// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class DiskResultIndexTests : IDisposable {
	readonly string directory = Path.Combine(Path.GetTempPath(), $"vdf-index-test-{Guid.NewGuid():N}");

	[Fact]
	public void IndexedCopyPreservesOverlapsAndDestinationOrderAcrossBatches() {
		Directory.CreateDirectory(directory);
		string target = Path.Combine(directory, "copied"), package = Path.Combine(directory, "copy.zip");
		string fork = Path.Combine(directory, "edit-copy.sqlite");
		var rows = new List<DuplicateItemVM>();
		for (int i = 0; i < 129; i++) {
			string source = Path.Combine(directory, $"source{i}.jpg");
			File.WriteAllText(source, $"image-{i}");
			var gid = Guid.NewGuid();
			rows.Add(Row(source, gid, 10, true, true));
			rows.Add(Row(Path.Combine(directory, "source0.jpg"), gid, 10, true, true));
		}
		WritePackage(package, rows.ToArray());
		using var original = DiskResultIndex.OpenOrBuild(package, package + ".db", "ops", (group, _) => group, default);
		original.ForkForEditing(fork);
		var ids = original.ReadAll(default).Select(pair => pair.Id).ToList();
		Assert.Equal(258, ids.Count);
		var progress = new List<int>();
		var copies = MainWindowVM.CopyIndexedRows(() => original, ids, target, (done, _) => progress.Add(done), errors => Assert.Equal(0, errors));
		original.EditPrivateIndex(fork, null, copies, null, null, default);
		Assert.Equal(new[] { 256, 258 }, progress);
		using var updated = DiskResultIndex.OpenExistingForWorker(package, fork, "ops", readOnly: false);
		var saved = updated.ReadAll(default).Select(pair => pair.Item.ItemInfo.Path).ToArray();
		Assert.Equal(258, saved.Distinct().Count());
		Assert.All(saved, path => Assert.True(File.Exists(path)));
		Assert.Equal("image-128", File.ReadAllText(saved[^2]));
		Assert.Equal("image-0", File.ReadAllText(saved[^1]));
		Assert.Equal("source0_128.jpg", Path.GetFileName(saved[^1]));
		Assert.All(original.ReadAll(default), pair => Assert.Equal(directory, Path.GetDirectoryName(pair.Item.ItemInfo.Path)));
	}

	[Fact]
	public void CheckedOperationsPreserveEditsFiltersFailuresAndOverlappingKeepers() {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "ops.zip");
		var a = Guid.NewGuid();
		var b = Guid.NewGuid();
		var c = Guid.NewGuid();
		WritePackage(package, Row("same", a, 20, true, true), Row("retained", a, 15, true, false),
			Row("same", b, 20, true, false), Row("failed", b, 30, true, false),
			Row("other", c, 20, true, false), Row("offscreen", c, 20, true, false));
		using var index = DiskResultIndex.OpenOrBuild(package, package + ".db", "ops", (rows, _) => rows, default);
		var rows = index.ReadSelectionGroups(default).SelectMany(group => group).ToArray();
		var second = rows.Single(row => row.ItemInfo.GroupId == b && row.ItemInfo.Path == "same");
		var checks = new Dictionary<long,bool> { [second.IndexedResultId] = true };
		var query = new DiskResultQuery("failed", FileTypeFilter.All, null, null, false, DiskResultSort.Original, false);
		var groups = MainWindowVM.SelectionGroups(index, query, new Dictionary<long,DiskResultRowEdit>(), checks, default, true);
		Assert.Equal(2, groups.Count());
		Assert.Equal(second.IndexedResultId, Assert.Single(MainWindowVM.CheckedOperationRows(groups, true)).IndexedResultId);
		Assert.Equal(2, MainWindowVM.CheckedOperationRows(groups, false).Count);
		Assert.Equal("retained", Assert.Single(index.ReadKeepers([a], new() { "same" }, default)).ItemInfo.Path);
		var removed = index.DeletionIds(new() { "same" }, new() { "failed" }, false, default);
		Assert.Equal(3, removed.Count);
		Assert.DoesNotContain(rows.Single(row => row.ItemInfo.Path == "failed").IndexedResultId, removed);
		var csv = package + ".csv";
		MainWindowVM.WriteScanResultsCsv(csv, groups.SelectMany(group => group));
		Assert.Equal(5, File.ReadLines(csv).Count());
		Assert.Equal(2, File.ReadLines(csv).Count(line => line.EndsWith(",True")));
	}

	[Fact]
	public void PrivateEditsKeepOriginalArchiveAndCacheIntactAndRefreshTotals() {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "edit.zip"), cache = package + ".db", fork = Path.Combine(directory, "edit-1.sqlite");
		var a = Guid.NewGuid();
		var b = Guid.NewGuid();
		WritePackage(package, Row("old", a, 20, true, true), Row("other", a, 15, true, false),
			Row("old", b, 20, true, false), Row("peer", b, 30, true, false));
		using var original = DiskResultIndex.OpenOrBuild(package, cache, "ops", (rows, _) => rows, default);
		original.ForkForEditing(fork);
		original.EditPrivateIndex(fork, new Dictionary<string,string> { ["old"] = "new" }, null, null, null, default);
		using var changed = DiskResultIndex.OpenExistingForWorker(package, fork, "ops", readOnly: false);
		Assert.Equal(2, changed.ReadAll(default).Count(pair => pair.Item.ItemInfo.Path == "new"));
		Assert.Equal(2, original.ReadAll(default).Count(pair => pair.Item.ItemInfo.Path == "old"));
		var group = changed.ReadSelectionGroups(default).Single(rows => rows[0].ItemInfo.GroupId == a);
		Assert.Throws<InvalidOperationException>(() => changed.EditPrivateIndex(fork, null, null, a, group, default));
		var next = Guid.NewGuid();
		foreach (var row in group) row.ItemInfo.GroupId = next;
		long id = group[1].IndexedResultId;
		group[1].IndexedResultId = -1;
		Assert.Throws<IOException>(() => changed.EditPrivateIndex(fork, null, null, a, group, default));
		group[1].IndexedResultId = id;
		changed.EditPrivateIndex(fork, null, null, a, group, default);
		using var regrouped = DiskResultIndex.OpenExistingForWorker(package, fork, "ops", readOnly: false);
		Assert.Equal(2, regrouped.ReadAll(default).Count(pair => pair.Item.ItemInfo.GroupId == next));
		Assert.Equal(original.Totals, regrouped.Totals);
		regrouped.EditPrivateIndex(fork, null, null, next, [], default);
		using var reduced = DiskResultIndex.OpenExistingForWorker(package, fork, "ops", readOnly: false);
		Assert.Equal(2, reduced.Totals.Rows);
		Assert.Equal(0, reduced.Totals.CheckedRows);
		Assert.Equal(4, original.ReadAll(default).Count());
	}

	[Fact]
	public void CompressedUndoPreservesRepeatedIdsOrderRebaseAndPruning() {
		var changes = Enumerable.Range(1, 5000).Select(i =>
			new MainWindowVM.SelectionChange(null, i % 211, (long)i << 33, i % 3 == 0, i % 7 == 0)).ToList();
		var saved = new MainWindowVM.UndoStep(changes);
		Assert.Equal(changes, saved.Read());
		saved.Rebase(new Dictionary<long,bool> { [42] = true });
		Assert.False(saved.Prune(new HashSet<long> { 7 }));
		Assert.Equal(changes.Where(c => c.Id != 7).Select(c => c.Id == 42 ? c with { OriginalChecked = true } : c), saved.Read());
	}

	[Fact]
	public void LogPagingSupportsRandomAccessClearAndCompleteEnumeration() {
		using var log = new SessionLog();
		for (int i = 0; i < 5200; i++) log.Add($"测试 {i}\nextra");
		Assert.Equal("测试 4022\nextra", log[4022]);
		Assert.Equal("测试 0\nextra", log[0]);
		Assert.Equal(Enumerable.Range(0,5200).Select(i => $"测试 {i}\nextra"), log.Cast<string>());
		log.Clear();
		log.Add("after");
		Assert.Equal("after", Assert.Single(log.Cast<string>()));
	}

	[Fact]
	public void IndexedCustomRulesMatchListForOverlappingInterleavedGroups() {
		var random = new Random(208);
		var gids = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToArray();
		var rows = Enumerable.Range(1, 288).Select(i => {
			var row = Row($"file{random.Next(40)}", gids[i % 24], random.Next(3), true, random.Next(6) == 0);
			row.IndexedResultId = i;
			row.IsVisibleInFilter = random.Next(5) != 0;
			row.ItemInfo.DateCreated = new DateTime(2001,1,1).AddDays(random.Next(5));
			return row;
		}).ToList();
		var original = rows.Select(row => row.Checked).ToArray();
		foreach (var rule in new[] { 0,1,2,3 })
		foreach (var date in new[] { 0,1,2 })
		foreach (bool scope in new[] { false,true })
		foreach (bool skip in new[] { false,true }) {
			for (int i = 0; i < rows.Count; i++) rows[i].Checked = original[i];
			var data = new CustomSelectionData { IdenticalSelection = rule, DateTimeSelection = date, IgnoreGroupsWithCheckedItems = skip };
			var selected = scope ? rows.Where((r,i) => i%5 != 0).Reverse().ToList() : rows;
			var changes = MainWindowVM.PlanCustomChecks(rows.GroupBy(row => row.ItemInfo.GroupId).Select(group => group.ToList()),
				data, scope ? selected : []);
			var actual = original.ToArray();
			foreach (var change in changes) actual[change.Id-1] = !change.OldChecked;
			MainWindowVM.ApplyCustomSelection(selected, data);
			MainWindowVM.PreserveAutomaticKeepers(rows);
			Assert.Equal(rows.Select(row => row.Checked), actual);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DeltaStagesUntouchedRowsAndPublishesAReusableIndex(bool removeAll) {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "backup.scanresults");
		string cache = package + ".browse.sqlite";
		string staged = package + ".next", stagedIndex = staged + ".sqlite";
		Guid keep = Guid.NewGuid(), changed = Guid.NewGuid(), projected = Guid.NewGuid();
		var original = new[] { Row("keep1", keep, 11, true, true), Row("replace1", changed, 9, true, false),
			Row("keep2", keep, 12, true, false), Row("replace2", changed, 17, true, false) };
		original[0].ThumbnailKey = "thumbA";
		using (var archive = ZipFile.Open(package, ZipArchiveMode.Create)) {
			using (var stream = archive.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
				JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [.. original] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
			using var extra = archive.CreateEntry("review/note.txt").Open();
			extra.Write("preserve"u8);
		}
		var rev = ResultPackageRevision.Read(package);
		using (var old = DiskResultIndex.OpenOrBuild(package, cache, "old", (rows, _) => {
			foreach (var row in rows.Where(row => row.ItemInfo.GroupId == keep)) row.ItemInfo.GroupId = projected;
			return rows;
		}, CancellationToken.None, projectedGroups: true)) {
			HashSet<Guid> replace = removeAll ? [projected, changed] : [changed];
			var replacement = removeAll ? Array.Empty<DuplicateItemVM>() : new[] {
				Row("replace2", changed, 17, true, false), Row("fresh", changed, 25, true, true) };
			if (!removeAll) replacement[1].IncrementalThumbnailSuffix = "|incremental=version";
			using var stop = new CancellationTokenSource();
			Assert.ThrowsAny<OperationCanceledException>(() => old.StageDelta(package, staged, stagedIndex, "new", replace,
				_ => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); return replacement; }, [],
				null, stop.Token));
			Assert.False(File.Exists(staged)); Assert.False(File.Exists(stagedIndex));
			Assert.Equal(rev, ResultPackageRevision.Read(package));
			old.StageDelta(package, staged, stagedIndex, "new", replace, _ => replacement, [], null, CancellationToken.None);
			var committed = DiskResultIndex.PublishIncrementalPackage(rev, staged, stagedIndex, package, "new", publish => publish());
			Assert.Equal(committed, ResultPackageRevision.Read(package));
			Assert.Equal(4, old.ReadAll(CancellationToken.None).Count());
		}
		using var reopened = DiskResultIndex.OpenOrBuild(package, cache, "new", (_,_) => throw new Exception("Unexpected rebuild"), CancellationToken.None);
		Assert.Equal(cache, reopened.DatabasePath);
		using var saved = ZipFile.OpenRead(package);
		using var streamIn = saved.GetEntry("scan.json")!.Open();
		var rowsOut = JsonSerializer.Deserialize(streamIn, GuiJsonFieldsContext.Default.ScanResultsEnvelope)!.Items;
		Assert.Equal(removeAll ? 0 : 4, rowsOut.Count);
		using var note = new StreamReader(saved.GetEntry("review/note.txt")!.Open());
		Assert.Equal("preserve", note.ReadToEnd());
		var indexed = reopened.ReadAll(CancellationToken.None).Select(row => row.Item).ToArray();
		Assert.Equal(rowsOut.Select(row => row.ItemInfo.Path), indexed.Select(row => row.ItemInfo.Path));
		if (!removeAll) {
			var kept = indexed.Single(row => row.ItemInfo.Path == "keep1");
			Assert.True(kept.Checked); Assert.Equal(projected, kept.ItemInfo.GroupId); Assert.Equal("thumbA", kept.ThumbnailKey);
			Assert.Equal(2L, reopened.Totals.CheckedRows);
			Assert.Equal("|incremental=version", indexed.Single(row => row.ItemInfo.Path == "fresh").IncrementalThumbnailSuffix);
		}
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void InterruptedIncrementalReplacementOnlyReclaimsVerifiedPreviousPackage(bool expectedVersion) {
		Directory.CreateDirectory(directory);
		string target = Path.Combine(directory, "results.zip");
		var group = Guid.NewGuid();
		WritePackage(target, Row("a", group, 10, true, true));
		var original = ResultPackageRevision.Read(target);
		using var stage = IncrementalStageFiles.Create(target, CancellationToken.None);
		string previous = stage.PackagePath + ".previous";
		WritePackage(stage.PackagePath, Row("b", group, 11, true, false));
		var next = ResultPackageRevision.Read(stage.PackagePath);
		stage.RecordCommitIntent(expectedVersion ? original : default, next);
		File.Replace(stage.PackagePath, target, previous);
		stage.Dispose();
		Assert.Equal(!expectedVersion, File.Exists(previous));
		Assert.Equal(next, ResultPackageRevision.Read(target));
	}

	[Fact]
	public void CancelIncrementalPublishWhileAnotherViewerHoldsTheLease() {
		Directory.CreateDirectory(directory);
		string target = Path.Combine(directory, "results.zip");
		string candidate = Path.Combine(directory, "candidate.zip");
		WritePackage(target, Row("first", Guid.NewGuid(), 1, true, false));
		WritePackage(candidate, Row("next", Guid.NewGuid(), 2, true, false));
		var revision = ResultPackageRevision.Read(target);
		using var lease = DiskResultIndex.AcquireBuildLease(target + ".browse.sqlite", CancellationToken.None);
		using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
		Assert.ThrowsAny<OperationCanceledException>(() => revision.CommitReview(candidate, target, token: cancel.Token));
		Assert.Equal(revision, ResultPackageRevision.Read(target));
		Assert.True(File.Exists(candidate));
	}

	[Fact]
	public void DirectoryBatchAcceleratesPresentFilesAndLeavesMissingFilesForStrictVerification() {
		Directory.CreateDirectory(directory);
		var paths = Enumerable.Range(1, 7).Select(n => Path.Combine(directory, n + ".mp4")).ToArray();
		foreach (var path in paths[..6]) File.WriteAllText(path, "test");
		var cache = new ResultWorkerHost.ReviewDirectoryEntries();
		Assert.Equal(6, cache.FindPresent(paths, CancellationToken.None).Count);
		Assert.True(cache.FindPresent([paths[1]], CancellationToken.None).Contains(paths[1]));
		Assert.DoesNotContain(paths[6], cache.FindPresent(paths, CancellationToken.None));
	}

	[Fact]
	public void StartupPaths_UsesFreshSightingsAndStillProbesEveryMissingEntry() {
		Directory.CreateDirectory(directory);
		var files = Enumerable.Range(0, 10).Select(i => Path.Combine(directory, $"图像-{i}.png")).ToArray();
		foreach (var file in files) File.WriteAllText(file, "ok");
		var worker = new ResultWorkerHost.ReviewDirectoryEntries();
		int probes = 0;
		bool? Probe(string path) {
			Interlocked.Increment(ref probes);
			return VDF.Core.Utils.FileAvailability.Probe(path);
		}
		var first = worker.CheckBatch(files, default, probe: Probe);
		Assert.Equal(10, first.PathsChecked);
		Assert.Empty(first.MissingPaths);
		Assert.Equal(0, probes);
		File.Move(files[4], files[4] + ".moved");
		File.Delete(files[6]);
		var changed = worker.CheckBatch([.. files, files[4], "", "  "], default, probe: Probe);
		Assert.Equal(10, changed.PathsChecked);
		Assert.True(changed.MissingPaths.SetEquals([files[4], files[6]]));
		Assert.Equal(2, probes);
		File.Move(files[4] + ".moved", files[4]);
		Assert.Equal(files[6], Assert.Single(worker.CheckBatch(files, default).MissingPaths));
	}

	[Fact]
	public void StartupPaths_PreservesUnavailablePathsAndSkipsDisconnectedRoots() {
		var worker = new ResultWorkerHost.ReviewDirectoryEntries();
		var files = Enumerable.Range(0, 17).Select(i => Path.Combine(directory, i.ToString(), "a.png")).ToArray();
		var offline = worker.CheckBatch(files, default, _ => false, _ => throw new InvalidOperationException());
		Assert.Empty(offline.MissingPaths);
		Assert.Equal(1, offline.UnavailableRoots);
		Assert.Equal(0, offline.PathsChecked);
		bool? Probe(string path) => path == files[2] ? false : path == files[3] ? true : null;
		var mixed = worker.CheckBatch(files, default, _ => true, Probe);
		Assert.Equal(17, mixed.PathsChecked);
		Assert.Equal(files[2], Assert.Single(mixed.MissingPaths));
		Assert.Equal(0, mixed.UnavailableRoots);
	}

	[Fact]
	public void StartupPaths_CancelAndResumeAtLastCompletePageMatchesSequentialProbe() {
		Directory.CreateDirectory(directory);
		var files = Enumerable.Range(0, 531).Select(i => Path.Combine(directory, (i % 27).ToString(), $"{i}.png")).ToArray();
		foreach (var file in files.Where((_, i) => i % 11 != 0)) {
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			File.WriteAllText(file, "ok");
		}
		string package = Path.Combine(directory, "pages.scanresults");
		var id = Guid.NewGuid();
		WritePackage(package, files.Concat(files.Take(50)).Select(path => Row(path, id, 6, true, false)).ToArray());
		using var index = DiskResultIndex.OpenOrBuild(package, package + ".sqlite", "test", (rows, _) => rows, default);
		var worker = new ResultWorkerHost.ReviewDirectoryEntries();
		var first = index.ReadPathBatch(null, default);
		Assert.Equal(256, first.Length);
		var result = worker.CheckBatch(first, default);
		var second = index.ReadPathBatch(first[^1], default);
		using var stop = new CancellationTokenSource();
		Assert.ThrowsAny<OperationCanceledException>(() => worker.CheckBatch(second, stop.Token,
			probe: _ => { stop.Cancel(); return null; }));
		var resumed = index.ReadPathBatch(first[^1], default);
		Assert.Equal(second, resumed);
		var third = index.ReadPathBatch(resumed[^1], default);
		Assert.Empty(index.ReadPathBatch(third[^1], default));
		Assert.Equal(files.Length, first.Concat(resumed).Concat(third).Distinct().Count());
		var remaining = worker.CheckBatch(resumed, default);
		var last = worker.CheckBatch(third, default);
		var actual = result.MissingPaths.Concat(remaining.MissingPaths).Concat(last.MissingPaths).Order().ToArray();
		Assert.Equal(files.Where(path => VDF.Core.Utils.FileAvailability.Probe(path) == false).Order(), actual);
		Assert.Equal(files.Length, result.PathsChecked + remaining.PathsChecked + last.PathsChecked);
	}

	[Fact]
	public void WorkerCanPublishAnArchivePreviewBeforeIndexing() {
		Directory.CreateDirectory(directory);
		var group = Guid.NewGuid();
		var rows = Enumerable.Range(1, 85).Select(i => Row($"preview-{i}.mp4", group, i, false, false)).ToArray();
		var package = Path.Combine(directory, "preview.scanresults");
		WritePackage(package, rows);
		var preview = ResultPreviewReader.Read(package, CancellationToken.None);
		Assert.Equal(ResultPreviewReader.MaxRows, preview.Length);
		var reply = WorkerProtocol.DeserializeReply(WorkerProtocol.SerializeReply(new WorkerReply("preview", 0, 0, PreviewRows: preview)));
		Assert.Equal("preview-1.mp4", reply.PreviewRows![0].Path);
		Assert.Equal(80, reply.PreviewRows[^1].SizeBytes);
		Assert.Equal(group, reply.PreviewRows[^1].GroupId);
	}

	[Fact]
	public void DiskActivityReducesThroughputWhileRepeatedShellTimeoutsSuspendWork() {
		Assert.InRange(IndexBuildPressure.RateForDisk(0, 40), 1, IndexBuildPressure.RateForDisk(99, 0) - 1);
		using var pressure = new IndexBuildPressure(directory);
		Assert.False(pressure.ShouldPause(true, false));
		Assert.False(pressure.ShouldPause(false, false));
		Assert.True(pressure.ShouldPause(false, false));
		Assert.False(pressure.ShouldPause(true, false));
		Assert.True(pressure.ShouldPause(true, true));
	}

	[Fact]
	public void WorkerRankChangesAcrossPagesAndTransfersPruningWithoutRebuildingGuiIndex() {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "backup.scanresults");
		string cache = Path.Combine(directory, "browse.sqlite");
		var rows = Enumerable.Range(1, 70).SelectMany(number => {
			var group = Guid.NewGuid();
			return new[] { Row($"left-{number}", group, number, false, false), Row($"right-{number}", group, number + 1, false, false) };
		}).ToArray();
		WritePackage(package, rows);
		using (DiskResultIndex.OpenOrBuild(package, cache, "test", (items, _) => items, CancellationToken.None)) { }
		using var gui = DiskResultIndex.OpenExistingForWorker(package, cache, "test", readOnly: false);
		using var worker = DiskResultIndex.OpenExistingForWorker(package, cache, "test");
		var query = new DiskResultQuery("left-*", FileTypeFilter.All, null, null, false, DiskResultSort.Size, true);
		Assert.False(worker.IsDirectQuery(query));
		var rank = Path.Combine(directory, "rank.sqlite");
		worker.ExportQueryOrder(query, new Dictionary<long, bool>(), rank, CancellationToken.None);
		gui.UseQueryOrder(query, rank, CancellationToken.None);
		Assert.Equal(3, gui.PageCount);
		Assert.Equal(rows[^1].ItemInfo.GroupId, gui.ReadPage(0, CancellationToken.None).Rows[0].ItemInfo.GroupId);
		Assert.Equal(12, gui.ReadPage(2, CancellationToken.None).Rows.Count);
		worker.AddPrunedPaths(["left-70"]);
		worker.ApplyPrunedPaths(CancellationToken.None);
		string next = Path.Combine(directory, "next.sqlite");
		worker.ExportQueryOrder(query, new Dictionary<long, bool>(), next, CancellationToken.None);
		gui.UseQueryOrder(query, next, CancellationToken.None);
		Assert.Equal(138, gui.Totals.Rows);
		Assert.Equal(rows[^3].ItemInfo.GroupId, gui.ReadPage(0, CancellationToken.None).Rows[0].ItemInfo.GroupId);
		Assert.DoesNotContain(gui.ReadAll(CancellationToken.None), row => row.Item.ItemInfo.Path == "right-70");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void InterruptedStoredProjectionResumesAtItsLastCommittedBatch(bool envelope) {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "backup.scanresults");
		string cache = Path.Combine(directory, "index.sqlite");
		const int count = 17000;
		var groups = Enumerable.Range(0, 80).Select(_ => Guid.NewGuid()).ToArray();
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var stream = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open()) {
			stream.Write(new byte[] { 0xef, 0xbb, 0xbf });
			using var writer = new Utf8JsonWriter(stream);
			if (envelope) { writer.WriteStartObject(); writer.WriteNumber("version", 1); writer.WritePropertyName("items"); }
			writer.WriteStartArray();
			for (int i = 0; i < count; i++) {
				writer.WriteStartObject(); writer.WriteStartObject("ItemInfo");
				writer.WriteString("Path", $"item-{i}");
				writer.WriteString("GroupId", groups[i % groups.Length]);
				writer.WriteNumber("SizeLong", i + 1);
				writer.WriteEndObject(); writer.WriteEndObject();
				if (writer.BytesPending >= 65536) writer.Flush();
			}
			writer.WriteEndArray();
			if (envelope) { writer.WriteBoolean("complete", true); writer.WriteEndObject(); }
		}
		using var cancelled = new CancellationTokenSource();
		Assert.ThrowsAny<OperationCanceledException>(() => {
			using var interrupted = DiskResultIndex.OpenOrBuild(package, cache, "test", (rows, _) => rows,
				cancelled.Token, n => { if (n >= 9000) cancelled.Cancel(); }, projectedGroups: true);
		});
		Assert.False(File.Exists(cache));
		string stage = cache + ".projection-stage.sqlite";
		Assert.True(File.Exists(stage));
		long firstProgress = 0;
		using var completed = DiskResultIndex.OpenOrBuild(package, cache, "test", (rows, _) => rows, CancellationToken.None,
			n => { if (firstProgress == 0 && n > 0) firstProgress = n; }, projectedGroups: true);
		Assert.InRange(firstProgress, 8192L, count - 1L);
		Assert.Equal(count, completed.Totals.Rows);
		Assert.Equal((long)count * (count + 1) / 2, completed.Totals.TotalBytes);
		Assert.False(File.Exists(stage));
	}

	[Fact]
	public void Zip64StoredEntryWithAnUnsigned64BitDataDescriptorIsLocatedWithoutReadingThePayload() {
		using var zip = new MemoryStream();
		using var w = new BinaryWriter(zip, Encoding.UTF8, leaveOpen: true);
		var name = "scan.json"u8.ToArray();
		var payload = "[{}]"u8.ToArray();
		uint crc = System.IO.Hashing.Crc32.HashToUInt32(payload);
		// Mirror the real export's ZIP64 central sizes and streaming local header.
		w.Write(0x04034b50u); w.Write((ushort)45); w.Write((ushort)8); w.Write((ushort)0);
		w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u); w.Write((ushort)name.Length);
		w.Write((ushort)0); w.Write(name);
		long data = zip.Position;
		w.Write(payload); w.Write(crc); w.Write((long)payload.Length); w.Write((long)payload.Length);
		long central = zip.Position;
		w.Write(0x02014b50u); w.Write((ushort)45); w.Write((ushort)45); w.Write((ushort)8);
		w.Write((ushort)0); w.Write(0u); w.Write(crc); w.Write(uint.MaxValue); w.Write(uint.MaxValue);
		w.Write((ushort)name.Length); w.Write((ushort)20); w.Write((ushort)0); w.Write((ushort)0);
		w.Write((ushort)0); w.Write(0u); w.Write(0u); w.Write(name);
		w.Write((ushort)1); w.Write((ushort)16); w.Write((long)payload.Length); w.Write((long)payload.Length);
		long end = zip.Position;
		w.Write(0x06064b50u); w.Write(44L); w.Write((ushort)45); w.Write((ushort)45);
		w.Write(0u); w.Write(0u); w.Write(1L); w.Write(1L); w.Write(end - central); w.Write(central);
		w.Write(0x07064b50u); w.Write(0u); w.Write(end); w.Write(1u);
		w.Write(0x06054b50u); w.Write(0u); w.Write((ushort)1); w.Write((ushort)1);
		w.Write((uint)(end - central)); w.Write(uint.MaxValue); w.Write((ushort)0);
		zip.Position = 7;
		Assert.True(ZipStoredEntryLocator.TryFindStoredEntry(zip, "scan.json", out var located));
		Assert.Equal(data, located.DataOffset);
		Assert.Equal(crc, located.Crc32);
		Assert.Equal(7L, zip.Position);
	}

	[Fact]
	public void SavingAnOlderReviewPreservesTheNewerArchive() {
		Directory.CreateDirectory(directory);
		var target = Path.Combine(directory, "backup.scanresults");
		var group = Guid.NewGuid();
		WritePackage(target, Row("first", group, 1, false, false));
		var revision = ResultPackageRevision.Read(target);
		var updated = Path.Combine(directory, "other.zip");
		WritePackage(updated, Row("other", group, 2, false, true));
		revision.CommitReview(updated, target);
		var current = ResultPackageRevision.Read(target);
		var pending = Path.Combine(directory, "pending.zip");
		WritePackage(pending, Row("pending", group, 3, false, false));
		Assert.Throws<IOException>(() => revision.CommitReview(pending, target));
		Assert.Equal(current, ResultPackageRevision.Read(target));
		Assert.True(File.Exists(pending));
	}

	[Fact]
	public void WindowsIndexBudgetPacesSmallReadsAndHonorsCancellation() {
		if (!OperatingSystem.IsWindows()) return;
		Directory.CreateDirectory(directory);
		string path = Path.Combine(directory, "sample");
		File.WriteAllBytes(path, new byte[1024 * 1024]);
		using var input = File.OpenRead(path);
		using var cancel = new CancellationTokenSource();
		var buffer = new byte[64 * 1024];
		using var budget = new IndexIoBudget(cancel.Token);
		var time = System.Diagnostics.Stopwatch.StartNew();
		for (int i = 0; i < 4; i++) {
			input.Position = 0;
			while (input.Read(buffer) != 0) budget.Checkpoint();
		}
		Assert.True(time.Elapsed >= TimeSpan.FromMilliseconds(180), $"4 MiB read took {time.Elapsed}.");
		cancel.Cancel();
		Assert.Throws<OperationCanceledException>(budget.Checkpoint);
	}

	[Fact]
	public void IndexReusesArchiveAndQueriesAcrossAllPages() {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "backup.scanresults");
		string indexPath = Path.Combine(directory, "index.sqlite");
		var groupIds = Enumerable.Range(0, 128).Select(_ => Guid.NewGuid()).ToArray();
		var rows = new List<DuplicateItemVM>();
		// The first and second members of each group are intentionally noncontiguous.
		for (int i = 0; i < groupIds.Length; i++)
			rows.Add(Row($"video-{i}.mp4", groupIds[i], i + 1, image: false, selected: i == 90));
		for (int i = 0; i < groupIds.Length; i++)
			rows.Add(Row(i == 127 ? "HIT-127.JPG" : $"image-{i}.jpg", groupIds[i], i + 2, image: true, selected: false));
		using (var archive = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var data = archive.CreateEntry("scan.json").Open())
			JsonSerializer.Serialize(data, new ScanResultsEnvelope { Items = rows }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);

		const string policy = "test";
		int normalized = 0;
		using (var index = DiskResultIndex.OpenOrBuild(package, indexPath, policy, (group, _) => {
			Assert.Equal(2, group.Count);
			normalized++;
			return group;
		}, CancellationToken.None)) {
			Assert.Equal(256, index.Totals.Rows);
			Assert.Equal(128, index.Totals.Groups);
			Assert.Equal(1, index.Totals.CheckedRows);
			Assert.Equal(128, normalized);
			var original = new DiskResultQuery("", FileTypeFilter.All, null, null, false, DiskResultSort.Original, false);
			index.PrepareQuery(original, new Dictionary<long, bool>(), CancellationToken.None);
			Assert.Equal(4, index.PageCount);
			Assert.Equal(64, index.ReadPage(0, CancellationToken.None).Rows.Count);
			Assert.Equal(groupIds[64], index.ReadPage(2, CancellationToken.None).Rows[0].ItemInfo.GroupId);

			index.PrepareQuery(original with { Sort = DiskResultSort.GroupBytes, Descending = true },
				new Dictionary<long, bool>(), CancellationToken.None);
			Assert.Equal(groupIds[127], index.ReadPage(0, CancellationToken.None).Rows[0].ItemInfo.GroupId);
			index.PrepareQuery(original with { PathNeedle = "hit-12?.jpg", FileType = FileTypeFilter.Videos },
				new Dictionary<long, bool>(), CancellationToken.None);
			var matching = index.ReadPage(0, CancellationToken.None);
			Assert.Equal(1, matching.TotalGroups);
			Assert.Equal(2, matching.Rows.Count);
			Assert.Equal("video-127.mp4", Assert.Single(matching.Rows, row => row.IndexedResultVisible).ItemInfo.Path);
			var all = index.ReadAll(CancellationToken.None).ToArray();
			long oldSelection = Assert.Single(all, row => row.Item.ItemInfo.Path == "video-90.mp4").Id;
			long newSelection = Assert.Single(all, row => row.Item.ItemInfo.Path == "video-127.mp4").Id;
			index.PrepareQuery(original with { OnlyCheckedGroups = true },
				new Dictionary<long, bool> { [oldSelection] = false, [newSelection] = true }, CancellationToken.None);
			var checkedPage = index.ReadPage(0, CancellationToken.None);
			Assert.Equal(1, checkedPage.TotalGroups);
			Assert.All(checkedPage.Rows, row => Assert.Equal(groupIds[127], row.ItemInfo.GroupId));

			index.AddPrunedPaths(["video-90.mp4"]);
			index.ApplyPrunedPaths(CancellationToken.None);
			Assert.Equal(254, index.Totals.Rows);
			Assert.Equal(127, index.Totals.Groups);
			Assert.Equal(0, index.Totals.CheckedRows);
			Assert.DoesNotContain(index.ReadAll(CancellationToken.None), row => row.Item.ItemInfo.GroupId == groupIds[90]);
		}
		Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp-*"));
		using var reused = DiskResultIndex.OpenOrBuild(package, indexPath, policy,
			(_, _) => throw new InvalidOperationException("Index should have been reused."), CancellationToken.None);
		Assert.Equal(256, reused.Totals.Rows);
	}

	[Fact]
	public void CheckedSaveRebindsIndexToTheCommittedArchive() {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "results.zip");
		string indexPath = Path.Combine(directory, "cached.sqlite");
		Guid group = Guid.NewGuid();
		var first = Row("first.mp4", group, 100, image: false, selected: false);
		var second = Row("second.mp4", group, 200, image: false, selected: false);
		WritePackage(package, first, second);
		using (var index = DiskResultIndex.OpenOrBuild(package, indexPath, "test", (rows, _) => rows, CancellationToken.None)) {
			long id = index.ReadAll(CancellationToken.None).First().Id;
			first.Checked = true;
			first.ThumbnailKey = "generated";
			first.ItemInfo.ThumbnailWidth = 120;
			string next = Path.Combine(directory, "next.zip");
			WritePackage(next, first, second);
			File.Move(next, package, overwrite: true);
			index.RebaseSavedPackage(package, new Dictionary<long, DiskResultRowEdit> {
				[id] = new(100, new DiskResultThumbnailEdit("generated", 120))
			},
				new Dictionary<long, bool> { [id] = true });
		}
		using var reopened = DiskResultIndex.OpenOrBuild(package, indexPath, "test",
			(_, _) => throw new InvalidOperationException("The saved archive should reuse the index."), CancellationToken.None);
		Assert.Equal(1, reopened.Totals.CheckedRows);
		Assert.Equal(100, reopened.Totals.CheckedBytes);
		var saved = reopened.ReadAll(CancellationToken.None).First().Item;
		Assert.True(saved.Checked);
		Assert.Equal("generated", saved.ThumbnailKey);
		Assert.Equal(120, saved.ItemInfo.ThumbnailWidth);
	}

	[Fact]
	public void StoredPackageReadsOriginalMetadataForRegroupedRowsAfterReopeningTheCache() {
		Directory.CreateDirectory(directory);
		var package = Path.Combine(directory, "stored.zip");
		var cache = Path.Combine(directory, "cache.sqlite");
		string abandoned = cache + ".tmp-" + Guid.NewGuid().ToString("N") + "-source";
		string unrelated = cache + ".tmp-user-file";
		File.WriteAllText(abandoned, "abandoned");
		File.WriteAllText(unrelated, "keep");
		var sourceGroup = Guid.NewGuid();
		var newGroup = Guid.NewGuid();
		var before = new[] { Row("first.mp4", sourceGroup, 41, false, true), Row("second.mp4", sourceGroup, 56, false, false) };
		before[1].ThumbnailKey = "original-preview";
		before[1].ItemInfo.AiUpscaleReason = "preserved review";
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var stream = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [.. before] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		using (var built = DiskResultIndex.OpenOrBuild(package, cache, "test", (group, _) =>
			group.Select(row => new DuplicateItemVM(row.ItemInfo.CloneForGroup(newGroup)) {
				IndexedResultId = row.IndexedResultId, Checked = row.Checked
			}).ToList(), CancellationToken.None, projectedGroups: true))
			Assert.Equal(1, built.Totals.CheckedRows);
		Assert.False(File.Exists(abandoned));
		Assert.True(File.Exists(unrelated));
		using var cached = DiskResultIndex.OpenOrBuild(package, cache, "test", (_, _) => throw new Exception("unexpected rebuild"),
			CancellationToken.None, projectedGroups: true);
		cached.PrepareQuery(new DiskResultQuery("", FileTypeFilter.All, null, null, false, DiskResultSort.GroupBytes, true),
			new Dictionary<long, bool>(), CancellationToken.None);
		var page = cached.ReadPage(0, CancellationToken.None);
		Assert.All(page.Rows, row => Assert.Equal(newGroup, row.ItemInfo.GroupId));
		Assert.Equal("original-preview", page.Rows[1].ThumbnailKey);
		Assert.Equal("preserved review", cached.ReadAll(CancellationToken.None).Last().Item.ItemInfo.AiUpscaleReason);

		long id = page.Rows[0].IndexedResultId;
		var checks = new Dictionary<long, bool> { [id] = false };
		var edits = new Dictionary<long, DiskResultRowEdit> { [id] = new(41) };
		string next = Path.Combine(directory, "next-stored.zip");
		var previousRevision = ResultPackageRevision.Read(package);
		using var observer = DiskResultIndex.OpenOrBuild(package, cache, "test",
			(_, _) => throw new Exception("A second viewer should reuse the same index."), CancellationToken.None, projectedGroups: true);
		using var map = DiskResultSaveMap.CreateTemporary(directory);
		using (var zip = ZipFile.Open(next, ZipArchiveMode.Create))
		using (var rows = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			MainWindowVM.WriteIndexedRows(rows, cached, edits, checks, pretty: true, map);
		map.Complete();
		previousRevision.CommitReview(next, package, () => cached.RebaseSavedPackage(package, edits, checks, map));
		Assert.True(observer.ReadAll(CancellationToken.None).First().Item.Checked);
		Assert.Equal("original-preview", observer.ReadAll(CancellationToken.None).Last().Item.ThumbnailKey);
		using var saved = DiskResultIndex.OpenOrBuild(package, cache, "test", (_, _) => throw new Exception("Saving rebuilt the result index"),
			CancellationToken.None, projectedGroups: true);
		Assert.Equal(0, saved.Totals.CheckedRows);
		Assert.Equal("preserved review", saved.ReadAll(CancellationToken.None).Last().Item.ItemInfo.AiUpscaleReason);
	}

	[Fact]
	public void LargePreviewDirectoryReopensWithoutExtractingAndPreservesSessionOverrides() {
		Directory.CreateDirectory(directory);
		string file = Path.Combine(directory, "thumbs.idx");
		string cache = Path.Combine(directory, "preview.sqlite");
		string session = Path.Combine(directory, "session.sqlite");
		using (var output = File.Create(file)) {
			var padding = Enumerable.Repeat((byte)' ', 64 * 1024).ToArray();
			for (int i = 0; i < 128; i++) output.Write(padding);
			output.Write("""{"a":{"Item1":12,"Item2":2},"b":{"Item1":14,"Item2":0}}"""u8);
		}
		long size = new FileInfo(file).Length;
		using var budget = new IndexIoBudget(CancellationToken.None);
		using (var first = IndexedThumbnailDirectory.Open(file, cache, session, 42, size, budget, CancellationToken.None)) {
			Assert.True(first.TryGetEntry("a", out long offset, out int length));
			Assert.Equal((12L, 2), (offset, length));
			first.AddSessionEntry("b", 16, 4);
			using var exported = new MemoryStream();
			first.WriteJson(exported, budget);
			exported.Position = 0;
			using var json = JsonDocument.Parse(exported);
			Assert.Equal(4, json.RootElement.GetProperty("b").GetProperty("Item2").GetInt32());
		}
		File.Delete(file);
		using var second = IndexedThumbnailDirectory.Open(file, cache, session, 42, size, budget, CancellationToken.None,
			() => throw new InvalidOperationException("A warm preview index should not extract the source directory."));
		Assert.True(second.TryGetEntry("b", out _, out int originalLength));
		Assert.Equal(0, originalLength);
	}

	[Fact]
	public void StoredPreviewPackCanAppendAndExportAfterOriginalArchiveIsReplaced() {
		Directory.CreateDirectory(directory);
		var packDirectory = Path.Combine(directory, "previews");
		Directory.CreateDirectory(packDirectory);
		File.WriteAllText(Path.Combine(packDirectory, "thumbs.idx"), """{"one":{"Item1":0,"Item2":3}}""");
		string path = Path.Combine(directory, "source.bin");
		File.WriteAllBytes(path, [0, 1, 2, 3, 0]);
		var pack = VDF.GUI.Utils.ThumbPack.Open(packDirectory);
		try {
			pack.UseStoredPack(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), 1, 3);
			File.Move(path, path + ".previous");
			File.WriteAllBytes(path, [7, 7, 7]);
			Assert.Equal((3L, 2), pack.AppendIfMissing("two", stream => stream.Write(new byte[] { 4, 5 })));
			using (var old = pack.OpenKey("one")) Assert.Equal(1, old!.ReadByte());
			using (var added = pack.OpenKey("two")) Assert.Equal(4, added!.ReadByte());
			using var result = new MemoryStream();
			pack.CopyTo(result);
			Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, result.ToArray());
		}
		finally { pack.Dispose(); }
	}

	[Fact]
	public void LargeIndexedExportFlushesBeforeItFinishes() {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "results.zip");
		var rows = Enumerable.Range(0, 4096)
			.Select(i => Row(new string('x', 700) + i + ".mp4", Guid.NewGuid(), i, image: false, selected: false))
			.ToArray();
		WritePackage(package, rows);
		using var index = DiskResultIndex.OpenOrBuild(package, Path.Combine(directory, "cache.sqlite"),
			"test", (items, _) => items, CancellationToken.None);
		using var output = new TrackingResultStream();
		MainWindowVM.WriteIndexedRows(output, index, new Dictionary<long, DiskResultRowEdit>(),
			new Dictionary<long, bool>(), pretty: false);
		Assert.True(output.Writes > 2);
		Assert.InRange(output.LargestWrite, 1, 1052672);
		output.Position = 0;
		using var document = JsonDocument.Parse(output);
		Assert.Equal(rows.Length, document.RootElement.GetProperty("items").GetArrayLength());
	}

	sealed class TrackingResultStream : MemoryStream {
		public int Writes;
		public int LargestWrite;

		public override void Write(ReadOnlySpan<byte> buffer) {
			Writes++;
			LargestWrite = Math.Max(LargestWrite, buffer.Length);
			base.Write(buffer);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void AddedDirectoriesReusePriorIndexAndPreserveSourceRows(bool wildcard) {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "original.scanresults"), cache = package + ".browse.sqlite";
		var keep = Guid.NewGuid();
		var gone = Guid.NewGuid();
		var untouched = Guid.NewGuid();
		string skip = Path.Combine(directory, "排除Test");
		var rules = new DiskResultIndex.DirectoryExtension([Path.Combine(directory, "prior"),
			wildcard ? "排除Te?t" : (OperatingSystem.IsWindows() ? skip.ToUpperInvariant() : skip) + Path.DirectorySeparatorChar,
			Path.Combine(directory, "missing")], "\0True\0\0");
		var rows = new[] {
			Row(Path.Combine(skip, "nested", "a"), keep, 100, true, true),
			Row(Path.Combine(skip + "2", "b"), keep, 20, true, true),
			Row(Path.Combine(directory, "c"), keep, 30, true, false),
			Row(Path.Combine(skip, "d"), gone, 80, true, true),
			Row(Path.Combine(directory, "e"), gone, 10, true, true),
			Row(Path.Combine(directory, "other", "f"), untouched, 4, true, false),
			Row(Path.Combine(directory, "other", "g"), untouched, 5, true, false)
		};
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var output = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			JsonSerializer.Serialize(output, new ScanResultsEnvelope { Items = [.. rows] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		var revision = ResultPackageRevision.Read(package);
		using (var old = DiskResultIndex.OpenOrBuild(package, cache, rules.Key(1), (items, _) => items,
			CancellationToken.None, projectedGroups: true))
			Assert.Equal(7, old.Totals.Rows);
		using var cancel = new CancellationTokenSource();
		var interrupted = rules with { Progress = (stage, count) => {
			if (stage == 4) {
				Assert.Equal(3, count);
				cancel.Cancel();
			}
		} };
		Assert.ThrowsAny<OperationCanceledException>(() => DiskResultIndex.OpenOrBuild(package, cache, rules.Key(3),
			(_, _) => throw new Exception("Unexpected rebuild"), cancel.Token, projectedGroups: true, extension: interrupted));
		using (var previous = DiskResultIndex.OpenExistingForWorker(package, cache, rules.Key(1)))
			Assert.Equal(7, previous.ReadAll(CancellationToken.None).Count());
		using (var fast = DiskResultIndex.OpenOrBuild(package, cache, rules.Key(3),
			(_, _) => throw new Exception("Unexpected rebuild"), CancellationToken.None,
			_ => throw new Exception("Unexpected source scan"), projectedGroups: true, extension: rules)) {
			Assert.True(fast.UsesPackageReferences);
			Assert.Equal(new DiskResultTotals(4, 2, 59, 24, 1, 20), fast.Totals);
			using var refs = fast.Connection.CreateCommand();
			refs.CommandText = "SELECT source_reference_count FROM store_meta";
			Assert.Equal(4L, refs.ExecuteScalar());
		}
		using (var reused = DiskResultIndex.OpenExistingForWorker(package, cache, rules.Key(3))) {
			using var full = DiskResultIndex.OpenOrBuild(package, cache + ".reference", rules.Key(3),
				(items, _) => MainWindowVM.PrepareImportedResultItems(items, VDF.Core.Utils.DeepReviewDisplayIndex.Empty,
					rules.Rules, [], [], true, log: false).Items, CancellationToken.None, projectedGroups: true);
			Assert.Equal(full.Totals, reused.Totals);
			Assert.Equal(full.ReadAll(CancellationToken.None).Select(r => (r.Item.ItemInfo.Path, r.Item.Checked)),
				reused.ReadAll(CancellationToken.None).Select(r => (r.Item.ItemInfo.Path, r.Item.Checked)));
		}
		Assert.Equal(revision, ResultPackageRevision.Read(package));
		int rebuilt = 0;
		using var restored = DiskResultIndex.OpenOrBuild(package, cache, rules.Key(1), (items, _) => {
			rebuilt++; return items;
		}, CancellationToken.None, projectedGroups: true, extension: new(rules.Rules[..1], rules.Suffix));
		Assert.True(rebuilt > 0);
		Assert.Equal(7, restored.Totals.Rows);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void OfflineExclusions_CompactOnlyIgnoredRowsAndOrphanPreviews(bool all) {
		Directory.CreateDirectory(directory);
		string package = Path.Combine(directory, "backup.scanresults");
		string cache = package + ".browse.sqlite";
		string skip = Path.Combine(directory, "ignore");
		var group = Guid.NewGuid();
		var rows = Enumerable.Range(0, 6).Select(i => Row(Path.Combine(i == 1 || i == 4 ? directory : skip, i + ".jpg"),
			group, 20 + i, true, i == 4)).ToArray();
		foreach (var row in rows) row.ThumbnailKey = "shared";
		rows[0].ThumbnailKey = "discard";
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create)) {
			using (var stream = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
				JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [.. rows] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
			using (var pack = zip.CreateEntry("thumbs.pack", CompressionLevel.NoCompression).Open()) pack.Write("oldgood"u8);
			using (var map = zip.CreateEntry("thumbs.idx").Open())
				JsonSerializer.Serialize(map, new Dictionary<string,(long,int)> { ["discard"] = (0,3), ["shared"] = (3,4) },
					GuiJsonFieldsContext.Default.ThumbPackIndex);
			using var note = zip.CreateEntry("note").Open();
			note.Write("keep"u8);
		}
		var policy = new DiskResultIndex.DirectoryExtension([all ? directory : skip], "\0True\0\0");
		using (var old = DiskResultIndex.OpenOrBuild(package, cache, policy.Key(0), (items, _) => items,
			CancellationToken.None, projectedGroups: true)) Assert.Equal(6, old.Totals.Rows);
		Assert.Equal((all ? 6L : 4L, all ? 2 : 1), DiskResultIndex.CompactBackup(package, policy, CancellationToken.None));
		using (var zip = ZipFile.OpenRead(package)) {
			using var scan = zip.GetEntry("scan.json")!.Open();
			Assert.Equal(all ? 0 : 2, ScanResultRowReader.ReadRows(scan).Count());
			using var previews = new StreamReader(zip.GetEntry("thumbs.pack")!.Open());
			Assert.Equal(all ? "" : "good", previews.ReadToEnd());
			using var note = new StreamReader(zip.GetEntry("note")!.Open());
			Assert.Equal("keep", note.ReadToEnd());
		}
		using (var kept = DiskResultIndex.OpenExistingForWorker(package, cache, policy.Key(1))) {
			Assert.Equal(all ? 0 : 2, kept.Totals.Rows);
			Assert.Equal(all ? Array.Empty<string>() : new[] { rows[1].ItemInfo.Path, rows[4].ItemInfo.Path },
				kept.ReadAll(CancellationToken.None).Select(row => row.Item.ItemInfo.Path));
		}
		Assert.Equal((0L,0), DiskResultIndex.CompactBackup(package, policy, CancellationToken.None));
	}

	static void WritePackage(string path, params DuplicateItemVM[] items) {
		using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
		using var output = zip.CreateEntry("scan.json").Open();
		JsonSerializer.Serialize(output, new ScanResultsEnvelope { Items = [.. items] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
	}

	[Theory]
	[InlineData("[{\"x\":\"[}]\"},null]")]
	[InlineData("{\"unknown\":{\"Items\":[false]},\"ITEMS\":[{\"x\":\"[}]\"},null],\"other\":[{}]}")]
	public void ResultReaderStreamsRowsInBothPackageShapes(string json) {
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
		var rows = ScanResultRowReader.ReadRows(stream).Select(row => Encoding.UTF8.GetString(row)).ToArray();
		Assert.Equal(new[] { "{\"x\":\"[}]\"}", "null" }, rows);
	}

	[Fact]
	public void ResultReaderRejectsATruncatedEnvelope() {
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"items\":[{}"));
		Assert.ThrowsAny<JsonException>(() => ScanResultRowReader.ReadRows(stream).ToArray());
	}

	static DuplicateItemVM Row(string path, Guid group, long bytes, bool image, bool selected) =>
		new(new DuplicateItem { Path = path, GroupId = group, SizeLong = bytes, IsImage = image, Similarity = 95 }) { Checked = selected };

	public void Dispose() {
		if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
	}
}
