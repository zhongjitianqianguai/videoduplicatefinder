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
		readonly FileStream _fs;
		FileStream? _package;
		long _baseOffset;
		long _baseLength;
		bool _indexDirty;
		readonly string _packPath;
		readonly string _idxPath;
		readonly Dictionary<string, (long off, int len)> _idx;
		readonly Data.IndexedThumbnailDirectory? _diskDirectory;
		readonly object _gate = new();
		public readonly string Folder;

		private ThumbPack(FileStream fs, string idxPath, Dictionary<string, (long, int)> idx, string packPath, string folder,
			Data.IndexedThumbnailDirectory? diskDirectory) {
			_fs = fs; _idxPath = idxPath; _idx = idx; Folder = folder; _packPath = packPath;
			_diskDirectory = diskDirectory;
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
						long off = _baseLength + _fs.Seek(0, SeekOrigin.End);
						int len = checked((int)data.Length);
						if (len == 0) return (off, 0);
						_fs.Write(data.GetBuffer(), 0, len);
						_fs.Flush();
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
			try { if (_diskDirectory == null || _indexDirty) FlushIndex(); }
			finally { _diskDirectory?.Dispose(); _package?.Dispose(); _fs.Dispose(); }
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

	/// <summary> Small, size-limited LRU cache for UI bitmaps (RAM capped). </summary>
	internal static class LRUBitmapCache {
		static readonly object gate = new();
		static readonly LinkedList<(long, string)> lru = new();
		static readonly Dictionary<(long, string), (Avalonia.Media.Imaging.Bitmap bmp, LinkedListNode<(long, string)> node, long size)> map = new();
		static long currentBytes;
		public static long MaxBytes { get; set; } = 128L * 1024 * 1024; // 128 MB

		static long ApproxSize(Avalonia.Media.Imaging.Bitmap bmp)
			=> (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4;

		public static bool TryGet((long, string) key, out Avalonia.Media.Imaging.Bitmap? bitmap) {
			lock (gate) {
				if (map.TryGetValue(key, out var e)) {
					lru.Remove(e.node);
					lru.AddFirst(e.node);
					bitmap = e.bmp;
					return true;
				}
			}
			bitmap = null;
			return false;
		}

		public static Avalonia.Media.Imaging.Bitmap? GetOrCreate((long, string) key, Func<Avalonia.Media.Imaging.Bitmap?> loader) {
			if (TryGet(key, out var cached)) return cached;
			var bmp = loader();
			if (bmp == null) return null;
			var size = ApproxSize(bmp);
			lock (gate) {
				// Multiple visible rows can refer to the same thumbnail. Recheck after
				// decoding so concurrent loads do not leave orphaned LRU nodes behind.
				if (map.TryGetValue(key, out var existing)) {
					lru.Remove(existing.node);
					lru.AddFirst(existing.node);
					return existing.bmp;
				}
				var node = lru.AddFirst(key);
				map[key] = (bmp, node, size);
				currentBytes += size;
				EvictIfNeeded();
			}
			return bmp;
		}

		static void EvictIfNeeded() {
			while (currentBytes > MaxBytes && lru.Last != null) {
				var key = lru.Last.Value;
				lru.RemoveLast();
				if (map.Remove(key, out var e)) {
					currentBytes -= e.size;
					// Important: do not dispose – UI may still display the bitmap.
					//try { e.bmp.Dispose(); } catch { }
				}
			}
		}
	}

}
