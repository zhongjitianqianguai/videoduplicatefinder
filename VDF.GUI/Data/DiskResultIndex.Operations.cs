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

using System.Linq;
using System.Threading;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VDF.Core.Utils;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		// Structural edits must be visible to the path/filter worker, but must
		// not mutate the shared browse cache before the archive is saved.
		internal void ForkForEditing(string path) {
			using (File.Open(path, FileMode.CreateNew, FileAccess.Write)) { }
			using var target = OpenConnection(path, create: false);
			Connection.BackupDatabase(target);
		}

		internal void EditPrivateIndex(string path, IReadOnlyDictionary<string, string>? moves,
			IEnumerable<(long Id, string NewPath)>? copies, Guid? replaceGroup, List<DuplicateItemVM>? replacement,
			CancellationToken token, HashSet<Guid>? affected = null) {
			var touched = new HashSet<Guid>();
			if (!Path.GetFileName(path).StartsWith("edit-", StringComparison.Ordinal))
				throw new InvalidOperationException("Only a private session index can be edited.");
			using var db = OpenConnection(path, create: false);
			using var tx = db.BeginTransaction();
			using var command = db.CreateCommand();
			command.Transaction = tx;
			if (moves != null || copies != null) {
				using var write = db.CreateCommand();
				write.Transaction = tx;
				write.CommandText = """
					UPDATE rows SET path=$path,payload=$payload,source_offset=NULL,source_length=NULL,source_crc=NULL WHERE id=$id
					""";
				var name = write.Parameters.Add("$path", SqliteType.Text);
				var data = write.Parameters.Add("$payload", SqliteType.Blob);
				var id = write.Parameters.Add("$id", SqliteType.Integer);
				// Read the pinned generation, never update a cursor being scanned.
				using var query = Connection.CreateCommand();
				query.CommandText = "SELECT id,payload,source_offset,source_length,source_crc,group_id,path FROM rows WHERE " +
					(copies != null ? "id=$key" : "path=$key");
				var key = query.Parameters.Add("$key", copies != null ? SqliteType.Integer : SqliteType.Text);
				long converted = 0;
				void Update(object lookup, string destination) {
					key.Value = lookup;
					using var input = query.ExecuteReader();
					while (input.Read()) {
						token.ThrowIfCancellationRequested();
						var row = ReadIndexedItem(input, 1, 2, 3, 4, 5);
						touched.Add(row.ItemInfo.GroupId);
						row.ItemInfo.Path = destination;
						id.Value = input.GetInt64(0);
						name.Value = destination;
						data.Value = JsonSerializer.SerializeToUtf8Bytes(row, GuiJsonFieldsContext.Default.DuplicateItemVM);
						if (write.ExecuteNonQuery() != 1) throw new IOException("Result row was changed.");
						if (!input.IsDBNull(2)) converted++;
					}
				}
				if (copies != null) foreach (var copy in copies) Update(copy.Id, copy.NewPath);
				else {
					// Preserve platform path equality, including non-ASCII case variants.
					foreach (string old in ReadDistinctDeltaPaths(token)) {
						if (moves!.TryGetValue(old, out string? destination)) Update(old, destination);
					}
				}
				command.CommandText = "UPDATE store_meta SET source_reference_count=source_reference_count-$converted";
				command.Parameters.AddWithValue("$converted", converted);
				command.ExecuteNonQuery();
			}
			if (replaceGroup is Guid group) {
				touched.Add(group);
				command.Parameters.AddWithValue("$old", group.ToByteArray());
				command.CommandText = "CREATE TEMP TABLE replacements(gid BLOB PRIMARY KEY) WITHOUT ROWID";
				command.ExecuteNonQuery();
				using var remember = db.CreateCommand();
				remember.Transaction = tx;
				remember.CommandText = "INSERT OR IGNORE INTO replacements VALUES($gid)";
				var newGroup = remember.Parameters.Add("$gid", SqliteType.Blob);
				command.CommandText = """
					INSERT INTO rows(group_id,path,checked,image,similarity,size,duration,resolution,created,payload)
					SELECT $gid,path,$checked,image,similarity,size,duration,resolution,created,$data
					FROM rows WHERE id=$id AND group_id=$old;
					""";
				var gid = command.Parameters.Add("$gid", SqliteType.Blob);
				var payload = command.Parameters.Add("$data", SqliteType.Blob);
				var source = command.Parameters.Add("$id", SqliteType.Integer);
				var check = command.Parameters.Add("$checked", SqliteType.Integer);
				foreach (var row in replacement!) {
					token.ThrowIfCancellationRequested();
					if (row.ItemInfo.GroupId == group) throw new InvalidOperationException("Replacement must have a fresh group ID.");
					touched.Add(row.ItemInfo.GroupId);
					newGroup.Value = gid.Value = row.ItemInfo.GroupId.ToByteArray();
					payload.Value = JsonSerializer.SerializeToUtf8Bytes(row, GuiJsonFieldsContext.Default.DuplicateItemVM);
					source.Value = row.IndexedResultId;
					check.Value = row.Checked;
					if (command.ExecuteNonQuery() != 1) throw new IOException("Original group member is no longer present.");
					remember.ExecuteNonQuery();
				}
				command.CommandText = """
					UPDATE store_meta SET source_reference_count=source_reference_count-
						(SELECT count(source_offset) FROM rows WHERE group_id=$old);
					DELETE FROM rows WHERE group_id=$old;
					DELETE FROM group_stats WHERE group_id=$old;
					INSERT INTO group_stats SELECT group_id,min(id),count(*),sum(size),sum(max(size,0)),
						sum(max(size,0))-max(max(size,0)),sum(checked),sum(checked*max(size,0))
						FROM rows WHERE group_id IN (SELECT gid FROM replacements) GROUP BY group_id;
					DELETE FROM store_totals;
					INSERT INTO store_totals SELECT coalesce(sum(row_count),0),count(*),coalesce(sum(positive_size),0),
						coalesce(sum(savings),0),coalesce(sum(checked_count),0),coalesce(sum(checked_bytes),0) FROM group_stats;
					""";
				command.ExecuteNonQuery();
			}
			token.ThrowIfCancellationRequested();
			tx.Commit();
			affected?.UnionWith(touched);
		}

		internal DuplicateItemVM[] ReadKeepers(IEnumerable<Guid> groups, HashSet<string> deleted, CancellationToken token) {
			var result = new List<DuplicateItemVM>();
			using var query = Connection.CreateCommand();
			query.CommandText = $"""
				SELECT r.id,r.payload,r.source_offset,r.source_length,r.source_crc,r.group_id,r.path
				FROM rows r WHERE r.group_id=$gid AND ({LocalRetentionTest}) ORDER BY r.id
				""";
			var key = query.Parameters.Add("$gid", SqliteType.Blob);
			foreach (var gid in groups) {
				token.ThrowIfCancellationRequested();
				key.Value = gid.ToByteArray();
				using var reader = query.ExecuteReader();
				while (reader.Read()) {
					if (IsExcludedByRank(reader.GetInt64(0)) || deleted.Contains(reader.GetString(6))) continue;
					result.Add(ReadIndexedItem(reader, 1, 2, 3, 4, 5));
					break;
				}
			}
			return result.ToArray();
		}

		// Work from the visible generation, including the external prune rank. A
		// failed file operation must retain every occurrence, even a singleton.
		internal HashSet<long> DeletionIds(HashSet<string> deleted, HashSet<string> failed,
			bool excludeHardLinks, CancellationToken token) {
			using var cancel = token.Register(InterruptQuery);
			var removed = new HashSet<long>();
			string filter = "1";
			if (!excludeHardLinks) {
				// Visit only affected groups plus pre-existing singletons. A manual
				// removal can have left a singleton in the external rank as well.
				var groups = FindIncrementalReviewGroups(deleted, [], token);
				if (HasPrunedRows) {
					using var singles = (rankConnection ?? Connection).CreateCommand();
					singles.CommandText = "SELECT group_id FROM result_remaining_group_stats WHERE row_count=1";
					using var rows = singles.ExecuteReader();
					while (rows.Read()) groups.Add(new Guid(rows.GetFieldValue<byte[]>(0)));
				}
				ExecuteQuerySql("""
					CREATE TEMP TABLE IF NOT EXISTS deletion_groups(gid BLOB PRIMARY KEY) WITHOUT ROWID;
					DELETE FROM deletion_groups;
					INSERT INTO deletion_groups SELECT group_id FROM group_stats WHERE row_count=1;
					""");
				using var add = DeltaCommand("INSERT OR IGNORE INTO deletion_groups VALUES($gid)", ("$gid", SqliteType.Blob));
				foreach (var group in groups) {
					token.ThrowIfCancellationRequested();
					add.Parameters[0].Value = group.ToByteArray();
					add.ExecuteNonQuery();
				}
				filter = "r.group_id IN (SELECT gid FROM deletion_groups)";
			}
			using var command = Connection.CreateCommand();
			command.CommandText = $"""
				SELECT r.group_id,r.id,r.path,r.size FROM rows r INDEXED BY rows_group_id_id
				WHERE {filter} AND ({LocalRetentionTest}) ORDER BY r.group_id,r.id
				""";
			using var reader = command.ExecuteReader();
			Guid? current = null;
			long single = 0;
			bool protect = false;
			int count = 0;
			var kept = new Dictionary<long, List<string>>();
			void Finish() {
				if (count == 1 && !protect) removed.Add(single);
			}
			while (reader.Read()) {
				token.ThrowIfCancellationRequested();
				long id = reader.GetInt64(1);
				if (IsExcludedByRank(id)) continue;
				var gid = new Guid(reader.GetFieldValue<byte[]>(0));
				if (gid != current) {
					Finish();
					kept.Clear();
					current = gid;
					count = 0;
				}
				string path = reader.GetString(2);
				if (deleted.Contains(path)) { removed.Add(id); continue; }
				bool failedPath = failed.Contains(path);
				if (excludeHardLinks) {
					long size = reader.GetInt64(3);
					if (!kept.TryGetValue(size, out var paths)) kept[size] = paths = [];
					if (!failedPath && paths.Any(other => HardLinkUtils.AreSameFile(path, other))) {
						removed.Add(id);
						continue;
					}
					paths.Add(path);
				}
				count++;
				single = id;
				protect = failedPath;
			}
			Finish();
			return removed;
		}
	}
}
