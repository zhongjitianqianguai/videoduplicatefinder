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
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal sealed class DiskIncrementalPlan(HashSet<string> affectedPaths) {
		internal HashSet<string> AffectedPaths { get; } = affectedPaths;
		internal HashSet<Guid> ChangedGroups { get; } = [];
		internal HashSet<Guid> ReviewGroups { get; } = [];
		internal List<Guid> NewGroupIds { get; } = [];
		internal Dictionary<Guid, List<DuplicateItem>> Additions { get; } = [];
		internal long RemovedRows { get; set; }
		internal int AddedRows { get; set; }
	}

	internal sealed partial class DiskResultIndex {
		SqliteCommand DeltaCommand(string sql, params (string Name, SqliteType Type)[] parameters) {
			var command = Connection.CreateCommand();
			command.CommandText = sql;
			foreach (var (name, type) in parameters) command.Parameters.Add(name, type);
			return command;
		}

		string DeltaRetention() {
			if (excludedRowLookup == null) return LocalRetentionTest;
			Connection.CreateFunction<long, bool>("delta_is_excluded", IsExcludedByRank);
			return "NOT delta_is_excluded(r.id)";
		}

		internal DuplicateItemVM? ReadPriorPreview(string path) {
			using var lookup = DeltaCommand($"SELECT r.id,r.payload,r.source_offset,r.source_length,r.source_crc,r.group_id FROM rows r WHERE r.path=$p AND ({LocalRetentionTest}) ORDER BY r.id",
				("$p", SqliteType.Text));
			lookup.Parameters[0].Value = path;
			using var read = lookup.ExecuteReader();
			while (read.Read()) {
				long id = read.GetInt64(0);
				if (IsExcludedByRank(id)) continue;
				var row = ReadIndexedItem(read, 1, 2, 3, 4, 5);
				row.IndexedResultId = id;
				return row;
			}
			return null;
		}

		// rows_path_group_id uses SQLite's BINARY collation. Match .NET's Unicode
		// ordinal casing on unique spellings, then seek each matching spelling exactly.
		void PopulateDeltaOwners(Dictionary<string, int> paths, HashSet<string> changed, CancellationToken token) {
			ExecuteQuerySql("CREATE TEMP TABLE delta_owner(pid INTEGER, gid BLOB, copies INTEGER, changed INTEGER, PRIMARY KEY(pid,gid)) WITHOUT ROWID");
			using var insert = DeltaCommand($"""
				INSERT INTO delta_owner SELECT $pid, r.group_id, count(*), $changed
				FROM rows r WHERE r.path=$path AND ({DeltaRetention()}) GROUP BY r.group_id
				ON CONFLICT(pid,gid) DO UPDATE SET copies=copies+excluded.copies
				""", ("$pid", SqliteType.Integer), ("$changed", SqliteType.Integer), ("$path", SqliteType.Text));
			void Add(string spelling, int pid) {
				insert.Parameters[0].Value = pid;
				insert.Parameters[1].Value = changed.Contains(spelling);
				insert.Parameters[2].Value = spelling;
				insert.ExecuteNonQuery();
			}
			if (paths.Count == 0) return;
			if (PathComparer.ForCurrentPlatform == StringComparer.Ordinal) {
				foreach (var (path, pid) in paths) {
					token.ThrowIfCancellationRequested();
					Add(path, pid);
				}
				return;
			}
			foreach (string spelling in ReadDistinctDeltaPaths(token))
				if (paths.TryGetValue(spelling, out int pid)) Add(spelling, pid);
		}

		internal IEnumerable<string> ReadDistinctDeltaPaths(CancellationToken token) {
			string? after = null;
			while (true) {
				var batch = ReadPathBatch(after, token);
				foreach (string spelling in batch) {
					token.ThrowIfCancellationRequested();
					yield return spelling;
				}
				if (batch.Length < 256) break;
				after = batch[^1];
			}
		}

		internal DiskIncrementalPlan PlanIncrementalMerge(IReadOnlyList<DuplicateItem> candidates,
			IReadOnlyCollection<string> affectedPaths, CancellationToken token, IEnumerable<PathPair>? reviews = null) {
			token.ThrowIfCancellationRequested();
			var comparer = PathComparer.ForCurrentPlatform;
			var plan = new DiskIncrementalPlan(affectedPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToHashSet(comparer));
			var groups = candidates.Where(i => !string.IsNullOrWhiteSpace(i.Path)).GroupBy(i => i.GroupId)
				.Where(g => g.Any(i => plan.AffectedPaths.Contains(i.Path)))
				.Select(g => (g.Key, Items: g.GroupBy(i => i.Path, comparer)
					.Select(p => p.OrderByDescending(i => i.Similarity).ThenByDescending(i => i.SizeLong).First())
					.OrderBy(i => i.Path, comparer).ToList()))
				.Where(g => g.Items.Count >= 2).OrderByDescending(g => g.Items.Count)
				.ThenBy(g => g.Items.First(i => plan.AffectedPaths.Contains(i.Path)).Path, comparer).ThenBy(g => g.Key).ToList();
			var paths = new Dictionary<string, int>(comparer);
			foreach (var path in plan.AffectedPaths.Concat(groups.SelectMany(g => g.Items).Select(i => i.Path)))
				paths.TryAdd(path, paths.Count);
			int mergeCount = paths.Count;
			var pairs = reviews?.ToArray() ?? [];
			foreach (var pair in pairs) {
				token.ThrowIfCancellationRequested();
				paths.TryAdd(pair.First, paths.Count);
				paths.TryAdd(pair.Second, paths.Count);
			}

			try {
				using var cancel = token.Register(InterruptQuery);
				PopulateDeltaOwners(paths, plan.AffectedPaths, token);
				// Review the original memberships before removing changed paths.
				// Review-only endpoints must never affect overlap or singleton tests.
				if (pairs.Length != 0) {
					MatchReviewPairs(paths, pairs, plan.ReviewGroups, token);
					if (paths.Count > mergeCount) {
						using var prune = DeltaCommand("DELETE FROM delta_owner WHERE pid >= $n", ("$n", SqliteType.Integer));
						prune.Parameters[0].Value = mergeCount;
						prune.ExecuteNonQuery();
					}
				}
				string sourceCount = HasPrunedRows
					? $"(SELECT count(*) FROM rows r WHERE r.group_id=d.gid AND ({DeltaRetention()}))"
					: "(SELECT row_count FROM group_stats WHERE group_id=d.gid)";
				ExecuteQuerySql($"""
					CREATE TEMP TABLE delta_group(gid BLOB PRIMARY KEY, rows INTEGER, indexed INTEGER, outside INTEGER, removed INTEGER) WITHOUT ROWID;
					INSERT INTO delta_group SELECT gid, sum(copies), sum(1-changed), 0, sum(changed*copies)
					FROM delta_owner GROUP BY gid;
					UPDATE delta_group AS d SET outside={sourceCount}-rows, rows={sourceCount}-removed;
					DELETE FROM delta_owner WHERE changed=1;
					CREATE TEMP TABLE delta_batch(pid INTEGER PRIMARY KEY);
					""");
				using var collect = DeltaCommand("SELECT gid,removed FROM delta_group WHERE removed>0");
				using (var read = collect.ExecuteReader())
					while (read.Read()) {
						plan.ChangedGroups.Add(new Guid(read.GetFieldValue<byte[]>(0)));
						plan.RemovedRows += read.GetInt64(1);
					}

				using var put = DeltaCommand("INSERT INTO delta_batch VALUES($pid)", ("$pid", SqliteType.Integer));
				using var overlap = DeltaCommand("""
					SELECT o.gid,count(*),d.indexed,d.outside FROM delta_batch b CROSS JOIN delta_owner o
					JOIN delta_group d ON d.gid=o.gid WHERE b.pid=o.pid GROUP BY o.gid
					""");
				using var add = DeltaCommand("INSERT OR IGNORE INTO delta_owner VALUES($pid,$gid,1,0)",
					("$pid", SqliteType.Integer), ("$gid", SqliteType.Blob));
				using var grow = DeltaCommand("""
					INSERT INTO delta_group VALUES($gid,$n,$n,0,0)
					ON CONFLICT(gid) DO UPDATE SET rows=rows+$n,indexed=indexed+$n
					""", ("$gid", SqliteType.Blob), ("$n", SqliteType.Integer));
				using var exists = DeltaCommand("SELECT 1 FROM group_stats WHERE group_id=$gid UNION ALL SELECT 1 FROM delta_group WHERE gid=$gid LIMIT 1", ("$gid", SqliteType.Blob));
				foreach (var (_, items) in groups) {
					token.ThrowIfCancellationRequested();
					ExecuteQuerySql("DELETE FROM delta_batch");
					foreach (var item in items) {
						put.Parameters[0].Value = paths[item.Path];
						put.ExecuteNonQuery();
					}
					bool represented = false;
					Guid? best = null;
					long bestShared = 0;
					using (var read = overlap.ExecuteReader())
						while (read.Read()) {
							long shared = read.GetInt64(1);
							if (shared == items.Count) { represented = true; break; }
							if (shared != read.GetInt64(2) || read.GetInt64(3) != 0) continue;
							var gid = new Guid(read.GetFieldValue<byte[]>(0));
							if (shared > bestShared || (shared == bestShared && gid.CompareTo(best) < 0)) {
								best = gid;
								bestShared = shared;
							}
						}
					if (represented) continue;
					Guid target;
					if (best.HasValue) target = best.Value;
					else {
						do {
							target = Guid.NewGuid();
							exists.Parameters[0].Value = target.ToByteArray();
						} while (exists.ExecuteScalar() != null);
						plan.NewGroupIds.Add(target);
					}
					plan.ChangedGroups.Add(target);
					if (!plan.Additions.TryGetValue(target, out var additions)) plan.Additions[target] = additions = [];
					add.Parameters[1].Value = target.ToByteArray();
					int count = 0;
					foreach (var item in items) {
						add.Parameters[0].Value = paths[item.Path];
						if (add.ExecuteNonQuery() == 0) continue;
						additions.Add(item.CloneForGroup(target));
						count++;
					}
					plan.AddedRows += count;
					grow.Parameters[0].Value = target.ToByteArray();
					grow.Parameters[1].Value = count;
					grow.ExecuteNonQuery();
				}
				// Unrelated pre-existing singletons follow the list merger's pruning rule.
				using var singles = DeltaCommand($"""
					SELECT gid FROM delta_group WHERE rows=1
					UNION ALL SELECT g.group_id FROM group_stats g JOIN rows r ON r.id=g.first_row
					WHERE g.row_count=1 AND ({DeltaRetention()}) AND NOT EXISTS(SELECT 1 FROM delta_group d WHERE d.gid=g.group_id)
					""");
				using var singletonRows = singles.ExecuteReader();
				while (singletonRows.Read()) {
					plan.ChangedGroups.Add(new Guid(singletonRows.GetFieldValue<byte[]>(0)));
					plan.RemovedRows++;
				}
				token.ThrowIfCancellationRequested();
				return plan;
			}
			finally {
				ExecuteQuerySql("DROP TABLE IF EXISTS temp.delta_batch; DROP TABLE IF EXISTS temp.delta_group; DROP TABLE IF EXISTS temp.delta_owner;");
			}
		}

		internal HashSet<Guid> FindIncrementalReviewGroups(IEnumerable<string> paths, IEnumerable<PathPair> pairs, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			var comparer = PathComparer.ForCurrentPlatform;
			var ids = new Dictionary<string, int>(comparer);
			foreach (string path in paths) ids.TryAdd(path, ids.Count);
			int pathCount = ids.Count;
			var blocked = pairs.ToArray();
			foreach (var pair in blocked) {
				ids.TryAdd(pair.First, ids.Count);
				ids.TryAdd(pair.Second, ids.Count);
			}
			var result = new HashSet<Guid>();
			if (ids.Count == 0) return result;
			try {
				using var cancel = token.Register(InterruptQuery);
				PopulateDeltaOwners(ids, new HashSet<string>(comparer), token);
				using var command = DeltaCommand("SELECT DISTINCT gid FROM delta_owner WHERE pid<$n", ("$n", SqliteType.Integer));
				command.Parameters[0].Value = pathCount;
				using (var read = command.ExecuteReader())
					while (read.Read()) result.Add(new Guid(read.GetFieldValue<byte[]>(0)));
				MatchReviewPairs(ids, blocked, result, token);
				return result;
			}
			finally { ExecuteQuerySql("DROP TABLE IF EXISTS temp.delta_owner"); }
		}

		void MatchReviewPairs(Dictionary<string, int> ids, PathPair[] pairs, HashSet<Guid> result, CancellationToken token) {
			using var matched = DeltaCommand("""
				SELECT a.gid FROM delta_owner a JOIN delta_owner b ON b.pid=$b AND b.gid=a.gid
				WHERE a.pid=$a AND (a.pid<>b.pid OR a.copies>1)
				""", ("$a", SqliteType.Integer), ("$b", SqliteType.Integer));
			foreach (var pair in pairs) {
				token.ThrowIfCancellationRequested();
				matched.Parameters[0].Value = ids[pair.First];
				matched.Parameters[1].Value = ids[pair.Second];
				using var read = matched.ExecuteReader();
				while (read.Read()) result.Add(new Guid(read.GetFieldValue<byte[]>(0)));
			}
		}

		internal List<(long Id, DuplicateItemVM Item)> ReadIncrementalGroup(DiskIncrementalPlan plan, Guid groupId, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			using var cancel = token.Register(InterruptQuery);
			using var command = DeltaCommand($"""
				SELECT r.id,r.payload,r.source_offset,r.source_length,r.source_crc,r.group_id,r.path
				FROM rows r WHERE r.group_id=$gid AND ({LocalRetentionTest}) ORDER BY r.id
				""", ("$gid", SqliteType.Blob));
			command.Parameters[0].Value = groupId.ToByteArray();
			var rows = new List<(long, DuplicateItemVM)>();
			using var read = command.ExecuteReader();
			while (read.Read()) {
				token.ThrowIfCancellationRequested();
				long id = read.GetInt64(0);
				if (IsExcludedByRank(id) || plan.AffectedPaths.Contains(read.GetString(6))) continue;
				var item = ReadIndexedItem(read, 1, 2, 3, 4, 5);
				item.IndexedResultId = id;
				item.IndexedOriginalChecked = item.Checked;
				rows.Add((id, item));
			}
			if (plan.Additions.TryGetValue(groupId, out var added))
				foreach (var item in added) rows.Add((0, new DuplicateItemVM(item.CloneForGroup(groupId))));
			if (rows.Count < 2) rows.Clear();
			return rows;
		}

		internal IEnumerable<List<(long Id, DuplicateItemVM Item)>> ReadIncrementalGroups(DiskIncrementalPlan plan, CancellationToken token) {
			using var groups = DeltaCommand("SELECT group_id FROM group_stats ORDER BY first_row");
			using var read = groups.ExecuteReader();
			while (read.Read()) {
				var rows = ReadIncrementalGroup(plan, new Guid(read.GetFieldValue<byte[]>(0)), token);
				if (rows.Count != 0) yield return rows;
			}
			foreach (Guid gid in plan.NewGroupIds) yield return ReadIncrementalGroup(plan, gid, token);
		}
	}
}
