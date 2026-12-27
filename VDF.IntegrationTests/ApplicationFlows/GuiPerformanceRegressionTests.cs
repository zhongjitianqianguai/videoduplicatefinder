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
using System.Text.Json;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using Rule = VDF.GUI.ViewModels.MainWindowVM.SelectionRule;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class GuiPerformanceRegressionTests : IDisposable {
	readonly string directory = Directory.CreateTempSubdirectory("vdf-gui-performance-").FullName;

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void F06_PageSizedReadsBoundSpeculationAndKeepEveryByte(int order) {
		string source = Path.Combine(directory, "rows");
		var content = new byte[4 * 1024 * 1024];
		new Random(123).NextBytes(content);
		File.WriteAllBytes(source, content);
		using var file = File.OpenRead(source);
		var reader = new DiskResultIndex.StoredPayloadReader(file, 32, content.Length - 64);
		for (int i = 0; i < 32; i++) {
			int group = order switch { 0 => i, 1 => 31 - i, _ => i % 2 == 1 ? 1200 + i : i };
			for (int j = 0; j < 2; j++) {
				int offset = 32 + group * 2050 + j * 1025;
				Assert.Equal(content.AsSpan(offset, 1024).ToArray(), reader.Read(offset, 1024));
			}
		}
		Assert.InRange(reader.BytesRead, 64L * 1024, order == 0 ? 128L * 1024 : 64L * 1024);
		Assert.Throws<InvalidDataException>(() => reader.Read(31, 1));
		Assert.Throws<InvalidDataException>(() => reader.Read(content.Length - 33, 2));
	}

	[Fact]
	public void F07_ThumbnailCopyDebitsOneMeterAndBothScopesCanCancel() {
		using var outerStop = new CancellationTokenSource();
		using var innerStop = new CancellationTokenSource();
		using (var outer = new IndexIoBudget(outerStop.Token)) {
			using (var inner = new IndexIoBudget(innerStop.Token)) {
				Assert.Same(outer, inner.Meter);
				inner.Checkpoint();
				innerStop.Cancel();
				Assert.ThrowsAny<OperationCanceledException>(inner.Checkpoint);
			}
			outer.Checkpoint();
			using var next = new IndexIoBudget(CancellationToken.None);
			Assert.Same(outer, next.Meter);
			outerStop.Cancel();
			Assert.ThrowsAny<OperationCanceledException>(next.Checkpoint);
		}
		using var independent = new IndexIoBudget(CancellationToken.None);
		Assert.Same(independent, independent.Meter);
	}

	static DuplicateItemVM Row(Guid id, string path, long size = 100) =>
		new(new DuplicateItem { GroupId = id, Path = path, SizeLong = size, Similarity = 95, DateCreated = DateTime.UnixEpoch });

	[Theory]
	[InlineData("Oldest", 0)]
	[InlineData("Newest", 0)]
	[InlineData("Smallest", 0)]
	[InlineData("Quality", 1)]
	[InlineData("Identical", 1)]
	public void F08_TiesRespectScopeAndOriginalPeerOrder(string mode, int selected) {
		var group = Guid.NewGuid();
		var a = Row(group, "a");
		var b = Row(group, "b");
		var hidden = Row(group, "hidden");
		hidden.IsVisibleInFilter = false;
		var rows = new[] { a, b, hidden };
		var changes = MainWindowVM.PlanSelection([rows.ToList()], Enum.Parse<Rule>(mode), false, [], [], default);
		Assert.Same(rows[selected], Assert.Single(changes).Item);
		var reversed = MainWindowVM.PlanSelection([rows.ToList()], Enum.Parse<Rule>(mode), false, [b, a], [], default);
		Assert.Same(rows[1 - selected], Assert.Single(reversed).Item);
	}

	[Fact]
	public void PathSearchIncludesEachRetainedGroupOnceWhenPathsRepeat() {
		string package = Path.Combine(directory, "search.zip");
		var a = Guid.NewGuid();
		var b = Guid.NewGuid();
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var output = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			JsonSerializer.Serialize(output, new ScanResultsEnvelope {
				Items = [Row(a, "hit-a"), Row(a, "hit-b"), Row(b, "hit-a"), Row(b, "other")]
			}, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		using var index = DiskResultIndex.OpenOrBuild(package, package + ".sqlite", "policy", (rows, _) => rows, default);
		var query = new DiskResultQuery("hit-?", FileTypeFilter.All, null, null, false, DiskResultSort.Original, false);
		var checks = new Dictionary<long, bool>();
		index.PrepareQuery(query, checks, default);
		var hits = index.ReadPage(0, default);
		Assert.Equal(2, hits.TotalGroups);
		Assert.Equal(4, hits.Rows.Count);
		index.PrepareQuery(query with { PathNeedle = "other" }, checks, default);
		Assert.Equal(1, index.ReadPage(0, default).TotalGroups);
		index.AddPrunedPaths([]);
		index.ApplyPrunedPaths(default, [hits.Rows.Single(r => r.ItemInfo.GroupId == b && r.ItemInfo.Path == "hit-a").IndexedResultId]);
		index.PrepareQuery(query, checks, default);
		var remaining = index.ReadPage(0, default);
		Assert.Equal(1, remaining.TotalGroups);
		Assert.All(remaining.Rows, row => Assert.Equal(a, row.ItemInfo.GroupId));
	}

	[Fact]
	public void F08_IndexedChecksSurvivePageChangesAndUndoWithoutPinningViewModels() {
		string package = Path.Combine(directory, "scan.zip");
		var rows = new List<DuplicateItemVM>();
		for (int i = 0; i < 128; i++) {
			var id = Guid.NewGuid();
			rows.Add(Row(id, $"keep-{i}", 10));
			rows.Add(Row(id, $"other-{i}", 20));
		}
		rows[1].ItemInfo.Path = rows[2].ItemInfo.Path;
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var output = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			JsonSerializer.Serialize(output, new ScanResultsEnvelope { Items = rows }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		using var index = DiskResultIndex.OpenOrBuild(package, package + ".sqlite", "policy", (group, _) => group,
			default, projectedGroups: true);
		var query = new DiskResultQuery("", FileTypeFilter.All, null, null, false, DiskResultSort.Original, false);
		Dictionary<long, DiskResultRowEdit> edits = new();
		Dictionary<long, bool> checks = new();
		index.PrepareQuery(query, checks, default);
		var page = index.ReadPage(0, default);
		Assert.Equal(64, page.Rows.Count);
		List<MainWindowVM.SelectionChange> Plan(Rule rule, IReadOnlyList<DuplicateItemVM>? selection = null,
			CleanupDryRunReport? report = null) => MainWindowVM.PlanSelection(
				MainWindowVM.SelectionGroups(index, query, edits, checks, default), rule, true,
				selection ?? [], [], default, report);
		var auto = Plan(Rule.Smallest);
		Assert.Equal(127, auto.Count);
		Assert.All(auto, change => {
			Assert.Null(change.Item);
			change.Apply(checks, edits, false);
		});
		Assert.False(checks.ContainsKey(page.Rows[1].IndexedResultId));
		var end = index.ReadPage(3, default);
		Assert.True(checks[end.Rows[^1].IndexedResultId]);
		var report = new CleanupDryRunReport();
		Assert.Empty(Plan(Rule.Preview, report: report));
		Assert.Equal(127, report.Groups.Count);
		Assert.Equal(127 * 20, report.EstimatedTotalSavingsBytes);
		Assert.All(report.Groups, group => { Assert.Single(group.KeepItems); Assert.Single(group.RemoveItems); });
		Assert.Equal(127, Plan(Rule.Clear).Count);
		var highlighted = Plan(Rule.Invert, [page.Rows[0], page.Rows[2]]);
		Assert.Equal(2, highlighted.Count);
		var inverse = Plan(Rule.Invert);
		Assert.Equal(256, inverse.Count);
		foreach (var change in inverse) change.Apply(checks, edits, false);
		Assert.Equal(129, checks.Count);
		foreach (var change in inverse) change.Apply(checks, edits, true);
		Assert.Equal(127, checks.Count);
		foreach (var change in auto) change.Apply(checks, edits, true);
		Assert.Empty(checks);
		Assert.Empty(edits);
		query = query with { PathNeedle = "other-123" };
		Assert.Equal(2, Plan(Rule.Invert).Count);
		index.AddPrunedPaths([]);
		index.ApplyPrunedPaths(default, [page.Rows[1].IndexedResultId]);
		Assert.Equal(255, index.Totals.Rows);
		Assert.Equal(128, index.Totals.Groups);
		Assert.Single(index.ReadSelectionGroups(default).First());
		Assert.Single(index.ReadAll(default), entry => entry.Item.ItemInfo.Path == rows[2].ItemInfo.Path);
	}

	[Fact]
	public void F08_ManualRowAndAutomaticMissingPathPruningRemainDistinctAcrossWorkerBoundary() {
		var first = Guid.NewGuid();
		var second = Guid.NewGuid();
		var third = Guid.NewGuid();
		string package = Path.Combine(directory, "prune.zip"), cache = package + ".sqlite";
		var rows = new List<DuplicateItemVM> { Row(first, "a"), Row(first, "b"), Row(second, "b"),
			Row(second, "c"), Row(third, "d"), Row(third, "e") };
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		using (var output = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			JsonSerializer.Serialize(output, new ScanResultsEnvelope { Items = rows }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		using var gui = DiskResultIndex.OpenOrBuild(package, cache, "policy", (group, _) => group, default, projectedGroups: true);
		var query = new DiskResultQuery("", FileTypeFilter.All, null, null, false, DiskResultSort.Original, false);
		long removed = gui.ReadAll(default).Single(row => row.Item.ItemInfo.GroupId == first && row.Item.ItemInfo.Path == "b").Id;
		var request = WorkerProtocol.DeserializeRequest(WorkerProtocol.SerializeRequest(new WorkerRequest {
			Mode = "query", Query = query, MissingPaths = ["d"], RemovedRows = [removed]
		}));
		using var worker = DiskResultIndex.OpenExistingForWorker(package, cache, "policy");
		worker.AddPrunedPaths(request.MissingPaths!);
		worker.ApplyPrunedPaths(default, request.RemovedRows);
		string rank = Path.Combine(directory, "pruned.sqlite");
		worker.ExportQueryOrder(query, new Dictionary<long, bool>(), rank, default);
		gui.UseQueryOrder(query, rank, default);
		Assert.Equal(3, gui.Totals.Rows);
		Assert.Equal(2, gui.Totals.Groups);
		Assert.Equal(new[] { "a", "b", "c" }, gui.ReadPage(0, default).Rows.Select(row => row.ItemInfo.Path));
		Assert.Equal(new[] { "a", "b", "c" }, gui.ReadSelectionGroups(default).SelectMany(group => group).Select(row => row.ItemInfo.Path));
		Assert.Equal(new[] { "a", "b", "c" }, gui.ReadAll(default).Select(row => row.Item.ItemInfo.Path));
	}

	[Fact]
	public void F08_OverlappingKeepersAndNoIdenticalMatchesUseOnePass() {
		int visited = 0;
		IEnumerable<List<DuplicateItemVM>> Groups() {
			for (int i = 0; i < 40001; i++) {
				visited++;
				var id = Guid.NewGuid();
				yield return [Row(id, $"a-{i}"), Row(id, $"b-{i}", 200)];
			}
		}
		Assert.Empty(MainWindowVM.PlanSelection(Groups(), Rule.Identical, false, [], [], default));
		Assert.Equal(40001, visited);
		var first = Guid.NewGuid();
		var second = Guid.NewGuid();
		var a = Row(first, "A", 10);
		var b = Row(first, "B", 20);
		var b2 = Row(second, "B", 20);
		var c = Row(second, "C", 30);
		var result = MainWindowVM.PlanSelection([[a, b], [b2, c]], Rule.Smallest, false, [], [], default);
		Assert.Same(c, Assert.Single(result).Item);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	public void F08_CustomRulesMatchCrossGroupAndOverlappingPathReference(int rule) {
		var groups = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
		var rows = Enumerable.Range(0, 28).Select(i => Row(groups[i % 7], $"path-{i % 11}", 100 + i % 2)).ToArray();
		for (int i = 0; i < rows.Length; i++) {
			rows[i].ItemInfo.DateCreated = DateTime.UnixEpoch.AddDays(i % 3);
			rows[i].IsVisibleInFilter = i % 5 != 0;
		}
		var eligible = rows.Where(row => row.IsVisibleInFilter).ToList();
		var expected = new Dictionary<DuplicateItemVM, bool>();
		foreach (var first in eligible.DistinctBy(row => row.ItemInfo.GroupId)) {
			var matches = eligible.Where(row => row.ItemInfo.Path == first.ItemInfo.Path || (rule switch {
				1 => row.EqualsFull(first),
				2 => row.EqualsButSize(first),
				3 => !row.EqualsFull(first) || !row.EqualsButSize(first),
				_ => row.ItemInfo.GroupId == first.ItemInfo.GroupId
			})).OrderBy(row => row.ItemInfo.DateCreated).ToArray();
			for (int i = 0; i < matches.Length; i++) expected[matches[i]] = i != 0;
		}
		MainWindowVM.ApplyCustomSelection(rows, new CustomSelectionData { IdenticalSelection = rule, DateTimeSelection = 1 });
		Assert.Equal(rows.Select(row => expected.GetValueOrDefault(row)), rows.Select(row => row.Checked));
	}

	[Fact]
	public void F17_MissingChecksDeduplicateAndDoNotTreatUncertaintyAsDeletion() {
		var missing = Path.Combine(directory, "missing");
		var unknown = Path.Combine(directory, "unavailable");
		var existing = Path.Combine(directory, "existing");
		int probes = 0;
		var confirmed = MainWindowVM.ConfirmMissing([missing, unknown, existing, missing], default, _ => true, path => {
			Interlocked.Increment(ref probes);
			return path == unknown ? null : path == existing;
		});
		Assert.Equal(missing, Assert.Single(confirmed));
		Assert.Equal(3, probes);
		Assert.Empty(MainWindowVM.ConfirmMissing([missing], default, _ => false, _ => throw new Exception("Offline")));
		Assert.ThrowsAny<OperationCanceledException>(() => MainWindowVM.ConfirmMissing([missing], new CancellationToken(true)));
	}

	[Fact]
	public void F17_OnlySuccessfulPathsAndUnrelatedSingletonsDisappear() {
		var one = Guid.NewGuid();
		var two = Guid.NewGuid();
		var three = Guid.NewGuid();
		var failed = Row(one, "failed");
		var kept = Row(two, "kept");
		var other = Row(two, "other");
		var rows = new[] { Row(one, "gone"), failed, kept, Row(two, "gone"), other, Row(three, "singleton") };
		var retained = MainWindowVM.RemainingAfterDeletion(rows, new HashSet<string> { "gone" },
			new HashSet<string> { "failed" }, false);
		Assert.Equal(new[] { failed, kept, other }, retained);
	}

	public void Dispose() {
		Directory.Delete(directory, recursive: true);
	}
}
