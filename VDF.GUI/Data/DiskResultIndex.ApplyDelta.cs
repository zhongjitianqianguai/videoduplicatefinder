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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using VDF.Core.Utils;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		readonly record struct DeltaBase(SourceIdentity Source, string Policy, long References, long Generation, bool HasGeneration);

		static DeltaBase ReadDeltaBase(SqliteConnection db, SqliteTransaction? tx = null) {
			using var command = db.CreateCommand();
			command.Transaction = tx;
			// Version 4 caches predate the journal. Inspect the actual table in
			// this snapshot, which can be in an attached read-only database.
			command.CommandText = "SELECT * FROM store_meta LIMIT 2";
			using var reader = command.ExecuteReader();
			if (!reader.Read() || reader.GetInt32(reader.GetOrdinal("schema_version")) != SchemaVersion ||
				!reader.GetBoolean(reader.GetOrdinal("cache_valid")))
				throw new InvalidDataException("Invalid result index metadata.");
			long Number(string field) => reader.GetInt64(reader.GetOrdinal(field));
			int generationColumn = -1;
			for (int i = 0; i < reader.FieldCount; i++)
				if (reader.GetName(i) == "delta_generation") generationColumn = i;
			var identity = new SourceIdentity(Number("source_entry_length"), checked((uint)Number("source_entry_crc")),
				Number("source_file_size"), Number("source_file_mtime_ticks"), Number("source_entry_data_offset"));
			var snapshot = new DeltaBase(identity, reader.GetString(reader.GetOrdinal("policy_key")),
				Number("source_reference_count"), generationColumn < 0 ? 0 : reader.GetInt64(generationColumn), generationColumn >= 0);
			if (reader.Read()) throw new InvalidDataException("Ambiguous result index metadata.");
			return snapshot;
		}

		// Keep this reader pinned to its original view. A new reader sees all
		// changes (including the journal generation) together after COMMIT.
		internal void ApplyDelta(string deltaZip, string policyKey, long previousGeneration, long generation, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			if (generation <= 0 || generation == previousGeneration || previousGeneration < 0)
				throw new InvalidDataException("Invalid result journal generation.");
			var snapshot = ReadDeltaBase(Connection);
			if (snapshot.Generation != previousGeneration)
				throw new IOException("The journal does not follow the selected result snapshot.");
			using var zip = ZipFile.OpenRead(deltaZip);
			using var db = OpenConnection(DatabasePath, create: false);
			using (var mode = db.CreateCommand()) {
				mode.CommandText = "PRAGMA journal_mode=WAL";
				if (mode.ExecuteScalar() as string != "wal") throw new IOException("Cannot open the result index in WAL mode.");
			}
			ExecutePragma(db, "PRAGMA synchronous=FULL;");
			using var pressure = new IndexBuildPressure(DatabasePath);
			using var budget = IndexIoBudget.ForIndexUpdate(token, pressure);
			using var monitor = budget.AttachSqliteProgressHandler(db);
			using var tx = db.BeginTransaction(deferred: false);
			if (snapshot != ReadDeltaBase(db, tx))
				throw new IOException("The result index changed before applying the journal.");
			if (!snapshot.HasGeneration)
				Execute(db, tx, "ALTER TABLE store_meta ADD COLUMN delta_generation INTEGER NOT NULL DEFAULT 0");
			Execute(db, tx, "CREATE TEMP TABLE touched(gid BLOB PRIMARY KEY) WITHOUT ROWID");
			SqliteCommand Command(string sql) {
				var command = db.CreateCommand();
				command.Transaction = tx;
				command.CommandText = sql;
				return command;
			}
			using var highWater = Command("SELECT coalesce(max(id),0) FROM rows");
			long nextId = Convert.ToInt64(highWater.ExecuteScalar());
			using var mark = Command("""
				INSERT OR IGNORE INTO touched SELECT $gid WHERE
				$original=2 OR EXISTS(SELECT 1 FROM group_stats WHERE group_id=$gid)=$original
				""");
			var marked = mark.Parameters.Add("$gid", SqliteType.Blob);
			var original = mark.Parameters.Add("$original", SqliteType.Integer);
			void Touch(Guid id, bool existing, bool tombstone = false) {
				marked.Value = id.ToByteArray();
				original.Value = tombstone ? 2 : existing ? 1 : 0;
				if (mark.ExecuteNonQuery() != 1)
					throw new InvalidDataException("Missing, repeated or conflicting journal group.");
			}
			using var members = Command("SELECT id,source_offset IS NOT NULL FROM rows WHERE group_id=$gid ORDER BY id");
			var memberGroup = members.Parameters.Add("$gid", SqliteType.Blob);
			using var remove = Command("DELETE FROM rows WHERE group_id=$gid");
			var removeGroup = remove.Parameters.Add("$gid", SqliteType.Blob);
			using var insert = Command("""
				INSERT INTO rows(id,group_id,path,checked,image,similarity,size,duration,resolution,created,payload)
				VALUES($id,$gid,$path,$checked,$image,$sim,$size,$duration,$resolution,$created,$payload)
				""");
			foreach (var name in new[] { "$id", "$gid", "$path", "$checked", "$image", "$sim", "$size", "$duration", "$resolution", "$created", "$payload" })
				insert.Parameters.Add(new SqliteParameter { ParameterName = name });
			var slots = new List<long>();
			var groups = new HashSet<Guid>();
			long references = snapshot.References;
			monitor.Run(() => {
				foreach (var (old, rows) in ResultDeltaRows.Read(zip, token)) {
					token.ThrowIfCancellationRequested();
					slots.Clear();
					groups.Clear();
					if (old is Guid previous) {
						// A projection can omit the original source group entirely.
						// Its tombstone must still survive a later cold rebuild.
						Touch(previous, true, rows.Count == 0);
						memberGroup.Value = removeGroup.Value = previous.ToByteArray();
						using (var member = members.ExecuteReader()) {
							while (member.Read()) {
								token.ThrowIfCancellationRequested();
								slots.Add(member.GetInt64(0));
								if (member.GetBoolean(1)) references--;
							}
						}
						if ((slots.Count == 0 && rows.Count != 0) || remove.ExecuteNonQuery() != slots.Count)
							throw new InvalidDataException("Inconsistent result group membership.");
					}
					else if (rows.Count == 0) throw new InvalidDataException("Empty appended group.");

					// Reserve one old slot for the first row of each split group.
					// Otherwise e.g. A1,A2,B1,B2 replacing two rows moves B behind
					// every unrelated group. Allocate the rest in peer order.
					if (slots.Count > 1) {
						foreach (byte[] payload in rows) {
							token.ThrowIfCancellationRequested();
							groups.Add(ResultDeltaReplay.Group(payload) ?? throw new InvalidDataException("Missing journal group ID."));
							if (groups.Count == slots.Count) break;
						}
					}
					int reserved = slots.Count == 1 ? 1 : groups.Count;
					groups.Clear();
					int firstSlot = 0, peerSlot = reserved;
					foreach (byte[] payload in rows) {
						token.ThrowIfCancellationRequested();
						var row = JsonSerializer.Deserialize(payload, GuiJsonFieldsContext.Default.DuplicateItemVM);
						if (row?.ItemInfo is not { } info) throw new InvalidDataException("Missing journal row information.");
						if (ResultDeltaReplay.Group(payload) != info.GroupId)
							throw new InvalidDataException("Missing or inconsistent journal group ID.");
						bool first = groups.Add(info.GroupId);
						if (first) {
							if (old == null && groups.Count > 1) throw new InvalidDataException("Mixed appended group.");
							if (info.GroupId != old) Touch(info.GroupId, false);
						}
						int slot = first && firstSlot < reserved ? firstSlot++ : peerSlot++;
						insert.Parameters[0].Value = slot < slots.Count ? slots[slot] : checked(++nextId);
						insert.Parameters[1].Value = info.GroupId.ToByteArray();
						insert.Parameters[2].Value = info.Path ?? string.Empty;
						insert.Parameters[3].Value = row.Checked;
						insert.Parameters[4].Value = info.IsImage;
						insert.Parameters[5].Value = info.Similarity;
						insert.Parameters[6].Value = info.SizeLong;
						insert.Parameters[7].Value = info.Duration.Ticks;
						insert.Parameters[8].Value = info.FrameSizeInt;
						insert.Parameters[9].Value = info.DateCreated.Ticks;
						insert.Parameters[10].Value = payload;
						if (insert.ExecuteNonQuery() != 1) throw new IOException("Cannot apply journal row.");
					}
				}
				RefreshDeltaStatistics(db, tx);
				Execute(db, tx, "CREATE TABLE IF NOT EXISTS delta_projection(source BLOB PRIMARY KEY) WITHOUT ROWID; DELETE FROM delta_projection; DROP TABLE IF EXISTS delta_origin;");
			});
			if (references < 0) throw new InvalidDataException("Inconsistent source references.");
			using var publish = Command("""
				UPDATE store_meta SET policy_key=$policy,source_reference_count=$refs,delta_generation=$next
				WHERE delta_generation=$prev AND cache_valid=1
				""");
			publish.Parameters.AddWithValue("$policy", policyKey);
			publish.Parameters.AddWithValue("$refs", references);
			publish.Parameters.AddWithValue("$next", generation);
			publish.Parameters.AddWithValue("$prev", previousGeneration);
			if (publish.ExecuteNonQuery() != 1) throw new IOException("Result generation changed during journal replay.");
			token.ThrowIfCancellationRequested();
			tx.Commit();
		}

		static void RefreshDeltaStatistics(SqliteConnection db, SqliteTransaction tx) {
			// Drive each aggregation from the small set of touched groups. Neither
			// untouched rows nor the old group_stats table need a full scan.
			void Accumulate(string sign) => Execute(db, tx, $$"""
				UPDATE store_totals SET rows=rows {{sign}} t.n,groups=groups {{sign}} t.g,
					bytes=bytes {{sign}} t.b,savings=savings {{sign}} t.s,
					checked_rows=checked_rows {{sign}} t.c,checked_bytes=checked_bytes {{sign}} t.cb
				FROM (SELECT coalesce(sum(row_count),0) n,count(*) g,coalesce(sum(positive_size),0) b,
					coalesce(sum(savings),0) s,coalesce(sum(checked_count),0) c,coalesce(sum(checked_bytes),0) cb
					FROM touched x CROSS JOIN group_stats s WHERE s.group_id=x.gid) t;
				""");
			Accumulate("-");
			Execute(db, tx, """
				DELETE FROM group_stats WHERE group_id IN (SELECT gid FROM touched);
				INSERT INTO group_stats(group_id,first_row,row_count,total_size,positive_size,savings,checked_count,checked_bytes)
				SELECT x.gid,min(r.id),count(*),sum(r.size),sum(max(0,r.size)),
					sum(max(0,r.size))-max(max(0,r.size)),sum(r.checked<>0),
					sum(CASE WHEN r.checked<>0 THEN max(r.size,0) ELSE 0 END)
				FROM touched x CROSS JOIN rows r INDEXED BY rows_group_id_id
				WHERE r.group_id=x.gid GROUP BY x.gid;
				""");
			Accumulate("+");
			// SQLite can silently promote integer overflow in a+b to a REAL.
			// Do not publish a cache that can no longer return exact counters.
			using var verify = db.CreateCommand();
			verify.Transaction = tx;
			verify.CommandText = """
				SELECT count(*)=1 AND min(
					typeof(rows)='integer' AND typeof(groups)='integer' AND typeof(bytes)='integer'
					AND typeof(savings)='integer' AND typeof(checked_rows)='integer' AND typeof(checked_bytes)='integer'
					AND groups BETWEEN 0 AND rows AND savings BETWEEN 0 AND bytes
					AND checked_rows BETWEEN 0 AND rows AND checked_bytes BETWEEN 0 AND bytes
				) FROM store_totals
				""";
			if (Convert.ToInt64(verify.ExecuteScalar()) != 1)
				throw new InvalidDataException("Invalid incremental result totals.");
		}
	}
}
