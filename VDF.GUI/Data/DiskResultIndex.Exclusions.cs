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
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using VDF.Core;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		// Version 4 stores the policy fingerprint but not the individual rules. Recreate
		// each possible prior prefix with the SAME frame, group and pair policy.
		internal sealed record DirectoryExtension(string[] Rules, string Suffix, Action<int, long>? Progress = null) {
			internal string Key(int count) => Convert.ToHexString(SHA256.HashData(
				Encoding.UTF8.GetBytes(string.Join("\0", Rules, 0, count) + Suffix)));

			internal bool Extends(string previous) {
				for (int i = Rules.Length - 1; i >= 0; i--)
					if (Key(i) == previous) return true;
				return false;
			}
		}

		static SqliteConnection? TryExtendExclusions(string path, SourceIdentity identity, string policyKey,
			DirectoryExtension extension, CancellationToken token) {
			if (extension.Key(extension.Rules.Length) != policyKey || extension.Rules.Any(rule => rule.Contains('\0')))
				return null;
			bool previous = false;
			var db = TryOpenCache(path, policyKey, identity, readOnly: false,
				acceptPrevious: old => previous = extension.Extends(old));
			if (db == null || !previous) return db;
			try {
				// TryOpenCache already pinned and validated the source in BEGIN DEFERRED.
				// Keep that transaction through publication. Disposal rolls back on cancellation.
				using var pressure = new IndexBuildPressure(path);
				using var budget = IndexIoBudget.ForIndexUpdate(token, pressure);
				long cache = IndexBuildPressure.UpdateCacheKiB();
				ExecutePragma(db, $"PRAGMA main.cache_size=-{cache}; PRAGMA temp.cache_size=-{Math.Min(cache / 4, 131072)};");
				using (var sql = budget.AttachSqliteProgressHandler(db)) {
					sql.Run(() => {
						ExecutePragma(db, "CREATE TEMP TABLE excluded_rows(id INTEGER PRIMARY KEY, gid BLOB NOT NULL);");
						// Old imports sometimes checked the parent of the containing folder.
						// Include existing rules to catch direct children missed by those builds.
						extension.Progress?.Invoke(1, 0);
						CollectExcludedRows(db, extension.Rules, token);
						// Preserve the changed group ids for journal publication.
						using (var marker = db.CreateCommand()) {
							marker.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='delta_projection'";
							if (marker.ExecuteScalar() != null)
								ExecutePragma(db, "INSERT OR IGNORE INTO delta_projection SELECT gid FROM excluded_rows");
						}
						RemoveExcludedRows(db, extension.Progress);
						using var publish = db.CreateCommand();
						publish.CommandText = "UPDATE store_meta SET policy_key=$key WHERE source_reference_count>=0";
						publish.Parameters.AddWithValue("$key", policyKey);
						if (publish.ExecuteNonQuery() != 1) throw new InvalidDataException("Invalid result index metadata.");
					});
				}
				token.ThrowIfCancellationRequested();
				ExecutePragma(db, $"COMMIT; PRAGMA main.cache_size=-{PageCacheKiB}; BEGIN DEFERRED; SELECT schema_version FROM store_meta;");
				return db;
			}
			catch {
				db.Dispose();
				throw;
			}
		}

		static void CollectExcludedRows(SqliteConnection db, string[] added, CancellationToken token) {
			// The existing path index uses BINARY order. Seek over entire sibling
			// directories, including differently cased spellings on Windows.
			if (added.Any(rule => rule.IndexOfAny(['*', '?']) >= 0 || !Path.IsPathFullyQualified(rule))) {
				var filter = new ScanEngine.LiveExclusions(added);
				db.CreateFunction<string, bool>("excluded_path", path => filter.MatchesFile(Path.GetFullPath(path)));
				ExecutePragma(db, """
					INSERT INTO excluded_rows SELECT id,group_id FROM rows INDEXED BY rows_path_group_id
					WHERE excluded_path(path);
					""");
				db.CreateFunction<string, bool>("excluded_path", null);
				return;
			}

			var prefixes = added.Select(rule => Path.TrimEndingDirectorySeparator(Path.GetFullPath(rule)))
				.Select(rule => Path.EndsInDirectorySeparator(rule) ? rule : rule + Path.DirectorySeparatorChar).ToArray();
			using var seek = db.CreateCommand();
			seek.CommandText = "SELECT path FROM rows WHERE path >= $start ORDER BY path LIMIT 1";
			var start = seek.Parameters.Add("$start", SqliteType.Text);
			using var collect = db.CreateCommand();
			collect.CommandText = """
				INSERT OR IGNORE INTO excluded_rows SELECT id,group_id FROM rows INDEXED BY rows_path_group_id
				WHERE path >= $lo AND path < $hi;
				""";
			var lo = collect.Parameters.Add("$lo", SqliteType.Text);
			var hi = collect.Parameters.Add("$hi", SqliteType.Text);
			string cursor = "";
			while (true) {
				token.ThrowIfCancellationRequested();
				start.Value = cursor;
				if (seek.ExecuteScalar() is not string path) break;
				string normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
				var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
				int boundary = 0;
				bool match = false;
				while ((boundary = normalized.IndexOf(Path.DirectorySeparatorChar, boundary)) >= 0) {
					boundary++;
					string folder = normalized[..boundary];
					match = prefixes.Any(prefix => prefix.Equals(folder, comparison));
					if (match || !prefixes.Any(prefix => prefix.StartsWith(folder, comparison))) break;
				}
				if (boundary < 0) {
					// A file directly in an ancestor folder, not a directory prefix.
					cursor = path + "\u0001";
					continue;
				}
				// Both supported separators have an immediate ASCII successor.
				cursor = path[..(boundary - 1)] + (char)(path[boundary - 1] + 1);
				if (!match) continue;
				lo.Value = path[..boundary];
				hi.Value = cursor;
				collect.ExecuteNonQuery();
			}
		}

		static void RemoveExcludedRows(SqliteConnection db, Action<int, long>? progress) {
			using var any = db.CreateCommand();
			any.CommandText = "SELECT count(*) FROM excluded_rows";
			long count = Convert.ToInt64(any.ExecuteScalar());
			progress?.Invoke(2, count);
			if (count == 0) {
				ExecutePragma(db, "DROP TABLE excluded_rows");
				return;
			}
			// CROSS JOIN fixes the small affected set as the outer loop. Retain
			// original row ids, thumbnail references and checks for surviving rows.
			ExecutePragma(db, """
				CREATE TEMP TABLE affected_groups(gid BLOB PRIMARY KEY) WITHOUT ROWID;
				INSERT OR IGNORE INTO affected_groups SELECT gid FROM excluded_rows ORDER BY gid;
				CREATE TEMP TABLE surviving_groups AS
				SELECT r.group_id, min(r.id) AS first_row, count(*) AS row_count,
				       sum(r.size) AS total_size, sum(max(r.size,0)) AS positive_size,
				       sum(max(r.size,0))-max(max(r.size,0)) AS savings,
				       sum(r.checked) AS checked_count, sum(r.checked*max(r.size,0)) AS checked_bytes
				FROM affected_groups g CROSS JOIN rows r INDEXED BY rows_group_id_id ON r.group_id=g.gid
				WHERE NOT EXISTS (SELECT 1 FROM excluded_rows e WHERE e.id=r.id)
				GROUP BY g.gid HAVING count(*)>=2;
				CREATE UNIQUE INDEX temp.surviving_id ON surviving_groups(group_id);
				INSERT OR IGNORE INTO excluded_rows
				SELECT r.id,r.group_id FROM affected_groups g CROSS JOIN rows r ON r.group_id=g.gid
				WHERE NOT EXISTS (SELECT 1 FROM surviving_groups s WHERE s.group_id=g.gid);
				""");
			count = Convert.ToInt64(any.ExecuteScalar());
			progress?.Invoke(3, count);
			ExecutePragma(db, """
				UPDATE store_meta SET source_reference_count=source_reference_count-
					(SELECT count(*) FROM excluded_rows e CROSS JOIN rows r ON r.id=e.id WHERE r.source_offset IS NOT NULL);
				DELETE FROM rows WHERE id IN (SELECT id FROM excluded_rows);
				""");
			progress?.Invoke(4, count);
			ExecutePragma(db, """
				DELETE FROM group_stats WHERE group_id IN (SELECT gid FROM affected_groups);
				INSERT INTO group_stats SELECT * FROM surviving_groups;
				DELETE FROM store_totals;
				INSERT INTO store_totals SELECT coalesce(sum(row_count),0),count(*),coalesce(sum(positive_size),0),
					coalesce(sum(savings),0),coalesce(sum(checked_count),0),coalesce(sum(checked_bytes),0)
					FROM group_stats;
				DROP TABLE surviving_groups;
				DROP TABLE affected_groups;
				DROP TABLE excluded_rows;
				""");
		}
	}
}
