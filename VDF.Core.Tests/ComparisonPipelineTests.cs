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
using VDF.Core.Utils;

namespace VDF.Core.Tests;

[CollectionDefinition(nameof(ComparisonPipelineTests), DisableParallelization = true)]
public sealed class ComparisonPipelineCollection { }

[Collection(nameof(ComparisonPipelineTests))]
public sealed class ComparisonPipelineTests : IDisposable {
	readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vdf-comparison-");
	readonly ScanEngine engine = new();

	public ComparisonPipelineTests() {
		Assert.True(DatabaseUtils.LoadDatabase(directory.FullName, onlyIfNeeded: false));
		engine.Settings.CustomDatabaseFolder = directory.FullName;
		engine.Settings.ScanAgainstEntireDatabase = true;
		engine.Settings.IncludeNonExistingFiles = true;
		engine.Settings.ThumbnailCount = 1;
		engine.Settings.MaxDegreeOfParallelism = 1;
		engine.Settings.DatabaseCheckpointIntervalMinutes = 0;
		engine.EnsureThumbnailPositions();
	}

	public void Dispose() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.InvalidateLoadedDatabaseState();
		directory.Delete(true);
	}

	FileEntry Add(string name, byte[] frame, double seconds = 0) {
		var entry = new FileEntry {
			Path = Path.Combine(directory.FullName, name),
			IsImage = seconds == 0,
			invalid = false,
			mediaInfo = new() { Duration = TimeSpan.FromSeconds(seconds), Streams = [] }
		};
		entry.grayBytes[seconds / 2] = frame;
		entry.PHashes[seconds / 2] = 42;
		Assert.True(DatabaseUtils.Database.Add(entry));
		return entry;
	}

	void SetChanged(params FileEntry[] changed) {
		// Isolate the in-memory comparison from the FFmpeg and enumeration phases.
		typeof(ScanEngine).GetField("incrementalScanActive", BindingFlags.Instance | BindingFlags.NonPublic)!
			.SetValue(engine, true);
		Assert.IsType<HashSet<string>>(engine.LastIncrementalPaths).UnionWith(changed.Select(e => e.Path));
	}

	[Fact]
	public void ChangedCandidates_VisitOnlyLaterPairsWithAChangedEndpoint() {
		var candidates = new ScanEngine.ComparisonCandidates();
		const int count = 8000;
		for (int i = 0; i < count; i++)
			candidates.Add(new FileEntry { compareIndex = i * 2 }, i == count - 1);
		int visited = 0;
		foreach (var row in candidates.All) {
			foreach (var later in candidates.After(row.compareIndex, row != candidates.All[^1])) {
				Assert.Same(candidates.All[^1], later);
				Assert.True(later.compareIndex > row.compareIndex);
				visited++;
			}
		}
		Assert.Equal(count - 1, visited);
	}

	[Theory]
	[InlineData(10, true)]
	[InlineData(10, false)]
	[InlineData(5000, false)]
	public void Incremental_FindsOnlyChangedPairs_IncludingDenseBuckets(int count, bool image) {
		var one = Enumerable.Repeat((byte)54, 1024).ToArray();
		var other = Enumerable.Repeat((byte)202, 1024).ToArray();
		double duration = image ? 0 : 14400;
		string ext = image ? ".png" : ".mp4";
		var first = Add("first" + ext, one, duration);
		for (int i = 0; i < count - 2; i++)
			Add(i + ext, other, duration);
		var last = Add("last" + ext, one, duration);
		SetChanged(last);
		engine.ScanForDuplicates();
		Assert.Equal(new[] { first.Path, last.Path }, engine.Duplicates.Select(d => d.Path).Order().ToArray());
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.All(engine.Duplicates, d => {
			Assert.Equal(100f, d.Similarity);
			Assert.Equal(-1L, d.SizeLong);
		});
		Assert.All(DatabaseUtils.Database, e => Assert.Null(e.compareGray));
	}

	[Fact]
	public void CandidateIndex_StillRejectsVariantsAndReversedPairsBeforeClustering() {
		var same = Enumerable.Repeat((byte)100, 1024).ToArray();
		var original = Add("movie.png", same);
		var processed = Add("movie.lada.png", same);
		var unrelated = Add("other.png", same);
		string Alias(string path) => PathComparer.ForCurrentPlatform.Equals("a", "A") ? path.ToUpperInvariant() : path;
		engine.PairBlacklist.Add(new PathPair(Alias(unrelated.Path), Alias(original.Path)));
		engine.PairBlacklist.Add(new PathPair(Alias(unrelated.Path), Alias(processed.Path)));
		engine.ScanForDuplicates();
		Assert.Empty(engine.Duplicates);
		engine.PairBlacklist.Remove(new PathPair(processed.Path, unrelated.Path));
		engine.ScanForDuplicates();
		Assert.Equal(new[] { processed.Path, unrelated.Path }.Order(), engine.Duplicates.Select(item => item.Path).Order());
	}

	[Fact]
	public void Incremental_PreservesMirrorDirectionAndPairBlacklist() {
		var frame = new byte[1024];
		new Random(5588).NextBytes(frame);
		var first = Add("left.png", frame);
		var rejected = Add("blocked.png", frame);
		var changed = Add("right.png", GrayBytesUtils.FlipGrayScale(frame));
		engine.Settings.CompareHorizontallyFlipped = true;
		engine.PairBlacklist.Add(new PathPair(changed.Path, rejected.Path));
		SetChanged(changed);
		engine.ScanForDuplicates();
		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Equal(DuplicateFlags.None, engine.Duplicates.Single(d => d.Path == first.Path).Flags);
		Assert.Equal(DuplicateFlags.Flipped, engine.Duplicates.Single(d => d.Path == changed.Path).Flags);
	}

	[Fact]
	public void LiveExclusionAfterFirstRow_RemovesAlreadyGroupedMember() {
		var frame = new byte[1024];
		var first = Add("first.png", frame);
		var excluded = Add(Path.Combine("excluded", "skip.png"), frame);
		var last = Add("last.png", frame);
		engine.Progress += (_, progress) => {
			if (progress.CurrentPosition == 1)
				engine.LiveBlacklist = new ScanEngine.LiveExclusions([excluded.Folder]);
		};
		engine.ScanForDuplicates();
		Assert.Equal(new[] { first.Path, last.Path }, engine.Duplicates.Select(i => i.Path).Order().ToArray());
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(4)]
	public async Task PartialComparison_OverlappingAudioMatches_KeepLongestSource(int parallelism) {
		var longest = Add("longest.mp4", new byte[1024], 200);
		var other = Add("other.mp4", new byte[1024], 150);
		var clip = Add("clip.mp4", new byte[1024], 30);
		longest.AudioFingerprint = Enumerable.Repeat(1u, 200).ToArray();
		other.AudioFingerprint = Enumerable.Repeat(2u, 150).ToArray();
		clip.AudioFingerprint = Enumerable.Range(10, 30).Select(i => (uint)i).ToArray();
		clip.AudioFingerprint.CopyTo(longest.AudioFingerprint, 100);
		clip.AudioFingerprint.CopyTo(other.AudioFingerprint, 10);
		engine.Settings.MaxDegreeOfParallelism = parallelism;
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipRequireVisualMatch = false;
		engine.Settings.PartialClipSimilarityThreshold = 1.0;
		DatabaseUtils.SaveDatabase();
		var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => completed.TrySetResult(true);
		engine.ScanAborted += (_, _) => completed.TrySetResult(false);
		try {
			engine.StartCompare();
			Assert.True(await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)), engine.LastScanError?.ToString());
			Assert.Equal(2, engine.Duplicates.Count);
			Assert.Contains(engine.Duplicates, d => d.Path == longest.Path);
			var match = engine.Duplicates.Single(d => d.Path == clip.Path);
			Assert.Equal(DuplicateFlags.PartialClip, match.Flags);
			Assert.Equal(TimeSpan.FromSeconds(100), match.PartialClipOffset);
		}
		finally {
			if (!completed.Task.IsCompleted) {
				engine.Stop();
				await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
			}
		}
	}

	[Fact]
	public void DurationKeys_VisitPopulatedSecondsOnly_AndRespectBothEndpoints() {
		Assert.Equal(new[] { 11520, 14400, 17280 },
			ScanEngine.DurationBucketRange([100, 11520, 14400, 17280, 17281], 14400, 2880).ToArray());
		Assert.Empty(ScanEngine.DurationBucketRange([2, 4], 3.5, 0).ToArray());
		var frame = new byte[1024];
		var source = Add("source.mp4", frame, 120);
		var edge = Add("edge.mp4", frame, 100);
		Add("outside.mp4", frame, 99);
		SetChanged(source);
		engine.ScanForDuplicates();
		Assert.Equal(new[] { edge.Path, source.Path }, engine.Duplicates.Select(d => d.Path).Order().ToArray());
	}

	[Fact]
	public void DurationTolerance_IsAppliedPerVideoAtComparisonSnapshot() {
		var frame = Enumerable.Repeat((byte)96, 1024).ToArray();
		var source = Add("tolerance-source.mp4", frame, 100);
		var near = Add("tolerance-near.mp4", frame, 104);
		Add("tolerance-far.mp4", frame, 112);
		engine.Settings.PercentDurationDifference = 1;
		engine.Settings.DurationDifferenceMinSeconds = 5;
		engine.Settings.DurationDifferenceMaxSeconds = 10;

		engine.ScanForDuplicates();

		Assert.Equal(new[] { near.Path, source.Path },
			engine.Duplicates.Select(d => d.Path).Order().ToArray());
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task CompareImages_PauseBlocksCompletion_ResumeOrCancelClearsSnapshots(bool stop) {
		var rng = new Random(318);
		for (int i = 0; i < 512; i++) {
			var frame = new byte[1024];
			rng.NextBytes(frame);
			Add($"{i}.png", frame);
			if (i == 0) Add("copy.png", frame);
		}
		DatabaseUtils.SaveDatabase();
		var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		int progress = 0;
		engine.Progress += (_, args) => {
			if (string.IsNullOrEmpty(args.CurrentFile)) return;
			if (Interlocked.Increment(ref progress) != 1) return;
			engine.Pause();
			paused.TrySetResult();
		};
		engine.ScanDone += (_, _) => completed.TrySetResult(true);
		engine.ScanAborted += (_, _) => completed.TrySetResult(false);
		try {
			engine.StartCompare();
			await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
			await Task.Delay(100);
			Assert.False(completed.Task.IsCompleted);
			Assert.Equal(1, Volatile.Read(ref progress));
			if (stop) engine.Stop();
			else engine.Resume();
			Assert.Equal(!stop, await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
			Assert.Null(engine.LastScanError);
			if (!stop)
				Assert.Equal(new[] { "0.png", "copy.png" }, engine.Duplicates.Select(d => Path.GetFileName(d.Path)).Order().ToArray());
			Assert.All(DatabaseUtils.Database, e => Assert.Null(e.compareGray));
		}
		finally {
			if (!completed.Task.IsCompleted) {
				engine.Stop();
				await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
			}
		}
	}
}

public sealed class ComparisonAlgorithmTests {
	[Fact]
	public void DiskBackedSimilarityGraph_PreservesEveryEdgeAndPruningOrder() {
		using var dense = new ScanEngine.SimilarityGraph(257);
		using var disk = new ScanEngine.SimilarityGraph(257, memoryLimit: 0);
		Assert.False(dense.UsesDisk);
		Assert.True(disk.UsesDisk);
		var random = new Random(4803);
		for (int i = 0; i < 257; i++)
			for (int j = i + 1; j < 257; j++) {
				if (random.Next(100) > 43) continue;
				dense.Connect(i, j);
				disk.Connect(i, j);
			}
		for (int i = 0; i < 257; i++)
			for (int j = 0; j < 257; j++)
				Assert.Equal(dense.Connected(i, j), disk.Connected(i, j));
		var a = Enumerable.Range(0, 257).ToList();
		var b = a.ToList();
		var pause = new PauseTokenSource();
		Assert.Equal(dense.Prune(a, false, pause, default), disk.Prune(b, false, pause, default));
		Assert.Equal(a, b);
	}

	[Fact]
	public void MajorityPruning_MatchesReferenceForRepeatedRemovalsAndTies() {
		var random = new Random(781);
		var pause = new PauseTokenSource();
		for (int n = 3; n <= 70; n++) {
			var graph = new ScanEngine.SimilarityGraph(n);
			var edges = new bool[n, n];
			for (int i = 0; i < n; i++) {
				for (int j = i + 1; j < n; j++) {
					if (random.Next(100) >= n % 4 * 25) continue;
					edges[i, j] = edges[j, i] = true;
					graph.Connect(i, j);
				}
			}
			var vertices = Enumerable.Range(0, n).ToList();
			Check(vertices, false);
			Check(vertices.Where(i => i % 3 != 1).Reverse().ToList(), true);

			void Check(List<int> source, bool component) {
				var expected = source.ToList();
				var removed = new List<int>();
				while (expected.Count >= 2) {
					int first = expected.MinBy(i => expected.Count(j => edges[i, j]));
					if (expected.Count(j => edges[first, j]) >= expected.Count / 2) break;
					removed.Add(first);
					expected.Remove(first);
				}
				var active = source.ToList();
				Assert.Equal(removed, graph.Prune(active, component, pause, default));
				Assert.Equal(expected, active);
			}
		}
	}

	[Fact]
	public void ImagePrefixBound_NeverRejectsAnExactOrThresholdMatch() {
		var rng = new Random(552);
		foreach (int length in new[] { 256, 1024 }) {
			for (int sample = 0; sample < 256; sample++) {
				var a = new byte[length];
				var b = new byte[length];
				rng.NextBytes(a);
				rng.NextBytes(b);
				if (sample % 3 == 0) a.AsSpan(length / 4).CopyTo(b.AsSpan(length / 4));
				if (sample == 0) a.CopyTo(b, 0);
				float exact = GrayBytesUtils.PercentageDifference(a, b);
				foreach (float limit in new[] { 0f, 0.04f, 0.05f, float.BitDecrement(exact), exact, 1f }) {
					float bounded = GrayBytesUtils.BoundedImageDifference(a, b, limit);
					Assert.Equal(exact <= limit, bounded <= limit);
					if (exact <= limit) Assert.Equal(exact, bounded);
				}
			}
		}
	}

	[Fact]
	public void VisualConfirmation_ScanDecisionMatchesDiagnostics_WithMissingFramesAndHashes() {
		var frame = new byte[1024];
		new Random(919).NextBytes(frame);
		foreach (int distance in Enumerable.Range(0, 65)) {
			ulong bits = distance == 64 ? ulong.MaxValue : (1UL << distance) - 1;
			byte[]?[] first = [frame, null, frame, new byte[256], frame];
			byte[]?[] second = [frame, frame, frame, new byte[1024], frame];
			ulong?[] a = [0, 0, null, 0, 0];
			ulong?[] b = [bits, 0, null, 0, bits];
			bool expected = VisualStructureUtils.PassesConfirmation(first, a, second, b, out float hash, out float gradient);
			bool actual = VisualStructureUtils.PassesConfirmation(first, a, second, b, out float boundedHash,
				out float boundedGradient, requireGradientScore: false);
			Assert.Equal(1f, gradient);
			Assert.Equal(expected, actual);
			Assert.Equal(hash, boundedHash);
			Assert.Equal(hash < VisualStructureUtils.MinimumCombinedPHashSimilarity ? 0f : gradient, boundedGradient);
		}
	}

	[Fact]
	public void PartialClipRange_PreservesRatioBoundariesAndChangedOnlyOrder() {
		double[] durations = [200, 100, 95, 94.999, 30, 10, 9.99, 1, 0.9, 0];
		foreach (var subset in new[] { Enumerable.Range(0, durations.Length).ToArray(), new[] { 0, 3, 5, 9 }, Array.Empty<int>() }) {
			foreach (var ratio in new[] { 0d, 0.1, 0.3, 0.95, 1d }) {
				foreach (var source in durations.Where(d => d >= 1)) {
					var expected = subset.Where(j => durations[j] >= 1 &&
						durations[j] / source >= ratio && durations[j] / source < 0.95);
					Assert.Equal(expected.ToArray(), ScanEngine.PartialClipRange(subset, durations, source, ratio).ToArray());
				}
			}
		}
	}

	[Fact]
	public void SlidingWindowCompare_LongChunkBoundaryAndEarliestBestOffset() {
		var rng = new Random(424);
		var clip = Enumerable.Range(0, 65541).Select(_ => (uint)rng.Next()).ToArray();
		var source = new uint[clip.Length + 11];
		clip.CopyTo(source, 7);
		source[7 + 32768] ^= 1;
		source[7 + 65539] ^= 2;
		var result = ScanEngine.SlidingWindowCompare(clip, source, 0.80f);
		Assert.Equal(7, result.offsetBlocks);
		Assert.Equal(1f - 2f / (clip.Length * 32), result.similarity);
		Assert.Equal((1f, 0), ScanEngine.SlidingWindowCompare([10, 20], [10, 20, 10, 20]));
	}

	[Fact]
	public async Task SlidingWindowCompare_StopsWhilePaused() {
		using var cancel = new CancellationTokenSource();
		var pause = new PauseTokenSource { IsPaused = true };
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var task = Task.Run(() => {
			started.SetResult();
			return ScanEngine.SlidingWindowCompare([1, 2], [3, 1, 2], 0.8f, pause, cancel.Token);
		});
		try {
			await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
			await Task.Delay(50);
			Assert.False(task.IsCompleted);
			cancel.Cancel();
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
		}
		finally {
			pause.IsPaused = false;
		}
	}
}
