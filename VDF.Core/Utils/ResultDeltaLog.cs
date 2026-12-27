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
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Buffers;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace VDF.Core.Utils {
	// HEAD is the sole commit point. It contains only fixed-size numeric identities,
	// never paths. Unreferenced files (including interrupted writes) are not replayed.
	internal sealed class ResultDeltaLog : IDisposable {
		readonly record struct Entry(long Generation, long Length, long Modified, byte[] Hash);
		readonly record struct Member(long Length, uint Crc);
		readonly record struct Identity(long Length, long Modified, Member Scan, Member Index, Member Pack) {
			// Copying a result set may reset timestamps without changing any
			// of its data. Use the stricter full identity during a live commit.
			internal bool SameContent(Identity other) => this == (other with { Modified = this.Modified });
		}
		static ReadOnlySpan<byte> Magic => "VDFHEAD1"u8;
		static ReadOnlySpan<byte> Retired => "VDFDONE1"u8;
		const int DigestSize = SHA256.HashSizeInBytes;
		const int EntrySize = 3 * sizeof(long) + DigestSize;

		readonly string package;
		readonly Identity identity;
		readonly Entry[] entries;
		readonly byte[]? stamp;
		// Every snapshot of a chain leases the first immutable segment. This
		// protects all generations with one handle, independent of chain length.
		FileStream? lease;
		bool disposed;
		internal long Generation => entries.Length == 0 ? 0 : entries[^1].Generation;
		internal IReadOnlyList<string> Paths { get; }
		string Head => package + ".delta.head";
		string Retirement => Paths[0] + ".retired";
		string Segment(long generation) => $"{package}.delta-{generation:x16}.zip";

		ResultDeltaLog(string package, Identity identity, Entry[] entries, byte[]? stamp) {
			this.package = package;
			this.identity = identity;
			this.entries = entries;
			this.stamp = stamp;
			Paths = Array.AsReadOnly(entries.Select(e => Segment(e.Generation)).ToArray());
			if (entries.Length == 0) return;
			try {
				lease = OpenSegment(0);
				CheckSegments(acceptCopiedTimes: true);
			}
			catch { Dispose(); throw; }
		}

		static Identity Identify(string package) {
			using var file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			using var archive = new ZipArchive(file, ZipArchiveMode.Read, true);
			Member Read(string name, bool required = false) {
				var entry = archive.GetEntry(name);
				if (entry == null && required) throw new InvalidDataException($"Missing {name}.");
				return entry == null ? new Member(-1, 0) : new Member(entry.Length, entry.Crc32);
			}
			return new(file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks,
				Read("scan.json", true), Read("thumbs.idx"), Read("thumbs.pack"));
		}

		static FileInfo Regular(string path) {
			var file = new FileInfo(path);
			if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) {
				throw new InvalidDataException("A result delta must be a regular file.");
			}
			return file;
		}

		static (Identity Identity, Entry[] Entries, byte[]? Stamp) ReadHead(string path) {
			try { Regular(path); }
			catch (FileNotFoundException) {
				// Never silently open just the base if power failed between parking
				// the old HEAD and the file replacement. Keep the evidence intact.
				try {
					using var parked = new FileStream(Regular(path + ".replacing").FullName, FileMode.Open,
						FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
					Span<byte> magic = new byte[8];
					parked.ReadExactly(magic);
					if (!magic.SequenceEqual(Retired))
						throw new IOException("Interrupted result replacement. The previous HEAD was preserved in " + parked.Name);
				}
				catch (FileNotFoundException) { }
				return default;
			}
			using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			using var reader = new BinaryReader(file);
			if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
				throw new InvalidDataException("Unknown result delta HEAD.");
			Member Part() => new(reader.ReadInt64(), reader.ReadUInt32());
			var id = new Identity(reader.ReadInt64(), reader.ReadInt64(), Part(), Part(), Part());
			int count = reader.ReadInt32();
			if (count <= 0 || file.Length - file.Position != (long)EntrySize * count + DigestSize)
				throw new InvalidDataException("Invalid result delta HEAD size.");
			var entries = new Entry[count];
			var seen = new HashSet<long>();
			for (int i = 0; i < count; i++) {
				var entry = new Entry(reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadBytes(DigestSize));
				if (entry.Generation <= 0 || !seen.Add(entry.Generation) || entry.Length <= 0)
					throw new InvalidDataException("Invalid result delta descriptor.");
				entries[i] = entry;
			}
			var hash = reader.ReadBytes(DigestSize);
			file.Position = 0;
			if (!Hash(file, file.Length - DigestSize, default).AsSpan().SequenceEqual(hash))
				throw new InvalidDataException("Corrupt result delta HEAD.");
			return (id, entries, hash);
		}

		internal static ResultDeltaLog Open(string packagePath) {
			string package = Path.GetFullPath(packagePath);
			var id = Identify(package);
			var current = ReadHead(package + ".delta.head");
			// A full save may already have replaced the base, including when
			// interrupted just before retirement of the old manifest.
			return new(package, id, current.Identity.SameContent(id) ? current.Entries : [], current.Stamp);
		}

		byte[] WriteHead(FileStream file, Entry[] chain) {
			using var writer = new BinaryWriter(file, Encoding.UTF8, true);
			writer.Write(Magic);
			writer.Write(identity.Length);
			writer.Write(identity.Modified);
			foreach (var part in new[] { identity.Scan, identity.Index, identity.Pack }) {
				writer.Write(part.Length);
				writer.Write(part.Crc);
			}
			writer.Write(chain.Length);
			foreach (var item in chain) {
				writer.Write(item.Generation);
				writer.Write(item.Length);
				writer.Write(item.Modified);
				writer.Write(item.Hash);
			}
			writer.Flush();
			file.Position = 0;
			byte[] stamp = Hash(file, file.Length, default);
			file.Write(stamp);
			file.Flush(true);
			return stamp;
		}

		static byte[] Hash(Stream stream, long left, CancellationToken token, Stream? copy = null) {
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
			try {
				while (left > 0) {
					token.ThrowIfCancellationRequested();
					int count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
					if (count == 0) throw new EndOfStreamException();
					hash.AppendData(buffer, 0, count);
					copy?.Write(buffer, 0, count);
					left -= count;
				}
				return hash.GetHashAndReset();
			}
			finally { ArrayPool<byte>.Shared.Return(buffer); }
		}

		FileStream OpenSegment(int index) =>
			new(Regular(Paths[index]).FullName, FileMode.Open, FileAccess.Read, FileShare.Read);

		void CheckSegments(CancellationToken token = default, bool verify = false, bool acceptCopiedTimes = false) {
			for (int i = 0; i < entries.Length; i++) {
				token.ThrowIfCancellationRequested();
				var file = Regular(Paths[i]);
				bool modified = file.LastWriteTimeUtc.Ticks != entries[i].Modified;
				if (file.Length != entries[i].Length || modified && !acceptCopiedTimes && !verify)
					throw new InvalidDataException($"Missing or modified result delta at generation {entries[i].Generation}.");
				if (!verify && !modified) continue;
				using var input = OpenSegment(i);
				if (!Hash(input, input.Length, token).AsSpan().SequenceEqual(entries[i].Hash))
					throw new InvalidDataException($"Result delta checksum mismatch at generation {entries[i].Generation}.");
				if (acceptCopiedTimes) entries[i] = entries[i] with { Modified = file.LastWriteTimeUtc.Ticks };
			}
		}

		internal void Verify(CancellationToken token) {
			ObjectDisposedException.ThrowIf(disposed, this);
			token.ThrowIfCancellationRequested();
			CheckSegments(token, verify: true);
		}

		static long NextGeneration() {
			Span<byte> random = stackalloc byte[sizeof(long)];
			long generation;
			do {
				RandomNumberGenerator.Fill(random);
				generation = BitConverter.ToInt64(random) & long.MaxValue;
			} while (generation == 0);
			return generation;
		}

		void CheckCurrent() {
			ObjectDisposedException.ThrowIf(disposed, this);
			if (Identify(package) != identity || !ReadHead(Head).Stamp.AsSpan().SequenceEqual(stamp))
				throw new IOException("The scan result package or its delta chain changed during the operation.");
		}

		// The caller holds the normal build lease. Also serialize the final
		// compare-and-rename with retirement, which may run on a separate thread.
		void Exclusive(Action action) {
			string key = OperatingSystem.IsLinux() ? package : package.ToUpperInvariant();
			using var gate = new Mutex(false, "VDF-ResultDelta-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
			try { gate.WaitOne(); }
			catch (AbandonedMutexException) { }
			try { action(); }
			finally { gate.ReleaseMutex(); }
		}

		internal ResultDeltaLog Commit(string stagedZip, Action<Action> publish, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			CheckCurrent();
			CheckSegments(token);
			string stage = Path.GetFullPath(stagedZip);
			string relative = Path.GetRelativePath(Path.GetDirectoryName(package)!, stage);
			if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
				|| PathComparer.ForCurrentPlatform.Equals(stage, package))
				throw new InvalidDataException("The staged delta must be local to its result package.");

			long generation = NextGeneration();
			string path = Segment(generation);
			string pending = Head + "." + Guid.NewGuid().ToString("N");
			bool ownsSegment = false, ownsHead = false, committed = false;
			ResultDeltaLog? next = null;
			try {
				// Never rename a caller-supplied path onto the chain. Copy only the
				// small delta and make it durable before the manifest can name it.
				byte[] digest;
				using (var input = new FileStream(Regular(stage).FullName, FileMode.Open, FileAccess.Read, FileShare.Read)) {
					using (var archive = new ZipArchive(input, ZipArchiveMode.Read, true)) {
						foreach (var item in archive.Entries) {
							string name = item.FullName.Replace('\\', '/');
							if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains(".."))
								throw new InvalidDataException("Unsafe entry in result delta.");
						}
					}
					input.Position = 0;
					using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
					ownsSegment = true;
					digest = Hash(input, input.Length, token, output);
					output.Flush(true);
				}
				var file = Regular(path);
				Entry[] chain = [.. entries, new(generation, file.Length, file.LastWriteTimeUtc.Ticks, digest)];
				byte[] newStamp;
				using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
					ownsHead = true;
					newStamp = WriteHead(output, chain);
				}
				next = new ResultDeltaLog(package, identity, chain, newStamp);
				token.ThrowIfCancellationRequested();
				bool active = true;
				try {
					publish(() => Exclusive(() => {
						if (!active || committed) throw new InvalidOperationException("Invalid result delta publication.");
						using var baseGuard = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
						CheckCurrent();
						next.CheckSegments(token);
						token.ThrowIfCancellationRequested();
						File.Move(pending, Head, overwrite: stamp != null);
						committed = true;
					}));
				}
				finally { active = false; }
				if (!committed) throw new IOException("The result delta was not published.");
				return next;
			}
			catch {
				next?.Dispose();
				throw;
			}
			finally {
				if (!committed) {
					if (ownsHead) File.Delete(pending);
					if (ownsSegment) File.Delete(path);
				}
			}
		}

		// A self-contained replacement can have exactly the same ZIP metadata as
		// the old base (for example Undo followed by Save). Detach the authoritative
		// HEAD *before* touching the base, or fail without calling the publisher.
		// The callback owns validation/rollback of the base and must throw on failure.
		internal void ReplaceBase(Action replace) {
			Exclusive(() => {
				CheckCurrent();
				if (stamp == null) {
					replace();
					return;
				}
				string parked = Head + ".replacing";
				using var guard = new FileStream(Head, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
				File.Move(Head, parked);
				try { replace(); }
				catch {
					File.Move(parked, Head);
					throw;
				}
				// The final reader of any prefix can reclaim the entire retired
				// chain, even if that reader is running in another process.
				if (Generation != 0) {
					try { File.Move(parked, Retirement); return; }
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
				}
				// The old manifest is already outside the live namespace. If the OS
				// delays deletion, leave a recognizable completed marker, never an
				// active HEAD that could replay after a same-name recreation.
				try {
					guard.Write(Retired);
					guard.Flush(true);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
				try { File.Delete(parked); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
			});
			Dispose();
		}

		internal void DeleteBase() => ReplaceBase(() => File.Delete(package));

		// Post-replacement compatibility path. Use ReplaceBase for new callers.
		internal void Retire() {
			if (Generation == 0) return;
			Dispose();
			Reclaim(detached: false);
		}

		void Reclaim(bool detached) {
			try {
				Exclusive(() => {
					var live = ReadHead(Head);
					Entry[] retired = entries;
					if (detached) {
						var marker = ReadHead(Retirement);
						if (!marker.Identity.SameContent(identity) || marker.Entries.Length < entries.Length ||
							live.Entries?.FirstOrDefault().Generation == entries[0].Generation) return;
						for (int i = 0; i < entries.Length; i++) {
							if (marker.Entries[i].Generation != entries[i].Generation ||
								!marker.Entries[i].Hash.AsSpan().SequenceEqual(entries[i].Hash)) return;
						}
						retired = marker.Entries;
					}
					else if (Identify(package).SameContent(identity) || !live.Stamp.AsSpan().SequenceEqual(stamp)) return;
					var locked = new List<FileStream>();
					try {
						foreach (var item in retired) {
							var file = Regular(Segment(item.Generation));
							if (file.Length != item.Length) return;
							var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None);
							locked.Add(input);
							if (!Hash(input, input.Length, default).AsSpan().SequenceEqual(item.Hash)) return;
						}
						if (!detached) {
							if (Identify(package).SameContent(identity) || !ReadHead(Head).Stamp.AsSpan().SequenceEqual(stamp)) return;
							File.Delete(Head);
						}
					}
					finally {
						foreach (var input in locked) input.Dispose();
					}
					foreach (var item in retired) File.Delete(Segment(item.Generation));
					if (detached) File.Delete(Retirement);
				});
			}
			catch (IOException) { }
			catch (InvalidDataException) { }
			catch (UnauthorizedAccessException) { }
		}

		public void Dispose() {
			disposed = true;
			if (Interlocked.Exchange(ref lease, null) is { } held) {
				held.Dispose();
				if (File.Exists(Retirement)) Reclaim(detached: true);
			}
		}
	}
}
