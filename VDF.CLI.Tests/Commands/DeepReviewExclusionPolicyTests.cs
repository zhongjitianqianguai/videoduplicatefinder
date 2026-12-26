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

using VDF.CLI.Commands;
using VDF.CLI.Output;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Commands;

public class DeepReviewExclusionPolicyTests {
	[Fact]
	public void Evaluate_PartialClipFlag_PreservesPositiveRelationshipEvidence() {
		var first = Video(TimeSpan.FromMinutes(20));
		var second = Video(TimeSpan.FromMinutes(20));
		second.Flags = DuplicateFlags.PartialClip;

		DeepReviewExclusionDecision decision = DeepReviewExclusionPolicy.Evaluate(
			first, second, ClearlyUnrelatedReview());

		Assert.True(decision.VisualCriteriaMet);
		Assert.True(decision.HasPartialClipEvidence);
		Assert.False(decision.FullTimelineCoverageTrusted);
		Assert.False(decision.ApplyAsExclusion);
		Assert.Equal(ContentRelation.PartialOverlap, decision.EffectiveRelation);
		Assert.Equal(PairDisposition.RelatedKeepBoth, decision.EffectiveDisposition);
		Assert.Equal("partial-clip-evidence", decision.Code);
	}

	[Fact]
	public void Evaluate_PartialClipOffsetWithoutFlag_StillPreservesEdge() {
		var first = Video(TimeSpan.FromMinutes(20));
		var second = Video(TimeSpan.FromMinutes(20));
		second.PartialClipOffset = TimeSpan.FromMinutes(4);

		DeepReviewExclusionDecision decision = DeepReviewExclusionPolicy.Evaluate(
			first, second, ClearlyUnrelatedReview());

		Assert.True(decision.HasPartialClipEvidence);
		Assert.False(decision.ApplyAsExclusion);
		Assert.Equal(PairDisposition.RelatedKeepBoth, decision.EffectiveDisposition);
		Assert.Contains("partial-clip", decision.Reason, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void Evaluate_MajorDurationRatioDifference_BlocksButDoesNotClaimSimilarity() {
		var first = Video(TimeSpan.FromMinutes(5));
		var second = Video(TimeSpan.FromMinutes(50));

		DeepReviewExclusionDecision decision = DeepReviewExclusionPolicy.Evaluate(
			first, second, ClearlyUnrelatedReview());

		Assert.Equal(0.1d, decision.DurationRatio, 6);
		Assert.False(decision.ApplyAsExclusion);
		Assert.False(decision.FullTimelineCoverageTrusted);
		Assert.False(decision.HasPartialClipEvidence);
		Assert.Equal(ContentRelation.Unrelated, decision.EffectiveRelation);
		Assert.Equal(PairDisposition.Unrelated, decision.EffectiveDisposition);
		Assert.Equal("duration-ratio-mismatch", decision.Code);
	}

	[Fact]
	public void Evaluate_ComparableFullTimelines_AllowsClearlyUnrelatedExclusion() {
		var first = Video(TimeSpan.FromMinutes(20));
		var second = Video(TimeSpan.FromMinutes(19.5));

		DeepReviewExclusionDecision decision = DeepReviewExclusionPolicy.Evaluate(
			first, second, ClearlyUnrelatedReview());

		Assert.True(decision.VisualCriteriaMet);
		Assert.True(decision.FullTimelineCoverageTrusted);
		Assert.False(decision.HasPartialClipEvidence);
		Assert.True(decision.ApplyAsExclusion);
		Assert.Equal("applied-high-confidence-unrelated", decision.Code);
	}

	[Fact]
	public void Evaluate_TooFewValidFrames_BlocksAutomaticExclusion() {
		var first = Video(TimeSpan.FromMinutes(20));
		var second = Video(TimeSpan.FromMinutes(20));

		DeepReviewExclusionDecision decision = DeepReviewExclusionPolicy.Evaluate(
			first, second, ClearlyUnrelatedReview(validFrames: 12));

		Assert.True(decision.VisualCriteriaMet);
		Assert.False(decision.FullTimelineCoverageTrusted);
		Assert.False(decision.ApplyAsExclusion);
		Assert.Equal("insufficient-timeline-coverage", decision.Code);
	}

	[Fact]
	public void UseCurrentGroup_ReevaluatesPersistedVisualReviewWithCurrentPartialClipMetadata() {
		Guid groupId = Guid.NewGuid();
		DuplicateItem first = Video(TimeSpan.FromMinutes(20));
		DuplicateItem second = Video(TimeSpan.FromMinutes(20));
		second.Flags = DuplicateFlags.PartialClip;
		second.PartialClipOffset = TimeSpan.FromMinutes(4);
		var candidate = new DeepReviewPairCandidate(
			groupId, new PathPair(first.Path, second.Path), first, second);
		var prior = new DeepReviewPairRecord {
			AlgorithmVersion = PersistentDeepReviewRunner.AlgorithmVersion,
			GroupId = Guid.NewGuid(),
			PathA = first.Path,
			PathB = second.Path,
			Status = PersistentDeepReviewRunner.CompletedStatus,
			Review = ClearlyUnrelatedReview(),
			VisualExclusionCriteriaMet = true,
			FullTimelineCoverageTrusted = true,
			AppliedAsExclusion = true,
			EffectiveRelation = ContentRelation.Unrelated,
			EffectiveDisposition = PairDisposition.Unrelated,
			ExclusionDecisionCode = "applied-high-confidence-unrelated"
		};

		DeepReviewPairRecord updated = PersistentDeepReviewRunner.UseCurrentGroup(candidate, prior);

		Assert.Equal(groupId, updated.GroupId);
		Assert.True(updated.VisualExclusionCriteriaMet);
		Assert.True(updated.HasPartialClipEvidence);
		Assert.False(updated.FullTimelineCoverageTrusted);
		Assert.False(updated.AppliedAsExclusion);
		Assert.Equal(ContentRelation.PartialOverlap, updated.EffectiveRelation);
		Assert.Equal(PairDisposition.RelatedKeepBoth, updated.EffectiveDisposition);
		Assert.Equal("partial-clip-evidence", updated.ExclusionDecisionCode);
	}

	[Fact]
	public void UseCurrentGroup_MissingReviewEvidenceCannotPreserveExclusion() {
		DuplicateItem first = Video(TimeSpan.FromMinutes(20));
		DuplicateItem second = Video(TimeSpan.FromMinutes(20));
		var candidate = new DeepReviewPairCandidate(
			Guid.NewGuid(), new PathPair(first.Path, second.Path), first, second);
		var prior = new DeepReviewPairRecord {
			Status = PersistentDeepReviewRunner.CompletedStatus,
			AppliedAsExclusion = true,
			EffectiveRelation = ContentRelation.Unrelated,
			EffectiveDisposition = PairDisposition.Unrelated
		};

		DeepReviewPairRecord updated = PersistentDeepReviewRunner.UseCurrentGroup(candidate, prior);

		Assert.False(PersistentDeepReviewRunner.CanReusePairDecision(prior));
		Assert.False(updated.AppliedAsExclusion);
		Assert.Equal(ContentRelation.Unknown, updated.EffectiveRelation);
		Assert.Equal(PairDisposition.ManualReview, updated.EffectiveDisposition);
		Assert.Equal("review-evidence-missing", updated.ExclusionDecisionCode);
	}

	static DuplicateItem Video(TimeSpan duration) => new() {
		Path = Guid.NewGuid() + ".mp4",
		Duration = duration,
		IsImage = false,
	};

	static VideoPairReviewResult ClearlyUnrelatedReview(int validFrames = 21) => new() {
		Relation = ContentRelation.Unrelated,
		Disposition = PairDisposition.Unrelated,
		Keeper = KeeperDecision.KeepBoth,
		Confidence = 0.95d,
		FirstValidFrameCount = validFrames,
		SecondValidFrameCount = validFrames,
		AnchorCount = 0,
		CandidateMatchCount = 0,
		MeanBestPairScore = 0.30d,
		BestPairScore = 0.50d,
		MeanAbsoluteDifference = 1d,
		Reason = "No structural anchors.",
	};
}
