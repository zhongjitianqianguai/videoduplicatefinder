// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or (at your
//     option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using VDF.Core.ViewModels;

namespace VDF.Core.Utils {
	/// <summary>
	/// Rebuilds raw duplicate groups using only pair edges that completed deep review
	/// as equivalent. Missing, manual-review, unrelated, and keep-both edges are treated
	/// as incompatible, preventing a transitive bridge from joining unverified items.
	/// </summary>
	public static class EquivalentPairFilter {
		public static List<DuplicateItem> Recluster(
			IEnumerable<DuplicateItem> source,
			IReadOnlySet<PathPair> equivalentPairs) => Recluster(source, equivalentPairs, false, default);

		internal static List<DuplicateItem> Recluster(IEnumerable<DuplicateItem> source,
			IReadOnlySet<PathPair> equivalentPairs, bool includeImagePairs, CancellationToken token) {
			ArgumentNullException.ThrowIfNull(source);
			ArgumentNullException.ThrowIfNull(equivalentPairs);
			var retained = new List<DuplicateItem>();
			foreach (var group in source.GroupBy(item => item.GroupId)) {
				token.ThrowIfCancellationRequested();
				var members = group
					.GroupBy(item => item.Path, PathComparer.ForCurrentPlatform)
					.Select(pathGroup => pathGroup.OrderByDescending(item => item.Similarity).First())
					.ToList();
				if (members.Count < 2) continue;

				bool Excluded(int left, int right) {
					var a = members[left];
					var b = members[right];
					return RetentionVariantPairFilter.ShouldKeepBoth(a.Path, b.Path) ||
						(!(includeImagePairs && a.IsImage && b.IsImage) && !equivalentPairs.Contains(new PathPair(a.Path, b.Path)));
				}
				IEnumerable<List<int>> components = includeImagePairs && members.All(m => m.IsImage) && !members.Any(m => RetentionVariantPairFilter.IsMarkedVariantPath(m.Path))
					? [Enumerable.Range(0, members.Count).ToList()]
					: PairBlacklistFilter.Partition(members.Count, Excluded, token);
				foreach (var component in components.Where(component => component.Count >= 2)) {
					bool unchanged = component.Count == members.Count;
					Guid groupId = unchanged ? group.Key : Guid.NewGuid();
					foreach (int index in component)
						retained.Add(unchanged
							? members[index]
							: members[index].CloneForGroup(groupId));
				}
			}
			return retained;
		}
	}
}
