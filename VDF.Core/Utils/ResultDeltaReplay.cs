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

using System.IO.Compression;
using System.Text.Json;
using VDF.GUI.Data;

namespace VDF.Core.Utils {
	internal static class ResultDeltaReplay {
		// Only patch payloads need seekable temporary storage. Base rows stay in
		// the original archive and retain their original scan.json offsets.
		sealed class Change(int generation, long position, int count) {
			internal readonly int Generation = generation;
			internal readonly long Position = position;
			internal readonly int Count = count;
			internal bool Applied;
			internal List<Change>? Children;
			internal bool Attached;
		}

		internal static IEnumerable<ScanResultRow> ReadRows(ZipArchive original, ResultDeltaLog snapshot,
			CancellationToken token, Action<int>? version = null) {
			token.ThrowIfCancellationRequested();
			var entry = original.GetEntry("scan.json") ?? throw new InvalidDataException("Missing scan.json.");
			using var input = entry.Open();
			var rows = ScanResultRowReader.ReadRowsWithOffsets(input, token, version);
			if (snapshot.Paths.Count == 0) {
				foreach (var row in rows) yield return row;
			}
			else {
				foreach (var row in Replay(rows, snapshot.Paths, token)) yield return row;
			}
			snapshot.Verify(token);
		}

		internal static IEnumerable<ScanResultRow> Replay(IEnumerable<ScanResultRow> original,
			IReadOnlyList<string> deltaPaths, CancellationToken token) {
			var changes = new Dictionary<Guid, List<Change>>();
			var order = new List<Change>();
			using var scratch = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
				FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
			using (var writer = new BinaryWriter(scratch, System.Text.Encoding.UTF8, leaveOpen: true)) {
				for (int i = 0; i < deltaPaths.Count; i++) {
					token.ThrowIfCancellationRequested();
					using var archive = ZipFile.OpenRead(deltaPaths[i]);
					foreach (var (key, items) in ResultDeltaRows.Read(archive, token)) {
						var change = new Change(i, scratch.Position, items.Count);
						if (key is { } id) {
							if (!changes.TryGetValue(id, out var list)) changes.Add(id, list = []);
							if (list.Count > 0 && list[^1].Generation == i)
								throw new InvalidDataException("Duplicate replacement in one result delta.");
							list.Add(change);
						}
						order.Add(change);
						foreach (var item in items) {
							token.ThrowIfCancellationRequested();
							writer.Write(item.Length);
							writer.Write(item);
						}
					}
					if (archive.GetEntry("projection.bin") is { } projection) {
						using var stream = projection.Open();
						var pair = new byte[32];
						for (long left = projection.Length; left > 0; left -= pair.Length) {
							token.ThrowIfCancellationRequested();
							stream.ReadExactly(pair);
							if (!changes.TryGetValue(new Guid(pair.AsSpan(0, 16)), out var sources) ||
								!changes.TryGetValue(new Guid(pair.AsSpan(16)), out var targets))
								throw new InvalidDataException("Missing projected result group.");
							var source = sources[^1];
							var target = targets[^1];
							if (source.Generation != i || target.Generation != i || source.Count != 0 ||
								source == target || target.Attached || source.Attached || target.Children != null)
								throw new InvalidDataException("Inconsistent result projection.");
							target.Attached = true;
							(source.Children ??= []).Add(target);
						}
					}
				}
			}

			using var reader = new BinaryReader(scratch);
			var pending = new Stack<(Change Change, long Position, int Remaining)>();
			foreach (var row in original) {
				token.ThrowIfCancellationRequested();
				Guid? group = Group(row.Payload);
				if (group == null || !changes.TryGetValue(group.Value, out var list)) {
					yield return row;
					continue;
				}
				if (!list[0].Applied)
					foreach (var replacement in Expand(list[0])) yield return replacement;
			}
			// Includes explicit appends and projected groups whose IDs did not
			// occur in the base archive. Preserve their first insertion order.
			foreach (var change in order)
				if (!change.Applied && !change.Attached)
					foreach (var replacement in Expand(change)) yield return replacement;

			IEnumerable<ScanResultRow> Expand(Change first) {
				Push(first);
				while (pending.TryPop(out var frame)) {
					token.ThrowIfCancellationRequested();
					if (scratch.Position != frame.Position) scratch.Position = frame.Position;
					int size = reader.ReadInt32();
					var payload = new byte[size];
					scratch.ReadExactly(payload);
					if (frame.Remaining > 1)
						pending.Push((frame.Change, scratch.Position, frame.Remaining - 1));
					Guid id = Group(payload) ?? throw new InvalidDataException("A result delta row has no group.");
					if (changes.TryGetValue(id, out var list)) {
						// Replacements can split a group or keep its ID. Only a later
						// generation can supersede a row produced by this generation.
						int lo = 0, hi = list.Count;
						while (lo < hi) {
							int mid = lo + (hi - lo) / 2;
							if (list[mid].Generation <= frame.Change.Generation) lo = mid + 1;
							else hi = mid;
						}
						if (lo < list.Count) {
							if (!list[lo].Applied) Push(list[lo]);
							continue;
						}
					}
					yield return new ScanResultRow(-1, payload);
				}
			}

			void Push(Change change) {
				change.Applied = true;
				if (change.Children is { } children)
					for (int n = children.Count - 1; n >= 0; n--)
						if (!children[n].Applied) Push(children[n]);
				if (change.Count != 0) pending.Push((change, change.Position, change.Count));
			}
		}

		internal static Guid? Group(ReadOnlySpan<byte> json) {
			var reader = new Utf8JsonReader(json);
			if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
				throw new JsonException("Expected a result row.");
			while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName) {
				bool info = reader.ValueTextEquals("ItemInfo"u8) || string.Equals(reader.GetString(), "ItemInfo", StringComparison.OrdinalIgnoreCase);
				reader.Read();
				if (!info) { reader.Skip(); continue; }
				if (reader.TokenType == JsonTokenType.Null) return null;
				if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Invalid result item.");
				while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName) {
					bool group = reader.ValueTextEquals("GroupId"u8) || string.Equals(reader.GetString(), "GroupId", StringComparison.OrdinalIgnoreCase);
					reader.Read();
					if (group) {
						if (reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var id)) return id;
						throw new JsonException("Invalid result group ID.");
					}
					reader.Skip();
				}
				return null;
			}
			return null;
		}

		internal static void Materialize(string packagePath, ResultDeltaLog snapshot, string destination, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			using var original = ZipFile.OpenRead(packagePath);
			string staging = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, Path.GetRandomFileName());
			using var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
			try {
				using (var output = new ZipArchive(file, ZipArchiveMode.Create)) {
					using (var stream = output.CreateEntry("scan.json", CompressionLevel.NoCompression).Open()) {
						using var writer = new Utf8JsonWriter(stream);
						writer.WriteStartObject();
						writer.WriteStartArray("items");
						int version = 1;
						foreach (var row in ReadRows(original, snapshot, token, n => version = n)) {
							writer.WriteRawValue(row.Payload, skipInputValidation: false);
							if (writer.BytesPending >= 128 * 1024) writer.Flush();
						}
						writer.WriteEndArray();
						writer.WriteNumber("version", Math.Max(1, version));
						writer.WriteEndObject();
					}
					DeltaPreviews.WriteMerged(original, snapshot.Paths, output, token);
					var buffer = new byte[128 * 1024];
					foreach (var entry in original.Entries) {
						if (entry.FullName is "scan.json" or "thumbs.idx" or "thumbs.pack") continue;
						token.ThrowIfCancellationRequested();
						using var source = entry.Open();
						using var target = output.CreateEntry(entry.FullName, CompressionLevel.NoCompression).Open();
						int length;
						while ((length = source.Read(buffer)) != 0) {
							token.ThrowIfCancellationRequested();
							target.Write(buffer, 0, length);
						}
					}
				}
				snapshot.Verify(token);
				token.ThrowIfCancellationRequested();
				File.Move(staging, destination, false);
			}
			catch {
				file.Dispose();
				try { File.Delete(staging); } catch (IOException) { }
				throw;
			}
		}
	}
}
