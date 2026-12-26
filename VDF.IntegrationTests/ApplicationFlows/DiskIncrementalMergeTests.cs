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
			Assert.Equal(new[] { bridge, shared1 }.Order(), index.FindIncrementalReviewGroups(["outside"], [
				new PathPair("pivot", "other1"), new PathPair("other1", "other2"), new PathPair("pruned", "stale")], CancellationToken.None).Order());
			Assert.Contains(gone, plan.ChangedGroups);
			Assert.Contains(singleton, plan.ChangedGroups);
			Assert.DoesNotContain(unrelated, plan.ChangedGroups);
		}
		finally { Directory.Delete(directory, recursive: true); }
	}
}
