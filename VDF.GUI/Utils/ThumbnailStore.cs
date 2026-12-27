// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VDF.Core.Utils;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using DynamicData;
using VDF.GUI.Utils;

namespace VDF.GUI.Utils {
	internal static class ThumbCacheHelpers {
		public static ThumbPack? Provider { get; set; }
		public static string XxHash64Hex(string s) {
			ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(s.AsSpan());
			byte[] hash = System.IO.Hashing.XxHash64.Hash(bytes);
			return Convert.ToHexStringLower(hash);
		}
		public static void DeletePackFolder(string? folder) {
			try {
				if (Directory.Exists(folder))
					Directory.Delete(folder, recursive: true);
			}
			catch { /* ignore */ }
		}

		public static string EnsureFolder(string baseFolder, string name) {
			var f = Path.Combine(baseFolder, name);
			Directory.CreateDirectory(f);
			return f;
		}

		/// <summary>
		/// Deletes the ThumbPack if the thumbnail width setting changed since the cache was created.
		/// Stores the current width in a marker file alongside the pack.
		/// </summary>
		public static void InvalidateIfWidthChanged(string packFolder, int currentWidth) {
			try {
				var markerPath = Path.Combine(packFolder, "thumbwidth.txt");
				if (File.Exists(markerPath)) {
					var stored = File.ReadAllText(markerPath).Trim();
					if (int.TryParse(stored, out var oldWidth) && oldWidth == currentWidth)
						return; // width unchanged, cache is valid
				}
				// Width changed or marker doesn't exist — delete the pack so it regenerates
				DeletePackFolder(packFolder);
				Directory.CreateDirectory(packFolder);
				File.WriteAllText(Path.Combine(packFolder, "thumbwidth.txt"), currentWidth.ToString());
			}
			catch { /* ignore */ }
		}

		public static void SetActiveProvider(ThumbPack? provider) {
			var path = Provider?.GetDirectory();
			try { Provider?.Dispose(); } catch { }
			DeletePackFolder(path);

			Provider = provider;
		}
	}

	/// <summary>
	/// A large, append-only thumbnail cache:
	///  - thumbs.pack : Binary data (JPEGs in sequence)
	///  - thumbs.idx  : JSON { key -> (offset,length) }
	/// </summary>
	public sealed class ThumbPack  {
		static long nextGeneration;
		readonly long generation = Interlocked.Increment(ref nextGeneration);
		internal (long Generation, string Key) BitmapKey(string key) => (generation, key);
		bool disposed;
		internal ThumbnailLru<Avalonia.Media.Imaging.Bitmap>.Lease? CacheDecoded(string key,
			Avalonia.Media.Imaging.Bitmap bitmap) {
			lock (_gate) {
				// Decoding runs outside the pack lock. Do not repopulate a retired
				// generation if switching results completed while the codec was busy.
				if (!disposed) return LRUBitmapCache.Instance.Add(BitmapKey(key), bitmap);
				bitmap.Dispose();
				return null;
			}
		}
		readonly FileStream _fs;
		FileStream? _package;
		long _baseOffset;
		long _baseLength;
		// Physical offset in the session file, excluding the separate stored ZIP slice.
		long sessionStart;
		bool _indexDirty;
		readonly string _packPath;
		readonly string _idxPath;
		readonly Dictionary<string, (long off, int len)> _idx;
		Data.IndexedThumbnailDirectory? _diskDirectory;
		bool temporaryView;
		readonly object _gate = new();
		public readonly string Folder;

		private ThumbPack(FileStream fs, string idxPath, Dictionary<string, (long, int)> idx, string packPath, string folder,
			Data.IndexedThumbnailDirectory? diskDirectory) {
			_fs = fs; _idxPath = idxPath; _idx = idx; Folder = folder; _packPath = packPath;
			_diskDirectory = diskDirectory;
			sessionStart = fs.Length;
		}

		public static ThumbPack Open(string folder) => Open(folder, null);

		internal static ThumbPack Open(string folder, Data.IndexedThumbnailDirectory? diskDirectory) {

			Directory.CreateDirectory(folder);
			string packPath = System.IO.Path.Combine(folder, "thumbs.pack");
			string idxPath = System.IO.Path.Combine(folder, "thumbs.idx");
			var fs = new FileStream(packPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
			try {
				using var input = diskDirectory == null && File.Exists(idxPath) ? File.OpenRead(idxPath) : null;
				var idx = input == null ? new Dictionary<string, (long, int)>()
					: System.Text.Json.JsonSerializer.Deserialize(input, Data.GuiJsonFieldsContext.Default.ThumbPackIndex) ?? new();
				return new ThumbPack(fs, idxPath, idx, packPath, folder, diskDirectory);
			}
			catch { fs.Dispose(); throw; }
		}

		public bool Contains(string key) {
			lock (_gate) return _diskDirectory?.ContainsKey(key) ?? _idx.ContainsKey(key);
		}

		// The original pack remains readable through its open handle if a save
		// replaces the archive. Only previews generated in this session are appended.
		internal void UseStoredPack(FileStream package, long offset, long length) {
			_package = package;
			_baseOffset = offset;
			_baseLength = length;
		}

		/// <summary>
		/// Inserts JPEG from src into the pack (if key does not exist OR existing entry
		/// is zero-length — see below). Returns with (offset, length).
		///
		/// Zero-length entries are treated as "missing" for two reasons (issue #751):
		///  - A 0-byte write means the producer (e.g. JoinImages) failed to write a JPEG.
		///    Recording a (off, 0) entry would mean the next OpenKey returns an empty slice,
		///    Bitmap construction throws, the UI shows blank, AND the per-path key is
		///    permanently latched, so explicit "Load thumbnails for group" would no-op
		///    forever.
		///  - Lets a corrupted pack from a prior session self-heal: empty entries become
		///    overwritable, and the next attempt that actually writes bytes wins.
		/// </summary>
		public (long off, int len) AppendIfMissing(string key, Action<Stream> writeJpeg) =>
			AppendIfMissing(key, writeJpeg, CancellationToken.None);

		// Bound producer memory and coalesce the same key without keeping a lock per
		// result forever. Reads and exports use _gate only and never wait for encoding.
		static readonly SemaphoreSlim[] Producers = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
		static readonly SemaphoreSlim EncodeSlots = new(2, 2);

		internal (long off, int len) AppendIfMissing(string key, Action<Stream> writeJpeg, CancellationToken token, bool verifyJpeg = false) {
			var producer = Producers[(int)((uint)key.GetHashCode() % (uint)Producers.Length)];
			producer.Wait(token);
			try {
				EncodeSlots.Wait(token);
				try {
					if (TryGetReadableEntry(key, out long offset, out int length)) {
						if (!verifyJpeg) return (offset, length);
						// An index hit can still point at a damaged JPEG with the right
						// byte count. Validate prior bytes outside _gate before discarding
						// freshly extracted frames. A failed decode only invalidates this slice.
						using var cached = OpenKey(key);
						if (cached != null && CanDecodeJpeg(cached)) return (offset, length);
						token.ThrowIfCancellationRequested();
						ReportFailedDecode(offset, length);
					}
					using var data = new MemoryStream();
					using (var limiting = new LengthCountingStream(data))
						writeJpeg(limiting);
					token.ThrowIfCancellationRequested();
					lock (_gate) {
						token.ThrowIfCancellationRequested();
						if (TryGetReadableEntry(key, out offset, out length)) return (offset, length);
						// A seek flushes earlier buffered appends. Reposition only after
						// opening a nonempty pack or reading it for an export.
						long end = _fs.Length;
						if (_fs.Position != end) _fs.Position = end;
						long off = checked(_baseLength + end);
						int len = checked((int)data.Length);
						if (len == 0) return (off, 0);
						_fs.Write(data.GetBuffer(), 0, len);
						if (_diskDirectory != null) _diskDirectory.AddSessionEntry(key, off, len);
						else _idx[key] = (off, len);
						_indexDirty = true;
						return (off, len);
					}
				}
				finally { EncodeSlots.Release(); }
			}
			finally { producer.Release(); }
		}

		static bool CanDecodeJpeg(Stream source) {
			try {
				using var decoded = SkiaSharp.SKBitmap.Decode(source);
				return decoded != null && decoded.Width > 0 && decoded.Height > 0;
			}
			catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) {
				return false;
			}
		}

		readonly HashSet<(long off, int len)> failedDecodes = [];
		internal void ReportFailedDecode(long off, int len) {
			// A later append has a new offset. A stale reader can never evict it.
			lock (_gate) failedDecodes.Add((off, len));
		}

		internal bool TryGetReadableEntry(string key, out long off, out int len) {
			lock (_gate) {
				if (!TryGetEntry(key, out off, out len) || off < 0 || len <= 0) return false;
				if (failedDecodes.Contains((off, len))) return false;
				if (off < _baseLength)
					return _package != null && len <= _baseLength - off && _baseOffset + off <= _package.Length - len;
				return off - _baseLength <= _fs.Length - len;
			}
		}

		public bool TryGetEntry(string key, out long off, out int len) {
			lock (_gate) {
				if (_diskDirectory != null) return _diskDirectory.TryGetEntry(key, out off, out len);
				if (_idx.TryGetValue(key, out var e)) { off = e.off; len = e.len; return true; }
				off = 0; len = 0; return false;
			}
		}

		public Stream? OpenKey(string key) => OpenKey(key, out _);

		internal Stream? OpenKey(string key, out long offset) {
			lock (_gate) {
				if (!TryGetReadableEntry(key, out offset, out int length)) return null;
				if (_package != null && offset < _baseLength) {
					if (offset < 0 || length <= 0 || length > _baseLength - offset) return null;
					return new StreamSlice(_package, _baseOffset + offset, length, leaveOpen: true);
				}
				// The independent reader cannot see bytes buffered by the writer.
				_fs.Flush();
				var rfs = new FileStream(_packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, useAsync: false);
				// This FileStream belongs exclusively to the returned slice. Keeping it open
				// leaked one file handle for every thumbnail decoded while scrolling.
				return new StreamSlice(rfs, offset - _baseLength, length, leaveOpen: false);
			}
		}
		public void FlushIndex() => FlushIndex(CancellationToken.None);

		void FlushIndex(CancellationToken token) {
			lock (_gate) {
				if (!_indexDirty && File.Exists(_idxPath)) return;
				_fs.Flush();
				string temp = _idxPath + ".tmp";
				try {
					using (var output = File.Create(temp)) {
						if (_diskDirectory != null) {
							using var budget = new Data.IndexIoBudget(token);
							_diskDirectory.WriteJson(output, budget);
						}
						else System.Text.Json.JsonSerializer.SerializeAsync(output, _idx, Data.GuiJsonFieldsContext.Default.ThumbPackIndex, token)
							.GetAwaiter().GetResult();
					}
					File.Move(temp, _idxPath, overwrite: true);
				}
				finally { File.Delete(temp); }
				_indexDirty = false;
			}
		}

		// Called while opening the provider, before exposing it to loaders. Replay
		// only the journal bytes; never extract or duplicate the stored base ZIP.
		internal void ApplyDeltaEntries(IReadOnlyList<string> deltaPaths, CancellationToken token) {
			lock (_gate) {
				temporaryView = true;
				token.ThrowIfCancellationRequested();
				if (deltaPaths.Count == 0) return;
				long start = _fs.Length;
				if (start != sessionStart) throw new InvalidOperationException("Cannot replay over uncommitted previews.");
				if (_diskDirectory == null) {
					long total = File.Exists(_idxPath) ? new FileInfo(_idxPath).Length : 0;
					foreach (var path in deltaPaths) {
						token.ThrowIfCancellationRequested();
						using var zip = ZipFile.OpenRead(path);
						total = checked(total + (zip.GetEntry("thumbs.idx")?.Length ?? 0));
						if (!Data.IndexedThumbnailDirectory.ShouldUse(total)) continue;
						// A small (or absent) base can grow into a large directory
						// through the journal. Keep that overlay on disk too.
						FlushIndex(token);
						using var budget = Data.IndexIoBudget.ForResultRead(token);
						var scratch = Path.Combine(Folder, Path.GetRandomFileName());
						_diskDirectory = Data.IndexedThumbnailDirectory.Open(_idxPath, scratch, scratch + ".changes",
							0, new FileInfo(_idxPath).Length, budget, token, allowSmallBase: true);
						_idx.Clear();
						_idx.TrimExcess();
						break;
					}
				}
				void Replay(Action<string, long, int> put) {
					foreach (var path in deltaPaths) {
						token.ThrowIfCancellationRequested();
						using var zip = ZipFile.OpenRead(path);
						long offset = checked(_baseLength + _fs.Seek(0, SeekOrigin.End));
						DeltaPreviews.Append(zip, _fs, offset, put, token);
					}
					_fs.Flush();
					token.ThrowIfCancellationRequested();
				}

				try {
					if (_diskDirectory != null) _diskDirectory.ReplaySession(Replay);
					else {
						var additions = new Dictionary<string, (long off, int len)>(StringComparer.Ordinal);
						Replay((key, off, len) => additions[key] = (off, len));
						foreach (var pair in additions) _idx[pair.Key] = pair.Value;
					}
					sessionStart = _fs.Length;
					_indexDirty |= sessionStart != start;
				}
				catch {
					_fs.SetLength(start);
					_fs.Position = start;
					throw;
				}
			}
		}

		// The owner calls this only after the full base or journal has committed,
		// before permitting another round of preview production.
		internal void MarkDeltaBoundary() {
			lock (_gate) sessionStart = _fs.Length;
		}

		internal long CaptureDeltaBoundary() {
			lock (_gate) return _fs.Length;
		}

		internal void MarkDeltaBoundary(long offset) {
			lock (_gate) sessionStart = Math.Max(sessionStart, Math.Min(offset, _fs.Length));
		}

		// Do not advance the boundary when staging a ZIP. If the later commit fails
		// all unpublished previews must still be available to the retry.
		internal void WriteDeltaEntries(ZipArchive target, CancellationToken token) {
			lock (_gate) {
				token.ThrowIfCancellationRequested();
				if (_fs.Length == sessionStart) return;
				long start = checked(_baseLength + sessionStart);
				void Visit(Action<string, long, int> visit) {
					void Valid(string key, long off, int len) {
						token.ThrowIfCancellationRequested();
						if (off < start || failedDecodes.Contains((off, len))) return;
						if (len <= 0 || off - _baseLength > _fs.Length - len)
							throw new InvalidDataException("Invalid session preview range.");
						visit(key, off, len);
					}
					if (_diskDirectory != null) _diskDirectory.ReadSessionFrom(start, Valid, token);
					else foreach (var pair in _idx) Valid(pair.Key, pair.Value.off, pair.Value.len);
				}

				// Compact overwritten and failed slices. Both passes enumerate the
				// same locked index, avoiding a second in-memory directory.
				_fs.Flush();
				Stream? output = null;
				var buffer = new byte[65536];
				try {
					Visit((key, off, len) => {
						output ??= target.CreateEntry("thumbs.pack", CompressionLevel.NoCompression).Open();
						_fs.Position = off - _baseLength;
						while (len > 0) {
							token.ThrowIfCancellationRequested();
							int size = Math.Min(len, buffer.Length);
							_fs.ReadExactly(buffer, 0, size);
							output.Write(buffer, 0, size);
							len -= size;
						}
					});
				}
				finally { output?.Dispose(); }
				if (output == null) return;

				using var stream = target.CreateEntry("thumbs.idx", CompressionLevel.Fastest).Open();
				using var writer = new Utf8JsonWriter(stream);
				writer.WriteStartObject();
				long offset = 0;
				Visit((key, _, len) => {
					DeltaPreviews.WriteEntry(writer, key, offset, len);
					offset = checked(offset + len);
				});
				writer.WriteEndObject();
			}
		}

		internal void WriteIncrementalEntries(ZipArchive archive, CancellationToken token) {
			lock (_gate) {
				token.ThrowIfCancellationRequested();
				using (var pack = archive.CreateEntry("thumbs.pack", CompressionLevel.NoCompression).Open())
					CopyTo(pack, token);
				FlushIndex(token);
				using var output = archive.CreateEntry("thumbs.idx", CompressionLevel.Fastest).Open();
				using var input = File.OpenRead(_idxPath);
				input.CopyToAsync(output, token).GetAwaiter().GetResult();
			}
		}

		public void CopyTo(Stream destination) => CopyTo(destination, CancellationToken.None);

		void CopyTo(Stream destination, CancellationToken token) {
			using var budget = new Data.IndexIoBudget(token);
			var buffer = new byte[128 * 1024];
			void Copy(Stream stream) {
				int read;
				while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
					destination.Write(buffer, 0, read);
					budget.Checkpoint();
				}
			}
			lock (_gate) {
				if (_package != null) {
					using var source = new StreamSlice(_package, _baseOffset, _baseLength, leaveOpen: true);
					Copy(source);
				}
				_fs.Flush();
				_fs.Seek(0, SeekOrigin.Begin);
				Copy(_fs);
				_fs.Seek(0, SeekOrigin.End);
			}
		}

		public void Dispose() {
			lock (_gate) {
				if (disposed) return;
				disposed = true;
			}
			// A temporary indexed view is discarded on close. Only explicit full
			// exports need its combined index; a journal commit already has its own.
			try { if (!temporaryView && (_diskDirectory == null || _indexDirty)) FlushIndex(); }
			finally {
				LRUBitmapCache.Instance.RemoveGeneration(generation);
				_diskDirectory?.Dispose();
				_package?.Dispose();
				_fs.Dispose();
			}
		}

		public string? GetDirectory() => Folder;
	}

	/// <summary> Stream slice without copy (reads range [offset, offsetlength) from shared FileStream). </summary>
	internal sealed class StreamSlice : Stream {
		readonly FileStream _fs;
		readonly long _start;
		readonly long _len;
		long _pos;
		readonly bool _leaveOpen;
		public StreamSlice(FileStream fs, long start, long len, bool leaveOpen) {
			_fs = fs; _start = start; _len = len; _pos = 0; _leaveOpen = leaveOpen;
		}
		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => false;
		public override long Length => _len;
		public override long Position { get => _pos; set => Seek(value, SeekOrigin.Begin); }
		public override void Flush() { }
		public override int Read(byte[] buffer, int offset, int count) {
			count = (int)Math.Min(count, _len - _pos);
			if (count <= 0) return 0;
			lock (_fs) {
				_fs.Seek(_start + _pos, SeekOrigin.Begin);
				int n = _fs.Read(buffer, offset, count);
				_pos += n; return n;
			}
		}
		public override long Seek(long offset, SeekOrigin origin) {
			long np = origin switch {
				SeekOrigin.Begin => offset,
				SeekOrigin.Current => _pos + offset,
				SeekOrigin.End => _len + offset,
				_ => _pos
			};
			_pos = Math.Max(0, Math.Min(_len, np));
			return _pos;
		}
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		protected override void Dispose(bool disposing) { if (!disposing || _leaveOpen) return; try { _fs.Dispose(); } catch { } }
	}

	internal sealed class LengthCountingStream : Stream {
		readonly Stream _inner;
		public long BytesWritten { get; private set; }
		public LengthCountingStream(Stream inner) => _inner = inner;
		public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() => _inner.Flush();
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) {
			_inner.Write(buffer, offset, count);
			BytesWritten += count;
		}

		public override void Write(ReadOnlySpan<byte> buffer) {
			_inner.Write(buffer);
			BytesWritten += buffer.Length;
		}

		public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) {
			BytesWritten += buffer.Length;
			return _inner.WriteAsync(buffer, ct);
		}
	}

	internal static class LRUBitmapCache {
		internal static readonly ThumbnailLru<Avalonia.Media.Imaging.Bitmap> Instance =
			new(128L * 1024 * 1024, bitmap => (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4);
	}

	// Entries have one reference while in the LRU, plus one per displayed row.
	// Concurrent loaders transfer ownership even when another decoder won the race.
	internal sealed class ThumbnailLru<T>(long maxBytes, Func<T, long> measure) where T : class, IDisposable {
		readonly object gate = new();
		readonly LinkedList<(long, string)> recent = new();
		readonly Dictionary<(long, string), Entry> entries = new();
		long bytes;

		internal sealed class Entry(T value, LinkedListNode<(long, string)> node, long size) {
			int references = 1;
			internal T Value => value;
			internal LinkedListNode<(long, string)> Node => node;
			internal long Size => size;
			internal Lease Acquire() {
				Interlocked.Increment(ref references);
				return new Lease(this);
			}
			internal void Release() {
				if (Interlocked.Decrement(ref references) == 0) value.Dispose();
			}
		}

		internal sealed class Lease(Entry entry) : IDisposable {
			Entry? owner = entry;
			internal T Value => owner!.Value;
			internal (long, string) Key => owner!.Node.Value;
			public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
		}

		internal Lease? TryAcquire((long, string) key) {
			lock (gate) {
				if (!entries.TryGetValue(key, out var entry)) return null;
				recent.Remove(entry.Node);
				recent.AddFirst(entry.Node);
				return entry.Acquire();
			}
		}

		internal Lease Add((long, string) key, T value) {
			try {
				var size = measure(value);
				lock (gate) {
					if (TryAcquire(key) is { } existing) return existing;
					var entry = new Entry(value, recent.AddFirst(key), size);
					entries.Add(key, entry);
					value = null!;
					bytes += size;
					var lease = entry.Acquire();
					while (bytes > maxBytes && recent.Last != null)
						Remove(recent.Last.Value);
					return lease;
				}
			}
			finally { value?.Dispose(); }
		}

		void Remove((long, string) key) {
			var entry = entries[key];
			entries.Remove(key);
			recent.Remove(entry.Node);
			bytes -= entry.Size;
			entry.Release();
		}

		internal void RemoveGeneration(long generation) {
			lock (gate) {
				foreach (var key in entries.Keys.Where(key => key.Item1 == generation).ToArray())
					Remove(key);
			}
		}
	}
}
