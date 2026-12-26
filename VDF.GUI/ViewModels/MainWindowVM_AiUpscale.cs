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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using System.Threading;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {
		const int MaxAutomaticAiUpscaleQueue = 24;
		readonly object aiUpscaleQueueGate = new();
		readonly LinkedList<Guid> aiUpscaleQueue = new();
		readonly HashSet<Guid> queuedAiUpscaleGroups = new();
		readonly HashSet<Guid> processingAiUpscaleGroups = new();
		readonly HashSet<PathPair> analyzedAiUpscalePairs = new();
		readonly Dictionary<Guid, CandidateStamp[]> emptyAiUpscaleGroups = new();
		int aiUpscaleProbeVersion = -1;
		readonly record struct CandidateStamp(string Path, string? FrameSize, TimeSpan Duration,
			bool Image, bool Completed, string Source) {
			internal static CandidateStamp From(DuplicateItemVM row) => new(row.ItemInfo.Path,
				row.ItemInfo.FrameSize, row.ItemInfo.Duration, row.ItemInfo.IsImage,
				row.ItemInfo.AiUpscaleDetectionCompleted, row.ItemInfo.AiUpscaleSourcePath);
		}
		bool aiUpscaleQueueWorkerRunning;
		Task? aiUpscaleQueueWorkerTask;
		CancellationTokenSource? activeAiUpscaleCancellation;
		bool aiUpscaleFfmpegMissingLogged;

		public void QueueAutomaticAiUpscaleDetection(Guid groupId) {
			if (IsBusy) return;
			lock (aiUpscaleQueueGate)
				if (queuedAiUpscaleGroups.Contains(groupId) || processingAiUpscaleGroups.Contains(groupId)) return;
			if (aiUpscaleProbeVersion != duplicatesCollectionVersion) {
				emptyAiUpscaleGroups.Clear();
				aiUpscaleProbeVersion = duplicatesCollectionVersion;
			}
			var groupItems = GetDuplicateRowsByGroup(groupId);
			if (emptyAiUpscaleGroups.TryGetValue(groupId, out var previous) &&
				groupItems.Select(CandidateStamp.From).SequenceEqual(previous)) return;
			if (!HasUndetectedAiUpscaleCandidate(groupItems)) {
				if (emptyAiUpscaleGroups.Count >= MaxAutomaticAiUpscaleQueue)
					emptyAiUpscaleGroups.Clear();
				emptyAiUpscaleGroups[groupId] = groupItems.Select(CandidateStamp.From).ToArray();
				return;
			}
			emptyAiUpscaleGroups.Remove(groupId);

			Guid? dropped = null;
			bool startWorker = false;
			lock (aiUpscaleQueueGate) {
				if (queuedAiUpscaleGroups.Contains(groupId) || processingAiUpscaleGroups.Contains(groupId)) return;
				queuedAiUpscaleGroups.Add(groupId);
				aiUpscaleQueue.AddFirst(groupId); // newest visible group has priority
				if (aiUpscaleQueue.Count > MaxAutomaticAiUpscaleQueue) {
					dropped = aiUpscaleQueue.Last!.Value;
					aiUpscaleQueue.RemoveLast();
					queuedAiUpscaleGroups.Remove(dropped.Value);
				}
				if (!aiUpscaleQueueWorkerRunning) {
					aiUpscaleQueueWorkerRunning = true;
					startWorker = true;
				}
			}
			SetGroupAiUpscalePending(groupId, true);
			if (dropped.HasValue)
				SetGroupAiUpscalePending(dropped.Value, false);
			if (startWorker)
				aiUpscaleQueueWorkerTask = ProcessAutomaticAiUpscaleQueue();
		}

		async Task ProcessAutomaticAiUpscaleQueue() {
			var cache = new AiUpscaleAnalysisCache();
			while (true) {
				Guid groupId;
				lock (aiUpscaleQueueGate) {
					if (aiUpscaleQueue.First == null) {
						aiUpscaleQueueWorkerRunning = false;
						return;
					}
					groupId = aiUpscaleQueue.First.Value;
					aiUpscaleQueue.RemoveFirst();
					queuedAiUpscaleGroups.Remove(groupId);
					processingAiUpscaleGroups.Add(groupId);
				}
				using var cancellation = new CancellationTokenSource();
				lock (aiUpscaleQueueGate)
					activeAiUpscaleCancellation = cancellation;
				try {
					await DetectAiUpscaleInGroupSilently(GetDuplicateRowsByGroup(groupId)
						.Where(item => !item.ItemInfo.IsImage).ToList(), cancellation.Token, cache: cache);
				}
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
				}
				catch (Exception e) {
					Logger.Instance.Info($"Automatic AI upscale detection failed for group {groupId}: {e}");
				}
				finally {
					lock (aiUpscaleQueueGate) {
						processingAiUpscaleGroups.Remove(groupId);
						if (ReferenceEquals(activeAiUpscaleCancellation, cancellation))
							activeAiUpscaleCancellation = null;
					}
					SetGroupAiUpscalePending(groupId, false);
				}
			}
		}

		async Task DetectAiUpscaleInGroupSilently(IReadOnlyList<DuplicateItemVM> groupItems, CancellationToken cancellationToken,
			HashSet<PathPair>? analyzedPairs = null, AiUpscaleAnalysisCache? cache = null) {
			cancellationToken.ThrowIfCancellationRequested();
			foreach (var item in groupItems) {
				if (item.ItemInfo.AiUpscaleDetectionCompleted ||
					!AiUpscaleDetector.TryGetStandaloneHintResult(item.ItemInfo, out var standaloneResult))
					continue;
				item.ItemInfo.AiUpscaleProbability = standaloneResult.Probability;
				item.ItemInfo.AiUpscaleDetectionCompleted = true;
				item.ItemInfo.AiUpscaleReason = App.Lang["AiUpscale.Reason.ExplicitEnhancementLabel"];
				item.RefreshAiUpscaleStatus();
			}

			var analyzed = analyzedPairs ?? analyzedAiUpscalePairs;
			using var candidates = UndetectedAiUpscaleCandidates(groupItems, analyzed, cancellationToken).GetEnumerator();
			if (!candidates.MoveNext()) return;
			SyncCoreSettings();
			if (!ScanEngine.FFmpegExists) {
				if (!aiUpscaleFfmpegMissingLogged) {
					aiUpscaleFfmpegMissingLogged = true;
					Logger.Instance.Info("Automatic AI upscale detection is unavailable because FFmpeg was not found.");
				}
				return;
			}

			var bestByHigherPath = new Dictionary<string, AiUpscaleDetectionResult>(PathComparer.ForCurrentPlatform);
			cache ??= new AiUpscaleAnalysisCache();
			do {
				var pair = candidates.Current;
				cancellationToken.ThrowIfCancellationRequested();
				AiUpscaleDetectionResult result = await Task.Run(() => AiUpscaleDetector.AnalyzeAsync(
					pair.First.ItemInfo, pair.Second.ItemInfo, cache, cancellationToken), cancellationToken);
				analyzed.Add(new PathPair(pair.First.ItemInfo.Path, pair.Second.ItemInfo.Path));
				if (!result.IsConclusive) continue;
				if (!bestByHigherPath.TryGetValue(result.HigherResolutionPath, out var current) ||
					result.Probability > current.Probability)
					bestByHigherPath[result.HigherResolutionPath] = result;
			} while (candidates.MoveNext());

			foreach (AiUpscaleDetectionResult result in bestByHigherPath.Values) {
					DuplicateItemVM? higher = groupItems.FirstOrDefault(item =>
						PathComparer.ForCurrentPlatform.Equals(item.ItemInfo.Path, result.HigherResolutionPath));
					if (higher == null) continue;
					higher.ItemInfo.AiUpscaleProbability = result.Probability;
					higher.ItemInfo.AiUpscaleSourcePath = result.LowerResolutionPath;
					higher.ItemInfo.AiUpscaleReason = FormatAiUpscaleReason(result);
					higher.ItemInfo.AiUpscaleDetectionCompleted = true;
					higher.RefreshAiUpscaleStatus();

					if (result.Probability < 80) continue;
					DuplicateItemVM? lower = groupItems.FirstOrDefault(item =>
						PathComparer.ForCurrentPlatform.Equals(item.ItemInfo.Path, result.LowerResolutionPath));
					if (lower != null) {
						lower.ItemInfo.AiUpscalePreferredOriginal = true;
						lower.ItemInfo.AiUpscaleReason = string.Format(App.Lang["AiUpscale.Reason.Original"],
							Path.GetFileName(result.HigherResolutionPath), result.Probability);
						lower.RefreshAiUpscaleStatus();
					}
			}
		}

		async Task CancelAutomaticAiUpscaleDetection() {
			List<Guid> queuedGroups;
			Task? workerTask;
			lock (aiUpscaleQueueGate) {
				queuedGroups = queuedAiUpscaleGroups.ToList();
				aiUpscaleQueue.Clear();
				queuedAiUpscaleGroups.Clear();
				activeAiUpscaleCancellation?.Cancel();
				workerTask = aiUpscaleQueueWorkerTask;
			}
			foreach (Guid groupId in queuedGroups)
				SetGroupAiUpscalePending(groupId, false);
			if (workerTask == null) return;
			try {
				await workerTask;
			}
			catch (OperationCanceledException) {
			}
		}

		bool HasUndetectedAiUpscaleCandidate(IReadOnlyList<DuplicateItemVM> items) =>
			items.Any(item => !item.ItemInfo.AiUpscaleDetectionCompleted &&
				AiUpscaleDetector.HasExplicitUpscaleNameHint(item.ItemInfo)) ||
			UndetectedAiUpscaleCandidates(items, analyzedAiUpscalePairs).Any();

		internal static IEnumerable<(DuplicateItemVM First, DuplicateItemVM Second)> UndetectedAiUpscaleCandidates(
			IReadOnlyList<DuplicateItemVM> items, HashSet<PathPair> analyzedPairs, CancellationToken token = default) {
			for (int i = 0; i < items.Count - 1; i++) {
				token.ThrowIfCancellationRequested();
				for (int j = i + 1; j < items.Count; j++) {
					var first = items[i];
					var second = items[j];
					if (!AiUpscaleDetector.CanAnalyzePair(first.ItemInfo, second.ItemInfo)) continue;
					if (analyzedPairs.Contains(new PathPair(first.ItemInfo.Path, second.ItemInfo.Path))) continue;
					bool alreadyDetected =
						PathComparer.ForCurrentPlatform.Equals(first.ItemInfo.AiUpscaleSourcePath, second.ItemInfo.Path) ||
						PathComparer.ForCurrentPlatform.Equals(second.ItemInfo.AiUpscaleSourcePath, first.ItemInfo.Path);
					if (!alreadyDetected)
						yield return (first, second);
				}
			}
		}

		void SetGroupAiUpscalePending(Guid groupId, bool value) {
			foreach (var item in GetDuplicateRowsByGroup(groupId))
				item.SetAiUpscaleDetectionPending(value);
		}

		static string FormatAiUpscaleReason(AiUpscaleDetectionResult result) {
			string reason = string.Format(App.Lang["AiUpscale.Reason.Metrics"],
				Path.GetFileName(result.LowerResolutionPath),
				result.CrossScaleSimilarity * 100,
				result.NovelDetailRatio * 100,
				result.SharpnessGain,
				result.ResolutionScale);
			reason += Environment.NewLine + string.Format(App.Lang["AiUpscale.Reason.Samples"],
				result.SampleCount, result.ContentSimilarity * 100);
			if (result.AlignmentSimilarity > 0)
				reason += Environment.NewLine + string.Format(App.Lang["AiUpscale.Reason.Alignment"],
					result.AlignmentSimilarity * 100, result.TimeOffsetSeconds);
			if (result.Evidence.HasFlag(AiUpscaleEvidence.FilenameHint))
				reason += Environment.NewLine + App.Lang["AiUpscale.Reason.FilenameHint"];
			if (result.Probability is >= 60 and < 80)
				reason += Environment.NewLine + App.Lang["AiUpscale.Reason.ManualReview"];
			return reason;
		}
	}
}
