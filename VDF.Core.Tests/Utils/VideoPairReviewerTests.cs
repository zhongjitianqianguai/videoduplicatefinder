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

using VDF.Core.Utils;
using System.Linq;

namespace VDF.Core.Tests.Utils;

public class VideoPairReviewerTests {
	[Fact]
	public void Review_SynchronizedTranscode_IsEquivalentSameTimeline() {
		var original = Features("missing-original.mp4", 0, 21);
		var recode = Features("missing-recode.mp4", 0, 21, transform: AddCompressionNoise);

		VideoPairReviewResult result = VideoPairReviewer.Review(original, recode);

		Assert.Equal(ContentRelation.SameTimeline, result.Relation);
		Assert.Equal(PairDisposition.Equivalent, result.Disposition);
		Assert.Equal(21, result.AnchorCount);
		Assert.Equal(1d, result.OverlapCoverage, 6);
		Assert.True(result.MeanPHashSimilarity > 0.95d);
		Assert.True(result.MeanGradientCorrelation > 0.95d);
		Assert.True(result.Variants.HasFlag(VariantKind.ProbableReencode));
	}

	[Fact]
	public void Review_TimeOffsetPartialClip_IsRelatedAndKept() {
		var longer = Features("longer.mp4", 0, 21, secondsPerFrame: 10d);
		var partial = Features("partial.mp4", 6, 21, secondsPerFrame: 10d);

		VideoPairReviewResult result = VideoPairReviewer.Review(longer, partial);

		Assert.Equal(ContentRelation.PartialOverlap, result.Relation);
		Assert.Equal(PairDisposition.RelatedKeepBoth, result.Disposition);
		Assert.Equal(KeeperDecision.KeepBoth, result.Keeper);
		Assert.Equal(15, result.AnchorCount);
		Assert.InRange(result.TimelineConsistency, 0.99d, 1d);
		Assert.True(result.Variants.HasFlag(VariantKind.PartialClip));
	}

	[Fact]
	public void Review_UnrelatedFramesWithSimilarBrightness_AreUnrelated() {
		var first = Features("first.mp4", 100, 21);
		var second = Features("second.mp4", 5000, 21);

		VideoPairReviewResult result = VideoPairReviewer.Review(first, second);

		Assert.Equal(ContentRelation.Unrelated, result.Relation);
		Assert.Equal(PairDisposition.Unrelated, result.Disposition);
		Assert.Equal(0, result.AnchorCount);
		Assert.Equal(KeeperDecision.KeepBoth, result.Keeper);
		Assert.True(result.MeanBestPairScore < 0.62d);
	}

	[Fact]
	public void Review_OneSharedFrame_DoesNotCreateRelatedFalsePositive() {
		var firstFrames = FrameRange(1000, 21, 5d);
		var secondFrames = FrameRange(2000, 21, 5d);
		secondFrames[8] = secondFrames[8] with { GrayBytes = firstFrames[11].GrayBytes.ToArray() };
		var first = new VideoPairFeatures("first.mp4", 105d, 1920, 1080, firstFrames);
		var second = new VideoPairFeatures("second.mp4", 105d, 1920, 1080, secondFrames);

		VideoPairReviewResult result = VideoPairReviewer.Review(first, second);

		Assert.Equal(ContentRelation.Unknown, result.Relation);
		Assert.Equal(PairDisposition.ManualReview, result.Disposition);
		Assert.Equal(1, result.AnchorCount);
		Assert.Contains("Only one", result.Reason);
	}

	[Fact]
	public void Review_HorizontallyMirroredTimeline_RemainsEquivalent() {
		var original = Features("original.mp4", 350, 21);
		var mirrored = Features("mirrored.mp4", 350, 21, transform: Mirror);

		VideoPairReviewResult result = VideoPairReviewer.Review(original, mirrored);

		Assert.Equal(ContentRelation.SameTimeline, result.Relation);
		Assert.Equal(PairDisposition.Equivalent, result.Disposition);
		Assert.Equal(21, result.AnchorCount);
		Assert.True(result.Variants.HasFlag(VariantKind.Mirrored));
	}

	[Fact]
	public void Review_ExactLadaPair_IsAlwaysRelatedKeepBoth() {
		var original = Features(@"E:\library\scene.mp4", 77, 21);
		var lada = Features(@"D:\processed\scene.lada.mp4", 77, 21, transform: AddCompressionNoise);

		VideoPairReviewResult result = VideoPairReviewer.Review(original, lada);

		Assert.Equal(ContentRelation.SameTimeline, result.Relation);
		Assert.Equal(PairDisposition.RelatedKeepBoth, result.Disposition);
		Assert.Equal(KeeperDecision.KeepBoth, result.Keeper);
		Assert.True(result.Variants.HasFlag(VariantKind.LadaDerivative));
		Assert.Contains("name.lada.ext", result.Reason);
	}

	[Fact]
	public void Review_LadaNameWithInsufficientFrames_StillKeepsBothWithoutInventingRelation() {
		var original = Features(@"E:\library\scene.mp4", 1, 3);
		var lada = Features(@"D:\processed\scene.lada.mp4", 1, 3);

		VideoPairReviewResult result = VideoPairReviewer.Review(original, lada);

		Assert.Equal(ContentRelation.Unknown, result.Relation);
		Assert.Equal(PairDisposition.RelatedKeepBoth, result.Disposition);
		Assert.Equal(KeeperDecision.KeepBoth, result.Keeper);
	}

	static VideoPairFeatures Features(
		string path, int seedStart, int count,
		double secondsPerFrame = 5d,
		Func<byte[], byte[]>? transform = null) {
		List<VideoPairFrameFeature> frames = FrameRange(seedStart, count, secondsPerFrame);
		if (transform != null) {
			for (int i = 0; i < frames.Count; i++)
				frames[i] = frames[i] with { GrayBytes = transform(frames[i].GrayBytes) };
		}
		return new VideoPairFeatures(path, count * secondsPerFrame, 1920, 1080, frames);
	}

	static List<VideoPairFrameFeature> FrameRange(int seedStart, int count, double secondsPerFrame) =>
		Enumerable.Range(0, count)
			.Select(index => new VideoPairFrameFeature(
				index * secondsPerFrame, 32, 32, Pattern(seedStart + index)))
			.ToList();

	static byte[] Pattern(int seed) {
		var random = new Random(seed);
		var result = new byte[32 * 32];
		// Every generated frame has essentially the same global luminance. Only its
		// spatial structure differs, which protects the test against brightness-only
		// similarity metrics.
		for (int i = 0; i < result.Length; i++)
			result[i] = (byte)(64 + random.Next(128));
		return result;
	}

	static byte[] AddCompressionNoise(byte[] source) {
		var result = new byte[source.Length];
		for (int i = 0; i < source.Length; i++) {
			int noise = i % 7 - 3;
			result[i] = (byte)Math.Clamp(source[i] + noise, 0, 255);
		}
		return result;
	}

	static byte[] Mirror(byte[] source) {
		var result = new byte[source.Length];
		for (int y = 0; y < 32; y++)
			for (int x = 0; x < 32; x++)
				result[y * 32 + x] = source[y * 32 + 31 - x];
		return result;
	}
}
