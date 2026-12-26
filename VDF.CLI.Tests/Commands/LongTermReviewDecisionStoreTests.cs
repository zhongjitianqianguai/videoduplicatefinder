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

using System.CommandLine;
using System.Text.Json;
using VDF.CLI.Commands;
using VDF.CLI.Output;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Commands;

public sealed class LongTermReviewDecisionStoreTests : IAsyncLifetime {
	readonly string _tempDirectory = Path.Combine(
		Path.GetTempPath(), $"vdf-long-term-store-{Guid.NewGuid():N}");
	string DecisionPath => Path.Combine(_tempDirectory, "decisions.jsonl");

	public Task InitializeAsync() {
		Directory.CreateDirectory(_tempDirectory);
		return Task.CompletedTask;
	}

	[Fact]
	public async Task Decisions_RoundTripAndCompactLastWins() {
		var pair = new PathPair(@"E:\a.mp4", @"E:\b.mp4");
		DeepReviewPairRecord first = Record(pair, fileSizeA: 10, fileSizeB: 20);
		DeepReviewPairRecord replacement = Record(pair, fileSizeA: 11, fileSizeB: 21);
		var store = new LongTermReviewDecisionStore(DecisionPath);
		await store.AppendDecisionAsync(first, CancellationToken.None);
		await store.AppendDecisionAsync(replacement, CancellationToken.None);
		var loaded = await store.LoadDecisionsAsync(CancellationToken.None);
		Assert.Equal(11, loaded[pair].FileSizeA);
		Assert.Equal(21, loaded[pair].FileSizeB);
		await store.CompactAsync(CancellationToken.None);

		Assert.Single(File.ReadAllLines(DecisionPath));
		var reopened = new LongTermReviewDecisionStore(DecisionPath);
		var compacted = await reopened.LoadAsync(CancellationToken.None);
		Assert.Equal(11, compacted[pair].FileSizeA);
	}

	[Fact]
	public async Task ManualQueue_StoresContactSheetsAndCompactsUnorderedPair() {
		string queuePath;
		var store = new LongTermReviewDecisionStore(DecisionPath);
		queuePath = Path.Combine(_tempDirectory, "manual-review-queue.jsonl");
		await store.AppendManualQueueAsync(new LongTermReviewQueueEntry {
			PathA = @"E:\a.mp4",
			PathB = @"E:\b.mp4",
			ContactSheetPathA = @"C:\cache\a.jpg",
			ContactSheetPathB = @"C:\cache\b.jpg",
			Priority = 0,
			PriorityLabel = "manual-review"
		}, CancellationToken.None);
		await store.AppendManualQueueAsync(new LongTermReviewQueueEntry {
			PathA = @"E:\b.mp4",
			PathB = @"E:\a.mp4",
			ContactSheetPathA = @"C:\cache\b-new.jpg",
			ContactSheetPathB = @"C:\cache\a-new.jpg",
			Priority = 1,
			PriorityLabel = "low-confidence-equivalent"
		}, CancellationToken.None);
		await store.CompactAsync(CancellationToken.None);

		string[] lines = File.ReadAllLines(queuePath);
		Assert.Single(lines);
		using var json = JsonDocument.Parse(lines[0]);
		Assert.Equal(@"C:\cache\b-new.jpg", json.RootElement
			.GetProperty(nameof(LongTermReviewQueueEntry.ContactSheetPathA)).GetString());
		Assert.Equal("low-confidence-equivalent", json.RootElement
			.GetProperty(nameof(LongTermReviewQueueEntry.PriorityLabel)).GetString());
	}

	[Fact]
	public async Task EnsureManualReviewQueueEntries_BackfillsRecoveredPairsWithoutResettingReviewedRows() {
		var store = new LongTermReviewDecisionStore(DecisionPath);
		string recoveredPathA = CreateSourceFile("recovered-a.mp4");
		string recoveredPathB = CreateSourceFile("recovered-b.mp4");
		string reviewedPathA = CreateSourceFile("reviewed-a.mp4");
		string reviewedPathB = CreateSourceFile("reviewed-b.mp4");
		var recoveredPair = new LongTermReviewQueueEntry {
			PathA = recoveredPathA,
			PathB = recoveredPathB,
			Status = "pending",
			Priority = 1,
			Reason = "recovered from pairs checkpoint"
		};
		var reviewedPair = new LongTermReviewQueueEntry {
			PathA = reviewedPathA,
			PathB = reviewedPathB,
			Status = "reviewed",
			Priority = 2,
			Reason = "human decision retained"
		};
		await store.AppendManualQueueAsync(reviewedPair);

		LongTermReviewQueueWriteResult result = await store.EnsureManualReviewQueueEntriesAsync([
			recoveredPair,
			new LongTermReviewQueueEntry {
				PathA = reviewedPair.PathA,
				PathB = reviewedPair.PathB,
				Status = "pending",
				Priority = 0,
				Reason = "new automatic suggestion"
			}
		]);

		var queue = LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath);
		Assert.Equal(1, result.AddedEntries);
		Assert.Equal(2, queue.Count);
		Assert.Equal("pending", queue[new PathPair(recoveredPair.PathA, recoveredPair.PathB)].Status);
		Assert.Equal("recovered from pairs checkpoint",
			queue[new PathPair(recoveredPair.PathA, recoveredPair.PathB)].Reason);
		Assert.Equal("reviewed", queue[new PathPair(reviewedPair.PathA, reviewedPair.PathB)].Status);
		Assert.Equal("human decision retained",
			queue[new PathPair(reviewedPair.PathA, reviewedPair.PathB)].Reason);
	}

	[Fact]
	public async Task EnsureManualReviewQueueEntries_ReversedSameIdentityKeepsReviewedStatus() {
		var store = new LongTermReviewDecisionStore(DecisionPath);
		string pathA = CreateSourceFile("same-a.mp4");
		string pathB = CreateSourceFile("same-b.mp4");
		var existing = QueueEntry(
			pathA, pathB, 10, 100, 20, 200, 3, "reviewed", "human decision");
		await store.AppendManualQueueAsync(existing);

		LongTermReviewQueueWriteResult result = await store.EnsureManualReviewQueueEntriesAsync([
			QueueEntry(
				pathB, pathA, 20, 200, 10, 100, 3, "pending", "current suggestion")
		]);

		var queue = LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath);
		LongTermReviewQueueEntry retained = queue[new PathPair(existing.PathA, existing.PathB)];
		Assert.Equal(0, result.AddedEntries);
		Assert.Equal("reviewed", retained.Status);
		Assert.Equal("human decision", retained.Reason);
	}

	[Fact]
	public async Task EnsureManualReviewQueueEntries_ChangedIdentityResetsRowsToCurrentPendingState() {
		var store = new LongTermReviewDecisionStore(DecisionPath);
		var oldEntries = new[] {
			QueueEntry(CreateSourceFile("size-a.mp4"), CreateSourceFile("size-b.mp4"), 10, 100, 20, 200, 3, "reviewed", "old size"),
			QueueEntry(CreateSourceFile("time-a.mp4"), CreateSourceFile("time-b.mp4"), 30, 300, 40, 400, 3, "reviewed", "old time"),
			QueueEntry(CreateSourceFile("algorithm-a.mp4"), CreateSourceFile("algorithm-b.mp4"), 50, 500, 60, 600, 3, "reviewed", "old algorithm")
		};
		foreach (LongTermReviewQueueEntry entry in oldEntries)
			await store.AppendManualQueueAsync(entry);

		var currentEntries = new[] {
			QueueEntry(oldEntries[0].PathA, oldEntries[0].PathB, 11, 100, 20, 200, 3, "pending", "current size"),
			QueueEntry(oldEntries[1].PathA, oldEntries[1].PathB, 30, 301, 40, 400, 3, "pending", "current time"),
			QueueEntry(oldEntries[2].PathA, oldEntries[2].PathB, 50, 500, 60, 600, 4, "pending", "current algorithm")
		};
		LongTermReviewQueueWriteResult result =
			await store.EnsureManualReviewQueueEntriesAsync(currentEntries);

		var queue = LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath);
		Assert.Equal(3, result.AddedEntries);
		foreach (LongTermReviewQueueEntry expected in currentEntries) {
			LongTermReviewQueueEntry actual = queue[new PathPair(expected.PathA, expected.PathB)];
			Assert.Equal("pending", actual.Status);
			Assert.Equal(expected.Reason, actual.Reason);
		}
	}

	[Fact]
	public async Task EnsureManualReviewQueueEntries_RemovesOnlyConfirmedMissingSourcesAndCanRequeueRestoredSource() {
		var store = new LongTermReviewDecisionStore(DecisionPath);
		string missingPath = Path.Combine(_tempDirectory, "gone.mp4");
		string missingPairOther = CreateSourceFile("gone-pair-other.mp4");
		string livePathA = CreateSourceFile("live-a.mp4");
		string livePathB = CreateSourceFile("live-b.mp4");
		var missingEntry = QueueEntry(
			missingPath, missingPairOther, 10, 100, 20, 200, 3, "reviewed", "missing source");
		var liveEntry = QueueEntry(
			livePathA, livePathB, 30, 300, 40, 400, 3, "reviewed", "human decision retained");
		liveEntry.ContactSheetPathA = Path.Combine(_tempDirectory, "missing-contact-sheet.jpg");
		await store.AppendManualQueueAsync(missingEntry);
		await store.AppendManualQueueAsync(liveEntry);
		DeepReviewPairRecord durableDecision = Record(
			new PathPair(missingPath, missingPairOther), 10, 20);
		await store.AppendDecisionAsync(durableDecision);
		string originalQueue = await File.ReadAllTextAsync(store.ManualQueuePath);

		LongTermReviewQueueWriteResult result = await store.EnsureManualReviewQueueEntriesAsync([
			missingEntry,
			QueueEntry(livePathA, livePathB, 30, 300, 40, 400, 3, "pending", "new suggestion")
		]);

		var queue = LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath);
		Assert.Equal(1, result.RemovedEntries);
		Assert.Equal(0, result.AddedEntries);
		Assert.Equal(1, result.FinalEntryCount);
		Assert.Equal("reviewed", queue[new PathPair(livePathA, livePathB)].Status);
		Assert.Equal(liveEntry.ContactSheetPathA,
			queue[new PathPair(livePathA, livePathB)].ContactSheetPathA);
		Assert.NotNull(result.BackupPath);
		Assert.True(File.Exists(result.BackupPath));
		Assert.Equal(originalQueue, await File.ReadAllTextAsync(result.BackupPath));
		Assert.Single(await store.LoadDecisionsAsync());
		Assert.Contains(new PathPair(missingPath, missingPairOther),
			(await store.LoadDecisionsAsync()).Keys);

		LongTermReviewQueueWriteResult repeated = await store.EnsureManualReviewQueueEntriesAsync([missingEntry]);
		Assert.Equal(0, repeated.AddedEntries);
		Assert.Equal(1, repeated.FinalEntryCount);
		Assert.Single(LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath));

		await File.WriteAllTextAsync(missingPath, "restored media");
		LongTermReviewQueueWriteResult restored = await store.EnsureManualReviewQueueEntriesAsync([missingEntry]);
		Assert.Equal(1, restored.AddedEntries);
		Assert.Equal(2, restored.FinalEntryCount);
		Assert.Contains(new PathPair(missingPath, missingPairOther),
			LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath).Keys);
	}

	[Fact]
	public async Task EnsureManualReviewQueueEntries_KeepsUnavailableSourceStatusAndRefusesCorruptCleanup() {
		var store = new LongTermReviewDecisionStore(DecisionPath);
		string pathA = CreateSourceFile("inaccessible-a.mp4");
		string pathB = CreateSourceFile("inaccessible-b.mp4");
		var entry = QueueEntry(pathA, pathB, 10, 100, 20, 200, 3, "reviewed", "retained");
		await store.AppendManualQueueAsync(entry);
		int probeCalls = 0;
		LongTermReviewQueueWriteResult unavailable = await store.EnsureManualReviewQueueEntriesAsync(
			[entry], sourceProbe: _ => {
				probeCalls++;
				return QueueSourceAvailability.Unavailable;
			});
		Assert.Equal(2, probeCalls);
		Assert.Equal(0, unavailable.RemovedEntries);
		Assert.Equal("reviewed", Assert.Single(
			LongTermReviewDecisionStore.LoadManualReviewQueue(store.ManualQueuePath)).Value.Status);

		string originalQueue = await File.ReadAllTextAsync(store.ManualQueuePath);
		await File.AppendAllTextAsync(store.ManualQueuePath, "{malformed queue row}\n");
		string damagedQueue = await File.ReadAllTextAsync(store.ManualQueuePath);
		await Assert.ThrowsAsync<InvalidDataException>(() =>
			store.EnsureManualReviewQueueEntriesAsync([entry], sourceProbe: _ => QueueSourceAvailability.ConfirmedMissing));
		Assert.Equal(damagedQueue, await File.ReadAllTextAsync(store.ManualQueuePath));
		Assert.Empty(Directory.GetFiles(_tempDirectory, "manual-review-queue.jsonl.backup-*"));
		Assert.NotEqual(damagedQueue, originalQueue);
	}

	[Fact]
	public async Task ReviewDecisionsPruneMissing_DryRunThenApplyCreatesExactBackup() {
		string queuePath = Path.Combine(_tempDirectory, "manual-review-queue.jsonl");
		string missingPath = Path.Combine(_tempDirectory, "prune-gone.mp4");
		string livePathA = CreateSourceFile("prune-live-a.mp4");
		string livePathB = CreateSourceFile("prune-live-b.mp4");
		var missingEntry = QueueEntry(missingPath, livePathA, 1, 2, 3, 4, 3, "pending", "missing");
		var liveEntry = QueueEntry(livePathA, livePathB, 5, 6, 7, 8, 3, "pending", "live");
		await LongTermReviewDecisionStore.WriteManualReviewQueueAsync(queuePath, [missingEntry, liveEntry]);
		byte[] original = await File.ReadAllBytesAsync(queuePath);
		string quotedQueuePath = $"\"{queuePath}\"";

		int previewExit = await InvokeReviewDecisionsAsync(
			$"review-decisions prune-missing --queue {quotedQueuePath}");
		Assert.Equal(0, previewExit);
		Assert.Equal(original, await File.ReadAllBytesAsync(queuePath));
		Assert.Empty(Directory.GetFiles(_tempDirectory, "manual-review-queue.jsonl.backup-*"));

		int applyExit = await InvokeReviewDecisionsAsync(
			$"review-decisions prune-missing --queue {quotedQueuePath} --apply");
		Assert.Equal(0, applyExit);
		var retained = LongTermReviewDecisionStore.LoadManualReviewQueue(queuePath);
		Assert.Single(retained);
		Assert.Contains(new PathPair(livePathA, livePathB), retained.Keys);
		string backup = Assert.Single(Directory.GetFiles(_tempDirectory, "manual-review-queue.jsonl.backup-*"));
		Assert.Equal(original, await File.ReadAllBytesAsync(backup));
	}

	[Fact]
	public async Task ReviewDecisionsPruneMissing_ExactPairAndCanceledApplyDoNotTouchOtherRows() {
		string queuePath = Path.Combine(_tempDirectory, "manual-review-queue.jsonl");
		string missingA = Path.Combine(_tempDirectory, "exact-missing-a.mp4");
		string liveA = CreateSourceFile("exact-live-a.mp4");
		string missingB = Path.Combine(_tempDirectory, "other-missing-b.mp4");
		string liveB = CreateSourceFile("other-live-b.mp4");
		var selected = QueueEntry(missingA, liveA, 1, 2, 3, 4, 3, "pending", "selected");
		var other = QueueEntry(missingB, liveB, 5, 6, 7, 8, 3, "pending", "other missing pair");
		await LongTermReviewDecisionStore.WriteManualReviewQueueAsync(queuePath, [selected, other]);
		string quotedQueuePath = $"\"{queuePath}\"";
		string quotedLiveA = $"\"{liveA}\"";
		string quotedMissingA = $"\"{missingA}\"";
		int exactExit = await InvokeReviewDecisionsAsync(
			$"review-decisions prune-missing --queue {quotedQueuePath} --path-a {quotedLiveA} --path-b {quotedMissingA} --apply");
		Assert.Equal(0, exactExit);
		var afterExact = LongTermReviewDecisionStore.LoadManualReviewQueue(queuePath);
		Assert.Single(afterExact);
		Assert.Contains(new PathPair(missingB, liveB), afterExact.Keys);

		byte[] beforeCanceled = await File.ReadAllBytesAsync(queuePath);
		using var canceled = new CancellationTokenSource();
		canceled.Cancel();
		try {
			await InvokeReviewDecisionsAsync(
				$"review-decisions prune-missing --queue {quotedQueuePath} --apply", canceled.Token);
		}
		catch (OperationCanceledException) { }
		Assert.Equal(beforeCanceled, await File.ReadAllBytesAsync(queuePath));
		Assert.Single(Directory.GetFiles(_tempDirectory, "manual-review-queue.jsonl.backup-*"));
	}

	[Fact]
	public async Task PruneMissing_ExactPairOnlyProbesSelectedPaths() {
		string queuePath = Path.Combine(_tempDirectory, "manual-review-queue.jsonl");
		string selectedA = Path.Combine(_tempDirectory, "selected-a.mp4");
		string selectedB = Path.Combine(_tempDirectory, "selected-b.mp4");
		string otherA = Path.Combine(_tempDirectory, "other-a.mp4");
		string otherB = Path.Combine(_tempDirectory, "other-b.mp4");
		await LongTermReviewDecisionStore.WriteManualReviewQueueAsync(queuePath, [
			QueueEntry(selectedA, selectedB, 1, 2, 3, 4, 3, "pending", "selected"),
			QueueEntry(otherA, otherB, 5, 6, 7, 8, 3, "pending", "not selected")
		]);
		var probedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		LongTermReviewQueueWriteResult preview = await LongTermReviewDecisionStore
			.PruneMissingManualReviewQueueAsync(
				queuePath, apply: false, pathA: selectedA, pathB: selectedB,
				sourceProbe: path => {
					probedPaths.Add(path);
					return path == Path.GetFullPath(selectedB)
						? QueueSourceAvailability.ConfirmedMissing
						: QueueSourceAvailability.Present;
				});

		Assert.Equal(1, preview.RemovedEntries);
		Assert.Equal(1, preview.FinalEntryCount);
		Assert.Equal(2, probedPaths.Count);
		Assert.Contains(Path.GetFullPath(selectedA), probedPaths);
		Assert.Contains(Path.GetFullPath(selectedB), probedPaths);
		Assert.DoesNotContain(Path.GetFullPath(otherA), probedPaths);
		Assert.DoesNotContain(Path.GetFullPath(otherB), probedPaths);
	}

	[Fact]
	public void ManualQueuePriority_PutsManualAndLowConfidenceFirst() {
		var manual = Record(new PathPair("a", "b"), 1, 2);
		manual.Status = PersistentDeepReviewRunner.UnavailableStatus;
		manual.EffectiveDisposition = PairDisposition.ManualReview;
		var lowEquivalent = Record(new PathPair("c", "d"), 1, 2);
		lowEquivalent.Review = new VideoPairReviewResult { Confidence = 0.50d };
		lowEquivalent.EffectiveDisposition = PairDisposition.Equivalent;
		var retained = Record(new PathPair("e", "f"), 1, 2);
		retained.EffectiveDisposition = PairDisposition.RelatedKeepBoth;

		Assert.Equal(0, PersistentDeepReviewRunner.GetManualQueuePriority(manual));
		Assert.Equal(1, PersistentDeepReviewRunner.GetManualQueuePriority(lowEquivalent));
		Assert.Equal(2, PersistentDeepReviewRunner.GetManualQueuePriority(retained));
	}

	static DeepReviewPairRecord Record(PathPair pair, long fileSizeA, long fileSizeB) => new() {
		AlgorithmVersion = PersistentDeepReviewRunner.AlgorithmVersion,
		PathA = pair.First,
		PathB = pair.Second,
		FileSizeA = fileSizeA,
		LastWriteTimeUtcTicksA = DateTime.UtcNow.Ticks,
		FileSizeB = fileSizeB,
		LastWriteTimeUtcTicksB = DateTime.UtcNow.Ticks,
		Status = PersistentDeepReviewRunner.CompletedStatus,
		EffectiveRelation = ContentRelation.SameTimeline,
		EffectiveDisposition = PairDisposition.Equivalent
	};

	static LongTermReviewQueueEntry QueueEntry(
		string pathA, string pathB, long sizeA, long ticksA, long sizeB, long ticksB,
		int algorithmVersion, string status, string reason) => new() {
		PathA = pathA,
		PathB = pathB,
		FileSizeA = sizeA,
		LastWriteTimeUtcTicksA = ticksA,
		FileSizeB = sizeB,
		LastWriteTimeUtcTicksB = ticksB,
		AlgorithmVersion = algorithmVersion,
		Status = status,
		Reason = reason
	};

	string CreateSourceFile(string name) {
		string path = Path.Combine(_tempDirectory, name);
		File.WriteAllText(path, "source fixture");
		return path;
	}

	static Task<int> InvokeReviewDecisionsAsync(string commandLine, CancellationToken cancellationToken = default) {
		var root = new RootCommand("vdf-cli");
		root.Subcommands.Add(ReviewDecisionsCommand.Build());
		return root.Parse(commandLine).InvokeAsync(cancellationToken: cancellationToken);
	}

	public Task DisposeAsync() {
		if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
		return Task.CompletedTask;
	}
}
