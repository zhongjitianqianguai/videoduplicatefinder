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
	/// Merges reviewed candidate groups into the curated result list while retaining
	/// unaffected rows and their group ids.
	/// </summary>
	internal static class IncrementalResultMerger {
		internal sealed record MergeResult(
			List<DuplicateItem> Items,
			int AddedRows,
			int RemovedRows,
			int NewGroups,
			int BridgedCandidateGroups,
			int RowsInExistingGroups,
			int RowsInSplitGroups,
			int MaxMatchedBaselineGroups);

		readonly record struct GroupMembership(int BaselineRows, int Rows, int IndexedPaths, bool HasOutsidePaths);

		/// <summary>
		/// Each candidate group already represents a clique of verified relationships.
		/// Keep it together and write it at most once, even when its paths overlap many
		/// curated groups. Only extend a group whose retained members are all verified.
		/// </summary>
		internal static MergeResult Merge(
			IReadOnlyList<DuplicateItem> baseline,
			IReadOnlyList<DuplicateItem> candidates,
			IReadOnlyCollection<string> incrementalPaths,
			CancellationToken cancellationToken = default) {
			ArgumentNullException.ThrowIfNull(baseline);
			ArgumentNullException.ThrowIfNull(candidates);
			ArgumentNullException.ThrowIfNull(incrementalPaths);

			StringComparer pathComparer = PathComparer.ForCurrentPlatform;
			var changedPaths = incrementalPaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToHashSet(pathComparer);
			var candidateGroups = candidates
				.Where(item => !string.IsNullOrWhiteSpace(item.Path))
				.GroupBy(item => item.GroupId)
				.Where(group => group.Any(item => changedPaths.Contains(item.Path)))
				.Select(group => new {
					group.Key,
					Items = group.GroupBy(item => item.Path, pathComparer)
						.Select(rows => rows.OrderByDescending(item => item.Similarity).ThenByDescending(item => item.SizeLong).First())
						.OrderBy(item => item.Path, pathComparer)
						.ToList(),
				})
				.Where(group => group.Items.Count >= 2)
				// A fully verified superset also represents its subsets on a retry.
				.OrderByDescending(group => group.Items.Count)
				.ThenBy(group => group.Items.First(item => changedPaths.Contains(item.Path)).Path, pathComparer)
				.ThenBy(group => group.Key)
				.ToList();

			// Index only paths used by this batch. Unrelated paths count toward group
			// membership and prevent joining an unverified endpoint.
			var ownersByPath = candidateGroups.SelectMany(group => group.Items)
				.Select(item => item.Path).Distinct(pathComparer)
				.ToDictionary(path => path, _ => new HashSet<Guid>(), pathComparer);
			var groups = new Dictionary<Guid, GroupMembership>();
			var result = new List<DuplicateItem>(baseline.Count);
			foreach (var item in baseline) {
				cancellationToken.ThrowIfCancellationRequested();
				string? path = item.Path;
				if (path != null && changedPaths.Contains(path))
					continue;

				groups.TryGetValue(item.GroupId, out var membership);
				var owners = path != null ? ownersByPath.GetValueOrDefault(path) : null;
				groups[item.GroupId] = new GroupMembership(
					membership.BaselineRows + 1,
					membership.Rows + 1,
					membership.IndexedPaths + (owners?.Add(item.GroupId) == true ? 1 : 0),
					membership.HasOutsidePaths || owners == null);
				result.Add(item);
			}

			int removedRows = baseline.Count - result.Count;
			int addedRows = 0, newGroups = 0, bridgedCandidateGroups = 0;
			int rowsInExistingGroups = 0, rowsInSplitGroups = 0, maxMatchedBaselineGroups = 0;
			var overlap = new Dictionary<Guid, int>();
			foreach (var candidateGroup in candidateGroups) {
				cancellationToken.ThrowIfCancellationRequested();
				var items = candidateGroup.Items;

				overlap.Clear();
				foreach (var item in items) {
					foreach (Guid groupId in ownersByPath[item.Path]) {
						overlap.TryGetValue(groupId, out int shared);
						overlap[groupId] = shared + 1;
					}
				}

				int matchedBaselineGroups = 0, bestShared = 0;
				Guid? bestGroup = null;
				bool alreadyRepresented = false;
				foreach (var (groupId, shared) in overlap) {
					cancellationToken.ThrowIfCancellationRequested();
					var membership = groups[groupId];
					if (membership.BaselineRows != 0)
						matchedBaselineGroups++;
					if (shared == items.Count)
						alreadyRepresented = true;
					if (membership.HasOutsidePaths || shared != membership.IndexedPaths)
						continue;
					if (bestGroup == null || shared > bestShared ||
						(shared == bestShared && groupId.CompareTo(bestGroup.Value) < 0)) {
						bestGroup = groupId;
						bestShared = shared;
					}
				}
				maxMatchedBaselineGroups = Math.Max(maxMatchedBaselineGroups, matchedBaselineGroups);
				if (matchedBaselineGroups > 1)
					bridgedCandidateGroups++;
				if (alreadyRepresented)
					continue;

				Guid target = bestGroup ?? Guid.NewGuid();
				if (bestGroup == null) {
					while (groups.ContainsKey(target))
						target = Guid.NewGuid();
					newGroups++;
				}

				int added = 0;
				foreach (var item in items) {
					if (!ownersByPath[item.Path].Add(target))
						continue;
					result.Add(item.CloneForGroup(target));
					added++;
				}
				var prior = groups.GetValueOrDefault(target);
				groups[target] = prior with { Rows = prior.Rows + added, IndexedPaths = prior.IndexedPaths + added };
				addedRows += added;
				if (bestGroup.HasValue)
					rowsInExistingGroups += added;
				else if (matchedBaselineGroups > 0)
					rowsInSplitGroups += added;
			}

			// Drop only the singleton groups left after the affected rows were replaced.
			if (groups.Values.Any(group => group.Rows < 2))
				removedRows += result.RemoveAll(item => groups[item.GroupId].Rows < 2);

			return new MergeResult(result, addedRows, removedRows, newGroups, bridgedCandidateGroups,
				rowsInExistingGroups, rowsInSplitGroups, maxMatchedBaselineGroups);
		}
	}
}
