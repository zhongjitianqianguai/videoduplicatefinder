// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;

namespace VDF.Core.Utils {
	/// <summary>Builds conservative result groups that never contain an excluded pair.</summary>
	public static class PairBlacklistFilter {
		/// <summary>
		/// Returns maximal compatible groups: no returned group contains an explicitly
		/// blacklisted pair or an automatic retain-both variant pair,
		/// while every still-possible pair remains represented. Groups may overlap when that
		/// is the only way to preserve unknown relationships (for example, rejecting A-B in
		/// {A,B,C} yields {A,C} and {B,C}). Singleton groups are included for callers to drop.
		/// </summary>
		public static List<List<int>> ComputeCompatibleGroups(
			IReadOnlyList<string> paths, IReadOnlySet<PathPair> blacklist) {

			if (paths.Count == 0) return new();
			if (blacklist.Count == 0 && !paths.Any(RetentionVariantPairFilter.IsMarkedVariantPath))
				return [Enumerable.Range(0, paths.Count).ToList()];
			var conflicts = new List<(int Left, int Right)>();
			for (int left = 0; left < paths.Count; left++) {
				for (int right = left + 1; right < paths.Count; right++) {
					if (IsExcluded(paths[left], paths[right], blacklist))
						conflicts.Add((left, right));
				}
			}
			if (conflicts.Count == 0)
				return [Enumerable.Range(0, paths.Count).ToList()];

			var groups = new List<HashSet<int>> { new(Enumerable.Range(0, paths.Count)) };
			foreach (var conflict in conflicts) {
				var split = new List<HashSet<int>>(groups.Count + 1);
				foreach (var group in groups) {
					if (!group.Contains(conflict.Left) || !group.Contains(conflict.Right)) {
						split.Add(group);
						continue;
					}
					var withoutLeft = new HashSet<int>(group);
					withoutLeft.Remove(conflict.Left);
					split.Add(withoutLeft);
					var withoutRight = new HashSet<int>(group);
					withoutRight.Remove(conflict.Right);
					split.Add(withoutRight);
				}
				groups = RemoveDuplicatesAndSubsets(split);
				// A conflict graph can have exponentially many maximal compatible sets.
				// Pair groups are a larger but bounded fallback that still preserves every
				// possible relationship without ever reintroducing a rejected pair.
				if (groups.Count > 4096)
					return BuildPairFallback(paths, blacklist);
			}

			return groups
				.Select(group => group.Order().ToList())
				.OrderBy(group => group[0])
				.ThenByDescending(group => group.Count)
				.ToList();
		}

		static List<HashSet<int>> RemoveDuplicatesAndSubsets(List<HashSet<int>> candidates) {
			var ordered = candidates.OrderByDescending(candidate => candidate.Count).ToList();
			var retained = new List<HashSet<int>>(ordered.Count);
			// Equal-size sets can only be subsets if equal. Keep first-occurrence
			// order, and scan for strict containment only among larger survivors.
			var sameSize = new HashSet<HashSet<int>>(new MemberSetComparer());
			int size = -1, largerCount = 0;
			foreach (var candidate in ordered) {
				if (candidate.Count != size) {
					size = candidate.Count;
					largerCount = retained.Count;
					sameSize.Clear();
				}
				if (!sameSize.Add(candidate)) continue;
				bool subset = false;
				for (int i = 0; i < largerCount; i++)
					if (candidate.IsSubsetOf(retained[i])) {
						subset = true;
						break;
					}
				if (subset) continue;
				retained.Add(candidate);
				// No remaining candidate can subsume a larger survivor.
				if (retained.Count > 4096) break;
			}
			return retained;
		}

		sealed class MemberSetComparer : IEqualityComparer<HashSet<int>> {
			public bool Equals(HashSet<int>? a, HashSet<int>? b) =>
				ReferenceEquals(a, b) || a != null && b != null && a.SetEquals(b);
			public int GetHashCode(HashSet<int> members) {
				int hash = 0;
				foreach (var member in members) hash ^= HashCode.Combine(member);
				return hash;
			}
		}

		static List<List<int>> BuildPairFallback(IReadOnlyList<string> paths, IReadOnlySet<PathPair> blacklist) {
			var result = new List<List<int>>();
			var hasPartner = new bool[paths.Count];
			for (int left = 0; left < paths.Count; left++) {
				for (int right = left + 1; right < paths.Count; right++) {
					if (IsExcluded(paths[left], paths[right], blacklist)) continue;
					result.Add([left, right]);
					hasPartner[left] = true;
					hasPartner[right] = true;
				}
			}
			for (int index = 0; index < paths.Count; index++)
				if (!hasPartner[index]) result.Add([index]);
			return result;
		}

		static bool IsExcluded(string firstPath, string secondPath, IReadOnlySet<PathPair> blacklist) =>
			RetentionVariantPairFilter.ShouldKeepBoth(firstPath, secondPath) ||
			blacklist.Contains(new PathPair(firstPath, secondPath));
	}
}
