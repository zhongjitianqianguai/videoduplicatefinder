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

using System.Reflection;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.Web.Services;

namespace VDF.IntegrationTests.ApplicationFlows;

[CollectionDefinition("Application flows", DisableParallelization = true)]
public class ApplicationFlowCollection { }

[Collection("Application flows")]
public sealed class ApplicationFlowTests : IDisposable {
	readonly string directory = Path.Combine(Path.GetTempPath(), $"vdf-app-flow-{Guid.NewGuid():N}");
	readonly string previousCurrentFolder = CoreUtils.CurrentFolder;
	readonly string previousGuiDatabaseFolder = SettingsFile.Instance.CustomDatabaseFolder;

	public ApplicationFlowTests() {
		Directory.CreateDirectory(directory);
		CoreUtils.CurrentFolder = AppContext.BaseDirectory;
		SettingsFile.Instance.CustomDatabaseFolder = directory;
		Assert.True(DatabaseUtils.LoadDatabase(directory, onlyIfNeeded: false));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void CustomSelection_LeavesOneDistinctFileUnchecked(int dateSelection) {
		Guid group = Guid.NewGuid();
		var first = Row("first.mp4", group);
		var second = Row("second.mp4", group);
		second.ItemInfo.DateCreated = first.ItemInfo.DateCreated.AddDays(1);
		var rows = new[] { first, second };
		MainWindowVM.ApplyCustomSelection(rows, new CustomSelectionData { DateTimeSelection = dateSelection });
		Assert.Single(rows, row => row.Checked);
		Assert.Single(rows, row => !row.Checked);
	}

	[Fact]
	public void OverlappingAutomaticSelection_PreservesKeepersByPhysicalPath() {
		Guid ab = Guid.NewGuid(), bc = Guid.NewGuid();
		var rows = new[] { Row("a.mp4", ab), Row("b.mp4", ab), Row("b.mp4", bc), Row("c.mp4", bc) };
		MainWindowVM.ApplyCustomSelection(rows, new CustomSelectionData());
		MainWindowVM.PreserveAutomaticKeepers(rows);
		Assert.False(rows[0].Checked);
		Assert.False(rows[1].Checked);
		Assert.False(rows[2].Checked);
		Assert.True(rows[3].Checked);
		foreach (var row in rows) row.Checked = true;
		MainWindowVM.PreserveAutomaticKeepers(rows);
		Assert.All(rows, row => Assert.True(row.Checked));
	}

	[Fact]
	public void IncrementalReview_ReappliesNewExclusionsToRetainedBaselineGroups() {
		Guid oldGroup = Guid.NewGuid(), candidateGroup = Guid.NewGuid();
		var a = Row("a.mp4", oldGroup).ItemInfo;
		var b = Row("b.mp4", oldGroup).ItemInfo;
		var c = Row("c.mp4", candidateGroup).ItemInfo;
		var merged = IncrementalResultMerger.Merge([a, b], [a.CloneForGroup(candidateGroup), c], [c.Path]);
		var rows = MainWindowVM.ReclusterImportedItems(
			merged.Items.Select(item => new DuplicateItemVM(item)).ToList(), [new PathPair(a.Path, b.Path)]);
		Assert.Equal(2, rows.Count);
		Assert.Contains(rows, row => row.ItemInfo.Path == a.Path);
		Assert.Contains(rows, row => row.ItemInfo.Path == c.Path);
		Assert.DoesNotContain(rows, row => row.ItemInfo.Path == b.Path);
	}

	[Fact]
	public void IncrementalReview_IndexesAffectedVideoGroupsInFirstAffectedRowOrder() {
		var first = Guid.NewGuid();
		var second = Guid.NewGuid();
		var imageGroup = Guid.NewGuid();
		var baseline = Row("retained.mp4", first);
		var added = Row("added.mp4", second);
		var samePath = Row("added.mp4", Guid.NewGuid());
		var changed = Row("changed.mp4", first);
		var image = Row("changed.png", imageGroup);
		image.ItemInfo.IsImage = true;

		var groups = MainWindowVM.IndexAffectedVideoGroups(
			[baseline, samePath, added, changed, image], [added, image],
			new HashSet<string>(PathComparer.ForCurrentPlatform) { changed.ItemInfo.Path });

		Assert.Collection(groups, group => Assert.Equal(new[] { added }, group),
			group => Assert.Equal(new[] { baseline, changed }, group));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void IncrementalRemovalCheck_OnlyProbesPathsInsideSuccessfullyScannedRoots(bool recursive) {
		string root = Path.Combine(directory, "scan");
		string restored = Path.Combine(root, "restored.mp4");
		string removed = Path.Combine(root, "removed.mp4");
		string visible = Path.Combine(root, "already-enumerated.mp4");
		string child = Path.Combine(root, "child", "child.mp4");
		string outside = Path.Combine(directory, "scan-other", "outside.mp4");
		string priorOfflineRemoval = Path.Combine(directory, "offline", "pending.mp4");
		var probed = new List<string>();
		var pending = new HashSet<string>(PathComparer.ForCurrentPlatform) { restored, priorOfflineRemoval };
		var deferred = new HashSet<string>(PathComparer.ForCurrentPlatform);

		var (checkedPaths, skippedPaths) = ScanEngine.ReconcileRemovedPaths(
			[removed, child, outside, visible, priorOfflineRemoval], new HashSet<string> { visible }, [root], pending, deferred,
			recursive, path => {
				probed.Add(path);
				return path == restored;
			}, CancellationToken.None);

		Assert.Equal(recursive ? new[] { restored, removed, child } : [restored, removed], probed);
		Assert.Equal(recursive ? 3 : 2, checkedPaths);
		Assert.Equal(recursive ? 2 : 3, skippedPaths);
		Assert.Equal(priorOfflineRemoval, Assert.Single(deferred));
		Assert.DoesNotContain(priorOfflineRemoval, pending);
		Assert.Contains(removed, pending);
		Assert.DoesNotContain(restored, pending);
		Assert.DoesNotContain(outside, pending);
		Assert.Equal(recursive, pending.Contains(child));
	}

	[Fact]
	public async Task CompareOnly_ReturnsToCallerAndCanStopWhileDatabasePreparationWaits() {
		var engine = new ScanEngine { Settings = new Settings { CustomDatabaseFolder = directory } };
		var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var release = new ManualResetEventSlim();
		var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanAborted += (_, _) => completed.TrySetResult();
		engine.ScanDone += (_, _) => completed.TrySetException(new InvalidOperationException("Canceled comparison completed."));
		var blocker = Task.Run(() => {
			lock (DatabaseUtils.SyncRoot) {
				locked.SetResult();
				release.Wait();
			}
		});
		try {
			await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
			await Task.Run(engine.StartCompare).WaitAsync(TimeSpan.FromSeconds(5));
			engine.Stop();
		}
		finally {
			release.Set();
			await blocker;
		}
		await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Null(engine.LastScanError);
	}

	[SkippableTheory]
	[InlineData(".mp4", true)]
	[InlineData(".png", false)]
	public async Task MissingRefinementCli_IsCheckedBeforeVideoSampling_WithoutBlockingImages(string extension, bool requiresCli) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		Write("input" + extension, "enumeration-only fixture");
		var engine = new ScanEngine {
			Settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], IncludeImages = true }
		};
		bool? rejected = null;
		var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.FilesEnumerated += (_, _) => {
			try {
				rejected = MainWindowVM.StopIfRefinementComponentMissing(engine, Path.Combine(directory, "missing-cli"));
			}
			finally { engine.Stop(); }
		};
		engine.ScanAborted += (_, _) => completed.TrySetResult();
		engine.StartIncrementalSearch(searchAndCompare: false);
		await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
		Assert.Null(engine.LastScanError);
		Assert.Equal(requiresCli, rejected);
		Assert.True(engine.HasPendingIncrementalScan);
		var entry = Assert.Single(DatabaseUtils.Database);
		Assert.Null(entry.mediaInfo);
		Assert.Empty(entry.grayBytes);
		Assert.False(entry.Flags.Any(EntryFlags.MetadataError | EntryFlags.ThumbnailError));
	}

	async Task<(Settings Settings, string Original, string Copy)> AddCopyAfterInitialScan(string subfolder) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string original = Path.Combine(directory, "original.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateH264_8bit(FfmpegEngine.FFmpegPath, original));
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 2 };
		var initial = await ScanVideos(settings);
		Assert.Equal(original, Assert.Single(initial.LastIncrementalPaths));
		Assert.Empty(initial.Duplicates);
		initial.CompleteIncrementalScan();
		string copy = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, subfolder)).FullName, "copy.mp4");
		File.Copy(original, copy);
		return (settings, original, copy);
	}

	async Task AssertCopyComparedOnce(Settings settings, string original, string copy) {
		Assert.True(await ScanEngine.LoadDatabase(directory));
		var scan = await ScanVideos(settings);
		Assert.Equal(copy, Assert.Single(scan.LastIncrementalPaths));
		Assert.Empty(scan.LastRemovedPaths);
		Assert.Equal(new[] { original, copy }.Order(), scan.Duplicates.Select(item => item.Path).Order());
		Assert.Equal(copy, Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
		scan.CompleteIncrementalScan();
		Assert.False(scan.HasPendingIncrementalScan);
		Assert.True(await ScanEngine.LoadDatabase(directory));
		var unchanged = await ScanVideos(settings);
		Assert.Empty(unchanged.LastIncrementalPaths);
		Assert.Empty(unchanged.LastRemovedPaths);
		Assert.Empty(unchanged.Duplicates);
		unchanged.CompleteIncrementalScan();
		Assert.False(unchanged.HasPendingIncrementalScan);
	}

	[SkippableFact]
	public async Task IncrementalScan_NewVideoInDotFolderMatchesCachedVideoOnce() {
		var (settings, original, copy) = await AddCopyAfterInitialScan(".archive");
		await AssertCopyComparedOnce(settings, original, copy);
	}

	[SkippableTheory]
	[InlineData(1, false)]
	[InlineData(1, true)]
	[InlineData(2, false)]
	[InlineData(9, false)]
	public async Task IncrementalScan_RecoversLegacyZeroDurationAndMatchesNewShortVideo(int frames, bool audioTail) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string original = Path.Combine(directory, "short.mp4"), copy = Path.Combine(directory, "copy.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateShortVideo(FfmpegEngine.FFmpegPath, original, frames, audioTail));
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 5 };
		var entry = new FileEntry(original) { mediaInfo = FFProbeEngine.GetMediaInfo(original, false) };
		Assert.NotNull(entry.mediaInfo);
		entry.mediaInfo.Duration = TimeSpan.Zero;
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, [0.5f], 0, false));
		DatabaseUtils.Database.Add(entry);
		DatabaseUtils.SaveDatabase();
		File.Copy(original, copy);
		var scan = await ScanVideos(settings);
		Assert.Equal(2, scan.Duplicates.Count);
		Assert.All(scan.Duplicates, item => Assert.InRange(item.Duration.TotalSeconds, frames / 15d - .001, frames / 15d + .001));
		Assert.Equal(2, scan.LastIncrementalPaths.Count);
		scan.CompleteIncrementalScan();
		Assert.False(scan.HasPendingIncrementalScan);
		Assert.True(await ScanEngine.LoadDatabase(directory));
		var next = await ScanVideos(settings);
		Assert.Empty(next.LastIncrementalPaths);
		Assert.Empty(next.Duplicates);
	}

	[SkippableFact]
	public async Task IncrementalScan_RetriesLegacyDarkFrameAfterTemporaryProbeFailure() {
		Skip.If(!OperatingSystem.IsWindows() || !ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists,
			"Requires Windows file locking and FFmpeg.");
		string original = Path.Combine(directory, "legacy.mp4"), copy = Path.Combine(directory, "copy.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateShortVideo(FfmpegEngine.FFmpegPath, original, 9));
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory] };
		var old = new FileEntry(original) { mediaInfo = FFProbeEngine.GetMediaInfo(original, false) };
		Assert.NotNull(old.mediaInfo);
		old.mediaInfo.Duration = TimeSpan.Zero;
		old.grayBytes[0] = new byte[1024];
		old.Flags.Set(EntryFlags.TooDark);
		DatabaseUtils.Database.Add(old);
		DatabaseUtils.SaveDatabase();
		File.Copy(original, copy);
		using (File.Open(original, FileMode.Open, FileAccess.Read, FileShare.None)) {
			var locked = await ScanVideos(settings);
			Assert.Empty(locked.Duplicates);
			locked.CompleteIncrementalScan();
		}
		await AssertCopyComparedOnce(settings, copy, original);
	}

	[SkippableFact]
	public async Task IncrementalScan_RestoredSameIdentityVideoIsComparedAgain() {
		var (settings, original, copy) = await AddCopyAfterInitialScan("incoming");
		await AssertCopyComparedOnce(settings, original, copy);
		var identity = ScanEngine.GetFileIdentity(new FileEntry(copy));
		string parked = copy + ".offline";
		File.Move(copy, parked);
		var removed = await ScanVideos(settings);
		Assert.Equal(copy, Assert.Single(removed.LastRemovedPaths));
		removed.CompleteIncrementalScan();
		File.Move(parked, copy);
		Assert.True(ScanEngine.HasSameFileIdentity(identity, new FileEntry(copy)));
		await AssertCopyComparedOnce(settings, original, copy);
	}

	[SkippableFact]
	public async Task IncrementalScan_WindowsIncludeCaseChangeKeepsCachedVideoInScope() {
		Skip.If(!OperatingSystem.IsWindows(), "Windows path comparison");
		var (settings, original, copy) = await AddCopyAfterInitialScan("incoming");
		settings.IncludeList = [directory.ToUpperInvariant()];
		var scan = await ScanVideos(settings);
		Assert.Equal(2, scan.Duplicates.Count);
		Assert.Contains(scan.Duplicates, item => PathComparer.ForCurrentPlatform.Equals(item.Path, original));
		Assert.Contains(scan.Duplicates, item => PathComparer.ForCurrentPlatform.Equals(item.Path, copy));
	}

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task IncrementalScan_DefersUncomparedVideoUntilItIsInScopeAndAvailable(bool moveAfterHashing) {
		var (settings, original, copy) = await AddCopyAfterInitialScan("incoming");
		string parked = copy + ".offline";
		ScanEngine deferred;
		if (moveAfterHashing) {
			deferred = await ScanVideos(settings, afterHashing: () => File.Move(copy, parked));
			Assert.True(File.Exists(parked));
		}
		else {
			// Simulate interruption after comparison, before the result package was committed.
			var interrupted = await ScanVideos(settings);
			Assert.Equal(2, interrupted.Duplicates.Count);
			Assert.Equal(copy, Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
			Assert.True(await ScanEngine.LoadDatabase(directory));
			settings.IncludeSubDirectories = false;
			deferred = await ScanVideos(settings);
		}
		Assert.Empty(deferred.LastIncrementalPaths);
		Assert.Empty(deferred.LastRemovedPaths);
		Assert.Empty(deferred.Duplicates);
		deferred.CompleteIncrementalScan();
		Assert.Equal(copy, Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
		if (moveAfterHashing) File.Move(parked, copy);
		settings.IncludeSubDirectories = true;
		await AssertCopyComparedOnce(settings, original, copy);
	}

	[SkippableFact]
	public async Task IncrementalScan_RetriesStandaloneThumbnailErrorOnlyWhenEnabled() {
		using var guard = new VDF.IntegrationTests.Fixtures.FfmpegStaticStateGuard();
		var (settings, original, copy) = await AddCopyAfterInitialScan("incoming");
		// A full scan can leave valid metadata and a sampling failure without any pending probe.
		settings.CustomFFArguments = "-vf vdf_nonexistent_filter";
		var failed = await ScanVideos(settings, incremental: false);
		Assert.Empty(failed.Duplicates);
		var entry = DatabaseUtils.Database.Single(e => e.Path == copy);
		Assert.NotNull(entry.mediaInfo);
		Assert.True(entry.Flags.Has(EntryFlags.ThumbnailError));
		Assert.False(entry.Flags.Any(EntryFlags.MetadataError | EntryFlags.ProbeComparisonPending));
		settings.CustomFFArguments = string.Empty;
		var skipped = await ScanVideos(settings);
		Assert.Empty(skipped.LastIncrementalPaths);
		Assert.Empty(skipped.Duplicates);
		Assert.Empty(DatabaseUtils.Database.Single(e => e.Path == copy).grayBytes);
		skipped.CompleteIncrementalScan();

		settings.AlwaysRetryFailedSampling = true;
		await AssertCopyComparedOnce(settings, original, copy);
		entry = DatabaseUtils.Database.Single(e => e.Path == copy);
		Assert.Equal(settings.ThumbnailCount, entry.grayBytes.Count);
		Assert.False(entry.Flags.Any(EntryFlags.ThumbnailError | EntryFlags.ProbeComparisonPending));
	}

	[SkippableFact]
	public async Task IncrementalProbe_LockedChangedVideoRetainsGroupAndComparesAfterRecovery() {
		Skip.If(!OperatingSystem.IsWindows(), "The fixture uses a Windows exclusive file lock.");
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string video = Path.Combine(directory, "a.mp4"), copy = Path.Combine(directory, "b.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateH264_8bit(FfmpegEngine.FFmpegPath, video));
		File.Copy(video, copy);
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 2 };
		var baseline = await ScanVideos(settings);
		var oldGroups = baseline.Duplicates.ToList();
		Assert.Equal(2, oldGroups.Count);
		baseline.CompleteIncrementalScan();

		File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(copy).AddMinutes(-2));
		using (File.Open(copy, FileMode.Open, FileAccess.Read, FileShare.None)) {
			var locked = await ScanVideos(settings);
			Assert.Empty(locked.LastIncrementalPaths);
			Assert.Empty(locked.LastRemovedPaths);
			Assert.Equal(2, IncrementalResultMerger.Merge(oldGroups, locked.Duplicates.ToList(), locked.LastIncrementalPaths).Items.Count);
			locked.CompleteIncrementalScan();
			Assert.Equal(copy, Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
			var failed = DatabaseUtils.Database.Single(e => e.Path == copy);
			Assert.True(failed.HasMetadataError);
			Assert.False(failed.Flags.Has(EntryFlags.InvalidMediaContent));
		}
		Assert.True(await ScanEngine.LoadDatabase(directory));
		var recovered = await ScanVideos(settings);
		Assert.Equal(copy, Assert.Single(recovered.LastIncrementalPaths));
		Assert.Equal(2, recovered.Duplicates.Count);
		Assert.False(DatabaseUtils.Database.Single(e => e.Path == copy).HasMetadataError);
		recovered.CompleteIncrementalScan();
		Assert.False(recovered.HasPendingIncrementalScan);
	}

	[SkippableTheory]
	[InlineData("retry")]
	[InlineData("full")]
	[InlineData("changed")]
	[InlineData("legacy")]
	public async Task IncrementalProbe_ReusesOnlyConfirmedUnchangedContentFailures(string action) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string path = Path.Combine(directory, "video.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateH264_8bit(FfmpegEngine.FFmpegPath, path));
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 1 };
		// A valid file bearing the prior failure lets the test observe whether a probe actually ran.
		var entry = new FileEntry(path);
		entry.Flags.Set(EntryFlags.MetadataError | EntryFlags.InvalidMediaContent);
		DatabaseUtils.Database.Add(entry);
		DatabaseUtils.SaveDatabase();
		Assert.True(await ScanEngine.LoadDatabase(directory));

		var skipped = await ScanVideos(settings);
		Assert.Empty(skipped.LastIncrementalPaths);
		Assert.Null(Assert.Single(DatabaseUtils.Database).mediaInfo);
		skipped.CompleteIncrementalScan();
		switch (action) {
			case "retry": settings.AlwaysRetryFailedSampling = true; break;
			case "changed": File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-2)); break;
			case "legacy":
				Assert.Single(DatabaseUtils.Database).Flags.Set(EntryFlags.InvalidMediaContent, false);
				DatabaseUtils.SaveDatabase();
				break;
		}
		var recovered = await ScanVideos(settings, incremental: action != "full");
		var loaded = Assert.Single(DatabaseUtils.Database);
		Assert.NotNull(loaded.mediaInfo);
		Assert.False(loaded.Flags.Any(EntryFlags.MetadataError | EntryFlags.InvalidMediaContent));
		if (action != "full") Assert.Equal(path, Assert.Single(recovered.LastIncrementalPaths));
	}

	[SkippableFact]
	public async Task IncrementalProbe_ConfirmedLegacyFailureKeepsExistingGroupUntouched() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string path = Path.Combine(directory, "bad.mp4");
		File.WriteAllBytes(path, [1, 2, 3, 4]);
		var old = new FileEntry(path);
		old.Flags.Set(EntryFlags.MetadataError);
		DatabaseUtils.Database.Add(old);
		DatabaseUtils.SaveDatabase();
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory] };
		var scan = await ScanVideos(settings);
		Assert.Empty(scan.LastIncrementalPaths);
		Assert.Empty(scan.LastRemovedPaths);
		Assert.True(Assert.Single(DatabaseUtils.Database).Flags.Has(EntryFlags.InvalidMediaContent));
	}

	[SkippableTheory]
	[InlineData(EntryFlags.MetadataError)]
	[InlineData(EntryFlags.ProbeComparisonPending)]
	public async Task IncrementalProbe_RecoversCachedMetadataExactlyOnce(EntryFlags persistedFlag) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string video = Path.Combine(directory, "a.mp4"), copy = Path.Combine(directory, "b.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateH264_8bit(FfmpegEngine.FFmpegPath, video));
		File.Copy(video, copy);
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 1 };
		(await ScanVideos(settings)).CompleteIncrementalScan();
		var entry = DatabaseUtils.Database.Single(e => e.Path == copy);
		Assert.NotNull(entry.mediaInfo);
		entry.Flags.Set(persistedFlag);
		DatabaseUtils.SaveDatabase();
		Assert.True(await ScanEngine.LoadDatabase(directory));

		var recovered = await ScanVideos(settings);
		Assert.Equal(copy, Assert.Single(recovered.LastIncrementalPaths));
		Assert.Equal(2, recovered.Duplicates.Count);
		Assert.False(DatabaseUtils.Database.Single(e => e.Path == copy).Flags.Has(persistedFlag));
		Assert.Equal(copy, Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
		recovered.CompleteIncrementalScan();
		Assert.Empty((await ScanVideos(settings)).LastIncrementalPaths);
	}

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task IncrementalProbe_SamplingFailureAfterMetadataRecoveryRetainsGroupUntilFramesRecover(bool fileReplaced) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		using var guard = new VDF.IntegrationTests.Fixtures.FfmpegStaticStateGuard();
		string video = Path.Combine(directory, "a.mp4"), copy = Path.Combine(directory, "b.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateH264_8bit(FfmpegEngine.FFmpegPath, video));
		File.Copy(video, copy);
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 2 };
		var first = await ScanVideos(settings);
		var baseline = first.Duplicates.ToList();
		Assert.Equal(2, baseline.Count);
		first.CompleteIncrementalScan();
		var target = DatabaseUtils.Database.Single(e => e.Path == copy);
		if (fileReplaced) {
			File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(copy).AddMinutes(-2));
		}
		else {
			target.mediaInfo = null;
			target.grayBytes.Clear();
			target.PHashes.Clear();
			target.Flags.Set(EntryFlags.MetadataError);
		}
		DatabaseUtils.SaveDatabase();

		// FFprobe still reads the real video, while FFmpeg fails only when it tries to decode frames.
		settings.CustomFFArguments = "-vf vdf_nonexistent_filter";
		var failed = await ScanVideos(settings);
		target = DatabaseUtils.Database.Single(e => e.Path == copy);
		Assert.NotNull(target.mediaInfo);
		Assert.Empty(target.grayBytes);
		Assert.True(target.Flags.Has(EntryFlags.ThumbnailError | EntryFlags.ProbeComparisonPending));
		Assert.Empty(failed.LastIncrementalPaths);
		Assert.Empty(failed.LastRemovedPaths);
		var retained = IncrementalResultMerger.Merge(baseline, failed.Duplicates.ToList(), failed.LastIncrementalPaths);
		Assert.Equal(baseline.Select(x => x.Path).Order(), retained.Items.Select(x => x.Path).Order());
		failed.CompleteIncrementalScan();
		Assert.Equal(copy, Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
		Assert.True(await ScanEngine.LoadDatabase(directory));

		settings.CustomFFArguments = string.Empty;
		var recovered = await ScanVideos(settings);
		Assert.Equal(copy, Assert.Single(recovered.LastIncrementalPaths));
		Assert.Equal(2, recovered.Duplicates.Count);
		var restored = DatabaseUtils.Database.Single(e => e.Path == copy);
		Assert.Equal(2, restored.grayBytes.Count);
		Assert.False(restored.Flags.Any(EntryFlags.MetadataError | EntryFlags.ThumbnailError | EntryFlags.ProbeComparisonPending));
		recovered.CompleteIncrementalScan();
		Assert.False(recovered.HasPendingIncrementalScan);
	}

	[Fact]
	public void IncrementalRemovalCheck_DefersUnavailableChildUntilVerified() {
		string path = Path.Combine(directory, "unknown.mp4");
		var removed = new HashSet<string>(PathComparer.ForCurrentPlatform);
		var deferred = new HashSet<string>(PathComparer.ForCurrentPlatform);
		ScanEngine.ReconcileRemovedPaths([path], new HashSet<string>(), [directory], removed, deferred,
			true, _ => null, CancellationToken.None);
		Assert.Empty(removed);
		Assert.Equal(path, Assert.Single(deferred));
	}

	[SkippableFact]
	public async Task ScanProgress_LastExcludedCacheEntryNeverAppearsAndValidationHasItsOwnCounter() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe unavailable.");
		string skip = Path.Combine(directory, "skip");
		string path = Path.Combine(skip, "nested", "ignored.mp4");
		DatabaseUtils.Database.Add(new FileEntry { Path = path });
		DatabaseUtils.SaveDatabase();
		var engine = new ScanEngine { Settings = new Settings {
			LanguageCode = "zh-Hans", CustomDatabaseFolder = directory, IncludeList = [directory],
			BlackList = [skip], MaxDegreeOfParallelism = 1
		} };
		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var updates = new List<ScanProgressChangedEventArgs>();
		engine.Progress += (_, e) => updates.Add(e);
		engine.ScanDone += (_, _) => done.TrySetResult();
		engine.ScanAborted += (_, _) => done.TrySetException(engine.LastScanError ?? new InvalidOperationException("Scan aborted"));
		engine.StartSearch();
		await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
		Assert.All(updates, e => {
			Assert.DoesNotContain(path, MainWindowVM.FormatScanProgress(e));
			Assert.True(e.Remaining >= TimeSpan.Zero);
		});
		Assert.Contains(updates, e => e.CurrentFile == "" && e.CurrentStage == "已跳过文件" && e.CurrentPosition == 1);
		Assert.Contains(updates, e => MainWindowVM.FormatScanProgress(e) == "正在校验缓存路径  1/1");
		Assert.Equal("正在保存扫描数据库", MainWindowVM.FormatScanProgress(updates[^1]));
		Assert.Empty(Assert.Single(DatabaseUtils.Database).grayBytes);
	}

	[SkippableFact]
	public async Task IncrementalValidation_RechecksCachedSiblingsAfterHashingAndRestoresDeferredPair() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		var paths = Enumerable.Range(0, 7).Select(i => Path.Combine(directory, $"sibling-{i}.mp4")).ToArray();
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateShortVideo(FfmpegEngine.FFmpegPath, paths[0], 9));
		foreach (var path in paths.Skip(1).Take(5)) File.Copy(paths[0], path);
		var settings = new Settings {
			CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 5,
			MaxDegreeOfParallelism = 3, Percent = 95
		};
		var initial = await ScanVideos(settings);
		Assert.Equal(6, initial.Duplicates.Count);
		initial.CompleteIncrementalScan();
		File.Copy(paths[0], paths[6]);
		string temporary = paths[6] + ".offline";
		var changed = await ScanVideos(settings, afterHashing: () => {
			File.Delete(paths[1]);
			Directory.CreateDirectory(paths[1]);
			File.Move(paths[6], temporary);
		});
		Assert.Empty(changed.Duplicates);
		Assert.Empty(changed.LastIncrementalPaths);
		Assert.True(DatabaseUtils.Database.Single(row => row.Path == paths[1]).invalid);
		Assert.True(DatabaseUtils.Database.Single(row => row.Path == paths[6]).invalid);
		changed.CompleteIncrementalScan();
		Assert.Equal(paths[6], Assert.Single(IncrementalScanStateStore.Load(directory).ChangedPaths));
		File.Move(temporary, paths[6]);
		Assert.True(await ScanEngine.LoadDatabase(directory));
		var restored = await ScanVideos(settings);
		Assert.Equal(paths[6], Assert.Single(restored.LastIncrementalPaths));
		Assert.Equal(paths.Where(path => path != paths[1]).Order(), restored.Duplicates.Select(row => row.Path).Order());
		Assert.Single(restored.Duplicates.Select(row => row.GroupId).Distinct());
		restored.CompleteIncrementalScan();
		Assert.Empty(IncrementalScanStateStore.Load(directory).ChangedPaths);
	}

	[SkippableFact]
	public async Task IncrementalCachedVideoRemovedAfterEnumerationDoesNotAcquirePermanentFailureFlags() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		string path = Write("cached.mp4", "synthetic cached file");
		var entry = new FileEntry(path) {
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(10), Streams = [] }
		};
		entry.grayBytes[5] = Enumerable.Repeat((byte)127, 1024).ToArray();
		DatabaseUtils.Database.Add(entry);
		DatabaseUtils.SaveDatabase();
		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = directory;
		engine.Settings.IncludeList.Add(directory);
		engine.Settings.ThumbnailCount = 5;
		engine.Settings.EnablePartialClipDetection = true;
		engine.FilesEnumerated += (_, _) => File.Delete(path);
		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => done.TrySetResult();
		engine.ScanAborted += (_, _) => done.TrySetException(engine.LastScanError ?? new Exception("Scan aborted."));
		engine.StartIncrementalSearch();
		await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
		Assert.False(File.Exists(path));
		Assert.Empty(engine.LastRemovedPaths);
		Assert.Empty(engine.LastIncrementalPaths);
		var retained = Assert.Single(DatabaseUtils.Database);
		Assert.True(retained.invalid);
		Assert.Single(retained.grayBytes);
		Assert.Null(retained.AudioFingerprint);
		Assert.False(retained.Flags.Any(EntryFlags.ThumbnailError | EntryFlags.AudioFingerprintError | EntryFlags.MetadataError));
		engine.CompleteIncrementalScan();
	}

	[Fact]
	public void LiveExclusions_StopEnumerationInsideCurrentDirectory() {
		string skip = Directory.CreateDirectory(Path.Combine(directory, "skip")).FullName;
		string nested = Directory.CreateDirectory(Path.Combine(skip, "nested")).FullName;
		string keep = Directory.CreateDirectory(Path.Combine(directory, "skip2")).FullName;
		foreach (string folder in new[] { skip, nested, keep })
			foreach (string name in new[] { "1.mp4", "2.mp4", "3.mp4" })
				File.WriteAllBytes(Path.Combine(folder, name), []);
		int visits = 0;
		ScanEngine.LiveExclusions? rules = null;
		var files = FileUtils.GetFilesRecursive(directory, false, false, true, true, [], CancellationToken.None,
			newlyExcluded: folder => {
				if (folder == skip && ++visits == 3) rules = new([skip]);
				return rules?.Matches(folder) == true;
			});
		Assert.Single(files, file => file.DirectoryName == skip);
		Assert.DoesNotContain(files, file => file.DirectoryName == nested);
		Assert.Equal(3, files.Count(file => file.DirectoryName == keep));
	}

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task LiveExclusions_SkipQueuedFilesAndPruneCompletedMatches(bool incremental) {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		var pixels = new byte[32 * 32 * 4];
		for (int i = 0; i < pixels.Length; i += 4) {
			pixels[i] = pixels[i + 1] = pixels[i + 2] = (byte)(25 + i / 4 % 200);
			pixels[i + 3] = 255;
		}
		var jpeg = FfmpegEngine.EncodeJpegFromBgra(pixels, 32, 32);
		Assert.NotNull(jpeg);
		string Image(string folder, string name) {
			string path = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, folder)).FullName, name + ".jpg");
			File.WriteAllBytes(path, jpeg);
			return path;
		}
		string queued = Image(Path.Combine("backup-1", "nested"), "queued");
		string processed = Image("skip", "processed");
		string a = Image("skip2", "a"), b = Image("keep", "b");
		var engine = new ScanEngine { Settings = new Settings {
			CustomDatabaseFolder = directory, IncludeList = [directory], MaxDegreeOfParallelism = 1
		} };
		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var directories = new System.Collections.ObjectModel.ObservableCollection<string>();
		using var watch = MainWindowVM.WatchExclusions(engine, directories);
		engine.FilesEnumerated += (_, _) => directories.Add("backup-*");
		bool comparing = false;
		engine.BuildingHashesDone += (_, _) => comparing = true;
		engine.Progress += (_, progress) => {
			if (comparing && progress.CurrentFile.Length != 0 && progress.CurrentPosition == progress.MaxPosition)
				directories.Add(Path.Combine(directory, "skip"));
		};
		engine.ScanDone += (_, _) => done.TrySetResult();
		engine.ScanAborted += (_, _) => done.TrySetException(engine.LastScanError ?? new InvalidOperationException("Scan aborted."));
		if (incremental) engine.StartIncrementalSearch();
		else engine.StartSearch();
		await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
		Assert.Empty(DatabaseUtils.Database.Single(e => e.Path == queued).grayBytes);
		Assert.NotEmpty(DatabaseUtils.Database.Single(e => e.Path == processed).grayBytes);
		Assert.Equal(new[] { a, b }.Order(), engine.Duplicates.Select(item => item.Path).Order());
		directories.Add(Path.Combine(directory, "skip2"));
		engine.PruneExcludedResults();
		Assert.Empty(engine.Duplicates);
		Assert.True(File.Exists(processed));
	}

	static async Task<ScanEngine> ScanVideos(Settings settings, bool incremental = true, Action? afterHashing = null) {
		var engine = new ScanEngine { Settings = settings };
		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		if (afterHashing != null) engine.BuildingHashesDone += (_, _) => afterHashing();
		engine.ScanDone += (_, _) => done.TrySetResult();
		engine.ScanAborted += (_, _) => done.TrySetException(engine.LastScanError ?? new InvalidOperationException("Scan aborted."));
		if (incremental) engine.StartIncrementalSearch();
		else engine.StartSearch();
		await done.Task.WaitAsync(TimeSpan.FromSeconds(45));
		return engine;
	}

	[SkippableFact]
	public async Task IncrementalScan_UnchangedFailedImagesRespectRetryAndChangedIdentity() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		var image = new byte[64 * 64 * 4];
		new Random(17).NextBytes(image);
		var bytes = FfmpegEngine.EncodeJpegFromBgra(image, 64, 64);
		Assert.NotNull(bytes);
		string path = Path.Combine(directory, "cached.jpg");
		File.WriteAllBytes(path, bytes);
		var previous = new FileEntry(path);
		previous.Flags.Set(EntryFlags.ThumbnailError);
		DatabaseUtils.Database.Add(previous);
		DatabaseUtils.SaveDatabase();
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], IncludeImages = true };
		var noRetry = await ScanVideos(settings);
		var cached = Assert.Single(DatabaseUtils.Database);
		Assert.True(cached.Flags.Has(EntryFlags.ThumbnailError));
		Assert.Equal(0, cached.FrameCount);
		Assert.Empty(noRetry.LastIncrementalPaths);
		noRetry.CompleteIncrementalScan();

		settings.AlwaysRetryFailedSampling = true;
		var retry = await ScanVideos(settings);
		Assert.Equal(1, Assert.Single(DatabaseUtils.Database).FrameCount);
		retry.CompleteIncrementalScan();

		settings.AlwaysRetryFailedSampling = false;
		cached = Assert.Single(DatabaseUtils.Database);
		cached.Flags.Set(EntryFlags.ThumbnailError);
		cached.grayBytes.Clear();
		DatabaseUtils.SaveDatabase();
		File.SetLastWriteTimeUtc(path, cached.DateModified.AddMinutes(-2));
		var modified = await ScanVideos(settings);
		Assert.Equal(path, Assert.Single(modified.LastIncrementalPaths));
		var replacement = Assert.Single(DatabaseUtils.Database);
		Assert.False(replacement.Flags.Has(EntryFlags.ThumbnailError));
		Assert.Equal(1, replacement.FrameCount);
		Assert.Equal(File.GetLastWriteTimeUtc(path), replacement.DateModified);
		modified.CompleteIncrementalScan();
	}

	[SkippableFact]
	public async Task ParallelScan_OverlappingRootsPreserveOneChangeAndDoNotDuplicateResults() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		var (settings, original, copy) = await AddCopyAfterInitialScan("included");
		settings.IncludeList.Add(Path.GetDirectoryName(copy)!);
		settings.MaxDegreeOfParallelism = 6;
		for (int i = 0; i < 10; i++)
			Directory.CreateDirectory(Path.Combine(directory, $"other-{i}"));
		await AssertCopyComparedOnce(settings, original, copy);
		Assert.Equal(2, DatabaseUtils.Database.Count);
	}

	[SkippableFact]
	public async Task IncrementalScan_DoesNotHashUnchangedExifImageAgainAfterReload() {
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		var pixels = new byte[32 * 32 * 4];
		for (int offset = 0; offset < pixels.Length; offset += 4) {
			byte value = (byte)(25 + (offset / 4) % 200);
			pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = value;
			pixels[offset + 3] = 255;
		}
		var jpeg = FfmpegEngine.EncodeJpegFromBgra(pixels, 32, 32);
		Assert.NotNull(jpeg);
		// APP1 EXIF IFD0 DateTime tag for 2013:04:05 06:07:08.
		byte[] exif = Convert.FromHexString(
			"FFE1003645786966000049492A0008000000010032010200140000001A00000000000000" +
			"323031333A30343A30352030363A30373A303800");
		string path = Path.Combine(directory, "image.jpg");
		File.WriteAllBytes(path, [.. jpeg.AsSpan(0, 2), .. exif, .. jpeg.AsSpan(2)]);
		var settings = new Settings { CustomDatabaseFolder = directory, IncludeList = [directory], UseExifCreationDate = true };
		var first = await ScanImages(settings);
		Assert.Contains(path, first.LastIncrementalPaths);
		first.CompleteIncrementalScan();
		Assert.True(await ScanEngine.LoadDatabase(directory));
		var cached = Assert.Single(DatabaseUtils.Database);
		var hash = Assert.Single(cached.grayBytes).Value;
		Assert.NotNull(hash);
		Assert.Equal(new DateTime(2013, 4, 5, 6, 7, 8, DateTimeKind.Utc), cached.DateCreated);
		Assert.Equal(File.GetCreationTimeUtc(path), cached.FileCreationTimeUtc);
		Assert.Equal(cached.DateCreated,
			new DuplicateItem(cached, 0f, Guid.Empty, DuplicateFlags.None, useExifCreationDate: true).DateCreated);
		Assert.Equal(cached.FileCreationTimeUtc,
			new DuplicateItem(cached, 0f, Guid.Empty, DuplicateFlags.None, useExifCreationDate: false).DateCreated);

		var second = await ScanImages(settings);
		Assert.Empty(second.LastIncrementalPaths);
		Assert.Same(cached, Assert.Single(DatabaseUtils.Database));
		Assert.Same(hash, Assert.Single(cached.grayBytes).Value);

		static async Task<ScanEngine> ScanImages(Settings settings) {
			var engine = new ScanEngine { Settings = settings };
			var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			engine.BuildingHashesDone += (_, _) => done.TrySetResult();
			engine.ScanAborted += (_, _) => done.TrySetException(engine.LastScanError ?? new InvalidOperationException("Scan aborted."));
			engine.StartIncrementalSearch(searchAndCompare: false);
			await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
			return engine;
		}
	}

	[SkippableFact]
	public async Task AudioReadTimeout_SavesCheckpointWithoutPermanentMediaFailureFlags() {
		Skip.If(!OperatingSystem.IsWindows(), "This fixture uses a Windows named pipe.");
		Skip.If(!ScanEngine.FFmpegExists || !ScanEngine.FFprobeExists, "FFmpeg/FFprobe are unavailable.");
		using var mediaState = new VDF.IntegrationTests.Fixtures.FfmpegStaticStateGuard();
		string pipeName = $"vdf-audio-timeout-{Guid.NewGuid():N}.mp4";
		using var pipe = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.Out,
			1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
		var entry = new FileEntry {
			Path = @"\\.\pipe\" + pipeName,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(10), Streams = [] }
		};
		entry.grayBytes[5] = Enumerable.Repeat((byte)128, 1024).ToArray();
		DatabaseUtils.Database.Add(entry);
		DatabaseUtils.SaveDatabase();
		var engine = new ScanEngine {
			Settings = new Settings {
				CustomDatabaseFolder = directory, IncludeList = [directory], ThumbnailCount = 1,
				IncludeNonExistingFiles = true, ScanAgainstEntireDatabase = true, EnablePartialClipDetection = true
			}
		};
		var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanAborted += (_, _) => completed.TrySetResult();
		engine.BuildingHashesDone += (_, _) => completed.TrySetException(new Exception("A timed-out audio read must remain retryable, not complete hashing."));
		try {
			Task connected = pipe.WaitForConnectionAsync();
			engine.StartSearch(searchAndCompare: false);
			await Task.WhenAny(connected, completed.Task).WaitAsync(TimeSpan.FromSeconds(10));
			await completed.Task.WaitAsync(TimeSpan.FromSeconds(45));
			Assert.True(connected.IsCompletedSuccessfully);
			Assert.IsType<TimeoutException>(engine.LastScanError);
			Assert.True(DatabaseUtils.LoadDatabase());
			var saved = Assert.Single(DatabaseUtils.Database);
			Assert.Null(saved.AudioFingerprint);
			Assert.False(saved.Flags.Any(EntryFlags.AudioFingerprintError | EntryFlags.ThumbnailError));
			Assert.Single(saved.grayBytes);
		}
		finally {
			engine.Stop();
			if (!completed.Task.IsCompleted) await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
		}
	}

	[Fact]
	public async Task GuiConfiguredDatabase_IsLoadedBeforeMaintenance() {
		string other = Path.Combine(directory, "other-db");
		Directory.CreateDirectory(other);
		DatabaseUtils.Database.Add(new FileEntry { Path = Path.Combine(directory, "default.mp4"), FileSize = 11 });
		DatabaseUtils.SaveDatabase();
		Assert.True(DatabaseUtils.LoadDatabase(other, onlyIfNeeded: false));
		DatabaseUtils.Database.Add(new FileEntry { Path = Path.Combine(directory, "custom.mp4"), FileSize = 22 });
		DatabaseUtils.SaveDatabase();
		Assert.True(DatabaseUtils.LoadDatabase(directory, onlyIfNeeded: false));

		SettingsFile.Instance.CustomDatabaseFolder = other;
		Assert.True(await MainWindowVM.EnsureConfiguredDatabase());
		Assert.Equal(22, Assert.Single(DatabaseUtils.Database).FileSize);
		ScanEngine.ClearDatabase();
		Assert.True(DatabaseUtils.LoadDatabase(directory, onlyIfNeeded: false));
		Assert.Equal(11, Assert.Single(DatabaseUtils.Database).FileSize);
	}

	[Fact]
	public void RenameImportedResult_WithoutDatabaseEntry_UpdatesAllResultRows() {
		string source = Write("source.mp4", "imported content");
		string target = Path.Combine(directory, "renamed.mp4");
		var rows = new[] {
			new DuplicateItemVM(new DuplicateItem { Path = source, GroupId = Guid.NewGuid() }),
			new DuplicateItemVM(new DuplicateItem { Path = source, GroupId = Guid.NewGuid() })
		};
		MainWindowVM.RenameResultFile(rows, source, target);
		Assert.False(File.Exists(source));
		Assert.Equal("imported content", File.ReadAllText(target));
		Assert.All(rows, row => Assert.Equal(target, row.ItemInfo.Path));
		Assert.Empty(DatabaseUtils.Database);
	}

	[Fact]
	public async Task CompareOnly_LoadsRequestedDatabaseAndRecoversUsableDarkMarkedCache() {
		byte[] frame = Enumerable.Range(0, 1024).Select(index => (byte)(40 + index * 13 % 180)).ToArray();
		foreach (string name in new[] { "first.mp4", "second.mp4" }) {
			var entry = new FileEntry {
				Path = Path.Combine(directory, name),
				mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(2), Streams = [] },
				Flags = EntryFlags.TooDark
			};
			foreach (float position in new[] { 1f / 3f, 2f / 3f })
				entry.grayBytes[entry.GetGrayBytesIndex(position)] = frame;
			DatabaseUtils.Database.Add(entry);
		}
		DatabaseUtils.SaveDatabase();
		string other = Path.Combine(directory, "other");
		Directory.CreateDirectory(other);
		Assert.True(DatabaseUtils.LoadDatabase(other, onlyIfNeeded: false));
		var engine = new ScanEngine {
			Settings = new Settings {
				CustomDatabaseFolder = directory, ThumbnailCount = 2,
				IncludeNonExistingFiles = true, ScanAgainstEntireDatabase = true, UsePHashing = true
			}
		};
		var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => complete.TrySetResult();
		engine.ScanAborted += (_, _) => complete.TrySetException(engine.LastScanError ?? new Exception("Comparison aborted."));
		engine.StartCompare();
		await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
		Assert.Equal(2, engine.Duplicates.Count);
		Assert.True(DatabaseUtils.LoadDatabase());
		Assert.All(DatabaseUtils.Database, entry => Assert.False(entry.Flags.Has(EntryFlags.TooDark)));
	}

	[Fact]
	public void OfflineExclusions_RespectRunningGuiAndPreserveMedia() {
		string ignored = Directory.CreateDirectory(Path.Combine(directory, "ignore")).FullName;
		string video = Write(Path.Combine("ignore", "a.mp4"), "video untouched");
		string picture = Write(Path.Combine("ignore", "b.jpg"), "image untouched");
		string other = Write("retained.mp4", "keep");
		foreach (string file in new[] { video, picture, other }) {
			var entry = new FileEntry(file);
			entry.grayBytes[1] = new byte[1024];
			DatabaseUtils.Database.Add(entry);
		}
		DatabaseUtils.SaveDatabase();
		string path = Path.Combine(directory, "ScannedFiles.db");
		long before = new FileInfo(path).Length;
		string settings = Path.Combine(directory, "Settings.json");
		File.WriteAllText(settings, System.Text.Json.JsonSerializer.Serialize(new {
			CustomDatabaseFolder = directory, Blacklists = new[] { ignored }
		}));
		using (var active = ExclusionMaintenance.EnterGui(settings)) {
			Assert.NotNull(active);
			Assert.NotEqual(0, ExclusionMaintenance.Run(settings));
			Assert.Equal(before, new FileInfo(path).Length);
		}
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
		Assert.True(new FileInfo(path).Length < before);
		Assert.True(DatabaseUtils.LoadDatabase(directory, onlyIfNeeded: false));
		Assert.Equal(other, Assert.Single(DatabaseUtils.Database).Path);
		Assert.Equal("video untouched", File.ReadAllText(video));
		Assert.Equal("image untouched", File.ReadAllText(picture));
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
	}

	[Fact]
	public async Task WebMove_PersistsNewDatabasePath() {
		string source = Write("source.mp4", "source content");
		string keeper = Write("keeper.mp4", "keeper content");
		string destination = Path.Combine(directory, "destination");
		Directory.CreateDirectory(destination);
		var row = new DuplicateItem { Path = source, GroupId = Guid.NewGuid() };
		using var service = Service(row, new DuplicateItem { Path = keeper, GroupId = row.GroupId });
		DatabaseUtils.Database.Add(new FileEntry(source));
		DatabaseUtils.SaveDatabase();

		FileOpResult moved = await service.MoveItemsAsync([row], destination);

		Assert.Equal(1, moved.Done);
		Assert.Equal(0, moved.Failed);
		string target = Path.Combine(destination, "source.mp4");
		Assert.Equal("source content", File.ReadAllText(target));
		Assert.False(File.Exists(source));
		Assert.True(DatabaseUtils.LoadDatabase());
		Assert.Equal(target, Assert.Single(DatabaseUtils.Database).Path);
	}

	[Fact]
	public async Task WebLinkFailure_RetainsOriginalAndReportsFailure() {
		if (!OperatingSystem.IsWindows()) return;
		string source = Write("source.mp4", "irreplaceable content");
		string keeper = Write("keeper.mp4", "keeper content");
		var row = new DuplicateItem { Path = source, GroupId = Guid.NewGuid() };
		using var service = Service(row, new DuplicateItem { Path = keeper, GroupId = row.GroupId });
		using (var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)) {
			var result = await service.CreateLinksAsync([row], hardLinks: true);
			Assert.Equal(0, result.Done);
			Assert.Equal(1, result.Failed);
		}
		Assert.Equal("irreplaceable content", File.ReadAllText(source));
		Assert.Equal(2, service.Duplicates.Count);
		Assert.Empty(Directory.GetFiles(directory, ".vdf-link-*"));
	}

	[Fact]
	public async Task WebCleanup_AwaitsPersistenceAndPropagatesSaveFailure() {
		using var service = Service();
		DatabaseUtils.Database.Add(new FileEntry { Path = Path.Combine(directory, "missing.mp4") });
		DatabaseUtils.SaveDatabase();
		int removed = await service.CleanDatabaseAsync();
		Assert.Equal(1, removed);
		Assert.False(service.FileOpRunning);
		Assert.True(DatabaseUtils.LoadDatabase());
		Assert.Empty(DatabaseUtils.Database);

		Directory.CreateDirectory(Path.Combine(directory, "ScannedFiles_new.db"));
		await Assert.ThrowsAsync<DatabaseSaveException>(() => service.CleanDatabaseAsync());
		Assert.False(service.FileOpRunning);
	}

	[Fact]
	public void WebAutomaticSelection_ClearsAnAlreadySelectedKeeper() {
		Guid group = Guid.NewGuid();
		var first = new DuplicateItem { Path = Path.Combine(directory, "large.mp4"), GroupId = group,
			SizeLong = 300, BitRateKbs = 100, DateCreated = new DateTime(2026, 1, 1) };
		var second = new DuplicateItem { Path = Path.Combine(directory, "small.mp4"), GroupId = group,
			SizeLong = 100, BitRateKbs = 50, DateCreated = new DateTime(2026, 2, 1) };
		using var service = Service(first, second);
		var page = new VDF.Web.Components.Pages.Results();
		var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
		typeof(VDF.Web.Components.Pages.Results).GetProperty("Scan", flags)!.SetValue(page, service);
		var selected = (HashSet<DuplicateItem>)typeof(VDF.Web.Components.Pages.Results).GetField("_selected", flags)!.GetValue(page)!;
		selected.Add(first);
		typeof(VDF.Web.Components.Pages.Results).GetMethod("KeepBest", flags)!.Invoke(page, [new List<DuplicateItem> { first, second }]);
		Assert.DoesNotContain(first, selected);
		Assert.Contains(second, selected);

		var auto = typeof(VDF.Web.Components.Pages.Results).GetMethod("AutoSelect", flags)!;
		var modeType = auto.GetParameters()[0].ParameterType;
		auto.Invoke(page, [Enum.Parse(modeType, "SmallestFile")]);
		auto.Invoke(page, [Enum.Parse(modeType, "Oldest")]);
		Assert.Single(selected);
		Assert.Contains(first, selected);
		Assert.DoesNotContain(second, selected);
	}

	ScanService Service(params DuplicateItem[] items) {
		var service = new ScanService(new WebSettingsService());
		service.Settings.CustomDatabaseFolder = directory;
		var engine = (ScanEngine)typeof(ScanService).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
		engine.Duplicates.UnionWith(items);
		return service;
	}

	DuplicateItemVM Row(string name, Guid group) => new(new DuplicateItem {
		Path = Path.Combine(directory, name), GroupId = group, SizeLong = 100,
		Similarity = 99, DateCreated = new DateTime(2026, 1, 1)
	});

	string Write(string name, string content) {
		string path = Path.Combine(directory, name);
		File.WriteAllText(path, content);
		return path;
	}

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		SettingsFile.Instance.CustomDatabaseFolder = previousGuiDatabaseFolder;
		CoreUtils.CurrentFolder = previousCurrentFolder;
		Directory.Delete(directory, recursive: true);
	}
}
