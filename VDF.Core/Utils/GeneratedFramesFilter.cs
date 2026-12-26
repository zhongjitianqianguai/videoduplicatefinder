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

using System.Linq;

namespace VDF.Core.Utils {
	/// <summary>
	/// Identifies videos produced by the frame-extraction naming convention and
	/// removes those entries from imported result groups when requested.
	/// </summary>
	public static class GeneratedFramesFilter {
		public const string Suffix = "_frames.mp4";

		public static bool IsGeneratedFramesVideo(string path) =>
			path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

		public static bool IsGeneratedFramesVideo(ReadOnlySpan<char> path) =>
			path.EndsWith(Suffix.AsSpan(), StringComparison.OrdinalIgnoreCase);

		/// <summary>
		/// Removes generated-frame videos and then drops only groups that became
		/// singletons because one of their members was removed. Existing singleton
		/// groups that were not affected by the filter are left unchanged.
		/// </summary>
		public static List<T> RemoveGeneratedFramesAndAffectedSingletonGroups<T>(
			IEnumerable<T> items,
			Func<T, string> pathSelector,
			Func<T, Guid> groupSelector,
			bool excludeGeneratedFrames) {
			var source = items.ToList();
			if (!excludeGeneratedFrames)
				return source;

			var affectedGroups = source
				.Where(item => IsGeneratedFramesVideo(pathSelector(item)))
				.Select(groupSelector)
				.ToHashSet();
			if (affectedGroups.Count == 0)
				return source;

			var remaining = source
				.Where(item => !IsGeneratedFramesVideo(pathSelector(item)))
				.ToList();
			var singletonGroups = remaining
				.GroupBy(groupSelector)
				.Where(group => group.Count() == 1 && affectedGroups.Contains(group.Key))
				.Select(group => group.Key)
				.ToHashSet();

			return remaining
				.Where(item => !singletonGroups.Contains(groupSelector(item)))
				.ToList();
		}
	}
}
