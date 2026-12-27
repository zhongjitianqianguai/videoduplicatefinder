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
using Microsoft.Data.Sqlite;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class DiskApplyDeltaTests : IDisposable {
	readonly string directory = Directory.CreateTempSubdirectory("vdf-apply-delta-").FullName;
	readonly Guid changed = Guid.NewGuid(), kept = Guid.NewGuid(), gone = Guid.NewGuid();
	string Package => Path.Combine(directory, "base.scanresults");
	string Cache => Package + ".browse.sqlite";
	public void Dispose() => Directory.Delete(directory, true);

	static DuplicateItemVM Row(Guid id, string path, long bytes, bool check = false) =>
		new(new DuplicateItem { GroupId = id, Path = path, SizeLong = bytes, Similarity = 98 }) { Checked = check };

	DiskResultIndex Create(CompressionLevel level = CompressionLevel.NoCompression) {
		using (var zip = ZipFile.Open(Package, ZipArchiveMode.Create))
		using (var stream = zip.CreateEntry("scan.json", level).Open())
			JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [
				Row(changed, "old a", 1), Row(changed, "old b", 20, true),
				Row(kept, "keep 1", 2, true), Row(kept, "keep 2", 9),
				Row(gone, "gone 1", 3), Row(gone, "gone 2", 14, true)
			] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		return DiskResultIndex.OpenOrBuild(Package, Cache, "original", (rows, _) => rows, default);
	}

	string Delta(params (Guid? Original, DuplicateItemVM[] Rows)[] changes) {
		string path = Path.Combine(directory, Path.GetRandomFileName());
		using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
		ResultDeltaRows.Write(archive, changes.Select(change => (change.Original, change.Rows.Select(row =>
			JsonSerializer.SerializeToUtf8Bytes(row, GuiJsonFieldsContext.Default.DuplicateItemVM)))), default);
		return path;
	}

	static long Number(DiskResultIndex index, string sql) {
		using var command = index.Connection.CreateCommand();
		command.CommandText = sql;
		return Convert.ToInt64(command.ExecuteScalar());
	}

	static string[] Groups(DiskResultIndex index) =>
		index.ReadSelectionGroups(default).Select(group => string.Join("|", group.Select(row => row.ItemInfo.Path))).ToArray();

	[Theory]
	[InlineData(CompressionLevel.NoCompression)]
	[InlineData(CompressionLevel.Fastest)]
	public void JournalUpdatesOnlyAffectedGroupsWithStableOldReadersAndExactTotals(CompressionLevel level) {
		using var old = Create(level);
		var bytes = File.ReadAllBytes(Package);
		Guid left = Guid.NewGuid(), right = Guid.NewGuid(), added = Guid.NewGuid();
		using var log = ResultDeltaLog.Open(Package);
		string first = Delta(
			(changed, [Row(left, "left 1", 10), Row(left, "left 2", 20, true),
				Row(right, "right 1", -3, true), Row(right, "right 2", 8)]),
			(gone, []), (Guid.NewGuid(), []),
			(null, [Row(added, "new 1", 5), Row(added, "new 2", 6)]));
		using var next = log.Commit(first, commit => commit(), default);
		old.ApplyDelta(next.Paths[^1], "next", log.Generation, next.Generation, default);
		Assert.Equal(["old a|old b", "keep 1|keep 2", "gone 1|gone 2"], Groups(old));
		Assert.Throws<IOException>(() => old.ApplyDelta(first, "again", log.Generation, next.Generation, default));
		using var current = DiskResultIndex.OpenExistingForWorker(Package, Cache, "next", readOnly: false);
		Assert.Equal(new DiskResultTotals(8, 4, 60, 17, 3, 22), current.Totals);
		Assert.Equal(["left 1|left 2", "right 1|right 2", "keep 1|keep 2", "new 1|new 2"], Groups(current));
		Assert.Equal(next.Generation, Number(current, "SELECT delta_generation FROM store_meta"));
		Assert.Equal(0, Number(current, "SELECT count(*) FROM delta_projection"));
		Assert.Equal(2, Number(current, "SELECT count(*) FROM rows WHERE id IN (3,4) AND path LIKE 'keep %'"));
		Assert.Equal(0, Number(current, "SELECT count(*) FROM rows WHERE id NOT IN (3,4) AND payload IS NULL"));
		long refs = level == CompressionLevel.NoCompression ? 2 : 0;
		Assert.Equal(refs, Number(current, "SELECT source_reference_count FROM store_meta"));
		Assert.Equal(refs, Number(current, "SELECT count(source_offset) FROM rows"));
		Assert.Equal(5, Number(current, "SELECT total_size FROM group_stats WHERE first_row=2"));

		string second = Delta((left, [Row(left, "left edited", 8), Row(left, "left 2", 12, true), Row(left, "left 3", 10)]),
			(added, []));
		using var last = next.Commit(second, commit => commit(), default);
		current.ApplyDelta(last.Paths[^1], "latest", next.Generation, last.Generation, default);
		using var final = DiskResultIndex.OpenExistingForWorker(Package, Cache, "latest");
		Assert.Equal(["left edited|left 2|left 3", "right 1|right 2", "keep 1|keep 2"], Groups(final));
		Assert.Equal(new DiskResultTotals(7, 3, 49, 20, 3, 14), final.Totals);
		Assert.Equal(refs, Number(final, "SELECT source_reference_count FROM store_meta"));
		Assert.Equal(4, Groups(current).Length);
		string missing = Path.Combine(directory, "rebuilt.sqlite");
		Assert.Throws<InvalidDataException>(() => DiskResultIndex.OpenExistingForWorker(Package, missing, "latest"));
		using var rebuilt = DiskResultIndex.OpenOrBuild(Package, missing,
			"latest", (rows, _) => rows, default);
		Assert.Equal(final.Totals, rebuilt.Totals);
		Assert.Equal(Groups(final), Groups(rebuilt));
		Assert.Equal(bytes, File.ReadAllBytes(Package));
	}

	[Fact]
	public void LateGroupConflictMissingRowsAndCancellationLeaveCacheUntouched() {
		using var old = Create();
		string conflict = Delta((gone, []), (null, [Row(kept, "collision", 4)]));
		Assert.Throws<InvalidDataException>(() => old.ApplyDelta(conflict, "bad", 0, 1, default));
		string missing = Delta((Guid.NewGuid(), [Row(Guid.NewGuid(), "missing", 20)]));
		Assert.Throws<InvalidDataException>(() => old.ApplyDelta(missing, "bad", 0, 1, default));
		var huge = Guid.NewGuid();
		string overflow = Delta((null, [Row(huge, "large", long.MaxValue), Row(huge, "empty", 0)]));
		Assert.Throws<InvalidDataException>(() => old.ApplyDelta(overflow, "bad", 0, 1, default));
		Assert.Throws<IOException>(() => old.ApplyDelta(conflict, "bad", 1, 2, default));
		Assert.ThrowsAny<OperationCanceledException>(() => old.ApplyDelta(conflict, "bad", 0, 1, new CancellationToken(true)));
		Assert.Throws<FileNotFoundException>(() => old.ApplyDelta(conflict + ".missing", "bad", 0, 1, default));
		using var current = DiskResultIndex.OpenExistingForWorker(Package, Cache, "original");
		Assert.Equal(old.Totals, current.Totals);
		Assert.Equal(Groups(old), Groups(current));
	}

	[Fact]
	public void ConcurrentPolicyChangePreventsStaleReaderFromMutatingTheCache() {
		using var old = Create();
		using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Cache, Pooling = false }.ToString())) {
			writer.Open();
			using var command = writer.CreateCommand();
			command.CommandText = "UPDATE store_meta SET policy_key='changed'";
			command.ExecuteNonQuery();
		}
		string delta = Delta((gone, []));
		Assert.Throws<IOException>(() => old.ApplyDelta(delta, "replayed", 0, 1, default));
		using var updated = DiskResultIndex.OpenExistingForWorker(Package, Cache, "changed");
		Assert.Equal(old.Totals, updated.Totals);
	}

	[Fact]
	public void InvalidatedCacheCannotPublishAnOtherwiseValidGeneration() {
		using var old = Create();
		using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Cache, Pooling = false }.ToString());
		writer.Open();
		using var edit = writer.CreateCommand();
		edit.CommandText = "UPDATE store_meta SET cache_valid=0";
		edit.ExecuteNonQuery();
		string delta = Delta((gone, []));
		Assert.Throws<InvalidDataException>(() => old.ApplyDelta(delta, "wrong", 0, 5, default));
		edit.CommandText = "SELECT count(*) FROM rows";
		Assert.Equal(old.Totals.Rows, Convert.ToInt64(edit.ExecuteScalar()));
		edit.CommandText = "SELECT cache_valid FROM store_meta";
		Assert.Equal(0, Convert.ToInt64(edit.ExecuteScalar()));
	}
}
