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
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class DiskIncrementalMergeTests {
	[Theory]
	[InlineData(CompressionLevel.NoCompression)]
	[InlineData(CompressionLevel.Fastest)]
	public void IncrementalStagePreservesMixedPayloadLengthsAndCancelsBeforePublication(CompressionLevel compression) {
		string directory = Path.Combine(Path.GetTempPath(), "vdf-stage-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try {
			string package = Path.Combine(directory, "results.scanresults"), database = Path.Combine(directory, "browse.sqlite");
			string output = package + ".next", index = database + ".next";
			var group = Guid.NewGuid();
			var keys = new[] { new string('a', 4096), "b", new string('c', 75000), "d" };
			var source = keys.Select((key, i) => new DuplicateItemVM(new DuplicateItem {
				Path = $"{i}.mp4", GroupId = group, SizeLong = i + 2, Similarity = 95
			}) { ThumbnailKey = key, Checked = i == 1 }).ToList();
			using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
			using (var stream = zip.CreateEntry("scan.json", compression).Open())
				JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [.. source] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
			var revision = ResultPackageRevision.Read(package);
			using var old = DiskResultIndex.OpenOrBuild(package, database, "source", (rows, _) => rows, CancellationToken.None);
			Assert.Equal(compression == CompressionLevel.NoCompression, old.UsesPackageReferences);
			Assert.Equal(source.Select(r => r.ItemInfo.Path), old.ReadDistinctDeltaPaths(default));
			using var cancel = new CancellationTokenSource();
			var phases = new List<DiskResultIndex.DeltaStage>();
			Assert.ThrowsAny<OperationCanceledException>(() =>
				old.StageDelta(package, output, index, "next", new HashSet<Guid>(), _ => [], [], null, cancel.Token,
					(stage, rows) => {
						phases.Add(stage);
						if (stage != DiskResultIndex.DeltaStage.Index) return;
						Assert.Equal(4L, rows);
						cancel.Cancel();
					}));
			Assert.Equal(Enum.GetValues<DiskResultIndex.DeltaStage>(), phases);
			Assert.False(File.Exists(output));
			Assert.False(File.Exists(index));
			Assert.Equal(revision, ResultPackageRevision.Read(package));
			old.StageDelta(package, output, index, "next", new HashSet<Guid>(), _ => [], [], null, default);
			using var saved = DiskResultIndex.OpenExistingForWorker(output, index, "next");
			Assert.Equal(old.Totals, saved.Totals);
			Assert.Equal(keys, saved.ReadAll(default).Select(r => r.Item.ThumbnailKey));
			using var archive = ZipFile.OpenRead(output);
			using var input = archive.GetEntry("scan.json")!.Open();
			var payload = JsonSerializer.Deserialize(input, GuiJsonFieldsContext.Default.ScanResultsEnvelope)!;
			Assert.Equal(keys, payload.Items.Select(row => row.ThumbnailKey));
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void SparseOverlapMatchesCuratedMergeWithPrunedRows(bool externalPruning) {
		string directory = Path.Combine(Path.GetTempPath(), "vdf-delta-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try {
			string package = Path.Combine(directory, "results.scanresults"), database = Path.Combine(directory, "browse.sqlite");
			Guid extend = Guid.NewGuid(), bridge = Guid.NewGuid(), gone = Guid.NewGuid(), unrelated = Guid.NewGuid();
			Guid shared1 = Guid.NewGuid(), shared2 = Guid.NewGuid(), singleton = Guid.NewGuid();
			DuplicateItem Row(Guid gid, string path, long size = 1) => new() { Path = path, GroupId = gid, SizeLong = size, Similarity = 95 };
			DuplicateItem[] source = [
				Row(extend, "ä"), Row(bridge, "ä"), Row(extend, "Ä"), Row(extend, "stale"), Row(extend, "pruned"),
				Row(bridge, "outside"), Row(gone, "missing"), Row(gone, "alone"), Row(unrelated, "one"), Row(unrelated, "two"),
				Row(shared1, "pivot"), Row(shared1, "other1"), Row(shared2, "pivot"), Row(shared2, "other2"), Row(singleton, "solo")];
			using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
			using (var output = zip.CreateEntry("scan.json").Open())
				JsonSerializer.Serialize(output, new ScanResultsEnvelope { Items = [.. source.Select(i => new DuplicateItemVM(i) { Checked = i.Path == "outside" })] },
					GuiJsonFieldsContext.Default.ScanResultsEnvelope);
			using var index = DiskResultIndex.OpenOrBuild(package, database, "delta-test", (items, _) => items, CancellationToken.None);
			using var worker = DiskResultIndex.OpenExistingForWorker(package, database, "delta-test");
			var pruning = externalPruning ? worker : index;
			pruning.AddPrunedPaths(["pruned"]);
			pruning.ApplyPrunedPaths(CancellationToken.None);
			if (externalPruning) {
				var query = new DiskResultQuery("", FileTypeFilter.All, null, null, false, DiskResultSort.Size, true);
				string rank = Path.Combine(directory, "rank.sqlite");
				worker.ExportQueryOrder(query, new Dictionary<long, bool>(), rank, CancellationToken.None);
				index.UseQueryOrder(query, rank, CancellationToken.None);
			}

			var baseline = index.ReadAll(CancellationToken.None).Select(r => r.Item.ItemInfo).ToList();
			Guid fresh = Guid.NewGuid(), subset = Guid.NewGuid(), split = Guid.NewGuid();
			DuplicateItem[] candidates = [Row(fresh, "Ä"), Row(fresh, "fresh"), Row(fresh, "fresh", 20), Row(fresh, "second"),
				Row(subset, "Ä"), Row(subset, "fresh"), Row(split, "pivot"), Row(split, "new")];
			string[] changed = ["fresh", "second", "stale", "missing", "new"];
			var reference = IncrementalResultMerger.Merge(baseline, candidates, changed);
			var plan = index.PlanIncrementalMerge(candidates, changed, CancellationToken.None);
			using (var openRowStream = index.ReadAll(CancellationToken.None).GetEnumerator()) {
				Assert.True(openRowStream.MoveNext());
				Assert.Null(index.ReadPriorPreview("pruned"));
				Assert.True(index.ReadPriorPreview("outside")!.Checked);
			}
			Assert.Equal(reference.AddedRows, plan.AddedRows);
			Assert.Equal(reference.RemovedRows, plan.RemovedRows);
			Assert.Equal(reference.NewGroups, plan.NewGroupIds.Count);
			var actual = index.ReadIncrementalGroups(plan, CancellationToken.None).SelectMany(g => g).ToList();
			Assert.Equal(reference.Items.Count, actual.Count);
			Assert.Equal(reference.AddedRows, actual.Count(r => r.Id == 0));
			Assert.True(actual.Single(r => r.Item.ItemInfo.Path == "outside").Item.Checked);
			var old = source.Select(i => i.GroupId).ToHashSet();
			string[] Snapshot(IEnumerable<DuplicateItem> items) => items.GroupBy(i => i.GroupId)
				.Select(g => (old.Contains(g.Key) ? g.Key.ToString() : "new") + "|" + string.Join(",", g.Select(i => $"{i.Path}:{i.SizeLong}")))
				.Order(StringComparer.Ordinal).ToArray();
			Assert.Equal(Snapshot(reference.Items), Snapshot(actual.Select(r => r.Item.ItemInfo)));
			PathPair[] reviews = [new("one", "two"), new("pivot", "other1"), new("missing", "alone"),
				new("Ä", "ä"), new("pruned", "stale"), new("one", "missing"), new("one", "one")];
			var reviewOnly = index.FindIncrementalReviewGroups([], reviews, default);
			Assert.Contains(unrelated, reviewOnly);
			Assert.Contains(gone, reviewOnly);
			var combined = index.PlanIncrementalMerge(candidates, changed, default, reviews);
			Assert.True(reviewOnly.SetEquals(combined.ReviewGroups));
			Assert.DoesNotContain(unrelated, combined.ChangedGroups);
			Assert.Equal(plan.AddedRows, combined.AddedRows);
			Assert.Equal(plan.RemovedRows, combined.RemovedRows);
			Assert.Equal(plan.NewGroupIds.Count, combined.NewGroupIds.Count);
			Assert.Equal(Snapshot(reference.Items), Snapshot(index.ReadIncrementalGroups(combined, default)
				.SelectMany(g => g).Select(r => r.Item.ItemInfo)));
			Assert.Throws<OperationCanceledException>(() =>
				index.PlanIncrementalMerge(candidates, changed, new CancellationToken(true), reviews));
			Assert.True(reviewOnly.SetEquals(index.FindIncrementalReviewGroups([], reviews, default)));
			Assert.Equal(new[] { bridge, shared1 }.Order(), index.FindIncrementalReviewGroups(["outside"], [
				new PathPair("pivot", "other1"), new PathPair("other1", "other2"), new PathPair("pruned", "stale")], CancellationToken.None).Order());
			Assert.Contains(gone, plan.ChangedGroups);
			Assert.Contains(singleton, plan.ChangedGroups);
			Assert.DoesNotContain(unrelated, plan.ChangedGroups);
		}
		finally { Directory.Delete(directory, recursive: true); }
	}
}
