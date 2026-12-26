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

using VDF.Core.pHash;

namespace VDF.Core.Utils {
	/// <summary>
	/// Confirms that frames which have similar average brightness also share visual
	/// structure. The legacy grayscale metric alone considers unrelated low-contrast
	/// frames similar when their pixels happen to have comparable luminance.
	/// </summary>
	internal static class VisualStructureUtils {
		internal const float MinimumHighPHashSimilarity = 0.82f;
		internal const float MinimumCombinedPHashSimilarity = 0.60f;
		internal const float MinimumHighPHashGradientCorrelation = 0.20f;
		internal const float MinimumCombinedGradientCorrelation = 0.45f;

		internal static bool PassesConfirmation(
			byte[]?[] firstFrames, ulong?[]? firstHashes,
			byte[]?[] secondFrames, ulong?[]? secondHashes,
			out float averagePHashSimilarity, out float averageGradientCorrelation,
			bool requireGradientScore = true) {
			if (firstFrames.Length != secondFrames.Length || firstFrames.Length == 0) {
				averagePHashSimilarity = 0f;
				averageGradientCorrelation = 0f;
				return false;
			}

			float pHashSum = 0f;
			int pHashCount = 0;
			for (int i = 0; i < firstFrames.Length; i++) {
				var first = firstFrames[i];
				var second = secondFrames[i];
				if (first == null || second == null || first.Length != second.Length)
					continue;

				ulong? firstHash = GetHash(firstHashes, i);
				ulong? secondHash = GetHash(secondHashes, i);
				if (firstHash == null && first.Length == GrayBytesUtils.Side * GrayBytesUtils.Side)
					firstHash = PerceptualHash.ComputePHashFromGray32x32(first);
				if (secondHash == null && second.Length == GrayBytesUtils.Side * GrayBytesUtils.Side)
					secondHash = PerceptualHash.ComputePHashFromGray32x32(second);
				if (firstHash != null && secondHash != null) {
					pHashSum += PHashCompare.Similarity(firstHash.Value, secondHash.Value);
					pHashCount++;
				}
			}

			averagePHashSimilarity = pHashCount > 0 ? pHashSum / pHashCount : 0f;
			// Both acceptance routes require this minimum. Diagnostic callers
			// still need the full gradient score even for a rejected comparison.
			if (!requireGradientScore && averagePHashSimilarity < MinimumCombinedPHashSimilarity) {
				averageGradientCorrelation = 0f;
				return false;
			}

			float gradientSum = 0f;
			int gradientCount = 0;
			for (int i = 0; i < firstFrames.Length; i++) {
				var first = firstFrames[i];
				var second = secondFrames[i];
				if (first == null || second == null || first.Length != second.Length)
					continue;

				float gradient = GrayBytesUtils.GradientCorrelation(first, second);
				if (!float.IsNaN(gradient)) {
					gradientSum += gradient;
					gradientCount++;
				}
			}
			averageGradientCorrelation = gradientCount > 0 ? gradientSum / gradientCount : 0f;
			if (pHashCount == 0 || gradientCount == 0)
				return false;

			// A single permissive signal is not enough. In particular, flat/dark frames
			// can produce a deceptively high pHash score, while unrelated scenes with a
			// similar amount of texture can produce a weak positive edge correlation.
			// Keep a high-pHash route for recodes/overlays, but require at least some
			// matching edge layout. The balanced route accepts stronger edge agreement
			// with a moderate pHash, which preserves genuine variants seen in real scans.
			return averagePHashSimilarity >= MinimumHighPHashSimilarity &&
				averageGradientCorrelation >= MinimumHighPHashGradientCorrelation ||
				averagePHashSimilarity >= MinimumCombinedPHashSimilarity &&
				averageGradientCorrelation >= MinimumCombinedGradientCorrelation;
		}

		internal static ulong?[] ComputePHashes(byte[]?[] frames) {
			var hashes = new ulong?[frames.Length];
			for (int i = 0; i < frames.Length; i++) {
				var frame = frames[i];
				if (frame?.Length == GrayBytesUtils.Side * GrayBytesUtils.Side)
					hashes[i] = PerceptualHash.ComputePHashFromGray32x32(frame);
			}
			return hashes;
		}

		static ulong? GetHash(ulong?[]? hashes, int index) =>
			hashes != null && index < hashes.Length ? hashes[index] : null;
	}
}
