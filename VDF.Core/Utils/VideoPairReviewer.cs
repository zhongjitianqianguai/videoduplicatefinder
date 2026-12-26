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

using VDF.Core.pHash;
using System.Linq;

namespace VDF.Core.Utils {
	public enum ContentRelation {
		Unknown,
		SameTimeline,
		PartialOverlap,
		DifferentEdit,
		Unrelated,
	}

	public enum PairDisposition {
		Equivalent,
		RelatedKeepBoth,
		Unrelated,
		ManualReview,
	}

	public enum KeeperDecision {
		Undetermined,
		KeepFirst,
		KeepSecond,
		KeepBoth,
	}

	[Flags]
	public enum VariantKind {
		None = 0,
		ProbableReencode = 1,
		ResolutionVariant = 2,
		DurationVariant = 4,
		PartialClip = 8,
		DifferentEdit = 16,
		LadaDerivative = 32,
		Mirrored = 64,
	}

	/// <summary>
	/// A persistable, decoded frame feature. The reviewer never opens the source
	/// path: callers extract these bytes once and may reuse them in later audits.
	/// </summary>
	public sealed record VideoPairFrameFeature(
		double TimeSeconds,
		int Width,
		int Height,
		byte[] GrayBytes,
		bool IsFlat = false);

	/// <summary>
	/// Persistable features for one video. Twenty-one uniformly distributed frames
	/// are recommended. Invalid or flat frames are ignored rather than treated as
	/// evidence that two videos are unrelated.
	/// </summary>
	public sealed record VideoPairFeatures(
		string Path,
		double DurationSeconds,
		int Width,
		int Height,
		IReadOnlyList<VideoPairFrameFeature> Frames);

	public sealed record VideoPairAnchor(
		int FirstFrameIndex,
		int SecondFrameIndex,
		double FirstTimeSeconds,
		double SecondTimeSeconds,
		double PHashSimilarity,
		double GradientCorrelation,
		double MeanAbsoluteDifference,
		double Score,
		bool Mirrored = false);

	public sealed class VideoPairReviewResult {
		public ContentRelation Relation { get; init; }
		public PairDisposition Disposition { get; init; }
		public KeeperDecision Keeper { get; init; }
		public VariantKind Variants { get; init; }
		public double Confidence { get; init; }
		public int FirstValidFrameCount { get; init; }
		public int SecondValidFrameCount { get; init; }
		public int CandidateMatchCount { get; init; }
		public int AnchorCount { get; init; }
		public double FirstCoverage { get; init; }
		public double SecondCoverage { get; init; }
		public double OverlapCoverage { get; init; }
		public double TimelineConsistency { get; init; }
		public double MeanPHashSimilarity { get; init; }
		public double MeanGradientCorrelation { get; init; }
		public double MeanAbsoluteDifference { get; init; }
		public double BestPairScore { get; init; }
		public double MeanBestPairScore { get; init; }
		public IReadOnlyList<VideoPairAnchor> Anchors { get; init; } = [];
		public string Reason { get; init; } = string.Empty;
	}

	/// <summary>
	/// Pure pairwise content review over persisted grayscale features. It evaluates
	/// all 21x21 cross-time combinations and retains the strongest monotonic anchor
	/// chain, so constant intro offsets and partial clips do not depend on equal
	/// relative timestamps.
	/// </summary>
	public static class VideoPairReviewer {
		const int MaxFrames = 21;
		const int NormalizedSide = 32;
		const int MinimumEvidenceFrames = 5;

		public static VideoPairReviewResult Review(VideoPairFeatures first, VideoPairFeatures second) {
			ArgumentNullException.ThrowIfNull(first);
			ArgumentNullException.ThrowIfNull(second);

			var firstFrames = PrepareFrames(first.Frames, mirror: false);
			var secondFrames = PrepareFrames(second.Frames, mirror: true);
			bool ladaPair = RetentionVariantPairFilter.ShouldKeepBoth(first.Path ?? string.Empty, second.Path ?? string.Empty);
			VariantKind baseVariants = GetBaseVariants(first, second, ladaPair);

			if (firstFrames.Count < MinimumEvidenceFrames || secondFrames.Count < MinimumEvidenceFrames)
				return BuildInsufficientResult(firstFrames.Count, secondFrames.Count, baseVariants, ladaPair);

			var comparisons = new PairComparison[firstFrames.Count, secondFrames.Count];
			int candidateCount = 0;
			double bestPairScore = 0d;
			double bestRowsSum = 0d;
			for (int i = 0; i < firstFrames.Count; i++) {
				double bestRow = 0d;
				for (int j = 0; j < secondFrames.Count; j++) {
					PairComparison comparison = Compare(firstFrames[i], secondFrames[j]);
					comparisons[i, j] = comparison;
					bestRow = Math.Max(bestRow, comparison.Score);
					bestPairScore = Math.Max(bestPairScore, comparison.Score);
					if (comparison.IsAnchor)
						candidateCount++;
				}
				bestRowsSum += bestRow;
			}

			var anchors = FindLongestMonotonicAnchors(firstFrames, secondFrames, comparisons);
			double firstCoverage = Divide(anchors.Count, firstFrames.Count);
			double secondCoverage = Divide(anchors.Count, secondFrames.Count);
			double overlapCoverage = Math.Min(firstCoverage, secondCoverage);
			double timelineConsistency = CalculateTimelineConsistency(anchors, firstFrames, secondFrames);
			double meanPHash = anchors.Count == 0 ? 0d : anchors.Average(anchor => anchor.PHashSimilarity);
			double meanGradient = anchors.Count == 0 ? 0d : anchors.Average(anchor => anchor.GradientCorrelation);
			double meanMad = anchors.Count == 0 ? 1d : anchors.Average(anchor => anchor.MeanAbsoluteDifference);
			double meanAnchorScore = anchors.Count == 0 ? 0d : anchors.Average(anchor => anchor.Score);
			double meanBestPairScore = bestRowsSum / firstFrames.Count;

			var classification = Classify(
				firstFrames.Count, secondFrames.Count, candidateCount, anchors.Count,
				firstCoverage, secondCoverage, timelineConsistency,
				meanPHash, meanGradient, meanMad, meanAnchorScore,
				bestPairScore, meanBestPairScore);

			VariantKind variants = baseVariants | classification.Variants;
			if (anchors.Count > 0 && anchors.Count(anchor => anchor.Mirrored) * 2 >= anchors.Count)
				variants |= VariantKind.Mirrored;
			ContentRelation relation = classification.Relation;
			PairDisposition disposition = classification.Disposition;
			KeeperDecision keeper = classification.Keeper;
			double confidence = classification.Confidence;
			string reason = classification.Reason;

			// An exact name.ext/name.lada.ext relationship is an explicit retention
			// policy. It never turns weak AI/upscale evidence into "unrelated" and it
			// never allows the ordinary duplicate keeper decision to discard either file.
			if (ladaPair) {
				if (relation == ContentRelation.Unrelated)
					relation = ContentRelation.Unknown;
				disposition = PairDisposition.RelatedKeepBoth;
				keeper = KeeperDecision.KeepBoth;
				confidence = Math.Max(confidence, 0.95d);
				reason = $"Exact name.lada.ext retention pair; keep both. Visual review: {reason}";
			}

			return new VideoPairReviewResult {
				Relation = relation,
				Disposition = disposition,
				Keeper = keeper,
				Variants = variants,
				Confidence = Clamp01(confidence),
				FirstValidFrameCount = firstFrames.Count,
				SecondValidFrameCount = secondFrames.Count,
				CandidateMatchCount = candidateCount,
				AnchorCount = anchors.Count,
				FirstCoverage = firstCoverage,
				SecondCoverage = secondCoverage,
				OverlapCoverage = overlapCoverage,
				TimelineConsistency = timelineConsistency,
				MeanPHashSimilarity = meanPHash,
				MeanGradientCorrelation = meanGradient,
				MeanAbsoluteDifference = meanMad,
				BestPairScore = bestPairScore,
				MeanBestPairScore = meanBestPairScore,
				Anchors = anchors,
				Reason = reason,
			};
		}

		static VideoPairReviewResult BuildInsufficientResult(
			int firstCount, int secondCount, VariantKind variants, bool ladaPair) => new() {
			Relation = ContentRelation.Unknown,
			Disposition = ladaPair ? PairDisposition.RelatedKeepBoth : PairDisposition.ManualReview,
			Keeper = ladaPair ? KeeperDecision.KeepBoth : KeeperDecision.Undetermined,
			Variants = variants,
			Confidence = ladaPair ? 0.95d : 0.15d,
			FirstValidFrameCount = firstCount,
			SecondValidFrameCount = secondCount,
			MeanAbsoluteDifference = 1d,
			Reason = ladaPair
				? "Exact name.lada.ext retention pair; keep both despite insufficient visual frames."
				: "Insufficient non-flat persisted frames; manual review required.",
		};

		static VariantKind GetBaseVariants(VideoPairFeatures first, VideoPairFeatures second, bool ladaPair) {
			VariantKind result = VariantKind.None;
			if (first.Width > 0 && first.Height > 0 && second.Width > 0 && second.Height > 0 &&
				(first.Width != second.Width || first.Height != second.Height))
				result |= VariantKind.ResolutionVariant;
			double longest = Math.Max(first.DurationSeconds, second.DurationSeconds);
			if (longest > 0d && Math.Abs(first.DurationSeconds - second.DurationSeconds) / longest > 0.02d)
				result |= VariantKind.DurationVariant;
			if (ladaPair)
				result |= VariantKind.LadaDerivative;
			return result;
		}

		static List<PreparedFrame> PrepareFrames(IReadOnlyList<VideoPairFrameFeature>? features, bool mirror) {
			if (features == null || features.Count == 0)
				return [];

			var result = new List<PreparedFrame>(Math.Min(features.Count, MaxFrames));
			foreach (var indexed in features
				.Select((feature, index) => (Feature: feature, Index: index))
				.OrderBy(value => value.Feature.TimeSeconds)
				.Take(MaxFrames)) {
				var feature = indexed.Feature;
				if (feature.GrayBytes == null || feature.Width <= 1 || feature.Height <= 1 ||
					feature.GrayBytes.Length != feature.Width * feature.Height ||
					double.IsNaN(feature.TimeSeconds) || double.IsInfinity(feature.TimeSeconds))
					continue;

				byte[] normalized = Normalize(feature.GrayBytes, feature.Width, feature.Height);
				if (feature.IsFlat || IsEffectivelyFlat(normalized))
					continue;
				// The right-hand frame and its mirror are shared by every row of the matrix.
				var flipped = mirror ? GrayBytesUtils.FlipGrayScale(normalized) : null;
				result.Add(new PreparedFrame(
					indexed.Index, feature.TimeSeconds, normalized,
					PerceptualHash.ComputePHashFromGray32x32(normalized),
					flipped, flipped == null ? 0UL : PerceptualHash.ComputePHashFromGray32x32(flipped)));
			}
			return result;
		}

		static byte[] Normalize(byte[] source, int width, int height) {
			if (width == NormalizedSide && height == NormalizedSide)
				return source;

			var result = new byte[NormalizedSide * NormalizedSide];
			for (int y = 0; y < NormalizedSide; y++) {
				double sourceY = (y + 0.5d) * height / NormalizedSide - 0.5d;
				int y0 = Math.Clamp((int)Math.Floor(sourceY), 0, height - 1);
				int y1 = Math.Min(y0 + 1, height - 1);
				double fy = Math.Clamp(sourceY - y0, 0d, 1d);
				for (int x = 0; x < NormalizedSide; x++) {
					double sourceX = (x + 0.5d) * width / NormalizedSide - 0.5d;
					int x0 = Math.Clamp((int)Math.Floor(sourceX), 0, width - 1);
					int x1 = Math.Min(x0 + 1, width - 1);
					double fx = Math.Clamp(sourceX - x0, 0d, 1d);
					double top = source[y0 * width + x0] * (1d - fx) + source[y0 * width + x1] * fx;
					double bottom = source[y1 * width + x0] * (1d - fx) + source[y1 * width + x1] * fx;
					result[y * NormalizedSide + x] = (byte)Math.Clamp(
						(int)Math.Round(top * (1d - fy) + bottom * fy), 0, 255);
				}
			}
			return result;
		}

		internal static bool IsEffectivelyFlat(byte[] pixels) {
			double mean = pixels.Average(value => (double)value);
			double variance = pixels.Sum(value => (value - mean) * (value - mean)) / pixels.Length;
			return variance < 2.25d;
		}

		static PairComparison Compare(PreparedFrame first, PreparedFrame second) {
			PairComparison direct = CompareOrientation(first, second.GrayBytes, second.PHash, false);
			PairComparison mirrored = CompareOrientation(first, second.FlippedGrayBytes!, second.FlippedHash, true);
			return mirrored.Score > direct.Score ? mirrored : direct;
		}

		static PairComparison CompareOrientation(
			PreparedFrame first, byte[] secondBytes, ulong secondHash, bool mirrored) {
			double pHash = PHashCompare.Similarity(first.PHash, secondHash);
			double gradient = GradientCorrelation(first.GrayBytes, secondBytes);
			double mad = MeanAbsoluteDifference(first.GrayBytes, secondBytes);
			double score = Clamp01(0.55d * pHash + 0.35d * Math.Max(0d, gradient) + 0.10d * (1d - mad));
			bool isAnchor = pHash >= 0.80d && gradient >= 0.48d && (mad <= 0.30d || gradient >= 0.85d) ||
				pHash >= 0.92d && gradient >= 0.30d && mad <= 0.22d;
			return new PairComparison(pHash, gradient, mad, score, isAnchor, mirrored);
		}

		static List<VideoPairAnchor> FindLongestMonotonicAnchors(
			IReadOnlyList<PreparedFrame> first, IReadOnlyList<PreparedFrame> second,
			PairComparison[,] comparisons) {
			int n = first.Count;
			int m = second.Count;
			var counts = new int[n + 1, m + 1];
			var quality = new double[n + 1, m + 1];
			var direction = new byte[n + 1, m + 1];

			for (int i = 1; i <= n; i++) {
				for (int j = 1; j <= m; j++) {
					Select(counts[i - 1, j], quality[i - 1, j], 1, ref counts[i, j], ref quality[i, j], ref direction[i, j]);
					Select(counts[i, j - 1], quality[i, j - 1], 2, ref counts[i, j], ref quality[i, j], ref direction[i, j]);
					PairComparison comparison = comparisons[i - 1, j - 1];
					if (comparison.IsAnchor)
						Select(counts[i - 1, j - 1] + 1, quality[i - 1, j - 1] + comparison.Score,
							3, ref counts[i, j], ref quality[i, j], ref direction[i, j]);
				}
			}

			var result = new List<VideoPairAnchor>(counts[n, m]);
			int row = n;
			int column = m;
			while (row > 0 && column > 0) {
				switch (direction[row, column]) {
					case 3:
						PreparedFrame firstFrame = first[row - 1];
						PreparedFrame secondFrame = second[column - 1];
						PairComparison comparison = comparisons[row - 1, column - 1];
						result.Add(new VideoPairAnchor(
							firstFrame.OriginalIndex, secondFrame.OriginalIndex,
							firstFrame.TimeSeconds, secondFrame.TimeSeconds,
							comparison.PHashSimilarity, comparison.GradientCorrelation,
							comparison.MeanAbsoluteDifference, comparison.Score, comparison.Mirrored));
						row--;
						column--;
						break;
					case 1:
						row--;
						break;
					case 2:
						column--;
						break;
					default:
						row = 0;
						column = 0;
						break;
				}
			}
			result.Reverse();
			return result;
		}

		static void Select(int candidateCount, double candidateQuality, byte candidateDirection,
			ref int count, ref double quality, ref byte direction) {
			if (candidateCount < count || candidateCount == count && candidateQuality <= quality)
				return;
			count = candidateCount;
			quality = candidateQuality;
			direction = candidateDirection;
		}

		static double CalculateTimelineConsistency(
			IReadOnlyList<VideoPairAnchor> anchors,
			IReadOnlyList<PreparedFrame> first,
			IReadOnlyList<PreparedFrame> second) {
			if (anchors.Count < 2)
				return 0d;

			double meanX = anchors.Average(anchor => anchor.FirstTimeSeconds);
			double meanY = anchors.Average(anchor => anchor.SecondTimeSeconds);
			double varianceX = anchors.Sum(anchor => Math.Pow(anchor.FirstTimeSeconds - meanX, 2d));
			double covariance = anchors.Sum(anchor =>
				(anchor.FirstTimeSeconds - meanX) * (anchor.SecondTimeSeconds - meanY));
			double slope = varianceX > 0d ? covariance / varianceX : 1d;
			double intercept = meanY - slope * meanX;
			double rmse = Math.Sqrt(anchors.Average(anchor => Math.Pow(
				anchor.SecondTimeSeconds - (intercept + slope * anchor.FirstTimeSeconds), 2d)));
			double firstInterval = MedianPositiveInterval(first);
			double secondInterval = MedianPositiveInterval(second);
			double tolerance = Math.Max(0.5d, Math.Max(firstInterval, secondInterval) * 0.75d);
			double residualScore = 1d / (1d + rmse / tolerance);
			double slopeScore = slope is >= 0.5d and <= 2d ? 1d : 0.5d;
			return Clamp01(residualScore * slopeScore);
		}

		static double MedianPositiveInterval(IReadOnlyList<PreparedFrame> frames) {
			var intervals = new List<double>(frames.Count - 1);
			for (int i = 1; i < frames.Count; i++) {
				double interval = frames[i].TimeSeconds - frames[i - 1].TimeSeconds;
				if (interval > 0d)
					intervals.Add(interval);
			}
			if (intervals.Count == 0)
				return 1d;
			intervals.Sort();
			int middle = intervals.Count / 2;
			return intervals.Count % 2 == 0
				? (intervals[middle - 1] + intervals[middle]) / 2d
				: intervals[middle];
		}

		static Classification Classify(
			int firstCount, int secondCount, int candidateCount, int anchorCount,
			double firstCoverage, double secondCoverage, double timelineConsistency,
			double meanPHash, double meanGradient, double meanMad, double meanAnchorScore,
			double bestPairScore, double meanBestPairScore) {
			bool sameTimeline = anchorCount >= 8 && firstCoverage >= 0.78d && secondCoverage >= 0.78d &&
				timelineConsistency >= 0.68d && meanPHash >= 0.84d && meanGradient >= 0.52d &&
				meanAnchorScore >= 0.78d;
			if (sameTimeline) {
				double confidence = 0.55d + 0.18d * Math.Min(firstCoverage, secondCoverage) +
					0.14d * timelineConsistency + 0.13d * meanAnchorScore;
				return new Classification(
					ContentRelation.SameTimeline, PairDisposition.Equivalent, KeeperDecision.Undetermined,
					VariantKind.ProbableReencode, confidence,
					$"High-coverage monotonic timeline: {anchorCount} anchors, " +
					$"{Math.Min(firstCoverage, secondCoverage):P0} coverage, pHash {meanPHash:P1}, " +
					$"gradient {meanGradient:P1}, MAD {meanMad:P1}.");
			}

			bool related = anchorCount >= 5 && Math.Max(firstCoverage, secondCoverage) >= 0.28d &&
				meanPHash >= 0.82d && meanGradient >= 0.50d && meanAnchorScore >= 0.77d;
			if (related && timelineConsistency >= 0.55d) {
				double confidence = 0.48d + 0.18d * Math.Min(1d, anchorCount / 10d) +
					0.16d * timelineConsistency + 0.12d * meanAnchorScore;
				return new Classification(
					ContentRelation.PartialOverlap, PairDisposition.RelatedKeepBoth, KeeperDecision.KeepBoth,
					VariantKind.PartialClip, confidence,
					$"Monotonic content overlap without full coverage: {anchorCount} anchors, " +
					$"coverage {firstCoverage:P0}/{secondCoverage:P0}; keep both edits.");
			}

			if (related) {
				double confidence = 0.45d + 0.18d * Math.Min(1d, anchorCount / 10d) +
					0.15d * meanAnchorScore;
				return new Classification(
					ContentRelation.DifferentEdit, PairDisposition.RelatedKeepBoth, KeeperDecision.KeepBoth,
					VariantKind.DifferentEdit, confidence,
					$"Several strong visual anchors exist but the time mapping changes " +
					$"(consistency {timelineConsistency:P0}); keep both edits.");
			}

			int minimumCount = Math.Min(firstCount, secondCount);
			bool clearlyUnrelated = minimumCount >= 10 && anchorCount == 0 && candidateCount == 0 &&
				meanBestPairScore < 0.62d && bestPairScore < 0.76d;
			if (clearlyUnrelated) {
				double confidence = 0.76d + 0.18d * (1d - meanBestPairScore);
				return new Classification(
					ContentRelation.Unrelated, PairDisposition.Unrelated, KeeperDecision.KeepBoth,
					VariantKind.None, confidence,
					$"No structural anchors across {firstCount * secondCount} cross-time comparisons; " +
					$"mean best-frame score {meanBestPairScore:P1}.");
			}

			return new Classification(
				ContentRelation.Unknown, PairDisposition.ManualReview, KeeperDecision.Undetermined,
				VariantKind.None, 0.35d + 0.25d * Math.Min(1d, anchorCount / 5d),
				anchorCount == 1
					? "Only one monotonic anchor was found; a shared intro or coincidental scene is not enough to claim related content."
					: $"Evidence is inconclusive ({anchorCount} anchors, best score {bestPairScore:P1}); manual review required.");
		}

		static double GradientCorrelation(byte[] first, byte[] second) {
			double sumA = 0d;
			double sumB = 0d;
			double sumAA = 0d;
			double sumBB = 0d;
			double sumAB = 0d;
			int count = 0;
			for (int y = 0; y < NormalizedSide; y++) {
				int row = y * NormalizedSide;
				for (int x = 0; x < NormalizedSide - 1; x++)
					Accumulate(first[row + x + 1] - first[row + x], second[row + x + 1] - second[row + x]);
			}
			for (int y = 0; y < NormalizedSide - 1; y++) {
				int row = y * NormalizedSide;
				for (int x = 0; x < NormalizedSide; x++)
					Accumulate(first[row + NormalizedSide + x] - first[row + x],
						second[row + NormalizedSide + x] - second[row + x]);
			}
			double numerator = count * sumAB - sumA * sumB;
			double varianceA = count * sumAA - sumA * sumA;
			double varianceB = count * sumBB - sumB * sumB;
			double denominator = Math.Sqrt(Math.Max(0d, varianceA) * Math.Max(0d, varianceB));
			return denominator > 0d ? Math.Clamp(numerator / denominator, -1d, 1d) : 0d;

			void Accumulate(int a, int b) {
				sumA += a;
				sumB += b;
				sumAA += (double)a * a;
				sumBB += (double)b * b;
				sumAB += (double)a * b;
				count++;
			}
		}

		static double MeanAbsoluteDifference(byte[] first, byte[] second) {
			long sum = 0;
			for (int i = 0; i < first.Length; i++)
				sum += Math.Abs(first[i] - second[i]);
			return (double)sum / first.Length / 255d;
		}

		static double Divide(int numerator, int denominator) =>
			denominator == 0 ? 0d : (double)numerator / denominator;

		static double Clamp01(double value) => Math.Clamp(value, 0d, 1d);

		sealed record PreparedFrame(
			int OriginalIndex, double TimeSeconds, byte[] GrayBytes, ulong PHash, byte[]? FlippedGrayBytes, ulong FlippedHash);
		readonly record struct PairComparison(
			double PHashSimilarity,
			double GradientCorrelation,
			double MeanAbsoluteDifference,
			double Score,
			bool IsAnchor,
			bool Mirrored);
		readonly record struct Classification(
			ContentRelation Relation,
			PairDisposition Disposition,
			KeeperDecision Keeper,
			VariantKind Variants,
			double Confidence,
			string Reason);
	}
}
