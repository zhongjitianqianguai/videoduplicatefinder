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

namespace VDF.Core.Utils {
	/// <summary>
	/// Identifies named derivative pairs that intentionally represent different
	/// versions and should therefore both be retained.
	/// </summary>
	public static class RetentionVariantPairFilter {
		const string LadaMarker = ".lada";

		/// <summary>True for a file whose final stem token is exactly <c>.lada</c>.</summary>
		public static bool IsMarkedVariantPath(string path) {
			var stem = Path.GetFileNameWithoutExtension(path.AsSpan());
			return stem.Length > LadaMarker.Length &&
				stem.EndsWith(LadaMarker, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Matches <c>name.ext</c> with <c>name.lada.ext</c>. Directories are ignored
		/// because visually matching copies may have been moved after processing.
		/// Both files must use the same extension and the marker must be a complete
		/// final token, avoiding broad matches on ordinary names containing "lada".
		/// </summary>
		public static bool ShouldKeepBoth(string firstPath, string secondPath) {
			var first = Path.GetFileName(firstPath.AsSpan());
			var second = Path.GetFileName(secondPath.AsSpan());
			// A trailing dot is stripped by GetFileNameWithoutExtension but does
			// not count as an extension. Compare the actual stems in that case.
			if (Math.Abs(first.Length - second.Length) != LadaMarker.Length &&
				!first.EndsWith(".") && !second.EndsWith(".")) return false;
			if (!Path.GetExtension(first).Equals(Path.GetExtension(second), StringComparison.OrdinalIgnoreCase))
				return false;
			var marked = Path.GetFileNameWithoutExtension(first.Length > second.Length ? first : second);
			var original = Path.GetFileNameWithoutExtension(first.Length > second.Length ? second : first);
			return marked.Length > LadaMarker.Length &&
				marked.EndsWith(LadaMarker, StringComparison.OrdinalIgnoreCase) &&
				marked[..^LadaMarker.Length].Equals(original, StringComparison.OrdinalIgnoreCase);
		}
	}
}
