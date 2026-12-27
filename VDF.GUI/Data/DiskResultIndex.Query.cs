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

using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal enum DiskResultSort {
		Original, Size, Duration, Resolution, Created, Similarity, GroupSize, GroupBytes, CheckedGroups
	}

	internal sealed record DiskResultQuery(string PathNeedle, FileTypeFilter FileType, int? MinSimilarity,
		int? MaxSimilarity, bool OnlyCheckedGroups, DiskResultSort Sort, bool Descending);

	internal sealed record DiskResultPage(long Page, long TotalGroups, List<DuplicateItemVM> Rows);

	internal readonly record struct DiskResultThumbnailEdit(string Key, int Width);

	internal readonly record struct DiskResultAiEdit(int Probability, string SourcePath, string Reason, bool Completed, bool PreferredOriginal);

	internal readonly record struct DiskResultRowEdit(long Bytes, DiskResultThumbnailEdit? Thumbnail = null, DiskResultAiEdit? Ai = null) {
		internal void Apply(DuplicateItemVM row) {
			if (Thumbnail is { } thumb) {
				row.ThumbnailKey = thumb.Key;
				row.ItemInfo.ThumbnailWidth = thumb.Width;
			}
			if (Ai is { } ai) {
				row.ItemInfo.AiUpscaleProbability = ai.Probability;
				row.ItemInfo.AiUpscaleSourcePath = ai.SourcePath;
				row.ItemInfo.AiUpscaleReason = ai.Reason;
				row.ItemInfo.AiUpscaleDetectionCompleted = ai.Completed;
				row.ItemInfo.AiUpscalePreferredOriginal = ai.PreferredOriginal;
			}
		}
	}

	internal sealed partial class DiskResultIndex {
		const int GroupsPerPage = 32;
		DiskResultQuery? currentQuery;
		long rankedGroups;
		string rowVisibility = "1";
		string rowOrder = "r.id";
		string? directGroupOrder;
		SqliteConnection? rankConnection;
		string? ownedRankPath;
		SqliteCommand? excludedRowLookup;
		internal bool HasPrunedRows { get; private set; }
		string BrowsableGroups => HasPrunedRows ? "result_browsable_groups" : "group_stats";
		string RetainedRowTest => !HasPrunedRows ? "1" : rankConnection != null
			? "NOT EXISTS (SELECT 1 FROM save_rank.result_excluded_rows x WHERE x.id = r.id)"
			: """
				NOT EXISTS (SELECT 1 FROM result_pruned_rows x WHERE x.id = r.id)
				AND (NOT EXISTS (SELECT 1 FROM result_pruned_groups x WHERE x.group_id = r.group_id)
				     OR EXISTS (SELECT 1 FROM result_remaining_group_stats g WHERE g.group_id = r.group_id))
				""";
		string LocalRetentionTest => rankConnection == null ? RetainedRowTest : "1";

		internal long PageCount => (rankedGroups + GroupsPerPage - 1) / GroupsPerPage;

		internal string[] ReadPathBatch(string? after, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			using var cancellation = token.Register(InterruptQuery);
			using var command = Connection.CreateCommand();
			string start = after == null ? "SELECT min(path) FROM rows" : "SELECT min(path) FROM rows WHERE path > $after";
			command.CommandText = $"""
				WITH RECURSIVE paths(path) AS (
				    {start} UNION ALL SELECT (SELECT min(r.path) FROM rows r WHERE r.path > paths.path)
				    FROM paths WHERE path IS NOT NULL LIMIT 256
				) SELECT path FROM paths WHERE path IS NOT NULL ORDER BY path
				""";
			if (after != null) command.Parameters.AddWithValue("$after", after);
			var paths = new List<string>();
			using var rows = command.ExecuteReader();
			while (rows.Read()) paths.Add(rows.GetString(0));
			return paths.ToArray();
		}

		internal void AddPrunedPaths(IEnumerable<string> paths) {
			using var command = Connection.CreateCommand();
			command.CommandText = "CREATE TEMP TABLE IF NOT EXISTS result_pruned_paths(path TEXT PRIMARY KEY) WITHOUT ROWID;";
			command.ExecuteNonQuery();
			command.CommandText = "INSERT OR IGNORE INTO result_pruned_paths VALUES ($path)";
			var path = command.Parameters.Add("$path", SqliteType.Text);
			command.Prepare();
			foreach (string removed in paths) {
				path.Value = removed;
				command.ExecuteNonQuery();
			}
		}

		internal void ApplyPrunedPaths(CancellationToken token, IReadOnlyList<long>? removedRows = null) {
			token.ThrowIfCancellationRequested();
			using var cancellation = token.Register(InterruptQuery);
			using var command = Connection.CreateCommand();
			command.CommandText = """
				CREATE TEMP TABLE result_pruned_rows(id INTEGER PRIMARY KEY, group_id BLOB NOT NULL);
				INSERT INTO result_pruned_rows SELECT r.id, r.group_id FROM result_pruned_paths p JOIN rows r ON r.path = p.path;
				-- Determine which groups became singletons due to missing paths
				-- alone, before merging any explicit single-row removals.
				CREATE TEMP TABLE result_missing_singletons(group_id BLOB PRIMARY KEY) WITHOUT ROWID;
				INSERT INTO result_missing_singletons
				SELECT x.group_id FROM result_pruned_rows x JOIN group_stats g ON g.group_id = x.group_id
				GROUP BY x.group_id HAVING max(g.row_count) - count(*) = 1;
				""";
			command.ExecuteNonQuery();
			if (removedRows is { Count: > 0 }) {
				// Manual "remove from list" removes only this row, including for
				// overlapping groups. Unlike missing files it may leave a singleton.
				using var manual = Connection.CreateCommand();
				manual.CommandText = "INSERT OR IGNORE INTO result_pruned_rows SELECT id,group_id FROM rows WHERE id = $id";
				var id = manual.Parameters.Add("$id", SqliteType.Integer);
				foreach (var rowId in removedRows) {
					token.ThrowIfCancellationRequested();
					id.Value = rowId;
					manual.ExecuteNonQuery();
				}
			}
			command.CommandText = """
				CREATE TEMP TABLE result_pruned_groups(group_id BLOB PRIMARY KEY) WITHOUT ROWID;
				INSERT OR IGNORE INTO result_pruned_groups SELECT group_id FROM result_pruned_rows;
				CREATE TEMP TABLE result_remaining_group_stats AS
				SELECT r.group_id, min(r.id) AS first_row, count(*) AS row_count,
				       sum(r.size) AS total_size, sum(max(r.size, 0)) AS positive_size,
				       sum(max(r.size, 0)) - max(max(r.size, 0)) AS savings,
				       sum(r.checked) AS checked_count, sum(r.checked * max(r.size, 0)) AS checked_bytes
				FROM result_pruned_groups p JOIN rows r ON r.group_id = p.group_id
				WHERE NOT EXISTS (SELECT 1 FROM result_pruned_rows x WHERE x.id = r.id)
				GROUP BY r.group_id HAVING count(*) >= 2 OR NOT EXISTS (
				    SELECT 1 FROM result_missing_singletons m WHERE m.group_id = r.group_id);
				CREATE UNIQUE INDEX temp.result_remaining_group_idx ON result_remaining_group_stats(group_id);
				CREATE TEMP VIEW result_browsable_groups AS
				SELECT * FROM group_stats g WHERE NOT EXISTS (SELECT 1 FROM result_pruned_groups p WHERE p.group_id = g.group_id)
				UNION ALL SELECT * FROM result_remaining_group_stats;
				""";
			command.ExecuteNonQuery();
			command.CommandText = """
				SELECT coalesce(sum(row_count), 0), count(*), coalesce(sum(positive_size), 0),
				       coalesce(sum(savings), 0), coalesce(sum(checked_count), 0), coalesce(sum(checked_bytes), 0)
				FROM result_browsable_groups
				""";
			using var read = command.ExecuteReader();
			read.Read();
			Totals = new DiskResultTotals(read.GetInt64(0), read.GetInt64(1), read.GetInt64(2),
				read.GetInt64(3), read.GetInt64(4), read.GetInt64(5));
			HasPrunedRows = true;
		}

		internal HashSet<long> ReadPrunedIds(CancellationToken token) {
			var removed = new HashSet<long>();
			if (!HasPrunedRows) return removed;
			if (rankConnection != null) {
				foreach (long id in ReadExternalExclusions()) {
					token.ThrowIfCancellationRequested();
					removed.Add(id);
				}
				return removed;
			}
			using var command = Connection.CreateCommand();
			command.CommandText = $"SELECT r.id FROM rows r WHERE NOT ({LocalRetentionTest})";
			using var reader = command.ExecuteReader();
			while (reader.Read()) {
				token.ThrowIfCancellationRequested();
				removed.Add(reader.GetInt64(0));
			}
			return removed;
		}

		bool IsExcludedByRank(long id) {
			if (!HasPrunedRows || excludedRowLookup == null) return false;
			excludedRowLookup.Parameters[0].Value = id;
			return excludedRowLookup.ExecuteScalar() != null;
		}

		static (string Column, string Visibility, string Order) RowPresentation(DiskResultQuery query) {
			var tests = new List<string>();
			if (query.FileType != FileTypeFilter.All)
				tests.Add(query.FileType == FileTypeFilter.Images ? "r.image = 1" : "r.image = 0");
			if (query.MinSimilarity is int min)
				tests.Add(FormattableString.Invariant($"r.similarity >= {min}"));
			if (query.MaxSimilarity is int max)
				tests.Add(FormattableString.Invariant($"r.similarity <= {max}"));
			string visibility = tests.Count == 0 ? "1" : string.Join(" AND ", tests);
			string column = query.Sort switch {
				DiskResultSort.Size => "r.size",
				DiskResultSort.Duration => "r.duration",
				DiskResultSort.Resolution => "r.resolution",
				DiskResultSort.Created => "r.created",
				DiskResultSort.Similarity => "r.similarity",
				_ => string.Empty
			};
			string direction = query.Descending ? "DESC" : "ASC";
			string order = column.Length == 0 ? "r.id" : $"{column} {direction}, r.id";
			return (column, visibility, order);
		}

		string? DirectGroupOrder(DiskResultQuery query) {
			if (HasPrunedRows || query.PathNeedle.Length != 0 || query.FileType != FileTypeFilter.All ||
				query.MinSimilarity != null || query.MaxSimilarity != null || query.OnlyCheckedGroups) return null;
			string direction = query.Descending ? "DESC" : "ASC";
			return query.Sort switch {
				DiskResultSort.Original => "first_row " + direction,
				DiskResultSort.GroupBytes => "total_size " + direction + ", first_row",
				DiskResultSort.GroupSize => "row_count " + direction + ", first_row",
				_ => null
			};
		}

		internal bool IsDirectQuery(DiskResultQuery query) => DirectGroupOrder(query) != null;

		// All commands for this connection are serialized by the browsing session.
		internal void PrepareQuery(DiskResultQuery query, IReadOnlyDictionary<long, bool> checkedEdits,
			CancellationToken token) => PrepareQuery(query, checkedEdits, token, "temp");

		void PrepareQuery(DiskResultQuery query, IReadOnlyDictionary<long, bool> checkedEdits, CancellationToken token, string orderSchema) {
			currentQuery = null;
			token.ThrowIfCancellationRequested();
			directGroupOrder = orderSchema == "temp" ? DirectGroupOrder(query) : null;
			if (directGroupOrder != null) {
				ReleaseQueryOrder();
				rankedGroups = Totals.Groups;
				rowVisibility = "1";
				rowOrder = "r.id";
				currentQuery = query;
				return;
			}
			using var cancellation = token.Register(InterruptQuery);
			ExecuteQuerySql($"""
				DROP TABLE IF EXISTS temp.result_group_order;
				DROP TABLE IF EXISTS temp.result_path_hits;
				DROP TABLE IF EXISTS temp.result_check_delta;
				DROP TABLE IF EXISTS temp.result_checked_edits;
				CREATE TABLE {orderSchema}.result_group_order(position INTEGER PRIMARY KEY, group_id BLOB NOT NULL);
				CREATE TEMP TABLE result_path_hits(group_id BLOB PRIMARY KEY) WITHOUT ROWID;
				CREATE TEMP TABLE result_check_delta(group_id BLOB PRIMARY KEY, delta INTEGER NOT NULL) WITHOUT ROWID;
				""");

			if (query.PathNeedle.Length != 0) {
				// The covering index places identical paths next to each other.
				// Only retain the last match and let the target primary key deduplicate groups.
				string needle = query.PathNeedle;
				string? previousPath = null;
				bool matched = false;
				Connection.CreateFunction<string, bool>("vdf_path_matches", path => {
					if (path != previousPath) {
						matched = MainWindowVM.PathMatchesFilter(path, needle);
						previousPath = path;
					}
					return matched;
				}, isDeterministic: true);
				using var paths = Connection.CreateCommand();
				paths.CommandText = $"""
					INSERT OR IGNORE INTO result_path_hits
					SELECT r.group_id FROM rows AS r INDEXED BY rows_path_group_id
					WHERE vdf_path_matches(r.path) AND ({RetainedRowTest})
					""";
				paths.ExecuteNonQuery();
			}
			if (checkedEdits.Count != 0 && (query.OnlyCheckedGroups || query.Sort == DiskResultSort.CheckedGroups)) {
				ExecuteQuerySql("CREATE TEMP TABLE result_checked_edits(id INTEGER PRIMARY KEY, selected INTEGER NOT NULL)");
				using (var insert = Connection.CreateCommand()) {
					insert.CommandText = "INSERT INTO result_checked_edits VALUES ($id, $selected)";
					var id = insert.Parameters.Add("$id", SqliteType.Integer);
					var selected = insert.Parameters.Add("$selected", SqliteType.Integer);
					insert.Prepare();
					foreach (var edit in checkedEdits) {
						token.ThrowIfCancellationRequested();
						id.Value = edit.Key;
						selected.Value = edit.Value ? 1 : 0;
						insert.ExecuteNonQuery();
					}
				}
				ExecuteQuerySql($"""
					INSERT INTO result_check_delta
					SELECT r.group_id, sum(e.selected - r.checked)
					FROM result_checked_edits e JOIN rows r ON r.id = e.id
					WHERE {RetainedRowTest}
					GROUP BY r.group_id
					""");
			}

			var presentation = RowPresentation(query);
			string column = presentation.Column;
			rowVisibility = presentation.Visibility;
			rowOrder = presentation.Order;
			string direction = query.Descending ? "DESC" : "ASC";
			const string checkedGroups = "(g.checked_count + coalesce(d.delta, 0) > 0)";
			string sort = query.Sort switch {
				DiskResultSort.GroupSize => "g.row_count",
				DiskResultSort.GroupBytes => "g.total_size",
				DiskResultSort.CheckedGroups => checkedGroups,
				_ when column.Length != 0 => $"(SELECT {(query.Descending ? "max" : "min")}({column}) FROM rows r WHERE r.group_id = g.group_id AND {rowVisibility} AND ({RetainedRowTest}))",
				_ => "g.first_row"
			};
			string pathTest = query.PathNeedle.Length == 0 ? "1" :
				"EXISTS (SELECT 1 FROM result_path_hits h WHERE h.group_id = g.group_id)";
			string visibilityTest = rowVisibility == "1" ? "1" :
				$"EXISTS (SELECT 1 FROM rows r WHERE r.group_id = g.group_id AND {rowVisibility} AND ({RetainedRowTest}))";
			using var rank = Connection.CreateCommand();
			rank.CommandText = $"""
				INSERT INTO {orderSchema}.result_group_order(group_id)
				SELECT g.group_id FROM {BrowsableGroups} g LEFT JOIN result_check_delta d ON g.group_id = d.group_id
				WHERE {pathTest} AND {visibilityTest} AND {(query.OnlyCheckedGroups ? checkedGroups : "1")}
				ORDER BY {sort} {direction}, g.first_row
				""";
			rank.ExecuteNonQuery();
			using var count = Connection.CreateCommand();
			count.CommandText = $"SELECT coalesce(max(position), 0) FROM {orderSchema}.result_group_order";
			rankedGroups = (long)count.ExecuteScalar()!;
			currentQuery = query;
		}

		internal void ExportQueryOrder(DiskResultQuery query, IReadOnlyDictionary<long, bool> checks,
			string? rankPath, CancellationToken token) {
			ArgumentException.ThrowIfNullOrWhiteSpace(rankPath);
			token.ThrowIfCancellationRequested();
			using (new FileStream(rankPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
			bool attached = false, committed = false;
			try {
				AttachDatabase(Connection, "exported", DatabaseUri(rankPath));
				attached = true;
				using (token.Register(InterruptQuery)) {
					PrepareQuery(query, checks, token, "exported");
					if (HasPrunedRows)
						ExecuteQuerySql($"""
							CREATE TABLE exported.result_excluded_rows(id INTEGER PRIMARY KEY);
							INSERT INTO exported.result_excluded_rows
							SELECT r.id FROM result_pruned_groups p JOIN rows r ON r.group_id = p.group_id
							WHERE NOT ({RetainedRowTest});
							CREATE TABLE exported.result_pruned_groups AS SELECT * FROM temp.result_pruned_groups;
							CREATE TABLE exported.result_remaining_group_stats AS SELECT * FROM temp.result_remaining_group_stats;
							""");
					using var meta = Connection.CreateCommand();
					meta.CommandText = """
						CREATE TABLE exported.rank_meta AS
						SELECT $count AS ranked, $pruned AS pruned, $rows AS rows, $groups AS groups_count,
						       $bytes AS bytes, $savings AS savings, $checks AS checks, $checkedBytes AS checked_bytes;
						""";
					meta.Parameters.AddWithValue("$count", rankedGroups);
					meta.Parameters.AddWithValue("$pruned", HasPrunedRows);
					meta.Parameters.AddWithValue("$rows", Totals.Rows);
					meta.Parameters.AddWithValue("$groups", Totals.Groups);
					meta.Parameters.AddWithValue("$bytes", Totals.TotalBytes);
					meta.Parameters.AddWithValue("$savings", Totals.SavingsBytes);
					meta.Parameters.AddWithValue("$checks", Totals.CheckedRows);
					meta.Parameters.AddWithValue("$checkedBytes", Totals.CheckedBytes);
					meta.ExecuteNonQuery();
					token.ThrowIfCancellationRequested();
					ExecuteQuerySql("COMMIT;");
					committed = true;
				}
			}
			finally {
				if (attached) {
					try {
						if (!committed && SQLitePCL.raw.sqlite3_get_autocommit(Connection.Handle!) == 0)
							ExecuteQuerySql("ROLLBACK;");
						ExecuteQuerySql("DETACH DATABASE exported;");
					}
					finally {
						if (!committed) DeleteOwnedBuildFiles(rankPath);
						PinViewSnapshot();
					}
				}
				else DeleteOwnedBuildFiles(rankPath);
			}
		}

		internal void UseQueryOrder(DiskResultQuery query, string rankPath, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			string path = Path.GetFullPath(rankPath);
			var candidate = OpenConnection(path, create: false, readOnly: true);
			SqliteCommand? lookup = null;
			try {
				using var meta = candidate.CreateCommand();
				meta.CommandText = "SELECT ranked, pruned, rows, groups_count, bytes, savings, checks, checked_bytes FROM rank_meta";
				using var read = meta.ExecuteReader();
				if (!read.Read()) throw new InvalidDataException("The result order is incomplete.");
				long count = read.GetInt64(0);
				bool pruned = read.GetBoolean(1);
				var totals = new DiskResultTotals(read.GetInt64(2), read.GetInt64(3), read.GetInt64(4),
					read.GetInt64(5), read.GetInt64(6), read.GetInt64(7));
				if (pruned) {
					lookup = candidate.CreateCommand();
					lookup.CommandText = "SELECT 1 FROM result_excluded_rows WHERE id = $id";
					lookup.Parameters.Add("$id", SqliteType.Integer);
					lookup.Prepare();
				}
				var presentation = RowPresentation(query);
				token.ThrowIfCancellationRequested();
				ReleaseQueryOrder();
				rankConnection = candidate;
				ownedRankPath = path;
				excludedRowLookup = lookup;
				HasPrunedRows = pruned;
				rankedGroups = count;
				Totals = totals;
				rowVisibility = presentation.Visibility;
				rowOrder = presentation.Order;
				directGroupOrder = null;
				currentQuery = query;
			}
			catch {
				lookup?.Dispose();
				candidate.Dispose();
				throw;
			}
		}

		void ReleaseQueryOrder() {
			excludedRowLookup?.Dispose();
			excludedRowLookup = null;
			rankConnection?.Dispose();
			rankConnection = null;
			if (ownedRankPath != null) DeleteOwnedBuildFiles(ownedRankPath);
			ownedRankPath = null;
		}

		string ExternalPageSource(SqliteCommand main, long after, long last, CancellationToken token) {
			using var command = rankConnection!.CreateCommand();
			command.CommandText = "SELECT group_id FROM result_group_order WHERE position > $after AND position <= $last ORDER BY position";
			command.Parameters.AddWithValue("$after", after);
			command.Parameters.AddWithValue("$last", last);
			using var groups = command.ExecuteReader();
			var values = new List<string>(GroupsPerPage);
			while (groups.Read()) {
				token.ThrowIfCancellationRequested();
				int ordinal = values.Count;
				string parameter = "$g" + ordinal;
				main.Parameters.AddWithValue(parameter, groups.GetFieldValue<byte[]>(0));
				values.Add($"({parameter},{ordinal})");
			}
			return values.Count == 0 ? "(SELECT NULL AS group_id, 0 AS position WHERE 0)" :
				"(SELECT column1 AS group_id, column2 AS position FROM (VALUES " + string.Join(",", values) + "))";
		}

		internal DiskResultPage ReadPage(long page, CancellationToken token) {
			if (page < 0)
				throw new ArgumentOutOfRangeException(nameof(page));
			if (currentQuery == null)
				throw new InvalidOperationException("A result query must be prepared before reading pages.");
			token.ThrowIfCancellationRequested();
			using var cancellation = token.Register(InterruptQuery);
			using var command = Connection.CreateCommand();
			long after = checked(page * GroupsPerPage);
			long last = checked(after + GroupsPerPage);
			var pageSource = rankConnection != null ? ExternalPageSource(command, after, last, token) : directGroupOrder == null
				? "(SELECT group_id, position FROM result_group_order WHERE position > $after AND position <= $last)"
				: $"""
					(SELECT group_id, row_number() OVER (ORDER BY {directGroupOrder}) AS position FROM
					    (SELECT group_id, first_row, total_size, row_count FROM group_stats
					     ORDER BY {directGroupOrder} LIMIT ($last - $after) OFFSET $after))
					""";
			command.CommandText = $"""
				SELECT r.id, r.payload, r.source_offset, r.source_length, r.source_crc, r.group_id, ({rowVisibility}) FROM {pageSource} p
				JOIN rows r ON r.group_id = p.group_id
				WHERE ({LocalRetentionTest})
				ORDER BY p.position, {rowOrder}
				""";
			if (rankConnection == null) {
				command.Parameters.AddWithValue("$after", after);
				command.Parameters.AddWithValue("$last", last);
			}
			using var read = command.ExecuteReader();
			var rows = new List<DuplicateItemVM>();
			while (read.Read()) {
				token.ThrowIfCancellationRequested();
				long id = read.GetInt64(0);
				if (IsExcludedByRank(id)) continue;
				var item = ReadIndexedItem(read, 1, 2, 3, 4, 5);
				item.IndexedResultId = id;
				item.IndexedResultVisible = read.GetBoolean(6);
				item.IndexedOriginalChecked = item.Checked;
				rows.Add(item);
			}
			return new DiskResultPage(page, rankedGroups, rows);
		}

		// Group and member order must match materialization, regardless of grid sorting.
		// Keep just one group of deserialized rows alive for selection and preview.
		internal IEnumerable<List<DuplicateItemVM>> ReadSelectionGroups(CancellationToken token, IReadOnlyDictionary<long, bool>? onlyChecked = null) {
			using var cancellation = token.Register(InterruptQuery);
			string candidate = "1";
			if (onlyChecked != null) {
				ExecuteQuerySql("CREATE TEMP TABLE IF NOT EXISTS checked_candidates(gid BLOB PRIMARY KEY) WITHOUT ROWID; DELETE FROM checked_candidates;");
				using var add = Connection.CreateCommand();
				add.CommandText = "INSERT OR IGNORE INTO checked_candidates SELECT group_id FROM rows WHERE id=$id";
				var key = add.Parameters.Add("$id", SqliteType.Integer);
				foreach (var (id, value) in onlyChecked) {
					token.ThrowIfCancellationRequested();
					if (!value) continue;
					key.Value = id;
					add.ExecuteNonQuery();
				}
				candidate = "(g.checked_count>0 OR g.group_id IN (SELECT gid FROM checked_candidates))";
			}
			using var command = Connection.CreateCommand();
			command.CommandText = $"""
				SELECT r.id, r.payload, r.source_offset, r.source_length, r.source_crc, r.group_id
				FROM group_stats g CROSS JOIN rows r
				WHERE {candidate} AND r.group_id = g.group_id AND ({LocalRetentionTest})
				ORDER BY g.first_row, r.id
				""";
			using var reader = command.ExecuteReader();
			var group = new List<DuplicateItemVM>();
			while (reader.Read()) {
				token.ThrowIfCancellationRequested();
				long id = reader.GetInt64(0);
				if (IsExcludedByRank(id)) continue;
				var row = ReadIndexedItem(reader, 1, 2, 3, 4, 5);
				row.IndexedResultId = id;
				row.IndexedOriginalChecked = row.Checked;
				if (group.Count != 0 && group[0].ItemInfo.GroupId != row.ItemInfo.GroupId) {
					yield return group;
					group = new();
				}
				group.Add(row);
			}
			if (group.Count != 0) yield return group;
		}

		void ExecuteQuerySql(string sql) {
			using var command = Connection.CreateCommand();
			command.CommandText = sql;
			command.ExecuteNonQuery();
		}

		void InterruptQuery() {
			if (Connection.Handle is { } handle)
				SQLitePCL.raw.sqlite3_interrupt(handle);
		}
	}
}
