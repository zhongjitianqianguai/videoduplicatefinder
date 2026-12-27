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
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace VDF.Core.Utils {
	// Each journal contains an independent pack. Offsets in its index start
	// at zero. Replaying in commit order leaves the latest value for each key.
	internal static class DeltaPreviews {
		static (ZipArchiveEntry? Pack, ZipArchiveEntry? Index) Entries(ZipArchive zip) {
			ZipArchiveEntry? pack = null, index = null;
			foreach (var entry in zip.Entries) {
				if (entry.FullName == "thumbs.pack")
					pack = pack == null ? entry : throw new InvalidDataException("Duplicate thumbs.pack.");
				if (entry.FullName == "thumbs.idx")
					index = index == null ? entry : throw new InvalidDataException("Duplicate thumbs.idx.");
			}
			if ((pack == null) != (index == null))
				throw new InvalidDataException("Incomplete thumbnail pair.");
			return (pack, index);
		}

		internal static void ReadIndex(ZipArchive zip, Action<string, long, int> visit, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			var (pack, index) = Entries(zip);
			if (index != null) ReadIndex(index, pack!.Length, visit, token, allowPlaceholder: true);
		}

		static void ReadIndex(ZipArchiveEntry entry, long packLength, Action<string, long, int> visit,
			CancellationToken token, bool allowPlaceholder) {
			using var input = entry.Open();
			var crc = new Crc32();
			var buffer = new byte[65536];
			var state = new JsonReaderState();
			int pending = 0;
			bool complete = false;
			long bytes = 0, offset = -1;
			int length = -1, field = 0;
			string? key = null;
			while (true) {
				token.ThrowIfCancellationRequested();
				int n = input.ReadAtLeast(buffer.AsSpan(pending), 1, throwOnEndOfStream: false);
				crc.Append(buffer.AsSpan(pending, n));
				bytes = checked(bytes + n);
				pending += n;
				if (bytes > entry.Length) throw new InvalidDataException("Oversized thumbnail index.");
				if (bytes == pending && n != 0 && pending < 3) continue;
				int skip = bytes == pending && buffer.AsSpan(0, pending).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
				var reader = new Utf8JsonReader(buffer.AsSpan(skip, pending - skip), n == 0, state);
				while (reader.Read()) {
					token.ThrowIfCancellationRequested();
					switch (reader.CurrentDepth) {
						case 0:
							if (reader.TokenType == JsonTokenType.EndObject) complete = true;
							else if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
							break;
						case 1:
							switch (reader.TokenType) {
								case JsonTokenType.PropertyName:
									key = reader.GetString();
									offset = length = -1;
									break;
								case JsonTokenType.StartObject: break;
								case JsonTokenType.EndObject:
									// Legacy packs use zero length for a missing thumbnail.
									// Omit those placeholders so a future load can repair them.
									if (key == null || length < 0 || offset < 0 || offset > packLength - length) throw Invalid();
									if (length > 0) visit(key, offset, length);
									else if (!allowPlaceholder) throw Invalid();
									key = null;
									break;
								default: throw Invalid();
							}
							break;
						case 2:
							if (reader.TokenType == JsonTokenType.PropertyName)
								field = reader.ValueTextEquals("Item1"u8) ? 1 : reader.ValueTextEquals("Item2"u8) ? 2 : 0;
							else {
								if (field == 1 && (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out offset))) throw Invalid();
								if (field == 2 && (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out length))) throw Invalid();
								field = 0;
							}
							break;
					}
				}
				if (n == 0) break;
				state = reader.CurrentState;
				int consumed = checked((int)reader.BytesConsumed + skip);
				pending -= consumed;
				buffer.AsSpan(consumed, pending).CopyTo(buffer);
				if (pending == buffer.Length) {
					if (pending >= 1024 * 1024) throw Invalid();
					Array.Resize(ref buffer, pending * 2);
				}
			}
			if (!complete || bytes != entry.Length || crc.GetCurrentHashAsUInt32() != entry.Crc32) throw Invalid();
			static InvalidDataException Invalid() => new("Invalid thumbnail index or out-of-range thumbnail.");
		}

		internal static long Append(ZipArchive zip, Stream target, long start,
			Action<string, long, int> visit, CancellationToken token, bool allowPlaceholder = false) {
			token.ThrowIfCancellationRequested();
			var (pack, index) = Entries(zip);
			if (pack == null) return 0;
			long bytes = 0;
			var crc = new Crc32();
			using (var source = pack.Open()) {
				var buffer = new byte[65536];
				int read;
				while ((read = source.Read(buffer)) > 0) {
					token.ThrowIfCancellationRequested();
					bytes = checked(bytes + read);
					if (bytes > pack.Length) throw new InvalidDataException("Oversized thumbnail pack.");
					crc.Append(buffer.AsSpan(0, read));
					target.Write(buffer, 0, read);
				}
			}
			if (bytes != pack.Length || crc.GetCurrentHashAsUInt32() != pack.Crc32)
				throw new InvalidDataException("Thumbnail pack length or CRC mismatch.");
			ReadIndex(index!, bytes, (key, off, length) => visit(key, checked(start + off), length), token, allowPlaceholder);
			return bytes;
		}

		internal static void WriteEntry(Utf8JsonWriter writer, string key, long offset, int length) {
			writer.WritePropertyName(key);
			writer.WriteStartObject();
			writer.WriteNumber("Item1", offset);
			writer.WriteNumber("Item2", length);
			writer.WriteEndObject();
			if (writer.BytesPending >= 65536) writer.Flush();
		}

		internal static void WriteMerged(ZipArchive original, IReadOnlyList<string> deltaPaths, ZipArchive output, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			using var directory = new MergedDirectory();
			long size = 0;
			Stream? destination = null;
			void Copy(ZipArchive archive) {
				if (Entries(archive).Pack == null) return;
				destination ??= output.CreateEntry("thumbs.pack", CompressionLevel.NoCompression).Open();
				size = checked(size + Append(archive, destination, size, directory.Add, token, ReferenceEquals(original, archive)));
			}
			try {
				Copy(original);
				foreach (string path in deltaPaths) {
					token.ThrowIfCancellationRequested();
					using var delta = ZipFile.OpenRead(path);
					Copy(delta);
				}
			}
			finally { destination?.Dispose(); }
			if (destination == null) return;
			using var stream = output.CreateEntry("thumbs.idx", CompressionLevel.Fastest).Open();
			using var json = new Utf8JsonWriter(stream);
			json.WriteStartObject();
			directory.Write(json, token);
			json.WriteEndObject();
		}

		// Avoid retaining a multi-million-entry directory while exporting. A key
		// and all its replacements always enter the same partition in commit order.
		sealed class MergedDirectory : IDisposable {
			readonly Dictionary<string, (long Offset, int Length)> rows = new(StringComparer.Ordinal);
			BinaryWriter?[]? files;

			public void Add(string key, long offset, int length) {
				if (files == null) {
					rows[key] = (offset, length);
					if (rows.Count < 65536) return;
					files = new BinaryWriter?[64];
					foreach (var row in rows) Spill(row.Key, row.Value.Offset, row.Value.Length);
					rows.Clear();
				}
				else Spill(key, offset, length);
			}

			void Spill(string key, long offset, int length) {
				ref var writer = ref files![key.GetHashCode(StringComparison.Ordinal) & 63];
				writer ??= new BinaryWriter(new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
					FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 32768, FileOptions.DeleteOnClose));
				writer.Write(key);
				writer.Write(offset);
				writer.Write(length);
			}

			internal void Write(Utf8JsonWriter output, CancellationToken token) {
				void Flush() {
					foreach (var row in rows) {
						token.ThrowIfCancellationRequested();
						WriteEntry(output, row.Key, row.Value.Offset, row.Value.Length);
					}
					rows.Clear();
				}
				if (files == null) Flush();
				else foreach (var writer in files) {
					if (writer == null) continue;
					var stream = writer.BaseStream;
					stream.Position = 0;
					using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
					while (stream.Position < stream.Length) {
						token.ThrowIfCancellationRequested();
						rows[reader.ReadString()] = (reader.ReadInt64(), reader.ReadInt32());
					}
					Flush();
				}
			}

			public void Dispose() {
				if (files != null) foreach (var writer in files) writer?.Dispose();
			}
		}
	}
}
