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

using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	/// <summary>
	/// Pure safety gate for automatic pair exclusions. A visual "unrelated"
	/// result remains useful audit evidence, but it cannot remove an edge when
	/// partial-clip metadata or incomplete whole-timeline coverage makes uniformly
	/// sampled frames unsafe as negative proof.
	/// </summary>
	internal static class DeepReviewExclusionPolicy {
		internal const int RequiredValidFrames = 18;
		internal const double MinimumComparableDurationRatio = 0.90d;

		internal static DeepReviewExclusionDecision Evaluate(
			DuplicateItem first, DuplicateItem second, VideoPairReviewResult review) {
			ArgumentNullException.ThrowIfNull(first);
			ArgumentNullException.ThrowIfNull(second);
			ArgumentNullException.ThrowIfNull(review);

			bool visualCriteriaMet = review.Disposition == PairDisposition.Unrelated &&
				review.Confidence >= 0.85d &&
				review.FirstValidFrameCount >= 10 && review.SecondValidFrameCount >= 10 &&
				review.AnchorCount == 0 && review.CandidateMatchCount == 0 &&
				review.MeanBestPairScore < 0.50d && review.BestPairScore < 0.68d;
			bool partialClipEvidence = first.Flags.HasFlag(DuplicateFlags.PartialClip) ||
				second.Flags.HasFlag(DuplicateFlags.PartialClip) ||
				first.PartialClipOffset != TimeSpan.Zero || second.PartialClipOffset != TimeSpan.Zero ||
				review.Variants.HasFlag(VariantKind.PartialClip);
			double firstDuration = first.Duration.TotalSeconds;
			double secondDuration = second.Duration.TotalSeconds;
			bool durationsValid = IsFinitePositive(firstDuration) && IsFinitePositive(secondDuration);
			double durationRatio = durationsValid
				? Math.Min(firstDuration, secondDuration) / Math.Max(firstDuration, secondDuration)
				: 0d;
			bool completeFrameCoverage = review.FirstValidFrameCount >= RequiredValidFrames &&
				review.SecondValidFrameCount >= RequiredValidFrames;
			bool fullTimelineCoverageTrusted = !partialClipEvidence && durationsValid &&
				durationRatio >= MinimumComparableDurationRatio && completeFrameCoverage;

			if (partialClipEvidence)
				return Decision(visualCriteriaMet, false, true, durationRatio,
					ContentRelation.PartialOverlap, PairDisposition.RelatedKeepBoth,
					"partial-clip-evidence",
					"Keep both: scan metadata contains partial-clip flags/offsets or visual overlap evidence; whole-video samples cannot overrule that positive relationship evidence.");
			if (!visualCriteriaMet)
				return Decision(false, fullTimelineCoverageTrusted, false, durationRatio,
					review.Relation, review.Disposition, "not-unrelated-threshold",
					"Not applied: the visual review did not meet every conservative unrelated threshold.");
			if (!durationsValid)
				return Decision(true, false, false, durationRatio,
					review.Relation, review.Disposition, "duration-unavailable",
					"Suppressed: one or both durations are unavailable, so full-timeline coverage cannot be trusted.");
			if (durationRatio < MinimumComparableDurationRatio)
				return Decision(true, false, false, durationRatio,
					review.Relation, review.Disposition, "duration-ratio-mismatch",
					$"Suppressed: the shorter video is only {durationRatio:P1} of the longer video; a missed partial clip or different edit remains possible.");
			if (!completeFrameCoverage)
				return Decision(true, false, false, durationRatio,
					review.Relation, review.Disposition, "insufficient-timeline-coverage",
					$"Suppressed: only {review.FirstValidFrameCount}/{review.SecondValidFrameCount} valid frames cover the two timelines; at least {RequiredValidFrames}/21 are required for each.");

			return Decision(true, true, false, durationRatio,
				review.Relation, review.Disposition, "applied-high-confidence-unrelated",
				"Applied: high-confidence unrelated evidence has comparable durations and reliable full-timeline sample coverage.");
		}

		static bool IsFinitePositive(double value) => value > 0d &&
			!double.IsNaN(value) && !double.IsInfinity(value);

		static DeepReviewExclusionDecision Decision(
			bool visualCriteriaMet, bool fullTimelineCoverageTrusted,
			bool partialClipEvidence, double durationRatio,
			ContentRelation effectiveRelation, PairDisposition effectiveDisposition,
			string code, string reason) => new(
				visualCriteriaMet,
				fullTimelineCoverageTrusted,
				partialClipEvidence,
				durationRatio,
				visualCriteriaMet && fullTimelineCoverageTrusted,
				effectiveRelation,
				effectiveDisposition,
				code,
				reason);
	}

	internal readonly record struct DeepReviewExclusionDecision(
		bool VisualCriteriaMet,
		bool FullTimelineCoverageTrusted,
		bool HasPartialClipEvidence,
		double DurationRatio,
		bool ApplyAsExclusion,
		ContentRelation EffectiveRelation,
		PairDisposition EffectiveDisposition,
		string Code,
		string Reason);
}
