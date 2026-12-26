// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace VDF.GUI.Data {
	internal readonly record struct DiskResultSaveMapRecord(long Id, long Offset, int Length, uint Crc32);

	/// <summary>Owns a sequential, fixed-width map from indexed row IDs to saved scan.json payloads.</summary>
	internal sealed class DiskResultSaveMap : IDisposable {
		const int RecordSize = sizeof(long) + sizeof(long) + sizeof(int) + sizeof(uint);
		readonly string path;
		readonly FileStream stream;
		long lastId;
		long recordCount;
		bool completed;
		bool disposed;

		string TemporaryPath => path;
		internal long RecordCount => recordCount;

		DiskResultSaveMap(string path, FileStream stream) {
			this.path = path;
			this.stream = stream;
		}

		internal static DiskResultSaveMap CreateTemporary(string directory) {
			ArgumentException.ThrowIfNullOrWhiteSpace(directory);
			string fullDirectory = Path.GetFullPath(directory);
			if (!Directory.Exists(fullDirectory))
				throw new DirectoryNotFoundException("The result save-map directory does not exist.");

			for (int attempt = 0; attempt < 10; attempt++) {
				string path = Path.Combine(fullDirectory, "vdf-save-map-" + Guid.NewGuid().ToString("N") + ".tmp");
				try {
					var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
						FileShare.Read | FileShare.Delete, bufferSize: 1024 * 1024, FileOptions.SequentialScan);
					return new DiskResultSaveMap(path, stream);
				}
				catch (IOException) when (File.Exists(path)) { }
			}
			throw new IOException("Could not create a unique result save map.");
		}

		/// <summary>Append one output row; offsets are relative to the first byte of scan.json.</summary>
		internal void Append(long id, long offset, int length, uint crc32) {
			ObjectDisposedException.ThrowIf(disposed, this);
			if (completed) throw new InvalidOperationException("The result save map is complete.");
			if (id <= lastId) throw new InvalidDataException("Result save-map IDs must be strictly increasing.");
			if (offset < 0 || length <= 0) throw new ArgumentOutOfRangeException(nameof(offset));

			Span<byte> record = stackalloc byte[RecordSize];
			BinaryPrimitives.WriteInt64LittleEndian(record, id);
			BinaryPrimitives.WriteInt64LittleEndian(record[sizeof(long)..], offset);
			BinaryPrimitives.WriteInt32LittleEndian(record[(2 * sizeof(long))..], length);
			BinaryPrimitives.WriteUInt32LittleEndian(record[(2 * sizeof(long) + sizeof(int))..], crc32);
			stream.Write(record);
			lastId = id;
			recordCount = checked(recordCount + 1);
		}

		internal void Complete() {
			ObjectDisposedException.ThrowIf(disposed, this);
			if (completed) return;
			stream.Flush(flushToDisk: true);
			completed = true;
		}

		internal void EnsureComplete() {
			ObjectDisposedException.ThrowIf(disposed, this);
			if (!completed) throw new InvalidOperationException("The result save map must be completed before rebasing.");
			if (stream.Length != checked(recordCount * RecordSize))
				throw new InvalidDataException("The result save map has an incomplete record.");
		}

		internal IEnumerable<DiskResultSaveMapRecord> ReadRecords() {
			EnsureComplete();
			using var reader = new FileStream(path, FileMode.Open, FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete, bufferSize: 1024 * 1024, FileOptions.SequentialScan);
			byte[] bytes = new byte[RecordSize];
			long previousId = 0;
			for (long i = 0; i < recordCount; i++) {
				ReadExactly(reader, bytes);
				var record = Decode(bytes);
				if (record.Id <= previousId || record.Offset < 0 || record.Length <= 0)
					throw new InvalidDataException("The result save map contains an invalid record.");
				previousId = record.Id;
				yield return record;
			}
		}

		static DiskResultSaveMapRecord Decode(byte[] bytes) => new(
			BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(0, sizeof(long))),
			BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(sizeof(long), sizeof(long))),
			BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(2 * sizeof(long), sizeof(int))),
			BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(2 * sizeof(long) + sizeof(int), sizeof(uint))));

		static void ReadExactly(Stream stream, byte[] bytes) {
			int read = 0;
			while (read < bytes.Length) {
				int count = stream.Read(bytes, read, bytes.Length - read);
				if (count == 0) throw new EndOfStreamException("The result save map was truncated.");
				read += count;
			}
		}

		public void Dispose() {
			if (disposed) return;
			disposed = true;
			try { stream.Dispose(); }
			finally { File.Delete(path); }
		}
	}
}
