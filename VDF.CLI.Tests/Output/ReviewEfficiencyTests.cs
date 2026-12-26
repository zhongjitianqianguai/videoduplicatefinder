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
using System.Text;
using System.Text.Json;
using VDF.CLI.Commands;
using VDF.CLI.Output;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Output;

public sealed class ReviewEfficiencyTests : IDisposable {
	readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vdf-review-batch-");

	VideoReviewFileIdentity Source(string name) {
		var path = Path.Combine(directory.FullName, name);
		File.WriteAllText(path, "synthetic");
		return VideoReviewFileIdentity.FromFile(new FileInfo(path), PersistentDeepReviewRunner.AlgorithmVersion);
	}

	static VideoReviewFeatureCacheEntry FlatEntry(VideoReviewFileIdentity identity, byte color) {
		var frame = new byte[VideoReviewFeatureCache.FrameByteLength];
		Array.Fill(frame, color);
		return new(identity, Enumerable.Repeat(frame, VideoReviewFeatureCache.FrameCount).ToArray(),
			[0xff, 0xd8, 0xff, color, 0xff, 0xd9]);
	}

	[Fact]
	public async Task PairPassSharesDecodedFramesButVerifiesReplacementAndDamage() {
		var cache = new VideoReviewFeatureCache(directory.FullName, decodedBudget: 400_000);
		var a = Source("a.mp4");
		var b = Source("b.mp4");
		cache.Save(FlatEntry(a, 12));
		cache.Save(FlatEntry(b, 25));
		var reads = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => cache.Load(a, false))));
		var initial = Assert.IsType<VideoReviewFeatureCacheEntry>(reads[0]);
		Assert.All(reads, value => Assert.Same(initial, value));
		Assert.NotNull(cache.Load(b, false));
		var reloaded = Assert.IsType<VideoReviewFeatureCacheEntry>(cache.Load(a, false));
		Assert.NotSame(initial, reloaded);
		Assert.Equal(12, reloaded.GrayFrames[0][0]);
		cache.Save(FlatEntry(a, 99));
		Assert.Equal(99, cache.Load(a, false)!.GrayFrames[0][0]);

		string file = cache.GetCacheFilePath(a);
		var time = File.GetLastWriteTimeUtc(file);
		byte[] data = File.ReadAllBytes(file);
		data[40] ^= 0x23;
		File.WriteAllBytes(file, data);
		File.SetLastWriteTimeUtc(file, time);
		Assert.Null(cache.Load(a, false));
	}

	[Fact]
	public async Task DecisionBatchKeepsRecordsAfterTornTailAndUsesLastLine() {
		string path = Path.Combine(directory.FullName, "history.jsonl");
		await File.WriteAllTextAsync(path, "{\"PathA\":\"torn");
		var batch = Enumerable.Range(0, 64).Select(i => new DeepReviewPairRecord {
			PathA = "a", PathB = "b" + i, FileSizeA = i
		}).ToList();
		batch.Add(new DeepReviewPairRecord { PathA = "b0", PathB = "a", FileSizeA = 500 });
		await LongTermReviewDecisionStore.AppendAsync(path, batch);
		var current = await LongTermReviewDecisionStore.LoadCurrentWithStatsAsync(path);
		Assert.Equal(1, current.SkippedCorruptLines);
		Assert.Equal(65, current.ValidRecordLines);
		Assert.Equal(64, current.Records.Count);
		Assert.Equal(500, current.Records[new PathPair("a", "b0")].FileSizeA);
		Assert.False(PersistentDeepReviewRunner.NeedsDecisionCompaction(current, 30, 30));
		string damaged = await File.ReadAllTextAsync(path);
		await new LongTermReviewDecisionStore(path).CompactDecisionsAsync();
		Assert.Equal(damaged, await File.ReadAllTextAsync(path));
		current.SkippedCorruptLines = 0;
		Assert.False(PersistentDeepReviewRunner.NeedsDecisionCompaction(current, 100, 1));
		Assert.True(PersistentDeepReviewRunner.NeedsDecisionCompaction(current, 30, 30));
	}

	[Theory]
	[InlineData("")]
	[InlineData("\r")]
	[InlineData("\n")]
	[InlineData("\r\n")]
	public async Task CompleteFinalRecordStaysSeparateOnAppendAndCompaction(string ending) {
		string path = Path.Combine(directory.FullName, "history.jsonl");
		var store = new LongTermReviewDecisionStore(path);
		var original = new DeepReviewPairRecord { PathA = "a", PathB = "b", FileSizeA = 123 };
		var reviewed = new LongTermReviewQueueEntry { PathA = "a", PathB = "b", Status = "reviewed" };
		await File.WriteAllTextAsync(path, JsonSerializer.Serialize(original,
			CheckpointJsonContext.Default.DeepReviewPairRecord) + ending);
		await File.WriteAllTextAsync(store.ManualQueuePath, JsonSerializer.Serialize(reviewed,
			CheckpointJsonContext.Default.LongTermReviewQueueEntry) + ending);
		await store.AppendDecisionAsync(new DeepReviewPairRecord { PathA = "c", PathB = "d" });
		await store.AppendManualQueueAsync(new LongTermReviewQueueEntry { PathA = "c", PathB = "d" });
		Assert.Equal(2, File.ReadAllLines(path).Length);
		Assert.Equal(2, File.ReadAllLines(store.ManualQueuePath).Length);
		await store.CompactAsync();
		var decisions = await store.LoadDecisionsAsync();
		var queue = LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath);
		Assert.Equal(2, decisions.Count);
		Assert.Equal(2, queue.Count);
		Assert.Equal(123, decisions[new PathPair("a", "b")].FileSizeA);
		Assert.Equal("reviewed", queue[new PathPair("a", "b")].Status);
	}

	[Fact]
	public async Task QueueMaintenanceRepairsMissingTerminatorOnceAndProtectsTornRecord() {
		var store = new LongTermReviewDecisionStore(Path.Combine(directory.FullName, "history.jsonl"));
		var reviewed = new LongTermReviewQueueEntry { PathA = "a", PathB = "b", Status = "reviewed" };
		var path = store.ManualQueuePath;
		await File.WriteAllTextAsync(path, JsonSerializer.Serialize(reviewed,
			CheckpointJsonContext.Default.LongTermReviewQueueEntry));
		await store.EnsureManualReviewQueueEntriesAsync([], sourceProbe: _ => QueueSourceAvailability.Present);
		Assert.EndsWith("\n", await File.ReadAllTextAsync(path));
		var old = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
		File.SetLastWriteTimeUtc(path, old);
		await store.EnsureManualReviewQueueEntriesAsync([], sourceProbe: _ => QueueSourceAvailability.Present);
		Assert.Equal(old, File.GetLastWriteTimeUtc(path));
		await File.AppendAllTextAsync(path, "{\"PathA\":\"torn");
		await store.AppendManualQueueAsync(new LongTermReviewQueueEntry { PathA = "c", PathB = "d" });
		var content = await File.ReadAllTextAsync(path);
		Assert.Equal(2, LongTermReviewDecisionStore.LoadManualReviewQueue(path).Count);
		await Assert.ThrowsAsync<InvalidDataException>(() => store.CompactAsync());
		Assert.Equal(content, await File.ReadAllTextAsync(path));
	}

	[Fact]
	public async Task ReviewRunnerPersistsFullAndPartialBatchesAndReusesHistoryAndQueue() {
		var cache = new VideoReviewFeatureCache(directory.FullName);
		var group = Guid.NewGuid();
		var items = new List<GuiScanResultItem>();
		for (int i = 0; i < 12; i++) {
			string name = i + ".mp4";
			var identity = Source(name);
			cache.Save(FlatEntry(identity, (byte)i));
			items.Add(new GuiScanResultItem { ItemInfo = new DuplicateItem {
				GroupId = group, Path = Path.Combine(directory.FullName, name),
				FrameSize = "160x90", Duration = TimeSpan.FromMinutes(1)
			} });
		}
		var package = Package(items, legacy: false);
		var output = directory.CreateSubdirectory("job");
		var decisions = new FileInfo(Path.Combine(directory.FullName, "decisions.jsonl"));
		var queue = Path.Combine(directory.FullName, "manual-review-queue.jsonl");
		var plan = new DeepReviewPlan(package, output, 1,
			DeepReviewCommand.CollectCandidatePairs(items.Select(row => row.ItemInfo!)), decisions, directory);
		var runner = new PersistentDeepReviewRunner();
		Assert.Equal(0, await runner.RunAsync(plan, default));
		Assert.Equal(66, File.ReadAllLines(decisions.FullName).Length);
		Assert.Equal(66, File.ReadAllLines(queue).Length);
		var records = LongTermReviewDecisionStore.LoadCurrent(decisions.FullName);
		Assert.All(records.Values, row => {
			Assert.False(row.AppliedAsExclusion);
			Assert.Equal(PairDisposition.ManualReview, row.EffectiveDisposition);
		});
		var past = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
		File.SetLastWriteTimeUtc(decisions.FullName, past);
		File.SetLastWriteTimeUtc(queue, past);
		Assert.Equal(0, await runner.RunAsync(plan, default));
		Assert.Equal(past, File.GetLastWriteTimeUtc(decisions.FullName));
		Assert.Equal(past, File.GetLastWriteTimeUtc(queue));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StreamedGroupQueriesMatchFullReadForInterleavedRowsAndExtractThumbnails(bool legacy) {
		var id = Guid.NewGuid();
		var other = Guid.NewGuid();
		var last = Guid.NewGuid();
		var input = Package([
			new() { ItemInfo = new() { GroupId = other, Path = "v.mp4", Similarity = 99f } },
			new() { Checked = true, ThumbnailKey = "b", ItemInfo = new() {
				GroupId = id, Path = "selected.mp4", Similarity = 96.321f, AiUpscaleReason = new string('x', 75_000) } },
			new() { ItemInfo = null },
			new() { ItemInfo = new() { GroupId = last, Path = "v.mp4", Similarity = 96.321f } },
			new() { ThumbnailKey = "a", ItemInfo = new() {
				GroupId = id, Path = "still.jpg", IsImage = true, Similarity = 98.565f } }
		], legacy, previews: true);
		var all = await ScanResultsPackageReader.ReadAsync(input);
		var listed = ScanResultsPackageReader.ReadGroups(input, null, 2, true, default);
		Assert.Empty(listed.Rows);
		Assert.Equal(3, listed.TotalGroups);
		Assert.Equal(4, listed.ItemCount);
		Assert.Equal(3, listed.Paths!.Count);
		var reference = ResultsCommand.SummarizeGroups(all).Take(2).ToList();
		Assert.Equal(ResultsCommand.FormatGroupList(reference, ResultsCommand.PackageOutputFormat.Json, 3),
			ResultsCommand.FormatGroupList(listed.Groups, ResultsCommand.PackageOutputFormat.Json, 3));
		var query = ScanResultsPackageReader.ReadGroups(input, id, 1, false, default);
		Assert.Empty(query.Groups);
		Assert.Null(query.Paths);
		Assert.Equal(2, query.ItemCount);
		Assert.Equal(75_000, query.Rows[0].ItemInfo!.AiUpscaleReason.Length);
		Assert.True(query.Rows[0].Checked);
		var destination = new DirectoryInfo(Path.Combine(directory.FullName, "thumbnails"));
		var result = await ScanResultsPackageReader.ExtractGroupThumbnailsAsync(input, query.Rows, id, destination, default);
		Assert.Equal(2, result.ExtractedCount);
		Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(Path.Combine(destination.FullName, "001.bin")));
		Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(destination.FullName, "002.bin")));
	}

	[Fact]
	public void GroupQueryDoesNotAcceptTruncatedTrailingJson() {
		var id = Guid.NewGuid();
		string path = Path.Combine(directory.FullName, "invalid.zip");
		var json = JsonSerializer.Serialize(new GuiScanResultItem { ItemInfo = new() { GroupId = id } },
			GuiPackageJsonContext.Default.GuiScanResultItem);
		byte[] truncated = Encoding.UTF8.GetBytes("[" + json + ",{");
		using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
		using (var stream = zip.CreateEntry("scan.json").Open()) {
			stream.Write(truncated);
		}
		var error = Assert.ThrowsAny<JsonException>(() =>
			ScanResultsPackageReader.ReadGroups(new FileInfo(path), id, 1, false, default));
		// Utf8JsonReader reports the byte after the truncated second object.
		Assert.Equal(0L, error.LineNumber);
		Assert.Equal((long)truncated.Length, error.BytePositionInLine);
	}

	FileInfo Package(List<GuiScanResultItem> rows, bool legacy, bool previews = false) {
		string path = Path.Combine(directory.FullName, "input.zip");
		using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
		using (var stream = archive.CreateEntry("scan.json", legacy ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open()) {
			if (legacy) JsonSerializer.Serialize(stream, rows, CliJsonContext.Default.ListGuiScanResultItem);
			else JsonSerializer.Serialize(stream, new GuiScanResultsEnvelope { Items = rows, Version = 1 },
				GuiPackageJsonContext.Default.GuiScanResultsEnvelope);
		}
		if (previews) {
			using (var pack = archive.CreateEntry("thumbs.pack").Open()) pack.Write([1,2,3,4,5,6]);
			using (var index = archive.CreateEntry("thumbs.idx").Open())
				index.Write("""{"a":{"Item1":0,"Item2":3},"b":{"Item1":3,"Item2":3}}"""u8);
			archive.CreateEntry("review/pairs.jsonl");
		}
		return new FileInfo(path);
	}

	public void Dispose() => directory.Delete(recursive: true);
}
