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
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class SelectionSafetyTests {
	static DuplicateItemVM Row(Guid group, string path, bool selected = false) =>
		new(new DuplicateItem { GroupId = group, Path = path, SizeLong = 100, Similarity = 95 }) { Checked = selected };

	[Fact]
	public async Task F17_LoggingFailureDoesNotHideSaveFailureOrStopPublication() {
		int logged = 0;
		var warnings = new List<string>();
		await MainWindowVM.SaveAfterDeletionAsync(() => throw new IOException("storage full"),
			message => { warnings.Add(message); return Task.CompletedTask; },
			_ => { logged++; throw new UnauthorizedAccessException("log locked"); });
		Assert.Equal(1, logged);
		Assert.Equal("storage full", Assert.Single(warnings));
		await MainWindowVM.SaveAfterDeletionAsync(() => { },
			message => { warnings.Add(message); return Task.CompletedTask; });
		Assert.Single(warnings);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void F08_PreviewCountsOnePhysicalPathAndShowsEveryAffectedRow(bool scoped) {
		var before = Guid.NewGuid();
		var middle = Guid.NewGuid();
		var last = Guid.NewGuid();
		var untouched = Guid.NewGuid();
		var selected = Row(middle, "shared", true);
		var second = Row(last, "shared", true);
		var hidden = Row(before, "shared");
		hidden.IsVisibleInFilter = false;
		var excluded = Row(untouched, "not-in-scope", true);
		excluded.IsVisibleInFilter = scoped;
		var rows = new List<List<DuplicateItemVM>> {
			new() { hidden, Row(before, "a") },
			new() { selected, Row(middle, "b") },
			new() { second, Row(last, "c") },
			new() { excluded, Row(untouched, "d") }
		};
		var report = new CleanupDryRunReport();
		Assert.Empty(MainWindowVM.PlanSelection(rows, MainWindowVM.SelectionRule.Preview, false,
			scoped ? [selected, second] : [], [], default, report));
		Assert.Equal(100, report.EstimatedTotalSavingsBytes);
		Assert.Equal(100, report.Groups.Sum(group => group.EstimatedSavingsBytes));
		Assert.Equal(new[] { before, middle, last }, report.Groups.Select(group => group.GroupId));
		Assert.All(report.Groups, group => {
			Assert.Equal("shared", Assert.Single(group.RemoveItems).Path);
			Assert.NotEqual("shared", Assert.Single(group.KeepItems).Path);
		});
		Assert.False(hidden.Checked);
		Assert.True(excluded.Checked);
		Assert.True(selected.Checked);
		Assert.True(second.Checked);
	}

	[Fact]
	public void F08_MissingThenManualRemovalRetainsLastRowAndDropsUndoForPrunedRowsAcrossSave() {
		var folder = Directory.CreateTempSubdirectory("vdf-selection-rank-");
		try {
			Guid first = Guid.NewGuid(), second = Guid.NewGuid();
			var rows = new List<DuplicateItemVM> {
				Row(first, "manual"), Row(first, "survivor"), Row(first, "missing"),
				Row(second, "orphan"), Row(second, "missing")
			};
			string package = Path.Combine(folder.FullName, "review.zip");
			string cache = package + ".sqlite";
			using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
			using (var output = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
				JsonSerializer.Serialize(output, new ScanResultsEnvelope { Items = rows }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);

			using var gui = DiskResultIndex.OpenOrBuild(package, cache, "test", (group, _) => group, default, projectedGroups: true);
			var ids = gui.ReadAll(default).Select(row => row.Id).ToArray();
			string rank = Path.Combine(folder.FullName, "rank.sqlite");
			var query = new DiskResultQuery("", FileTypeFilter.All, null, null, false, DiskResultSort.Original, false);
			using (var worker = DiskResultIndex.OpenExistingForWorker(package, cache, "test")) {
				worker.AddPrunedPaths(["missing"]);
				worker.ApplyPrunedPaths(default, [ids[0]]);
				Assert.True(worker.ReadPrunedIds(default).SetEquals([ids[0], ids[2], ids[3], ids[4]]));
				worker.ExportQueryOrder(query, new Dictionary<long, bool>(), rank, default);
			}
			gui.UseQueryOrder(query, rank, default);
			Assert.Equal("survivor", Assert.Single(gui.ReadPage(0, default).Rows).ItemInfo.Path);
			Assert.Equal(1, gui.Totals.Rows);
			Assert.Equal(1, gui.Totals.Groups);
			var removed = gui.ReadPrunedIds(default);
			Assert.True(removed.SetEquals([ids[0], ids[2], ids[3], ids[4]]));
			// The orphan was toggled twice and has no live edit. Undo must still
			// drop both gestures without discarding another row from a mixed step.
			var history = new List<List<MainWindowVM.SelectionChange>> {
				new() { new(null, ids[3], 100, false, false) },
				new() { new(null, ids[3], 100, false, true), new(null, ids[1], 100, false, true) }
			};
			MainWindowVM.PruneSelectionHistory(history, removed);
			Assert.Equal(ids[1], Assert.Single(Assert.Single(history)).Id);

			string staged = Path.Combine(folder.FullName, "saved.zip");
			var original = ResultPackageRevision.Read(package);
			using var map = DiskResultSaveMap.CreateTemporary(folder.FullName);
			var edits = new Dictionary<long, DiskResultRowEdit>();
			var checks = new Dictionary<long, bool>();
			using (var zip = ZipFile.Open(staged, ZipArchiveMode.Create))
			using (var data = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
				MainWindowVM.WriteIndexedRows(data, gui, edits, checks, false, map);
			map.Complete();
			original.CommitReview(staged, package, () => gui.RebaseSavedPackage(package, edits, checks, map));
			using var saved = DiskResultIndex.OpenOrBuild(package, cache, "test",
				(_, _) => throw new InvalidOperationException("The saved cache must be reusable."), default, projectedGroups: true);
			Assert.Equal("survivor", Assert.Single(saved.ReadAll(default)).Item.ItemInfo.Path);
		}
		finally { folder.Delete(recursive: true); }
	}
}
