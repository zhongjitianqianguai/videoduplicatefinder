// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.IO.Compression;
using System.Text.Json;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class IncrementalPublicationTests : IDisposable {
	readonly string directory = Directory.CreateTempSubdirectory("vdf-publication-").FullName;
	readonly Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
	string Package => Path.Combine(directory, "backup.scanresults");
	string Cache => Package + ".browse.sqlite";

	static DuplicateItemVM Row(Guid group, string path, bool check = false) =>
		new(new DuplicateItem { GroupId = group, Path = path, Similarity = 98, SizeLong = 12, IsImage = true }) { Checked = check };

	void Create() {
		using var zip = ZipFile.Open(Package, ZipArchiveMode.Create);
		using var stream = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open();
		JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [
			Row(a, "A"), Row(a, "B"), Row(b, "C"), Row(b, "D", true), Row(c, "E"), Row(c, "F")
		] }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
	}

	static string[] Read(DiskResultIndex index) => index.ReadSelectionGroups(default)
		.SelectMany(group => group.Select(row => row.ItemInfo.Path + (row.Checked ? "*" : ""))).ToArray();

	[Fact]
	public void PublishDoesNotReplaceBaseOrLosePartialEditsAndFullSaveDetachesChain() {
		Create();
		var original = File.ReadAllBytes(Package);
		var revision = ResultPackageRevision.Read(Package);
		using var index = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => rows, default, projectedGroups: true);
		var first = index.ReadSelectionGroups(default).First()[0];
		index.AddPrunedPaths([]);
		index.ApplyPrunedPaths(default, [first.IndexedResultId]);
		var affected = new HashSet<Guid>();
		index.IncludeProjectedGroups(Package, affected, default);
		Assert.True(affected.SetEquals([a]));
		using var stage = IncrementalStageFiles.Create(Package, default);
		DiskResultIndex.WriteGroupPatch(stage.PackagePath, [(a, index.ReadRetainedGroup(a, default)),
			(b, new[] { Row(b, "C*"), Row(b, "D", true) })], null, default);
		Assert.Throws<OperationCanceledException>(() =>
			index.CommitGroupPatch(Package, revision, stage.PackagePath, "p", _ => throw new OperationCanceledException(), default));
		Assert.Equal(revision, ResultPackageRevision.Read(Package));
		index.CommitGroupPatch(Package, revision, stage.PackagePath, "p", commit => commit(), default);
		Assert.Throws<IOException>(() => index.CommitGroupPatch(Package, revision, stage.PackagePath, "p", commit => commit(), default));
		Assert.Equal(original, File.ReadAllBytes(Package));
		var updated = ResultPackageRevision.Read(Package);
		Assert.NotEqual(0, updated.Generation);
		using var live = DiskResultIndex.OpenExistingForWorker(Package, Cache, "p", readOnly: false);
		Assert.Equal(["B","C*","D*","E","F"], Read(live));
		using var cold = DiskResultIndex.OpenOrBuild(Package, Cache + ".cold", "p", (rows, _) => rows, default, projectedGroups: true);
		Assert.Equal(Read(live), Read(cold));
		var full = Path.Combine(directory, "full.zip");
		using (var log = ResultDeltaLog.Open(Package))
			ResultDeltaReplay.Materialize(Package, log, full, default);
		updated.CommitReview(full, Package);
		Assert.Equal(0, ResultPackageRevision.Read(Package).Generation);
		using var reloaded = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => rows, default);
		Assert.Equal(Read(cold), Read(reloaded));
	}

	[Fact]
	public void MaterializedJournalReusesVerifiedRowsAndCancellationLeavesOldCacheIntact() {
		Create();
		var added = Guid.NewGuid();
		string[] expected;
		using (var index = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => rows, default, projectedGroups: true)) {
			using var stage = IncrementalStageFiles.Create(Package, default);
			DiskResultIndex.WriteGroupPatch(stage.PackagePath, [(a, Array.Empty<DuplicateItemVM>()),
				(null, new[] { Row(added, "added"), Row(added, "selected", true) })], null, default);
			index.CommitGroupPatch(Package, ResultPackageRevision.Read(Package), stage.PackagePath, "p", publish => publish(), default);
		}
		using (var old = DiskResultIndex.OpenExistingForWorker(Package, Cache, "p")) expected = Read(old);
		var full = Path.Combine(directory, "full.zip");
		using (var log = ResultDeltaLog.Open(Package))
			ResultDeltaReplay.Materialize(Package, log, full, default);
		ResultPackageRevision.Read(Package).CommitReview(full, Package);
		using var stop = new CancellationTokenSource();
		Assert.ThrowsAny<OperationCanceledException>(() => DiskResultIndex.OpenOrBuild(Package, Cache, "p",
			(_, _) => throw new InvalidOperationException(), stop.Token, _ => stop.Cancel(), projectedGroups: true));
		using (var restored = DiskResultIndex.OpenOrBuild(Package, Cache, "p",
			(_, _) => throw new InvalidOperationException("Unnecessary rebuild"), default, projectedGroups: true))
			Assert.Equal(expected, Read(restored));
		using var hot = DiskResultIndex.OpenExistingForWorker(Package, Cache, "p");
		Assert.Equal(expected, Read(hot));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void MaterializedIndexRejectsDifferentPolicyOrSameSizeChangedRow(bool changePolicy) {
		Create();
		using (var index = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => rows, default, projectedGroups: true)) {
			using var stage = IncrementalStageFiles.Create(Package, default);
			DiskResultIndex.WriteGroupPatch(stage.PackagePath, [(a, Array.Empty<DuplicateItemVM>())], null, default);
			index.CommitGroupPatch(Package, ResultPackageRevision.Read(Package), stage.PackagePath, "p", publish => publish(), default);
		}
		var full = Path.Combine(directory, "full.zip");
		using (var log = ResultDeltaLog.Open(Package))
			ResultDeltaReplay.Materialize(Package, log, full, default);
		if (!changePolicy) {
			using var archive = ZipFile.Open(full, ZipArchiveMode.Update);
			var scan = archive.GetEntry("scan.json")!;
			string original;
			using (var input = new StreamReader(scan.Open())) original = input.ReadToEnd();
			string altered = original.Replace("\"Path\":\"C\"", "\"Path\":\"X\"");
			Assert.NotEqual(original, altered);
			scan.Delete();
			using var output = archive.CreateEntry("scan.json", CompressionLevel.NoCompression).Open();
			output.Write(System.Text.Encoding.UTF8.GetBytes(altered));
		}
		ResultPackageRevision.Read(Package).CommitReview(full, Package);
		int built = 0;
		using var reloaded = DiskResultIndex.OpenOrBuild(Package, Cache, changePolicy ? "new" : "p",
			(rows, _) => { built++; return rows; }, default, projectedGroups: true);
		Assert.True(built > 0);
		Assert.Equal([changePolicy ? "C" : "X", "D*", "E", "F"], Read(reloaded));
	}

	[Fact]
	public void CombinedLookupPublishes107GroupsAndReplaysIdenticalSelectionsWithoutRewritingBase() {
		var kept = new[] { Row(a, "keep-first", true), Row(a, "keep-second") };
		var removed = Enumerable.Range(0, 84).SelectMany(i => {
			var id = Guid.NewGuid();
			return new[] { Row(id, $"drop-{i}"), Row(id, $"partner-{i}") };
		}).ToArray();
		using (var zip = ZipFile.Open(Package, ZipArchiveMode.Create))
		using (var stream = zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open())
			JsonSerializer.Serialize(stream, new ScanResultsEnvelope { Items = [.. kept, .. removed] },
				GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		var baseline = File.ReadAllBytes(Package);
		var fresh = Enumerable.Range(0, 23).SelectMany(i => {
			var id = Guid.NewGuid();
			return Enumerable.Range(0, i == 0 ? 4 : i == 1 ? 3 : 2)
				.Select(j => Row(id, $"fresh-{i}-{j}").ItemInfo);
		}).ToList();
		var changed = fresh.Select(x => x.Path).Concat(removed.Select(x => x.ItemInfo.Path)).ToArray();
		using var index = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => rows, default, projectedGroups: true);
		var plan = index.PlanIncrementalMerge(fresh, changed, default, [new PathPair("drop-0", "partner-0")]);
		Assert.Equal(49, plan.AddedRows);
		Assert.Equal(168, plan.RemovedRows);
		Assert.Equal(107, plan.ChangedGroups.Count);
		Assert.Equal(23, plan.NewGroupIds.Count);
		Assert.Equal(removed[0].ItemInfo.GroupId, Assert.Single(plan.ReviewGroups));
		using var stage = IncrementalStageFiles.Create(Package, default);
		var groups = plan.ChangedGroups.Except(plan.NewGroupIds).Concat(plan.NewGroupIds);
		DiskResultIndex.WriteGroupPatch(stage.PackagePath, groups.Select(id =>
			(plan.NewGroupIds.Contains(id) ? (Guid?)null : id, index.ReadIncrementalGroup(plan, id, default)
				.Select(entry => entry.Item))), null, default);
		index.CommitGroupPatch(Package, ResultPackageRevision.Read(Package), stage.PackagePath, "p", publish => publish(), default);
		Assert.Equal(baseline, File.ReadAllBytes(Package));
		using var hot = DiskResultIndex.OpenExistingForWorker(Package, Cache, "p");
		using var cold = DiskResultIndex.OpenOrBuild(Package, Cache + ".rebuilt", "p", (rows, _) => rows, default);
		Assert.Equal(51, hot.Totals.Rows);
		Assert.Equal(24, hot.Totals.Groups);
		Assert.Equal(Read(hot), Read(cold));
		Assert.Equal(new[] { "keep-first*", "keep-second" }.Concat(fresh.Select(x => x.Path)).Order(), Read(cold).Order());
	}

	[Fact]
	public void SubgroupProjectionAndFullyExcludedGroupsSurviveLossOfIndex() {
		Create();
		var replacement = Guid.NewGuid();
		using var index = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => {
			if (rows[0].ItemInfo.GroupId == a) return [];
			if (rows[0].ItemInfo.GroupId == b) foreach (var row in rows) row.ItemInfo.GroupId = replacement;
			return rows;
		}, default, projectedGroups: true);
		var changed = new HashSet<Guid>();
		index.IncludeProjectedGroups(Package, changed, default);
		Assert.True(changed.SetEquals([a,b,replacement]));
		using var stage = IncrementalStageFiles.Create(Package, default);
		DiskResultIndex.WriteGroupPatch(stage.PackagePath, changed.Select(id =>
			((Guid?)id, index.ReadRetainedGroup(id, default).AsEnumerable())), zip => index.WriteProjectionOrder(zip, default), default);
		index.CommitGroupPatch(Package, ResultPackageRevision.Read(Package), stage.PackagePath, "p", commit => commit(), default);
		using var hot = DiskResultIndex.OpenExistingForWorker(Package, Cache, "p");
		using var cold = DiskResultIndex.OpenOrBuild(Package, Cache + ".cold", "p", (rows, _) => rows, default);
		Assert.Equal(Read(index), Read(hot));
		Assert.Equal(Read(hot), Read(cold));
		Assert.False(cold.HasGroup(a));
		Assert.False(cold.HasGroup(b));
		Assert.True(cold.HasGroup(replacement));
	}

	[Fact]
	public void InMemorySuccessivePatchesTouchOnlyChangedGroupsAndRejectStaleSnapshots() {
		Create();
		var bytes = File.ReadAllBytes(Package);
		var start = new InMemoryResultSnapshot(Package, ResultPackageRevision.Read(Package), null);
		var next = start.Append([Row(a, "A"), Row(a, "B"), Row(b, "C"), Row(b, "D", true)], commit => commit(), default);
		Assert.Throws<IOException>(() => start.Append([], commit => commit(), default));
		next.Append([Row(a, "A"), Row(a, "B", true), Row(b, "C"), Row(b, "D", true)], commit => commit(), default);
		using var log = ResultDeltaLog.Open(Package);
		Assert.Equal(2, log.Paths.Count);
		using var first = ZipFile.OpenRead(log.Paths[0]);
		using var last = ZipFile.OpenRead(log.Paths[1]);
		Assert.Equal(c, Assert.Single(ResultDeltaRows.Read(first, default)).Original);
		Assert.Equal(a, Assert.Single(ResultDeltaRows.Read(last, default)).Original);
		using var result = DiskResultIndex.OpenOrBuild(Package, Cache, "p", (rows, _) => rows, default);
		Assert.Equal(["A","B*","C","D*"], Read(result));
		Assert.Equal(bytes, File.ReadAllBytes(Package));
	}

	public void Dispose() => Directory.Delete(directory, recursive: true);
}
