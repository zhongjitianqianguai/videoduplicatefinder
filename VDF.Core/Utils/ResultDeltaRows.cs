// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.IO.Compression;
using System.IO.Hashing;
using System.Text;

namespace VDF.Core.Utils {
	// One immutable patch, never an instruction to mutate the base archive.
	// Group boundaries are explicit so an empty replacement represents deletion.
	internal static class ResultDeltaRows {
		internal static void Write(ZipArchive archive, IEnumerable<(Guid? Original, IEnumerable<byte[]> Rows)> changes,
			CancellationToken token) {
			token.ThrowIfCancellationRequested();
			using var output = new BufferedStream(archive.CreateEntry("changes.bin", CompressionLevel.Fastest).Open(), 65536);
			using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
			writer.Write("VDFDROP1"u8);
			var seen = new HashSet<Guid>();
			foreach (var (original, rows) in changes) {
				token.ThrowIfCancellationRequested();
				if (original is Guid group) {
					if (!seen.Add(group)) throw new InvalidDataException("Duplicate replacement group.");
					writer.Write((byte)1);
					writer.Write(group.ToByteArray());
				}
				else writer.Write((byte)2);
				bool empty = true;
				foreach (var row in rows) {
					token.ThrowIfCancellationRequested();
					if (row.Length == 0) throw new InvalidDataException("Empty incremental row.");
					empty = false;
					writer.Write(row.Length);
					writer.Write(Crc32.HashToUInt32(row));
					writer.Write(row);
				}
				if (empty && !original.HasValue) throw new InvalidDataException("Empty incremental addition.");
				writer.Write(0);
			}
			writer.Write((byte)0);
		}

		internal static IEnumerable<(Guid? Original, List<byte[]> Rows)> Read(ZipArchive archive, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			var entry = archive.GetEntry("changes.bin") ?? throw new InvalidDataException("Missing incremental rows.");
			using var input = new BufferedStream(entry.Open(), 65536);
			using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
			if (!reader.ReadBytes(8).AsSpan().SequenceEqual("VDFDROP1"u8))
				throw new InvalidDataException("Unsupported result patch.");
			var seen = new HashSet<Guid>();
			while (true) {
				token.ThrowIfCancellationRequested();
				int mode = reader.ReadByte();
				if (mode == 0) break;
				if (mode != 1 && mode != 2) throw new InvalidDataException("Bad incremental group marker.");
				Guid? original = mode == 1 ? new Guid(reader.ReadBytes(16)) : null;
				if (original.HasValue && !seen.Add(original.Value)) throw new InvalidDataException("Duplicate replacement group.");
				var rows = new List<byte[]>();
				while (true) {
					token.ThrowIfCancellationRequested();
					int length = reader.ReadInt32();
					if (length == 0) break;
					if (length < 0 || length > entry.Length || length > Array.MaxLength)
						throw new InvalidDataException("Invalid incremental row length.");
					uint crc = reader.ReadUInt32();
					var bytes = reader.ReadBytes(length);
					if (bytes.Length != length || Crc32.HashToUInt32(bytes) != crc)
						throw new InvalidDataException("Damaged incremental row.");
					rows.Add(bytes);
				}
				if (!original.HasValue && rows.Count == 0) throw new InvalidDataException("Empty incremental addition.");
				yield return (original, rows);
			}
			if (input.ReadByte() != -1) throw new InvalidDataException("Trailing incremental data.");
		}
	}
}
