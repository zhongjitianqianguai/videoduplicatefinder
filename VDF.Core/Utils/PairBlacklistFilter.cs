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
using System.Numerics;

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
			IReadOnlyList<string> paths, IReadOnlySet<PathPair> blacklist) =>
			EnumerateCompatibleGroups(paths, blacklist).ToList();

		public static IEnumerable<List<int>> EnumerateCompatibleGroups(
			IReadOnlyList<string> paths, IReadOnlySet<PathPair> blacklist, CancellationToken token = default) {
			if (paths.Count == 0) return [];
			if (blacklist.Count == 0 && !paths.Any(RetentionVariantPairFilter.IsMarkedVariantPath))
				return [Enumerable.Range(0, paths.Count).ToList()];
			return Partition(paths.Count, (a, b) => IsExcluded(paths[a], paths[b], blacklist), token);
		}

		// Consume conflicts in the original lexicographic order without storing the
		// entire graph. A complete set of members implies there was no split.
		internal static IEnumerable<List<int>> Partition(int count, Func<int, int, bool> excluded, CancellationToken token) {
			List<Members>? groups = null;
			foreach (var conflict in Conflicts(count, excluded, token)) {
				groups ??= [new(count)];
				var split = new List<Members>(groups.Count + 1);
				foreach (var group in groups) {
					if (!group.Contains(conflict.Left) || !group.Contains(conflict.Right)) {
						split.Add(group);
						continue;
					}
					split.Add(group.Without(conflict.Left));
					split.Add(group.Without(conflict.Right));
				}
				groups = RemoveDuplicatesAndSubsets(split);
				// A conflict graph can have exponentially many maximal compatible sets.
				// Pair groups are a larger but bounded fallback that still preserves every
				// possible relationship without ever reintroducing a rejected pair.
				if (groups.Count > 4096)
					return BuildPairFallback(count, excluded, token);
			}

			if (groups == null) return [Enumerable.Range(0, count).ToList()];
			return groups
				.OrderBy(group => group.First)
				.ThenByDescending(group => group.Count)
				.Select(group => group.ToList());
		}

		static List<Members> RemoveDuplicatesAndSubsets(List<Members> candidates) {
			var ordered = candidates.OrderByDescending(candidate => candidate.Count).ToList();
			var retained = new List<Members>(ordered.Count);
			// Equal-size sets can only be subsets if equal. Keep first-occurrence
			// order, and scan for strict containment only among larger survivors.
			var sameSize = new HashSet<Members>();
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

		// Immutable packed sets keep overlapping groups compact. Iterate the set bits
		// from low to high to preserve the original ascending member order.
		sealed class Members : IEquatable<Members> {
			readonly ulong[] bits;
			readonly int hash;
			internal int Count { get; }
			internal int First { get; }

			internal Members(int count) {
				Count = count;
				bits = new ulong[((count - 1) >> 6) + 1];
				Array.Fill(bits, ulong.MaxValue);
				bits[^1] >>= (64 - count) & 63;
			}

			Members(Members source, int remove) {
				Count = source.Count - 1;
				bits = (ulong[])source.bits.Clone();
				bits[remove >> 6] &= ~(1UL << (remove & 63));
				hash = source.hash ^ HashCode.Combine(remove);
				First = source.First;
				if (remove == First) {
					int word = First >> 6;
					while (bits[word] == 0) word++;
					First = (word << 6) + BitOperations.TrailingZeroCount(bits[word]);
				}
			}

			internal Members Without(int index) => new(this, index);
			internal bool Contains(int index) => (bits[index >> 6] & (1UL << (index & 63))) != 0;
			internal bool IsSubsetOf(Members other) {
				for (int i = 0; i < bits.Length; i++)
					if ((bits[i] & ~other.bits[i]) != 0) return false;
				return true;
			}
			public bool Equals(Members? other) => other != null && bits.AsSpan().SequenceEqual(other.bits);
			public override bool Equals(object? obj) => obj is Members other && Equals(other);
			public override int GetHashCode() => hash;

			internal List<int> ToList() {
				var indices = new List<int>(Count);
				for (int i = 0; i < bits.Length; i++)
					for (ulong word = bits[i]; word != 0; word &= word - 1)
						indices.Add((i << 6) + BitOperations.TrailingZeroCount(word));
				return indices;
			}
		}

		static IEnumerable<(int Left, int Right)> Conflicts(int count, Func<int, int, bool> excluded, CancellationToken token) {
			for (int left = 0; left < count; left++) {
				token.ThrowIfCancellationRequested();
				for (int right = left + 1; right < count; right++)
					if (excluded(left, right)) yield return (left, right);
			}
		}

		static IEnumerable<List<int>> BuildPairFallback(int count, Func<int, int, bool> excluded, CancellationToken token) {
			var hasPartner = new bool[count];
			for (int left = 0; left < count; left++) {
				token.ThrowIfCancellationRequested();
				for (int right = left + 1; right < count; right++) {
					if (excluded(left, right)) continue;
					yield return [left, right];
					hasPartner[left] = hasPartner[right] = true;
				}
			}
			for (int index = 0; index < count; index++)
				if (!hasPartner[index]) yield return [index];
		}

		static bool IsExcluded(string firstPath, string secondPath, IReadOnlySet<PathPair> blacklist) =>
			RetentionVariantPairFilter.ShouldKeepBoth(firstPath, secondPath) ||
			blacklist.Contains(new PathPair(firstPath, secondPath));
	}
}
