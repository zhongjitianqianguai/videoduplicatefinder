// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//


using System.Diagnostics;
using System.Reflection;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests.Utils;

[Collection(nameof(ComparisonPipelineTests))]
public sealed class ScanEfficiencyTests : IDisposable {
	readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vdf-efficiency-");

	public ScanEfficiencyTests() {
		Assert.True(DatabaseUtils.LoadDatabase(root.FullName, onlyIfNeeded: false));
	}

	[Fact]
	public void Retention_FullPathRulesAgreeIncludingTrailingDotsAndMixedCase() {
		static bool WasVariant(string candidate, string original) {
			string name = Path.GetFileNameWithoutExtension(candidate);
			return Path.GetExtension(candidate).Equals(Path.GetExtension(original), StringComparison.OrdinalIgnoreCase) &&
				name.Length > 5 && name.EndsWith(".lada", StringComparison.OrdinalIgnoreCase) &&
				name[..^5].Equals(Path.GetFileNameWithoutExtension(original), StringComparison.OrdinalIgnoreCase);
		}
		var files = (from dir in new[] { "", "a/", "x.lada/" }
			from name in new[] { "x", "X", "x.lada", "x.LADA.lada", "x.LadA", ".lada", "", "视频", "视频.lada", "x." }
			from ext in new[] { "", ".", ".MP4", ".mp4", ".jpg", "..", ".lada.mp4" }
			select dir + name + ext).ToArray();
		foreach (var a in files)
			foreach (var b in files)
				Assert.Equal(WasVariant(a, b) || WasVariant(b, a), RetentionVariantPairFilter.ShouldKeepBoth(a, b));
		var allocated = GC.GetAllocatedBytesForCurrentThread();
		bool found = false;
		for (int i = 0; i < 10000; i++)
			found |= RetentionVariantPairFilter.ShouldKeepBoth("a/item000001.mp4", "b/item000002.mp4");
		allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
		Assert.False(found);
		Assert.True(allocated < 1024, $"Unexpected per-pair allocation: {allocated}");
	}

	[Fact]
	public void CleanScanSkipsOnlyVerifiedAndUnchangedStorage() {
		var path = Path.Combine(root.FullName, "ScannedFiles.db");
		var entry = new FileEntry { Path = Path.Combine(root.FullName, "one.mp4") };
		DatabaseUtils.Database.Add(entry);
		Assert.True(DatabaseUtils.SaveScanChanges());
		Assert.False(DatabaseUtils.SaveScanChanges());
		Assert.True(DatabaseUtils.LoadDatabase(root.FullName, false));
		Assert.False(DatabaseUtils.SaveScanChanges());
		entry = Assert.Single(DatabaseUtils.Database);
		entry.PHashes[0] = 456;
		DatabaseUtils.MarkDirty();
		Assert.True(DatabaseUtils.SaveScanChanges());
		Assert.False(DatabaseUtils.SaveScanChanges());
		Assert.True(DatabaseUtils.LoadDatabase(root.FullName, false));
		Assert.Equal(456ul, Assert.Single(DatabaseUtils.Database).PHashes[0]);
		File.Delete(path);
		Assert.True(DatabaseUtils.SaveScanChanges());
		Assert.True(File.Exists(path));
		Assert.False(DatabaseUtils.SaveScanChanges());
		ScanEngine.RemoveFromDatabase(Assert.Single(DatabaseUtils.Database));
		Assert.True(DatabaseUtils.SaveScanChanges());
		Assert.True(DatabaseUtils.LoadDatabase(root.FullName, false));
		Assert.Empty(DatabaseUtils.Database);
	}

	[Fact]
	public void DueCheckpoint_SurvivesFrameProgressThrottling_FailedWriteIsRetried() {
		var engine = new ScanEngine();
		const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
		var type = typeof(ScanEngine);
		void Call(string method, params object[] args) => type.GetMethod(method, flags)!.Invoke(engine, args);
		Call("InitProgress", 101);
		var time = type.GetField("lastCheckpointTime", flags)!;
		long expired = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 600;
		time.SetValue(engine, expired);
		string main = Path.Combine(root.FullName, "ScannedFiles.db");
		string temporary = Path.Combine(root.FullName, "ScannedFiles_new.db");
		engine.Settings.DatabaseCheckpointIntervalMinutes = 0;
		Call("IncrementProgress", "one", "", true);
		Assert.False(File.Exists(main));
		engine.Settings.DatabaseCheckpointIntervalMinutes = 5;
		Directory.CreateDirectory(temporary);
		Call("ReportStage", "two", "frame", 5, 5);
		Assert.IsType<DatabaseSaveException>(Assert.Throws<TargetInvocationException>(
			() => Call("IncrementProgress", "two", "", true)).InnerException);
		Assert.Equal(expired, time.GetValue(engine));
		Directory.Delete(temporary);
		Call("ReportStage", "three", "frame", 5, 5);
		Call("IncrementProgress", "three", "", true);
		Assert.True(File.Exists(main));
		Assert.NotEqual(expired, time.GetValue(engine));
		Assert.False(DatabaseUtils.SaveScanChanges());
	}

	[Fact]
	public void DisconnectedDatabaseFolderIsAPersistenceFailure() {
		Assert.True(DatabaseUtils.SaveScanChanges());
		DatabaseUtils.CustomDatabaseFolder = Path.Combine(root.FullName, "unavailable");
		var error = Assert.Throws<DatabaseSaveException>(() => DatabaseUtils.SaveScanChanges());
		Assert.IsType<DirectoryNotFoundException>(error.InnerException);
		Assert.Throws<DatabaseSaveException>(DatabaseUtils.SaveDatabase);
	}

	[Fact]
	public void ParallelDiscoveryPreservesBreadthFirstOrderAndMetadataAcrossFilters() {
		for (int i = 0; i < 15; i++) {
			var parent = root.CreateSubdirectory(i == 4 ? ".hidden" : $"folder-{i}");
			foreach (var child in new[] { parent, parent.CreateSubdirectory("nested"), parent.CreateSubdirectory("omit-this") })
				foreach (string name in new[] { "test.MP4", "测试.jpg", "skip.txt", "test_frames.mp4" })
					File.WriteAllText(Path.Combine(child.FullName, name), child.Name + name);
		}
		var excluded = new List<string> { "omit-*", Path.Combine(root.FullName, "folder-10") };
		foreach (bool images in new[] { false, true })
		foreach (bool generated in new[] { false, true }) {
			var serial = FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, images, excluded, default, generated)
				.Select(file => (file.FullName, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc, file.Attributes)).ToArray();
			Assert.Equal(28 * (1 + (images ? 1 : 0) + (generated ? 0 : 1)), serial.Length);
			foreach (int workers in new[] { 2, 6 }) {
				var actual = FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, images, excluded, default,
					generated, directoryParallelism: workers).Select(file =>
					(file.FullName, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc, file.Attributes)).ToArray();
				Assert.Equal(serial, actual);
			}
		}
		Assert.Empty(FileUtils.EnumerateFilesRecursive(root.FullName, false, false, false, true, [], default, directoryParallelism: 6));
	}

	[Fact]
	public void ParallelDiscoveryRechecksPrefetchedFoldersAndStopsOnCancellation() {
		for (int i = 0; i < 10; i++) {
			var folder = root.CreateSubdirectory($"part-{i}");
			File.WriteAllText(Path.Combine(folder.FullName, "item.mp4"), "content");
			File.WriteAllText(Path.Combine(folder.CreateSubdirectory("child").FullName, "item.mp4"), "content");
		}
		var serial = FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, false, [], default).ToList();
		var engine = new ScanEngine();
		var result = new List<string>();
		foreach (var file in FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, false, [], default,
			newlyExcluded: folder => engine.LiveBlacklist?.Matches(folder) == true, directoryParallelism: 6)) {
			result.Add(file.FullName);
			engine.LiveBlacklist ??= new([serial[1].DirectoryName!]);
		}
		Assert.Equal(serial.Where(f => !engine.LiveBlacklist!.MatchesFile(f.FullName)).Select(f => f.FullName), result);
		using var cancel = new CancellationTokenSource();
		using var walk = FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, false, [], cancel.Token,
			directoryParallelism: 6).GetEnumerator();
		Assert.True(walk.MoveNext());
		cancel.Cancel();
		Assert.False(walk.MoveNext());
	}

	[Theory]
	[InlineData(1)]
	[InlineData(6)]
	public void BatchedRemovalChecksMatchOriginalProbeAndPreserveUnknownPaths(int workers) {
		var paths = new HashSet<string>(PathComparer.ForCurrentPlatform);
		for (int i = 0; i < 8; i++) {
			var dir = root.CreateSubdirectory($"group-{i}");
			for (int j = 0; j < 20; j++) {
				var path = Path.Combine(dir.FullName, $"{j}_frames.mp4");
				if (j != 5) File.WriteAllText(path, "");
				paths.Add(path);
			}
			paths.Add(Path.Combine(dir.FullName, "missing", "nested", "absent.mp4"));
			paths.Add(dir.CreateSubdirectory("dir.mp4").FullName);
		}
		var expected = FileAvailability.ProbeBatch(paths, default);
		var actual = FileAvailability.ProbeRemovals(paths, workers, new(), default, out int confirmed);
		Assert.Equal(OperatingSystem.IsWindows() ? 152 : 0, confirmed);
		Assert.Equal(expected.Count, actual.Count);
		foreach (var pair in expected) Assert.Equal(pair.Value, actual[pair.Key]);
		Assert.Equal(16, actual.Values.Count(v => v == false));
		Assert.ThrowsAny<OperationCanceledException>(() =>
			FileAvailability.ProbeRemovals(paths, workers, new(), new CancellationToken(true), out _));
	}

	[Fact]
	public void MissingBatch_EnumeratesLargeParentOnce_AndPreservesUnknownOrReappeared() {
		var paths = Enumerable.Range(0, 100).Select(i => Path.Combine(root.FullName, $"missing{i}.mp4")).ToArray();
		int scans = 0;
		IEnumerable<string> Enumerate(string directory) {
			scans++;
			for (int i = 0; i < 20000; i++) yield return Path.Combine(directory, $"other{i}.mp4");
			yield return paths[1];
			File.WriteAllText(paths[2], "reappeared");
		}
		var result = FileAvailability.ProbeBatch(paths, default, Enumerate);
		Assert.Equal(1, scans);
		Assert.True(result[paths[1]]);
		Assert.True(result[paths[2]]);
		Assert.Equal(98, result.Values.Count(x => x == false));
		var unknown = FileAvailability.ProbeBatch(paths, default, _ => throw new IOException());
		Assert.True(unknown[paths[2]]);
		Assert.Equal(99, unknown.Values.Count(x => x == null));
		Assert.Throws<OperationCanceledException>(() => FileAvailability.ProbeBatch(paths, new CancellationToken(true)));
	}

	[Fact]
	public void DirectoryIdentity_SkipsAncestorsButRetainsSiblingAliases() {
		var child = root.CreateSubdirectory("child");
		var leaf = child.CreateSubdirectory("leaf");
		var sibling = root.CreateSubdirectory("sibling");
		Assert.True(FileUtils.LinksToAncestor(root, leaf, root));
		Assert.True(FileUtils.LinksToAncestor(child, leaf, root));
		Assert.True(FileUtils.LinksToAncestor(leaf, leaf, root));
		Assert.False(FileUtils.LinksToAncestor(sibling, leaf, root));
		File.WriteAllBytes(Path.Combine(sibling.FullName, "other.mp4"), []);
		File.WriteAllBytes(Path.Combine(leaf.FullName, "pic.png"), []);
		Assert.Equal(2, FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, true, [], default).Count());
		Assert.Single(FileUtils.EnumerateFilesRecursive(root.FullName, false, false, true, true, ["sibling*"], default));
	}

	[Theory]
	[InlineData(10, 1024)]
	[InlineData(12, 4096)]
	[InlineData(13, 312)]
	public void IndependentPairConflicts_RetainEveryAllowedPairAtFallbackBoundary(int count, int expected) {
		var names = Enumerable.Range(0, count).SelectMany(i => new[] { $"x{i}.mp4", $"x{i}.lada.mp4" }).ToArray();
		var groups = PairBlacklistFilter.ComputeCompatibleGroups(names, new HashSet<PathPair>());
		Assert.Equal(expected, groups.Count);
		var edges = new HashSet<(int, int)>();
		foreach (var group in groups)
			foreach (var left in group)
				foreach (var right in group)
					if (left < right) {
						Assert.NotEqual(left / 2, right / 2);
						edges.Add((left, right));
					}
		Assert.Equal(names.Length * (names.Length - 1) / 2 - count, edges.Count);
	}

	[Fact]
	public void ImplicitImageEdges_EqualExplicitEdgesWithoutConnectingVideoOrLadaPairs() {
		var id = Guid.NewGuid();
		var items = new[] { "a.jpg", "a.lada.jpg", "b.jpg", "d.mp4" }
			.Select(path => new DuplicateItem { Path = path, GroupId = id, IsImage = path.EndsWith(".jpg") }).ToList();
		var explicitEdges = new HashSet<PathPair> { new("a.jpg", "b.jpg"), new("a.lada.jpg", "b.jpg"), new("a.jpg", "a.lada.jpg") };
		static string[] Keys(List<DuplicateItem> rows) => rows.GroupBy(r => r.GroupId)
			.Select(g => string.Join(",", g.Select(r => r.Path).Order())).Order().ToArray();
		var result = EquivalentPairFilter.Recluster(items, new HashSet<PathPair>(), true, default);
		Assert.Equal(Keys(EquivalentPairFilter.Recluster(items, explicitEdges)), Keys(result));
		Assert.Equal(4, result.Count);
		Assert.DoesNotContain(result, item => !item.IsImage);
	}

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.InvalidateLoadedDatabaseState();
		root.Delete(true);
	}
}
