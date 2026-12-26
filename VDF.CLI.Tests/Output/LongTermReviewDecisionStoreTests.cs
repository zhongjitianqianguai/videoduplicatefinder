// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or (at your
//     option) any later version.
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
using VDF.CLI.Output;
using VDF.Core.Utils;

namespace VDF.CLI.Tests.Output;

public sealed class LongTermReviewDecisionStoreTests : IDisposable {
	readonly string directory = Path.Combine(Path.GetTempPath(), $"vdf-long-term-{Guid.NewGuid():N}");

	public LongTermReviewDecisionStoreTests() => Directory.CreateDirectory(directory);

	[Fact]
	public async Task LoadCurrent_UsesUnorderedPairAndSkipsCorruptLines() {
		string path = Path.Combine(directory, "decisions.jsonl");
		DeepReviewPairRecord oldRecord = Record(@"E:\a.mp4", @"E:\b.mp4", "old");
		DeepReviewPairRecord currentRecord = Record(@"E:\b.mp4", @"E:\a.mp4", "current");
		await File.WriteAllTextAsync(path,
			JsonSerializer.Serialize(oldRecord, CheckpointJsonContext.Default.DeepReviewPairRecord) + "\n" +
			"{not-json}\n" +
			JsonSerializer.Serialize(currentRecord, CheckpointJsonContext.Default.DeepReviewPairRecord) + "\n");

		LongTermReviewDecisionLoadResult result =
			VDF.CLI.Output.LongTermReviewDecisionStore.LoadCurrentWithStats(path);

		Assert.Single(result.Records);
		Assert.Equal("current", result.Records[new PathPair(oldRecord.PathA, oldRecord.PathB)].FailureReason);
		Assert.Equal(1, result.SkippedCorruptLines);
		Assert.Equal(3, result.TotalLines);
	}

	[Fact]
	public async Task Import_RawJsonlMergesAndCompactsAtomically() {
		string storePath = Path.Combine(directory, "decisions.jsonl");
		string inputPath = Path.Combine(directory, "pairs.jsonl");
		DeepReviewPairRecord existing = Record(@"E:\a.mp4", @"E:\b.mp4", "existing");
		DeepReviewPairRecord replacement = Record(@"E:\b.mp4", @"E:\a.mp4", "replacement");
		DeepReviewPairRecord added = Record(@"E:\c.mp4", @"E:\d.mp4", "added");
		await File.WriteAllTextAsync(storePath,
			JsonSerializer.Serialize(existing, CheckpointJsonContext.Default.DeepReviewPairRecord) + "\n");
		await File.WriteAllTextAsync(inputPath,
			JsonSerializer.Serialize(replacement, CheckpointJsonContext.Default.DeepReviewPairRecord) + "\n" +
			"garbage\n" +
			JsonSerializer.Serialize(added, CheckpointJsonContext.Default.DeepReviewPairRecord) + "\n");

		LongTermReviewImportResult result = await VDF.CLI.Output.LongTermReviewDecisionStore.ImportAsync(
			inputPath, storePath);

		Assert.Equal(2, result.ImportedRecordLines);
		Assert.Equal(2, result.ImportedUniquePairs);
		Assert.Equal(1, result.SkippedCorruptLines);
		Assert.Equal(2, result.FinalPairCount);
		Assert.True(result.StoreReplaced);
		Dictionary<PathPair, DeepReviewPairRecord> current =
			VDF.CLI.Output.LongTermReviewDecisionStore.LoadCurrent(storePath);
		Assert.Equal("replacement", current[new PathPair(existing.PathA, existing.PathB)].FailureReason);
		Assert.Equal("added", current[new PathPair(added.PathA, added.PathB)].FailureReason);
		Assert.Equal(2, File.ReadAllLines(storePath).Length);
	}

	[Fact]
	public async Task Import_ZipReadsReviewPairsJsonl() {
		string zipPath = Path.Combine(directory, "reviewed.zip");
		string storePath = Path.Combine(directory, "decisions.jsonl");
		DeepReviewPairRecord record = Record(@"E:\zip-a.mp4", @"E:\zip-b.mp4", "zip");
		await using (var file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
		using (var zip = new ZipArchive(file, ZipArchiveMode.Create)) {
			ZipArchiveEntry entry = zip.CreateEntry("review/pairs.jsonl");
			await using Stream stream = entry.Open();
			await using var writer = new StreamWriter(stream);
			await writer.WriteLineAsync(JsonSerializer.Serialize(
				record, CheckpointJsonContext.Default.DeepReviewPairRecord));
		}

		LongTermReviewImportResult result = await VDF.CLI.Output.LongTermReviewDecisionStore.ImportAsync(
			zipPath, storePath);

		Assert.Equal(1, result.ImportedRecordLines);
		Assert.Equal(1, result.FinalPairCount);
		Assert.Equal("zip", VDF.CLI.Output.LongTermReviewDecisionStore.LoadCurrent(storePath)
			.Single().Value.FailureReason);
	}

	[Fact]
	public async Task QueueUpdate_PreservesRequiredEvidenceFieldsAndLastWins() {
		string path = Path.Combine(directory, "manual-review-queue.jsonl");
		var first = new LongTermReviewQueueEntry {
			PathA = @"E:\a.mp4", PathB = @"E:\b.mp4",
			ContactSheetPathA = @"C:\cache\a.jpg", ContactSheetPathB = @"C:\cache\b.jpg",
			FileSizeA = 10, LastWriteTimeUtcTicksA = 11, FileSizeB = 20, LastWriteTimeUtcTicksB = 21,
			EffectiveRelation = "Unknown", EffectiveDisposition = "ManualReview", Confidence = 0.4,
			Priority = 0, Status = "pending"
		};
		var second = new LongTermReviewQueueEntry {
			PathA = first.PathB, PathB = first.PathA,
			ContactSheetPathA = @"C:\cache\b2.jpg", ContactSheetPathB = @"C:\cache\a2.jpg",
			EffectiveRelation = "Unrelated", EffectiveDisposition = "ManualReview",
			Confidence = 0.7, Priority = 1, Status = "pending"
		};

		await VDF.CLI.Output.LongTermReviewDecisionStore.WriteManualReviewQueueAsync(path, [first]);
		await VDF.CLI.Output.LongTermReviewDecisionStore.UpdateManualReviewQueueAsync(path, [second]);

		Dictionary<PathPair, LongTermReviewQueueEntry> current =
			VDF.CLI.Output.LongTermReviewDecisionStore.LoadManualReviewQueue(path);
		LongTermReviewQueueEntry actual = Assert.Single(current).Value;
		Assert.Equal(second.ContactSheetPathA, actual.ContactSheetPathA);
		Assert.Equal(second.EffectiveRelation, actual.EffectiveRelation);
		Assert.Equal(second.Confidence, actual.Confidence);
	}

	static DeepReviewPairRecord Record(string pathA, string pathB, string reason) => new() {
		AlgorithmVersion = 2,
		PathA = pathA,
		PathB = pathB,
		Status = "completed",
		FailureReason = reason,
		CompletedAtUtc = DateTimeOffset.UtcNow
	};

	public void Dispose() {
		if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
	}
}
