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
using VDF.Core.ViewModels;

namespace VDF.Core.Tests.Utils;

public class AiUpscaleDetectorTests {
	[Fact]
	public void CanCompare_RequiresResolutionIncreaseAndCompatibleTiming() {
		var low = Item("low.mp4", "1280x720", TimeSpan.FromMinutes(2));
		var high = Item("high.mp4", "2560x1440", TimeSpan.FromSeconds(121));
		var offsetCut = Item("offset.mp4", "2560x1440", TimeSpan.FromSeconds(149));
		var differentCut = Item("cut.mp4", "2560x1440", TimeSpan.FromMinutes(5));

		Assert.True(AiUpscaleDetector.CanCompare(low, high));
		Assert.True(AiUpscaleDetector.CanCompare(low, offsetCut));
		Assert.False(AiUpscaleDetector.CanCompare(low, differentCut));
		Assert.False(AiUpscaleDetector.CanCompare(low, Item("same.mp4", "1366x768", low.Duration)));
	}

	[Fact]
	public void CanAnalyzePair_AllowsExplicitSameResolutionDerivativeOnly() {
		var original = Item("original.mp4", "1920x1080", TimeSpan.FromMinutes(2));
		var ai = Item("original_AI修复.mp4", "1920x1080", original.Duration);
		var ordinaryCopy = Item("copy.mp4", "1920x1080", original.Duration);

		Assert.True(AiUpscaleDetector.CanAnalyzePair(original, ai));
		Assert.False(AiUpscaleDetector.CanAnalyzePair(original, ordinaryCopy));
	}

	[Fact]
	public void BuildAudioAlignment_MapsConstantIntroOffset() {
		uint[] longer = Fingerprint(140, 0);
		uint[] shorter = longer.Skip(17).Take(100).ToArray();

		var alignment = AiUpscaleDetector.BuildAudioAlignment(
			shorter, longer, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(140));

		Assert.NotNull(alignment);
		Assert.Equal(9, alignment.LowerPositions.Count);
		Assert.True(alignment.Similarity > 0.99);
		Assert.InRange(alignment.OffsetSeconds, 16, 19);
	}

	[Fact]
	public void BuildAudioAlignment_MapsAnchorsAcrossInternalInsertion() {
		uint[] original = Fingerprint(160, 0);
		uint[] inserted = Fingerprint(23, 10_000);
		uint[] edited = original.Take(75).Concat(inserted).Concat(original.Skip(75)).ToArray();

		var alignment = AiUpscaleDetector.BuildAudioAlignment(
			original, edited, TimeSpan.FromSeconds(160), TimeSpan.FromSeconds(183));

		Assert.NotNull(alignment);
		Assert.True(alignment.LowerPositions.Count >= 7);
		Assert.True(alignment.Similarity > 0.99);
		var paired = alignment.LowerPositions.Zip(alignment.HigherPositions).ToList();
		Assert.Contains(paired, pair => pair.First.TotalSeconds < 70 &&
			Math.Abs(pair.Second.TotalSeconds - pair.First.TotalSeconds) < 2);
		Assert.Contains(paired, pair => pair.First.TotalSeconds > 90 &&
			pair.Second.TotalSeconds - pair.First.TotalSeconds > 20);
	}

	[Fact]
	public void FindVisualAlignment_MapsMonotonicCrossTimeAnchors() {
		const int width = 64;
		const int height = 36;
		var lowerFrames = Enumerable.Range(0, 9).Select(seed => RandomPattern(width, height, seed)).ToList();
		var higherFrames = new List<byte[]> {
			RandomPattern(width, height, 100),
			RandomPattern(width, height, 101)
		};
		higherFrames.AddRange(lowerFrames.Take(7).Select(frame => frame.ToArray()));
		var positions = Enumerable.Range(1, 9).Select(index => TimeSpan.FromSeconds(index * 10)).ToList();

		var search = AiUpscaleDetector.FindVisualAlignment(
			lowerFrames, higherFrames, positions, positions,
			TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(100), width, height);

		Assert.NotEmpty(search.Alignments);
		Assert.True(search.Alignments[0].Similarity > 0.99);
		Assert.InRange(search.Alignments[0].OffsetSeconds, 19.9, 20.1);
		Assert.True(search.Alignments[0].LowerPositions.Count >= 6);
	}

	[Fact]
	public void FindVisualAlignment_UsesStrongSingleAnchorAsValidatedOffsetHypothesis() {
		const int width = 64;
		const int height = 36;
		var lowerFrames = Enumerable.Range(0, 9).Select(seed => RandomPattern(width, height, seed)).ToList();
		var higherFrames = Enumerable.Range(100, 9).Select(seed => RandomPattern(width, height, seed)).ToList();
		higherFrames[2] = lowerFrames[5].ToArray();
		var positions = Enumerable.Range(1, 9).Select(index => TimeSpan.FromSeconds(index * 10)).ToList();

		var search = AiUpscaleDetector.FindVisualAlignment(
			lowerFrames, higherFrames, positions, positions,
			TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(100), width, height);

		Assert.NotEmpty(search.Alignments);
		Assert.Contains(search.Alignments, alignment => alignment.Similarity > 0.99 &&
			alignment.OffsetSeconds is >= -30.1 and <= -29.9);
		Assert.All(search.Alignments, alignment => Assert.Equal(9, alignment.LowerPositions.Count));
	}

	[Theory]
	[InlineData("听译字幕4K增强版.mp4")]
	[InlineData("clip_AI高清修复.mp4")]
	[InlineData("render_prob4.mp4")]
	[InlineData("Topaz Video AI output.mp4")]
	public void StandaloneHint_RecognizesExplicitEnhancementOutputs(string path) {
		Assert.True(AiUpscaleDetector.TryGetStandaloneHintResult(
			Item(path, "3840x2160", TimeSpan.FromMinutes(2)), out var result));
		Assert.True(result.IsConclusive);
		Assert.Equal(95, result.Probability);
		Assert.True(result.Evidence.HasFlag(AiUpscaleEvidence.ExplicitEnhancementLabel));
	}

	[Theory]
	[InlineData("高分探花4K超清.mp4")]
	[InlineData("高清原版.mp4")]
	[InlineData("native-4k-master.mp4")]
	public void StandaloneHint_DoesNotTreatGenericQualityWordsAsUpscaleEvidence(string path) {
		Assert.False(AiUpscaleDetector.TryGetStandaloneHintResult(
			Item(path, "3840x2160", TimeSpan.FromMinutes(2)), out _));
	}

	[Fact]
	public void ScoreFrames_IdenticalCrossScaleFrames_AreHighConfidence() {
		const int width = 64;
		const int height = 36;
		byte[] frame = Pattern(width, height);
		var low = Item("original.mp4", "1280x720", TimeSpan.FromMinutes(2), bitrate: 4000);
		var high = Item("render.mp4", "2560x1440", low.Duration, bitrate: 8000);

		var result = AiUpscaleDetector.ScoreFrames(low, high, 1280, 720, 2560, 1440,
			[frame, frame, frame], [frame.ToArray(), frame.ToArray(), frame.ToArray()], width, height);

		Assert.True(result.IsConclusive);
		Assert.True(result.Probability >= 80);
		Assert.True(result.Evidence.HasFlag(AiUpscaleEvidence.LittleNovelDetail));
		Assert.True(result.Evidence.HasFlag(AiUpscaleEvidence.LittleSharpnessGain));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(96)]
	public void ScoreFrames_IdenticalFlatFrames_AreInconclusive(byte value) {
		const int width = 64;
		const int height = 36;
		byte[] frame = Enumerable.Repeat(value, width * height).ToArray();
		var low = Item("original.mp4", "1280x720", TimeSpan.FromMinutes(2));
		var high = Item("render.mp4", "2560x1440", low.Duration);

		var result = AiUpscaleDetector.ScoreFrames(low, high, 1280, 720, 2560, 1440,
			[frame, frame, frame], [frame.ToArray(), frame.ToArray(), frame.ToArray()], width, height);

		Assert.False(result.IsConclusive);
		Assert.Equal(0, result.SampleCount);
	}

	[Fact]
	public void ScoreFrames_NovelFineDetail_DoesNotAutoRejectHigherResolutionFile() {
		const int width = 64;
		const int height = 36;
		byte[] lowFrame = Pattern(width, height);
		byte[] highFrame = lowFrame.ToArray();
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
				highFrame[y * width + x] = (byte)Math.Clamp(highFrame[y * width + x] + (((x + y) & 1) == 0 ? 28 : -28), 0, 255);
		var low = Item("original.mp4", "1280x720", TimeSpan.FromMinutes(2), bitrate: 4000);
		var high = Item("native-master.mp4", "2560x1440", low.Duration, bitrate: 16000);

		var result = AiUpscaleDetector.ScoreFrames(low, high, 1280, 720, 2560, 1440,
			[lowFrame, lowFrame, lowFrame], [highFrame, highFrame, highFrame], width, height);

		Assert.False(result.IsConclusive && result.Probability >= 80);
	}

	[Fact]
	public void ScoreFrames_AiToolHintAndCloseReconstruction_HandlesEnhancedUpscale() {
		const int width = 64;
		const int height = 36;
		byte[] lowFrame = Pattern(width, height);
		byte[] highFrame = lowFrame.ToArray();
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
				highFrame[y * width + x] = (byte)Math.Clamp(highFrame[y * width + x] + (((x + y) & 1) == 0 ? 4 : -4), 0, 255);
		var low = Item("original.mp4", "720x1280", TimeSpan.FromMinutes(2), bitrate: 3000);
		var high = Item("render_prob4.mp4", "2160x3840", low.Duration, bitrate: 9000);

		var result = AiUpscaleDetector.ScoreFrames(low, high, 720, 1280, 2160, 3840,
			[lowFrame, lowFrame, lowFrame], [highFrame, highFrame, highFrame], width, height);

		Assert.True(result.IsConclusive);
		Assert.True(result.Probability >= 80);
		Assert.True(result.Evidence.HasFlag(AiUpscaleEvidence.FilenameHint));
	}

	static DuplicateItem Item(string path, string frameSize, TimeSpan duration, decimal bitrate = 0) => new() {
		Path = path,
		FrameSize = frameSize,
		Duration = duration,
		BitRateKbs = bitrate,
		DateCreated = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
	};

	static byte[] Pattern(int width, int height) {
		var result = new byte[width * height];
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
				result[y * width + x] = (byte)(32 + (x * 3 + y * 5) % 190);
		return result;
	}

	static uint[] Fingerprint(int count, int seed) => Enumerable.Range(0, count)
		.Select(index => unchecked((uint)((index + seed + 1) * 2_654_435_761L)))
		.ToArray();

	static byte[] RandomPattern(int width, int height, int seed) {
		var result = new byte[width * height];
		uint state = unchecked((uint)(seed + 1) * 747_796_405u + 2_891_336_453u);
		for (int index = 0; index < result.Length; index++) {
			state ^= state << 13;
			state ^= state >> 17;
			state ^= state << 5;
			result[index] = (byte)(state >> 24);
		}
		return result;
	}
}
