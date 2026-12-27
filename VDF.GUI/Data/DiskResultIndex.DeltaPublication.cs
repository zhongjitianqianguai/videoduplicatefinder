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
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using VDF.Core.Utils;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		internal void IncludePrunedGroups(HashSet<Guid> changes, CancellationToken token) {
			if (HasPrunedRows) {
				using var pruned = (rankConnection ?? Connection).CreateCommand();
				pruned.CommandText = "SELECT group_id FROM result_pruned_groups";
				using var reader = pruned.ExecuteReader();
				while (reader.Read()) {
					token.ThrowIfCancellationRequested();
					changes.Add(new Guid(reader.GetFieldValue<byte[]>(0)));
				}
			}
		}

		internal void IncludeProjectedGroups(string package, HashSet<Guid> changes, CancellationToken token) {
			IncludePrunedGroups(changes, token);
			using var query = Connection.CreateCommand();
			query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='delta_projection'";
			if (query.ExecuteScalar() != null) {
				query.CommandText = "SELECT source FROM delta_projection";
				using var reader = query.ExecuteReader();
				while (reader.Read()) {
					token.ThrowIfCancellationRequested();
					changes.Add(new Guid(reader.GetFieldValue<byte[]>(0)));
				}
				return;
			}

			// Legacy v4 indexes did not record groups changed by import filters.
			// A compact, contiguous stream of original row references proves that
			// no member was omitted or duplicated. Check this once, never on a
			// subsequent incremental generation. No media or preview reads.
			using var registration = token.Register(InterruptQuery);
			using var original = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			using var archive = new ZipArchive(original, ZipArchiveMode.Read, true);
			var metadata = ReadDeltaBase(Connection);
			if (metadata.Generation == 0 && metadata.Source.EntryDataOffset >= 0 &&
				IsCompactSequence(original, metadata.Source, token))
				return;

			// Legacy projections may be interleaved, compressed or split into
			// overlapping groups. Compare their cardinalities against the source.
			using var snapshot = ResultDeltaLog.Open(package);
			var counts = new Dictionary<Guid, int>();
			foreach (var row in ResultDeltaReplay.ReadRows(archive, snapshot, token)) {
				if (ResultDeltaReplay.Group(row.Payload) is Guid group)
					counts[group] = counts.GetValueOrDefault(group) + 1;
			}
			query.CommandText = "SELECT group_id,row_count FROM group_stats ORDER BY first_row";
			using var stats = query.ExecuteReader();
			while (stats.Read()) {
				token.ThrowIfCancellationRequested();
				var id = new Guid(stats.GetFieldValue<byte[]>(0));
				if (!counts.Remove(id, out var count) || count != stats.GetInt64(1)) changes.Add(id);
			}
			changes.UnionWith(counts.Keys);
		}

		bool IsCompactSequence(FileStream original, SourceIdentity identity, CancellationToken token) {
			byte[] prefix = System.Text.Encoding.UTF8.GetBytes($"{{\"version\":{ScanResultsEnvelope.CurrentVersion},\"items\":[");
			var header = new byte[prefix.Length];
			if (RandomAccess.Read(original.SafeFileHandle, header, identity.EntryDataOffset) != header.Length ||
				!header.AsSpan().SequenceEqual(prefix)) return false;
			using var validation = Connection.CreateCommand();
			// A single sequential pass over integer fields in the old index.
			validation.CommandText = "SELECT source_offset,source_length FROM rows ORDER BY id";
			using var reader = validation.ExecuteReader();
			long offset = identity.EntryDataOffset + prefix.Length;
			while (reader.Read()) {
				token.ThrowIfCancellationRequested();
				if (reader.IsDBNull(0) || reader.GetInt64(0) != offset) return false;
				offset += reader.GetInt64(1) + 1;
			}
			reader.Close();
			if (offset + 1 != identity.EntryDataOffset + identity.EntryLength) return false;
			// Splitting an original group can change only the ids, leaving
			// offsets contiguous. Check the first original of every group too.
			validation.CommandText = """
				SELECT g.group_id, r.payload,r.source_offset,r.source_length,r.source_crc
				FROM group_stats g CROSS JOIN rows r WHERE r.id=g.first_row ORDER BY g.first_row
				""";
			using var members = validation.ExecuteReader();
			var scratch = new byte[65536];
			while (members.Read()) {
				token.ThrowIfCancellationRequested();
				var bytes = ReadPayload(members, 1, 2, 3, 4, scratch, out int size);
				if (ResultDeltaReplay.Group(bytes.AsSpan(0, size)) != new Guid(members.GetFieldValue<byte[]>(0))) return false;
			}
			return true;
		}

		internal List<DuplicateItemVM> ReadRetainedGroup(Guid group, CancellationToken token) {
			using var query = DeltaCommand($"""
				SELECT r.id,r.payload,r.source_offset,r.source_length,r.source_crc,r.group_id
				FROM rows r WHERE r.group_id=$gid AND ({LocalRetentionTest}) ORDER BY r.id
				""", ("$gid", SqliteType.Blob));
			query.Parameters[0].Value = group.ToByteArray();
			using var input = query.ExecuteReader();
			var result = new List<DuplicateItemVM>();
			while (input.Read()) {
				token.ThrowIfCancellationRequested();
				long id = input.GetInt64(0);
				if (IsExcludedByRank(id)) continue;
				var row = ReadIndexedItem(input, 1, 2, 3, 4, 5);
				row.IndexedResultId = id;
				row.IndexedOriginalChecked = row.Checked;
				result.Add(row);
			}
			return result;
		}

		internal bool HasGroup(Guid group) {
			using var query = DeltaCommand("SELECT 1 FROM group_stats WHERE group_id=$gid", ("$gid", SqliteType.Blob));
			query.Parameters[0].Value = group.ToByteArray();
			return query.ExecuteScalar() != null;
		}

		// A filter can split an original group into several groups before the
		// first merge. On cold replay insert those groups at the original slot.
		internal void WriteProjectionOrder(ZipArchive zip, CancellationToken token) {
			using var query = Connection.CreateCommand();
			query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='delta_origin'";
			if (query.ExecuteScalar() == null) return;
			query.CommandText = "SELECT original,gid FROM delta_origin ORDER BY rowid";
			using var rows = query.ExecuteReader();
			if (!rows.Read()) return;
			using var output = zip.CreateEntry("projection.bin", CompressionLevel.Fastest).Open();
			do {
				token.ThrowIfCancellationRequested();
				output.Write(rows.GetFieldValue<byte[]>(0));
				output.Write(rows.GetFieldValue<byte[]>(1));
			} while (rows.Read());
		}

		internal static void WriteGroupPatch(string stage,
			IEnumerable<(Guid? Original, IEnumerable<DuplicateItemVM> Rows)> changes,
			Action<ZipArchive>? previews, CancellationToken token) {
			using var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
			using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true)) {
				ResultDeltaRows.Write(zip, changes.Select(change => (change.Original,
					change.Rows.Select(row => JsonSerializer.SerializeToUtf8Bytes(row, GuiJsonFieldsContext.Default.DuplicateItemVM)))), token);
				previews?.Invoke(zip);
			}
			token.ThrowIfCancellationRequested();
			output.Flush(true);
		}

		// The immutable segment and atomic HEAD are authoritative. SQLite is
		// derived and disposable, so interruption after HEAD only costs a rebuild.
		internal void CommitGroupPatch(string package, ResultPackageRevision revision, string stage, string policyKey,
			Action<Action> publish, CancellationToken token) {
			using var lease = AcquireBuildLease(package + ".browse.sqlite", token);
			using var log = ResultDeltaLog.Open(package);
			if (revision != ResultPackageRevision.Read(package) || log.Generation != revision.Generation ||
				ReadDeltaBase(Connection).Generation != revision.Generation)
				throw new IOException("The result snapshot changed during incremental merge.");
			using var next = log.Commit(stage, publish, token);
			try {
				ApplyDelta(next.Paths[^1], policyKey, revision.Generation, next.Generation, CancellationToken.None);
			}
			catch (Exception ex) {
				// Reopening checks the generation before accepting any index.
				Logger.Instance.TryInfo($"Incremental archive committed. Its index will be rebuilt on open: {ex.Message}");
			}
		}
	}
}
