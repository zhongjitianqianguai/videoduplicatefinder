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

using System.Globalization;
using System.Linq;
using System.Numerics;
using VDF.Core.FFTools;
using VDF.Core.ViewModels;

namespace VDF.Core.Utils {
	[Flags]
	public enum AiUpscaleEvidence {
		None = 0,
		FilenameHint = 1,
		IntegerScale = 2,
		LowBitrateDensity = 4,
		VeryStrongCrossScaleMatch = 8,
		LittleNovelDetail = 16,
		LittleSharpnessGain = 32,
		NewerHighResolutionFile = 64,
		ExplicitEnhancementLabel = 128,
	}

	public sealed class AiUpscaleDetectionResult {
		public string LowerResolutionPath { get; init; } = string.Empty;
		public string HigherResolutionPath { get; init; } = string.Empty;
		public int Probability { get; init; }
		public bool IsConclusive { get; init; }
		public double CrossScaleSimilarity { get; init; }
		public double ContentSimilarity { get; init; }
		public double MeanPixelDifference { get; init; }
		public double NovelDetailRatio { get; init; }
		public double SharpnessGain { get; init; }
		public double ResolutionScale { get; init; }
		public int SampleCount { get; init; }
		public double AlignmentSimilarity { get; init; }
		public double TimeOffsetSeconds { get; init; }
		public string AlignmentMethod { get; init; } = string.Empty;
		public AiUpscaleEvidence Evidence { get; init; }
		public string FailureReason { get; init; } = string.Empty;
	}

	/// <summary>
	/// Reuses expensive whole-video audio fingerprints during a batch audit. A file
	/// may be compared with several neighbours in one duplicate group; decoding its
	/// audio once keeps a resumable network audit practical.
	/// </summary>
	public sealed class AiUpscaleAnalysisCache {
		internal bool BatchShortVideos { get; init; }
		readonly record struct FileStamp(long Size, DateTime Modified, DateTime Created);
		sealed class Entry(string path, FileStamp stamp) {
			internal readonly string Path = path;
			internal readonly FileStamp Stamp = stamp;
			internal Task<uint[]?> Extraction = null!;
			internal LinkedListNode<Entry>? Node;
			internal long Cost;
		}
		readonly Dictionary<string, Entry> entries = new(PathComparer.ForCurrentPlatform);
		readonly LinkedList<Entry> recent = new();
		readonly long byteLimit;
		readonly Func<string, CancellationToken, uint[]?> extract;
		long retainedBytes;

		public AiUpscaleAnalysisCache() : this(32L * 1024 * 1024,
			(path, token) => ChromaprintEngine.ExtractFingerprint(path, false, token)) { }

		internal AiUpscaleAnalysisCache(long byteLimit, Func<string, CancellationToken, uint[]?> extract) {
			this.byteLimit = byteLimit;
			this.extract = extract;
		}

		static FileStamp? GetStamp(string path) {
			try {
				var file = new FileInfo(path);
				return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
			}
			catch (Exception ex) when (FileAvailability.IsUnavailableException(ex)) { return null; }
		}

		internal Task<uint[]?> GetAudioFingerprintAsync(string path, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			var stamp = GetStamp(path);
			if (stamp == null)
				return Task.Run(() => extract(path, cancellationToken), cancellationToken);
			lock (entries) {
				if (entries.TryGetValue(path, out var entry)) {
					if (entry.Stamp == stamp.Value) {
						if (entry.Node != null) {
							recent.Remove(entry.Node);
							recent.AddFirst(entry.Node);
						}
						return entry.Extraction.WaitAsync(cancellationToken);
					}
					Remove(entry);
				}
				entry = new Entry(path, stamp.Value);
				entries.Add(path, entry);
				// The worker must enter finally even when canceled before starting.
				entry.Extraction = Task.Run(() => Extract(entry, cancellationToken));
				return entry.Extraction.WaitAsync(cancellationToken);
			}
		}

		uint[]? Extract(Entry entry, CancellationToken token) {
			long cost = 0;
			try {
				token.ThrowIfCancellationRequested();
				var result = extract(entry.Path, token);
				token.ThrowIfCancellationRequested();
				if (result != null && GetStamp(entry.Path) == entry.Stamp)
					cost = result.LongLength * sizeof(uint) + 2L * entry.Path.Length + 256;
				return result;
			}
			finally {
				lock (entries) {
					if (entries.GetValueOrDefault(entry.Path) == entry) {
						if (cost == 0 || cost > byteLimit || token.IsCancellationRequested)
							Remove(entry);
						else {
							while (retainedBytes + cost > byteLimit && recent.Last != null)
								Remove(recent.Last.Value);
							entry.Node = recent.AddFirst(entry);
							entry.Cost = cost;
							retainedBytes += cost;
						}
					}
				}
			}
		}

		void Remove(Entry entry) {
			entries.Remove(entry.Path);
			if (entry.Node != null) recent.Remove(entry.Node);
			retainedBytes -= entry.Cost;
		}
	}

	/// <summary>
	/// Detects a pairwise "higher resolution derived from lower resolution" relationship.
	/// This deliberately does not label a whole group: one group may contain an enlarged
	/// copy as well as a genuinely better master.
	/// </summary>
	public static class AiUpscaleDetector {
		const int Samples = 9;
		static readonly double[] SampleFractions = [0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9];
		const int MinAnalysisLongEdge = 960;
		const int MaxAnalysisLongEdge = 1920;

		public static bool TryGetDimensions(DuplicateItem item, out int width, out int height) {
			width = 0;
			height = 0;
			if (string.IsNullOrWhiteSpace(item.FrameSize)) return false;
			string[] parts = item.FrameSize.Split('x', 'X', '×');
			return parts.Length == 2 &&
				int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) &&
				int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height) &&
				width > 0 && height > 0;
		}

		/// <summary>
		/// Returns a high-confidence result when the file name explicitly identifies
		/// the video as an AI/super-resolution or 2K/4K/8K enhanced/restored output.
		/// Unlike pairwise analysis, this can label two same-resolution derivatives.
		/// Deliberately vague quality words such as "HD", "高清", and "高分" are not
		/// accepted because they also occur in native-source names.
		/// </summary>
		public static bool TryGetStandaloneHintResult(DuplicateItem item, out AiUpscaleDetectionResult result) {
			result = new AiUpscaleDetectionResult();
			if (item.IsImage || !HasExplicitUpscaleNameHint(item.Path)) return false;

			result = new AiUpscaleDetectionResult {
				HigherResolutionPath = item.Path,
				Probability = 95,
				IsConclusive = true,
				ResolutionScale = 1,
				Evidence = AiUpscaleEvidence.FilenameHint | AiUpscaleEvidence.ExplicitEnhancementLabel,
			};
			return true;
		}

		public static bool HasExplicitUpscaleNameHint(DuplicateItem item) =>
			!item.IsImage && HasExplicitUpscaleNameHint(item.Path);

		public static bool CanCompare(DuplicateItem first, DuplicateItem second) {
			if (first.IsImage || second.IsImage ||
				!TryGetDimensions(first, out int firstWidth, out int firstHeight) ||
				!TryGetDimensions(second, out int secondWidth, out int secondHeight))
				return false;

			long firstPixels = (long)firstWidth * firstHeight;
			long secondPixels = (long)secondWidth * secondHeight;
			long lowerPixels = Math.Min(firstPixels, secondPixels);
			long higherPixels = Math.Max(firstPixels, secondPixels);
			if (higherPixels < lowerPixels * 1.35)
				return false;

			double firstAspect = firstWidth / (double)firstHeight;
			double secondAspect = secondWidth / (double)secondHeight;
			if (Math.Abs(firstAspect - secondAspect) / Math.Max(firstAspect, secondAspect) > 0.04)
				return false;

			double durationDifference = Math.Abs((first.Duration - second.Duration).TotalSeconds);
			double durationLimit = Math.Max(10d, Math.Max(first.Duration.TotalSeconds, second.Duration.TotalSeconds) * 0.50);
			return durationDifference <= durationLimit;
		}

		/// <summary>
		/// Includes cross-resolution pairs plus same-resolution pairs where exactly one
		/// filename explicitly identifies an AI/enhancement output. The latter lets the
		/// audit confirm AI restoration that preserves the original dimensions.
		/// </summary>
		public static bool CanAnalyzePair(DuplicateItem first, DuplicateItem second) {
			if (first.IsImage || second.IsImage ||
				!TryGetDimensions(first, out int firstWidth, out int firstHeight) ||
				!TryGetDimensions(second, out int secondWidth, out int secondHeight))
				return false;

			double firstAspect = firstWidth / (double)firstHeight;
			double secondAspect = secondWidth / (double)secondHeight;
			if (Math.Abs(firstAspect - secondAspect) / Math.Max(firstAspect, secondAspect) > 0.04)
				return false;

			double durationDifference = Math.Abs((first.Duration - second.Duration).TotalSeconds);
			double durationLimit = Math.Max(10d, Math.Max(first.Duration.TotalSeconds, second.Duration.TotalSeconds) * 0.50);
			if (durationDifference > durationLimit) return false;

			long firstPixels = (long)firstWidth * firstHeight;
			long secondPixels = (long)secondWidth * secondHeight;
			long lowerPixels = Math.Min(firstPixels, secondPixels);
			long higherPixels = Math.Max(firstPixels, secondPixels);
			if (higherPixels >= lowerPixels * 1.35) return true;

			return HasExplicitUpscaleNameHint(first) != HasExplicitUpscaleNameHint(second);
		}

		public static async Task<AiUpscaleDetectionResult> AnalyzeAsync(
			DuplicateItem first,
			DuplicateItem second,
			CancellationToken cancellationToken = default) {
			return await AnalyzeAsync(first, second, null, cancellationToken);
		}

		public static async Task<AiUpscaleDetectionResult> AnalyzeAsync(
			DuplicateItem first,
			DuplicateItem second,
			AiUpscaleAnalysisCache? cache,
			CancellationToken cancellationToken = default) {
			if (!CanAnalyzePair(first, second))
				return Inconclusive(first.Path, second.Path, "The pair does not have compatible duration, aspect ratio, and resolution.");

			TryGetDimensions(first, out int firstWidth, out int firstHeight);
			TryGetDimensions(second, out int secondWidth, out int secondHeight);
			long firstPixels = (long)firstWidth * firstHeight;
			long secondPixels = (long)secondWidth * secondHeight;
			bool sameResolutionVariant = Math.Max(firstPixels, secondPixels) < Math.Min(firstPixels, secondPixels) * 1.35;
			bool firstIsLower = sameResolutionVariant
				? !HasExplicitUpscaleNameHint(first)
				: firstPixels < secondPixels;
			DuplicateItem lower = firstIsLower ? first : second;
			DuplicateItem higher = firstIsLower ? second : first;
			int lowerWidth = firstIsLower ? firstWidth : secondWidth;
			int lowerHeight = firstIsLower ? firstHeight : secondHeight;
			int higherWidth = firstIsLower ? secondWidth : firstWidth;
			int higherHeight = firstIsLower ? secondHeight : firstHeight;

			int lowerLongEdge = Math.Max(lowerWidth, lowerHeight);
			int higherLongEdge = Math.Max(higherWidth, higherHeight);
			int analysisLongEdge = Math.Min(higherLongEdge,
				Math.Max(MinAnalysisLongEdge, Math.Min(lowerLongEdge, MaxAnalysisLongEdge)));
			double analysisScale = analysisLongEdge / (double)higherLongEdge;
			int analysisWidth = Math.Max(2, (int)Math.Round(higherWidth * analysisScale));
			int analysisHeight = Math.Max(2, (int)Math.Round(higherHeight * analysisScale));
			// YUV video dimensions need to be even on a number of codecs/hardware paths.
			analysisWidth &= ~1;
			analysisHeight &= ~1;

			var lowerPositions = SampleFractions
				.Select(fraction => TimeSpan.FromTicks((long)(lower.Duration.Ticks * fraction))).ToList();
			var higherPositions = SampleFractions
				.Select(fraction => TimeSpan.FromTicks((long)(higher.Duration.Ticks * fraction))).ToList();
			var (lowerFrames, higherFrames) = await ExtractPairFramesAsync(
				lower.Path, lowerPositions, higher.Path, higherPositions,
				analysisWidth, analysisHeight, cancellationToken,
				cache?.BatchShortVideos == true && lower.Duration.TotalSeconds is > 0 and < 1 &&
					higher.Duration.TotalSeconds is > 0 and < 1);

			if (lowerFrames.Count < 2)
				return Inconclusive(lower.Path, higher.Path, "FFmpeg could not decode enough matching frames.");

			AiUpscaleDetectionResult normalizedResult = ScoreFrames(lower, higher, lowerWidth, lowerHeight, higherWidth, higherHeight,
				lowerFrames, higherFrames, analysisWidth, analysisHeight);
			if (normalizedResult.IsConclusive) return normalizedResult;

			// Equal-length videos which fail nine same-time samples are almost certainly
			// unrelated false positives. Skip extra cross-time seeks and complete-file audio
			// reads for these negatives. Duration-mismatched pairs and explicitly named
			// enhancement outputs still receive visual and audio timeline alignment.
			double durationDifferenceRatio = Math.Abs(lower.Duration.TotalSeconds - higher.Duration.TotalSeconds) /
				Math.Max(1, Math.Max(lower.Duration.TotalSeconds, higher.Duration.TotalSeconds));
			if (durationDifferenceRatio <= 0.02 && !HasExplicitUpscaleNameHint(higher))
				return normalizedResult;

			VisualAlignmentSearch visualSearch = FindVisualAlignment(
				lowerFrames, higherFrames, lowerPositions, higherPositions, lower.Duration, higher.Duration,
				analysisWidth, analysisHeight);
			foreach (AudioAlignment visualAlignment in visualSearch.Alignments) {
				(lowerFrames, higherFrames) = await ExtractPairFramesAsync(
					lower.Path, visualAlignment.LowerPositions,
					higher.Path, visualAlignment.HigherPositions,
					analysisWidth, analysisHeight, cancellationToken);
				if (lowerFrames.Count >= 2 && higherFrames.Count >= 2) {
					AiUpscaleDetectionResult visuallyAligned = ScoreFrames(
						lower, higher, lowerWidth, lowerHeight, higherWidth, higherHeight,
						lowerFrames, higherFrames, analysisWidth, analysisHeight,
						visualAlignment.Similarity, visualAlignment.OffsetSeconds, "visual");
					if (visuallyAligned.IsConclusive) return visuallyAligned;
				}
			}

			AudioAlignment? alignment = await FindAudioAlignmentAsync(lower, higher, cache, cancellationToken);
			if (alignment == null || alignment.Similarity < 0.65) return normalizedResult;
			(lowerFrames, higherFrames) = await ExtractPairFramesAsync(
				lower.Path, alignment.LowerPositions, higher.Path, alignment.HigherPositions,
				analysisWidth, analysisHeight, cancellationToken);
			if (lowerFrames.Count < 2 || higherFrames.Count < 2) return normalizedResult;

			return ScoreFrames(lower, higher, lowerWidth, lowerHeight, higherWidth, higherHeight,
				lowerFrames, higherFrames, analysisWidth, analysisHeight,
				alignment.Similarity, alignment.OffsetSeconds, "audio");
		}

		internal static VisualAlignmentSearch FindVisualAlignment(
			IReadOnlyList<byte[]> lowerFrames, IReadOnlyList<byte[]> higherFrames,
			IReadOnlyList<TimeSpan> lowerPositions, IReadOnlyList<TimeSpan> higherPositions,
			TimeSpan lowerDuration, TimeSpan higherDuration, int width, int height) {
			int lowerCount = Math.Min(lowerFrames.Count, lowerPositions.Count);
			int higherCount = Math.Min(higherFrames.Count, higherPositions.Count);
			if (lowerCount < 3 || higherCount < 3 || width < 32 || height < 32)
				return new VisualAlignmentSearch([], 0);

			var lowerHashes = new FrameSignature?[lowerCount];
			var higherHashes = new FrameSignature?[higherCount];
			for (int index = 0; index < lowerCount; index++)
				lowerHashes[index] = TryComputeFrameHash(lowerFrames[index], width, height);
			for (int index = 0; index < higherCount; index++)
				higherHashes[index] = TryComputeFrameHash(higherFrames[index], width, height);

			var matches = new List<VisualAnchorMatch>();
			double bestSimilarity = 0;
			for (int lowerIndex = 0; lowerIndex < lowerCount; lowerIndex++) {
				if (lowerHashes[lowerIndex] == null) continue;
				for (int higherIndex = 0; higherIndex < higherCount; higherIndex++) {
					if (higherHashes[higherIndex] == null) continue;
					FrameSignature lowerSignature = lowerHashes[lowerIndex]!;
					FrameSignature higherSignature = higherHashes[higherIndex]!;
					double hashSimilarity = 1d - BitOperations.PopCount(
						lowerSignature.Hash ^ higherSignature.Hash) / 64d;
					double pixelSimilarity = MeanPixelSimilarity(
						lowerSignature.Pixels, higherSignature.Pixels);
					double similarity = Math.Max(hashSimilarity, pixelSimilarity);
					bestSimilarity = Math.Max(bestSimilarity, similarity);
					if (hashSimilarity >= 0.84 || pixelSimilarity >= 0.94)
						matches.Add(new VisualAnchorMatch(lowerIndex, higherIndex, similarity));
				}
			}

			var alignments = new List<AudioAlignment>();
			List<VisualAnchorMatch> monotonic = LongestMonotonicVisualMatches(matches);
			if (monotonic.Count >= 3 &&
				monotonic[^1].LowerIndex - monotonic[0].LowerIndex >= 4 &&
				monotonic[^1].HigherIndex - monotonic[0].HigherIndex >= 4) {
				var anchors = monotonic.Select(match => new VisualTimeAnchor(
					lowerPositions[match.LowerIndex].TotalSeconds,
					higherPositions[match.HigherIndex].TotalSeconds,
					match.Similarity)).ToList();
				var alignedLower = new List<TimeSpan>(Samples);
				var alignedHigher = new List<TimeSpan>(Samples);
				foreach (double fraction in SampleFractions) {
					double lowerSeconds = lowerDuration.TotalSeconds * fraction;
					double higherSeconds = MapVisualTime(lowerSeconds, anchors);
					if (higherSeconds < 0 || higherSeconds >= higherDuration.TotalSeconds) continue;
					alignedLower.Add(TimeSpan.FromSeconds(lowerSeconds));
					alignedHigher.Add(TimeSpan.FromSeconds(higherSeconds));
				}
				if (alignedLower.Count >= 4) {
					var similarities = monotonic.Select(match => match.Similarity).ToList();
					var offsets = anchors.Select(anchor => anchor.HigherSeconds - anchor.LowerSeconds).ToList();
					alignments.Add(new AudioAlignment(
						alignedLower, alignedHigher, Median(similarities), Median(offsets)));
				}
			}

			// Repeated shots can make the single strongest anchor point to the wrong
			// moment. Rank distinct constant-offset hypotheses by nearby anchor support,
			// then validate each by nine full-resolution frame pairs.
			double offsetTolerance = Math.Max(5, Math.Min(lowerDuration.TotalSeconds,
				higherDuration.TotalSeconds) * 0.01);
			var offsetMatches = matches.Select(match => new {
				Match = match,
				Offset = higherPositions[match.HigherIndex].TotalSeconds - lowerPositions[match.LowerIndex].TotalSeconds
			}).ToList();
			var hypotheses = offsetMatches.Select(candidate => {
				var nearby = offsetMatches.Where(other => Math.Abs(other.Offset - candidate.Offset) <= offsetTolerance).ToList();
				return new {
					candidate.Offset,
					Support = nearby.Count,
					Similarity = nearby.Average(item => item.Match.Similarity)
				};
			}).OrderByDescending(candidate => candidate.Support)
				.ThenByDescending(candidate => candidate.Similarity).ToList();
			foreach (var hypothesis in hypotheses) {
				if (hypothesis.Similarity < 0.90 ||
					alignments.Any(existing => Math.Abs(existing.OffsetSeconds - hypothesis.Offset) <= offsetTolerance))
					continue;
				AudioAlignment? alignment = CreateConstantTimeAlignment(
					hypothesis.Offset, hypothesis.Similarity, lowerDuration, higherDuration);
				if (alignment != null) alignments.Add(alignment);
				if (alignments.Count >= 8) break;
			}

			return new VisualAlignmentSearch(alignments, bestSimilarity);
		}

		static AudioAlignment? CreateConstantTimeAlignment(
			double higherFromLowerOffset, double similarity,
			TimeSpan lowerDuration, TimeSpan higherDuration) {
			double lowerStart = Math.Max(0, -higherFromLowerOffset);
			double lowerEnd = Math.Min(lowerDuration.TotalSeconds,
				higherDuration.TotalSeconds - higherFromLowerOffset);
			if (lowerEnd - lowerStart < 10) return null;
			var lowerPositions = new List<TimeSpan>(Samples);
			var higherPositions = new List<TimeSpan>(Samples);
			foreach (double fraction in SampleFractions) {
				double lowerSeconds = lowerStart + (lowerEnd - lowerStart) * fraction;
				double higherSeconds = lowerSeconds + higherFromLowerOffset;
				lowerPositions.Add(TimeSpan.FromSeconds(lowerSeconds));
				higherPositions.Add(TimeSpan.FromSeconds(higherSeconds));
			}
			return new AudioAlignment(lowerPositions, higherPositions, similarity, higherFromLowerOffset);
		}

		static async Task<(List<byte[]> Lower, List<byte[]> Higher)> ExtractPairFramesAsync(
			string lowerPath, IReadOnlyList<TimeSpan> lowerPositions,
			string higherPath, IReadOnlyList<TimeSpan> higherPositions,
			int width, int height, CancellationToken cancellationToken, bool batchShortVideos = false) {
			// Only the initial nine normalized positions are eligible. Alignment
			// retries and other callers retain the original independent seeks.
			async Task<List<byte[]>> ReadFrames(string path, IReadOnlyList<TimeSpan> positions) {
				if (batchShortVideos && FfmpegEngine.EffectiveHardwareAccelerationMode is FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto) {
					var batch = FfmpegEngine.TryShortAnalysisBatch(path, positions, width, height, cancellationToken);
					if (batch != null) return [.. batch];
				}
				return await FfmpegEngine.ExtractGrayFramesAsync(path, positions, width, height, cancellationToken) ?? new();
			}
			if (ShareStorageRoot(lowerPath, higherPath) ||
				FfmpegEngine.EffectiveHardwareAccelerationMode != FFHardwareAccelerationMode.none) {
				var lower = await ReadFrames(lowerPath, lowerPositions);
				var higher = await ReadFrames(higherPath, higherPositions);
				return (lower, higher);
			}

			Task<List<byte[]>?> lowerTask = FfmpegEngine.ExtractGrayFramesAsync(
				lowerPath, lowerPositions, width, height, cancellationToken);
			Task<List<byte[]>?> higherTask = FfmpegEngine.ExtractGrayFramesAsync(
				higherPath, higherPositions, width, height, cancellationToken);
			await Task.WhenAll(lowerTask, higherTask);
			return (await lowerTask ?? new(), await higherTask ?? new());
		}

		static async Task<AudioAlignment?> FindAudioAlignmentAsync(
			DuplicateItem lower, DuplicateItem higher, AiUpscaleAnalysisCache? cache,
			CancellationToken cancellationToken) {
			uint[]? lowerFingerprint;
			uint[]? higherFingerprint;
			if (ShareStorageRoot(lower.Path, higher.Path)) {
				lowerFingerprint = cache == null
					? await Task.Run(() => ChromaprintEngine.ExtractFingerprint(lower.Path, false, cancellationToken), cancellationToken)
					: await cache.GetAudioFingerprintAsync(lower.Path, cancellationToken);
				higherFingerprint = cache == null
					? await Task.Run(() => ChromaprintEngine.ExtractFingerprint(higher.Path, false, cancellationToken), cancellationToken)
					: await cache.GetAudioFingerprintAsync(higher.Path, cancellationToken);
			}
			else {
				Task<uint[]?> lowerTask = cache?.GetAudioFingerprintAsync(lower.Path, cancellationToken) ?? Task.Run(() =>
					ChromaprintEngine.ExtractFingerprint(lower.Path, false, cancellationToken), cancellationToken);
				Task<uint[]?> higherTask = cache?.GetAudioFingerprintAsync(higher.Path, cancellationToken) ?? Task.Run(() =>
					ChromaprintEngine.ExtractFingerprint(higher.Path, false, cancellationToken), cancellationToken);
				await Task.WhenAll(lowerTask, higherTask);
				lowerFingerprint = await lowerTask;
				higherFingerprint = await higherTask;
			}
			if (lowerFingerprint == null || higherFingerprint == null ||
				lowerFingerprint.Length < 20 || higherFingerprint.Length < 20)
				return null;

			return BuildAudioAlignment(lowerFingerprint, higherFingerprint, lower.Duration, higher.Duration);
		}

		static bool ShareStorageRoot(string first, string second) => string.Equals(
			Path.GetPathRoot(first), Path.GetPathRoot(second), StringComparison.OrdinalIgnoreCase);

		internal static AudioAlignment? BuildAudioAlignment(
			uint[] lowerFingerprint, uint[] higherFingerprint,
			TimeSpan lowerDuration, TimeSpan higherDuration) {
			if (lowerFingerprint.Length < 20 || higherFingerprint.Length < 20) return null;

			bool lowerIsShorter = lowerFingerprint.Length <= higherFingerprint.Length;
			uint[] shorter = lowerIsShorter ? lowerFingerprint : higherFingerprint;
			uint[] longer = lowerIsShorter ? higherFingerprint : lowerFingerprint;
			TimeSpan shorterDuration = lowerIsShorter ? lowerDuration : higherDuration;
			TimeSpan longerDuration = lowerIsShorter ? higherDuration : lowerDuration;

			// Calculate a constant-offset fallback for the common intro/outro case.
			int cropStart = Math.Max(1, shorter.Length * 15 / 100);
			int cropLength = Math.Max(10, shorter.Length * 70 / 100);
			if (cropStart + cropLength > shorter.Length) cropLength = shorter.Length - cropStart;
			var middle = new uint[cropLength];
			Array.Copy(shorter, cropStart, middle, 0, cropLength);
			var (globalSimilarity, globalOffset) = ScanEngine.SlidingWindowCompare(middle, longer);
			AudioAlignment? globalAlignment = null;
			if (globalSimilarity >= 0.65) {
				int shorterToLongerOffset = globalOffset - cropStart;
				var matches = SampleFractions.Select(fraction => {
					int shorterBlock = Math.Clamp((int)Math.Round((shorter.Length - 1) * fraction), 0, shorter.Length - 1);
					int longerBlock = shorterBlock + shorterToLongerOffset;
					return new AudioAnchorMatch(shorterBlock, longerBlock, globalSimilarity);
				}).Where(match => match.LongerBlock >= 0 && match.LongerBlock < longer.Length).ToList();
				globalAlignment = CreateAudioAlignment(matches, lowerIsShorter, shorter.Length, longer.Length,
					shorterDuration, longerDuration);
			}

			// Always match nine short windows independently. If material was inserted or
			// removed in the middle, every anchor can have a different offset; using only
			// the otherwise-good global score would misalign all samples after that edit.
			var anchors = new List<AudioAnchorMatch>(Samples);
			foreach (double fraction in SampleFractions) {
				int anchor = Math.Clamp((int)Math.Round((shorter.Length - 1) * fraction), 0, shorter.Length - 1);
				int segmentLength = Math.Min(31, shorter.Length);
				int segmentStart = Math.Clamp(anchor - segmentLength / 2, 0, shorter.Length - segmentLength);
				var segment = new uint[segmentLength];
				Array.Copy(shorter, segmentStart, segment, 0, segmentLength);
				var (similarity, offset) = ScanEngine.SlidingWindowCompare(segment, longer, 0.60f);
				if (similarity < 0.65) continue;
				anchors.Add(new AudioAnchorMatch(anchor, offset + anchor - segmentStart, similarity));
			}

			List<AudioAnchorMatch> monotonic = LongestMonotonicMatches(anchors);
			if (monotonic.Count >= 4)
				return CreateAudioAlignment(monotonic, lowerIsShorter, shorter.Length, longer.Length,
					shorterDuration, longerDuration);
			return globalAlignment;
		}

		static List<AudioAnchorMatch> LongestMonotonicMatches(List<AudioAnchorMatch> matches) {
			if (matches.Count == 0) return new();
			int[] counts = Enumerable.Repeat(1, matches.Count).ToArray();
			double[] scores = matches.Select(match => match.Similarity).ToArray();
			int[] previous = Enumerable.Repeat(-1, matches.Count).ToArray();
			for (int current = 0; current < matches.Count; current++)
				for (int prior = 0; prior < current; prior++) {
					if (matches[prior].LongerBlock >= matches[current].LongerBlock) continue;
					int candidateCount = counts[prior] + 1;
					double candidateScore = scores[prior] + matches[current].Similarity;
					if (candidateCount < counts[current] ||
						(candidateCount == counts[current] && candidateScore <= scores[current]))
						continue;
					counts[current] = candidateCount;
					scores[current] = candidateScore;
					previous[current] = prior;
				}

			int best = 0;
			for (int index = 1; index < matches.Count; index++)
				if (counts[index] > counts[best] ||
					(counts[index] == counts[best] && scores[index] > scores[best]))
					best = index;

			var result = new List<AudioAnchorMatch>(counts[best]);
			for (int index = best; index >= 0; index = previous[index]) {
				result.Add(matches[index]);
				if (previous[index] < 0) break;
			}
			result.Reverse();
			return result;
		}

		static List<VisualAnchorMatch> LongestMonotonicVisualMatches(List<VisualAnchorMatch> matches) {
			if (matches.Count == 0) return new();
			matches.Sort((first, second) => first.LowerIndex != second.LowerIndex
				? first.LowerIndex.CompareTo(second.LowerIndex)
				: first.HigherIndex.CompareTo(second.HigherIndex));
			int[] counts = Enumerable.Repeat(1, matches.Count).ToArray();
			double[] scores = matches.Select(match => match.Similarity).ToArray();
			int[] previous = Enumerable.Repeat(-1, matches.Count).ToArray();
			for (int current = 0; current < matches.Count; current++)
				for (int prior = 0; prior < current; prior++) {
					if (matches[prior].LowerIndex >= matches[current].LowerIndex ||
						matches[prior].HigherIndex >= matches[current].HigherIndex)
						continue;
					int candidateCount = counts[prior] + 1;
					double candidateScore = scores[prior] + matches[current].Similarity;
					if (candidateCount < counts[current] ||
						(candidateCount == counts[current] && candidateScore <= scores[current]))
						continue;
					counts[current] = candidateCount;
					scores[current] = candidateScore;
					previous[current] = prior;
				}

			int best = 0;
			for (int index = 1; index < matches.Count; index++)
				if (counts[index] > counts[best] ||
					(counts[index] == counts[best] && scores[index] > scores[best]))
					best = index;
			var result = new List<VisualAnchorMatch>(counts[best]);
			for (int index = best; index >= 0; index = previous[index]) {
				result.Add(matches[index]);
				if (previous[index] < 0) break;
			}
			result.Reverse();
			return result;
		}

		static FrameSignature? TryComputeFrameHash(byte[] frame, int width, int height) {
			if (frame.Length != width * height) return null;
			var small = new byte[32 * 32];
			double sum = 0;
			double sumSquares = 0;
			for (int y = 0; y < 32; y++) {
				int startY = y * height / 32;
				int endY = Math.Max(startY + 1, (y + 1) * height / 32);
				for (int x = 0; x < 32; x++) {
					int startX = x * width / 32;
					int endX = Math.Max(startX + 1, (x + 1) * width / 32);
					long cellSum = 0;
					int cellCount = 0;
					for (int sourceY = startY; sourceY < endY; sourceY++) {
						int row = sourceY * width;
						for (int sourceX = startX; sourceX < endX; sourceX++) {
							cellSum += frame[row + sourceX];
							cellCount++;
						}
					}
					byte value = (byte)(cellSum / Math.Max(1, cellCount));
					small[y * 32 + x] = value;
					sum += value;
					sumSquares += (double)value * value;
				}
			}
			double variance = sumSquares / small.Length - Math.Pow(sum / small.Length, 2);
			if (variance < 64) return null; // black/title fades create unsafe universal anchors
			return new FrameSignature(pHash.PerceptualHash.ComputePHashFromGray32x32(small), small);
		}

		static double MeanPixelSimilarity(byte[] first, byte[] second) {
			long difference = 0;
			for (int index = 0; index < first.Length; index++)
				difference += Math.Abs(first[index] - second[index]);
			return 1d - difference / (double)(first.Length * 255);
		}

		static double MapVisualTime(double lowerSeconds, List<VisualTimeAnchor> anchors) {
			if (lowerSeconds <= anchors[0].LowerSeconds)
				return lowerSeconds + anchors[0].HigherSeconds - anchors[0].LowerSeconds;
			if (lowerSeconds >= anchors[^1].LowerSeconds)
				return lowerSeconds + anchors[^1].HigherSeconds - anchors[^1].LowerSeconds;
			for (int index = 1; index < anchors.Count; index++) {
				VisualTimeAnchor right = anchors[index];
				if (lowerSeconds > right.LowerSeconds) continue;
				VisualTimeAnchor left = anchors[index - 1];
				double fraction = (lowerSeconds - left.LowerSeconds) /
					Math.Max(0.001, right.LowerSeconds - left.LowerSeconds);
				return left.HigherSeconds + (right.HigherSeconds - left.HigherSeconds) * fraction;
			}
			return lowerSeconds;
		}

		static AudioAlignment? CreateAudioAlignment(
			List<AudioAnchorMatch> matches, bool lowerIsShorter,
			int shorterLength, int longerLength,
			TimeSpan shorterDuration, TimeSpan longerDuration) {
			if (matches.Count < 2) return null;
			var lowerPositions = new List<TimeSpan>(matches.Count);
			var higherPositions = new List<TimeSpan>(matches.Count);
			var similarities = new List<double>(matches.Count);
			var offsets = new List<double>(matches.Count);
			foreach (AudioAnchorMatch match in matches) {
				double shorterSeconds = BlockToSeconds(match.ShorterBlock, shorterLength, shorterDuration);
				double longerSeconds = BlockToSeconds(match.LongerBlock, longerLength, longerDuration);
				double lowerSeconds = lowerIsShorter ? shorterSeconds : longerSeconds;
				double higherSeconds = lowerIsShorter ? longerSeconds : shorterSeconds;
				if (lowerSeconds < 0 || higherSeconds < 0 ||
					lowerSeconds >= (lowerIsShorter ? shorterDuration : longerDuration).TotalSeconds ||
					higherSeconds >= (lowerIsShorter ? longerDuration : shorterDuration).TotalSeconds)
					continue;
				lowerPositions.Add(TimeSpan.FromSeconds(lowerSeconds));
				higherPositions.Add(TimeSpan.FromSeconds(higherSeconds));
				similarities.Add(match.Similarity);
				offsets.Add(higherSeconds - lowerSeconds);
			}
			if (lowerPositions.Count < 2) return null;
			return new AudioAlignment(lowerPositions, higherPositions, Median(similarities), Median(offsets));

			static double BlockToSeconds(int block, int length, TimeSpan duration) =>
				block / (double)Math.Max(1, length - 1) * duration.TotalSeconds;
		}

		internal static AiUpscaleDetectionResult ScoreFrames(
			DuplicateItem lower,
			DuplicateItem higher,
			int lowerWidth,
			int lowerHeight,
			int higherWidth,
			int higherHeight,
			IReadOnlyList<byte[]> lowerFrames,
			IReadOnlyList<byte[]> higherFrames,
			int width,
			int height,
			double alignmentSimilarity = 0,
			double timeOffsetSeconds = 0,
			string alignmentMethod = "") {
			int frameCount = Math.Min(lowerFrames.Count, higherFrames.Count);
			if (frameCount == 0 || width < 2 || height < 2)
				return Inconclusive(lower.Path, higher.Path, "No analysable frames were supplied.");

			var correlations = new List<double>(frameCount);
			var differences = new List<double>(frameCount);
			var noveltyRatios = new List<double>(frameCount);
			var sharpnessGains = new List<double>(frameCount);
			for (int i = 0; i < frameCount; i++) {
				byte[] low = lowerFrames[i];
				byte[] high = higherFrames[i];
				if (low.Length != width * height || high.Length != width * height)
					continue;
				if (VideoPairReviewer.IsEffectivelyFlat(low) || VideoPairReviewer.IsEffectivelyFlat(high))
					continue;
				correlations.Add(GradientCorrelation(low, high, width, height));
				differences.Add(MeanAbsoluteDifference(low, high));
				double lowSharpness = LaplacianEnergy(low, width, height);
				double highSharpness = LaplacianEnergy(high, width, height);
				sharpnessGains.Add(highSharpness / Math.Max(0.001, lowSharpness));
				noveltyRatios.Add(NovelGradientRatio(low, high, width, height));
			}

			if (correlations.Count < 2)
				return Inconclusive(lower.Path, higher.Path,
					"Too few informative frames remained after filtering invalid or effectively flat samples.");

			double correlation = Median(correlations);
			double difference = Median(differences);
			double novelty = Median(noveltyRatios);
			double sharpnessGain = Median(sharpnessGains);
			double lowerPixels = (double)lowerWidth * lowerHeight;
			double higherPixels = (double)higherWidth * higherHeight;
			double resolutionScale = Math.Sqrt(higherPixels / lowerPixels);

			// A low cross-scale correlation means the samples are not aligned closely enough
			// to infer derivation. Returning an explicit inconclusive state is safer than
			// treating unrelated or differently cut footage as an upscale.
			if (correlation < 0.82 && difference > 0.035)
				return new AiUpscaleDetectionResult {
					LowerResolutionPath = lower.Path,
					HigherResolutionPath = higher.Path,
					IsConclusive = false,
					CrossScaleSimilarity = correlation,
					ContentSimilarity = Math.Clamp(1d - difference, 0, 1),
					MeanPixelDifference = difference,
					NovelDetailRatio = novelty,
					SharpnessGain = sharpnessGain,
					ResolutionScale = resolutionScale,
					SampleCount = correlations.Count,
					AlignmentSimilarity = alignmentSimilarity,
					TimeOffsetSeconds = timeOffsetSeconds,
					AlignmentMethod = alignmentMethod,
					FailureReason = "The sampled frames are not aligned closely enough for a safe upscale decision."
				};

			int score = resolutionScale switch {
				>= 2.8 => 15,
				>= 1.8 => 12,
				_ => 7
			};
			AiUpscaleEvidence evidence = AiUpscaleEvidence.None;

			double nearestScale = Math.Round(resolutionScale * 2d) / 2d;
			if (Math.Abs(resolutionScale - nearestScale) <= 0.06) {
				score += 5;
				evidence |= AiUpscaleEvidence.IntegerScale;
			}

			bool hasFilenameHint = HasUpscaleNameHint(higher.Path);
			if (hasFilenameHint) {
				score += 25;
				evidence |= AiUpscaleEvidence.FilenameHint;
			}

			if (higher.DateCreated > lower.DateCreated.AddMinutes(1)) {
				score += 2;
				evidence |= AiUpscaleEvidence.NewerHighResolutionFile;
			}

			if (lower.BitRateKbs > 0 && higher.BitRateKbs > 0) {
				double densityRatio = (double)higher.BitRateKbs / higherPixels /
					((double)lower.BitRateKbs / lowerPixels);
				if (densityRatio <= 0.5) {
					score += 8;
					evidence |= AiUpscaleEvidence.LowBitrateDensity;
				}
				else if (densityRatio <= 0.75) {
					score += 4;
					evidence |= AiUpscaleEvidence.LowBitrateDensity;
				}
			}

			if (correlation >= 0.985) {
				score += 25;
				evidence |= AiUpscaleEvidence.VeryStrongCrossScaleMatch;
			}
			else if (correlation >= 0.96) score += 18;
			else if (correlation >= 0.91) score += 10;
			else score += 4;

			if (difference <= 0.018) {
				score += 20;
				evidence |= AiUpscaleEvidence.VeryStrongCrossScaleMatch;
			}
			else if (difference <= 0.035) score += 14;
			else if (difference <= 0.06) score += 7;

			// AI enhancement often adds sharpened or hallucinated texture, which can lower
			// raw gradient correlation even though the enlarged video collapses almost
			// exactly back onto the source. Tool-style filenames plus that very low pixel
			// residual are strong joint evidence (e.g. common *_prob4 outputs).
			bool enhancedUpscaleSignature = hasFilenameHint && difference <= 0.035;
			if (enhancedUpscaleSignature) score += 25;

			if (novelty <= 0.12) {
				score += 15;
				evidence |= AiUpscaleEvidence.LittleNovelDetail;
			}
			else if (novelty <= 0.22) {
				score += 9;
				evidence |= AiUpscaleEvidence.LittleNovelDetail;
			}
			else if (novelty <= 0.35) score += 4;
			else if (!enhancedUpscaleSignature) score -= 8;

			if (sharpnessGain <= 1.08) {
				score += 18;
				evidence |= AiUpscaleEvidence.LittleSharpnessGain;
			}
			else if (sharpnessGain <= 1.22) {
				score += 10;
				evidence |= AiUpscaleEvidence.LittleSharpnessGain;
			}
			else if (sharpnessGain <= 1.45) score += 3;
			else if (!enhancedUpscaleSignature) score -= 8;

			return new AiUpscaleDetectionResult {
				LowerResolutionPath = lower.Path,
				HigherResolutionPath = higher.Path,
				Probability = Math.Clamp(score, 0, 100),
				IsConclusive = true,
				CrossScaleSimilarity = correlation,
				ContentSimilarity = Math.Clamp(1d - difference, 0, 1),
				MeanPixelDifference = difference,
				NovelDetailRatio = novelty,
				SharpnessGain = sharpnessGain,
				ResolutionScale = resolutionScale,
				SampleCount = correlations.Count,
				AlignmentSimilarity = alignmentSimilarity,
				TimeOffsetSeconds = timeOffsetSeconds,
				AlignmentMethod = alignmentMethod,
				Evidence = evidence,
			};
		}

		static AiUpscaleDetectionResult Inconclusive(string lower, string higher, string reason) => new() {
			LowerResolutionPath = lower,
			HigherResolutionPath = higher,
			IsConclusive = false,
			FailureReason = reason
		};

		static bool HasUpscaleNameHint(string path) {
			string name = Path.GetFileNameWithoutExtension(path);
			string[] hints = ["topaz", "video ai", "upscale", "upscaled", "enhance", "enhanced", "remini", "waifu2x", "esrgan", "real-esrgan", "_prob", "-prob", "ai放大", "ai超分", "ai修复", "ai增强", "ai高清修复", "ai高清增强", "超分辨率", "2k增强", "2k修复", "4k增强", "4k修复", "8k增强", "8k修复"];
			return hints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));
		}

		static bool HasExplicitUpscaleNameHint(string path) {
			string name = Path.GetFileNameWithoutExtension(path);
			string[] explicitHints = [
				"topaz", "video ai", "upscale", "upscaled", "remini", "waifu2x", "esrgan", "real-esrgan",
				"_prob", "-prob", "ai放大", "ai超分", "ai修复", "ai增强", "ai高清修复", "ai高清增强", "超分辨率",
				"2k增强", "2k修复", "4k增强", "4k修复", "8k增强", "8k修复"
			];
			return explicitHints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));
		}

		static double MeanAbsoluteDifference(byte[] first, byte[] second) {
			long total = 0;
			for (int i = 0; i < first.Length; i++)
				total += Math.Abs(first[i] - second[i]);
			return total / (double)first.Length / 255d;
		}

		static double GradientCorrelation(byte[] first, byte[] second, int width, int height) {
			double sumA = 0;
			double sumB = 0;
			double sumAA = 0;
			double sumBB = 0;
			double sumAB = 0;
			int count = 0;
			for (int y = 0; y < height; y++) {
				int row = y * width;
				for (int x = 0; x < width - 1; x++)
					Accumulate(first[row + x + 1] - first[row + x], second[row + x + 1] - second[row + x]);
			}
			for (int y = 0; y < height - 1; y++) {
				int row = y * width;
				for (int x = 0; x < width; x++)
					Accumulate(first[row + width + x] - first[row + x], second[row + width + x] - second[row + x]);
			}
			double numerator = count * sumAB - sumA * sumB;
			double varianceA = count * sumAA - sumA * sumA;
			double varianceB = count * sumBB - sumB * sumB;
			double denominator = Math.Sqrt(Math.Max(0, varianceA) * Math.Max(0, varianceB));
			return denominator > 0 ? Math.Clamp(numerator / denominator, -1, 1) : 0;

			void Accumulate(int a, int b) {
				sumA += a;
				sumB += b;
				sumAA += (double)a * a;
				sumBB += (double)b * b;
				sumAB += (double)a * b;
				count++;
			}
		}

		static double LaplacianEnergy(byte[] image, int width, int height) {
			double total = 0;
			int count = 0;
			for (int y = 1; y < height - 1; y++) {
				int row = y * width;
				for (int x = 1; x < width - 1; x++) {
					int center = image[row + x] * 4;
					int neighbours = image[row + x - 1] + image[row + x + 1] +
						image[row - width + x] + image[row + width + x];
					total += Math.Abs(center - neighbours);
					count++;
				}
			}
			return total / Math.Max(1, count);
		}

		static double NovelGradientRatio(byte[] lower, byte[] higher, int width, int height) {
			double residual = 0;
			double higherEnergy = 0;
			int count = 0;
			for (int y = 0; y < height; y++) {
				int row = y * width;
				for (int x = 0; x < width - 1; x++)
					Accumulate(lower[row + x + 1] - lower[row + x], higher[row + x + 1] - higher[row + x]);
			}
			for (int y = 0; y < height - 1; y++) {
				int row = y * width;
				for (int x = 0; x < width; x++)
					Accumulate(lower[row + width + x] - lower[row + x], higher[row + width + x] - higher[row + x]);
			}
			return residual / Math.Max(1, higherEnergy);

			void Accumulate(int lowGradient, int highGradient) {
				residual += Math.Abs(highGradient - lowGradient);
				higherEnergy += Math.Abs(highGradient);
				count++;
			}
		}

		static double Median(List<double> values) {
			values.Sort();
			int middle = values.Count / 2;
			return values.Count % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
		}

		internal sealed record AudioAlignment(
			List<TimeSpan> LowerPositions,
			List<TimeSpan> HigherPositions,
			double Similarity,
			double OffsetSeconds);

		sealed record AudioAnchorMatch(int ShorterBlock, int LongerBlock, double Similarity);
		sealed record VisualAnchorMatch(int LowerIndex, int HigherIndex, double Similarity);
		sealed record VisualTimeAnchor(double LowerSeconds, double HigherSeconds, double Similarity);
		sealed record FrameSignature(ulong Hash, byte[] Pixels);
		internal sealed record VisualAlignmentSearch(IReadOnlyList<AudioAlignment> Alignments, double BestSimilarity);
	}
}
