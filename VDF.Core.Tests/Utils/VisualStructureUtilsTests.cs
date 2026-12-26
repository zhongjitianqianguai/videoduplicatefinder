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

using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public sealed class VisualStructureUtilsTests {
	[Fact]
	public void PassesConfirmation_RelatedFramesWithBrightnessShift_ReturnsTrue() {
		byte[] first = new byte[1024];
		byte[] second = new byte[1024];
		for (int y = 0; y < 32; y++)
			for (int x = 0; x < 32; x++) {
				first[y * 32 + x] = (byte)(40 + x * 4 + y);
				second[y * 32 + x] = (byte)(first[y * 32 + x] + 8);
			}

		bool result = VisualStructureUtils.PassesConfirmation(
			[first], [0UL], [second], [0UL], out _, out float gradientCorrelation);

		Assert.True(result);
		Assert.Equal(1f, gradientCorrelation, precision: 5);
	}

	[Fact]
	public void PassesConfirmation_UnrelatedLowContrastFrames_ReturnsFalse() {
		byte[] first = new byte[1024];
		byte[] second = new byte[1024];
		var firstRandom = new Random(11);
		var secondRandom = new Random(29);
		for (int i = 0; i < first.Length; i++) {
			first[i] = (byte)(124 + firstRandom.Next(9));
			second[i] = (byte)(124 + secondRandom.Next(9));
		}
		float brightnessSimilarity = 1f - GrayBytesUtils.PercentageDifference(first, second);

		bool result = VisualStructureUtils.PassesConfirmation(
			[first], null, [second], null,
			out float pHashSimilarity, out float gradientCorrelation);

		Assert.True(brightnessSimilarity > 0.98f);
		Assert.False(result);
		Assert.True(pHashSimilarity < VisualStructureUtils.MinimumCombinedPHashSimilarity);
		Assert.True(gradientCorrelation < VisualStructureUtils.MinimumHighPHashGradientCorrelation);
	}

	[Fact]
	public void PassesConfirmation_HighPHashWithoutMatchingEdges_ReturnsFalse() {
		byte[] first = new byte[1024];
		byte[] second = new byte[1024];
		var firstRandom = new Random(31);
		var secondRandom = new Random(47);
		firstRandom.NextBytes(first);
		secondRandom.NextBytes(second);

		bool result = VisualStructureUtils.PassesConfirmation(
			[first], [0UL], [second], [(1UL << 10) - 1],
			out float pHashSimilarity, out float gradientCorrelation);

		Assert.True(pHashSimilarity >= VisualStructureUtils.MinimumHighPHashSimilarity);
		Assert.True(gradientCorrelation < VisualStructureUtils.MinimumHighPHashGradientCorrelation);
		Assert.False(result);
	}

	[Fact]
	public void PassesConfirmation_ModeratePHashWithMatchingEdges_ReturnsTrue() {
		byte[] frame = new byte[1024];
		for (int y = 0; y < 32; y++)
			for (int x = 0; x < 32; x++)
				frame[y * 32 + x] = (byte)(x * 7 + y);

		bool result = VisualStructureUtils.PassesConfirmation(
			[frame], [0UL], [frame], [(1UL << 24) - 1],
			out float pHashSimilarity, out float gradientCorrelation);

		Assert.InRange(pHashSimilarity,
			VisualStructureUtils.MinimumCombinedPHashSimilarity,
			VisualStructureUtils.MinimumHighPHashSimilarity);
		Assert.True(gradientCorrelation >= VisualStructureUtils.MinimumCombinedGradientCorrelation);
		Assert.True(result);
	}
}
