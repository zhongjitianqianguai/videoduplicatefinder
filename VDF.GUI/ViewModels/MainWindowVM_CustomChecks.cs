// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using VDF.Core.Utils;
using VDF.GUI.Data;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {
		readonly record struct CustomChoice(long Order, long Id, DateTime Date, Guid Group);

		// Each enumeration opens a fresh cursor against the same pinned index.
		// Keep only path winners and the two last non-identical passes. In
		// particular a path repeated in many groups owns no list of VM objects.
		internal static List<SelectionChange> PlanCustomChecks(IEnumerable<List<DuplicateItemVM>> groups,
			CustomSelectionData data, IReadOnlyList<DuplicateItemVM> highlighted) {
			var ordered = highlighted.Count > 1
				? highlighted.Select((row, i) => (row.IndexedResultId, i)).ToDictionary(v => v.IndexedResultId, v => v.i)
				: null;
			List<DuplicateItemVM> Eligible(List<DuplicateItemVM> group) =>
				EligibleCustomRows(ordered == null ? group : group.Where(r => ordered.ContainsKey(r.IndexedResultId))
					.OrderBy(r => ordered[r.IndexedResultId]), data).ToList();
			CustomChoice Choice(DuplicateItemVM row) => new(ordered == null ? row.IndexedResultId : ordered[row.IndexedResultId],
				row.IndexedResultId, row.ItemInfo.DateCreated, row.ItemInfo.GroupId);
			CustomChoice Better(CustomChoice a, CustomChoice b) {
				if (a.Id == 0) return b;
				if (b.Id == 0) return a;
				if (a.Date != b.Date) {
					if (data.DateTimeSelection == 1) return a.Date < b.Date ? a : b;
					if (data.DateTimeSelection == 2) return a.Date > b.Date ? a : b;
				}
				return a.Order <= b.Order ? a : b;
			}
			bool Matches(DuplicateItemVM row, DuplicateItemVM first) => row.ItemInfo.Path == first.ItemInfo.Path ||
				(data.IdenticalSelection switch {
					1 => row.EqualsFull(first),
					2 => row.EqualsButSize(first),
					3 => !row.EqualsFull(first) || !row.EqualsButSize(first),
					_ => row.ItemInfo.GroupId == first.ItemInfo.GroupId
				});

			var bestPath = new Dictionary<string, CustomChoice>(StringComparer.Ordinal);
			var latest = new Dictionary<string, (long Order, CustomChoice Best)>(StringComparer.Ordinal);
			var last = new List<(DuplicateItemVM First, CustomChoice Best)>();
			CustomChoice best = default, second = default;
			foreach (var group in groups) {
				var eligible = Eligible(group);
				if (eligible.Count == 0) continue;
				var first = eligible[0];
				var firstChoice = Choice(first);
				CustomChoice local = default, any = default;
				foreach (var row in eligible) {
					var choice = Choice(row);
					any = Better(any, choice);
					if (Matches(row, first)) local = Better(local, choice);
					if (data.IdenticalSelection != 3) {
						string key = row.ItemInfo.Path;
						bestPath[key] = Better(bestPath.GetValueOrDefault(key), choice);
					}
				}
				if (data.IdenticalSelection == 3) {
					if (Better(best, any) == any) { second = best; best = any; }
					else second = Better(second, any);
					last.Add((first, local));
					last.Sort((a,b) => Choice(b.First).Order.CompareTo(Choice(a.First).Order));
					if (last.Count > 2) last.RemoveAt(2);
				}
				else if (!latest.TryGetValue(first.ItemInfo.Path, out var previous) || previous.Order < firstChoice.Order)
					latest[first.ItemInfo.Path] = (firstChoice.Order, local);
			}
			var keep = new HashSet<string>(PathComparer.ForCurrentPlatform);
			foreach (var group in groups) {
				var eligible = Eligible(group);
				var ids = eligible.Select(row => row.IndexedResultId).ToHashSet();
				var first = eligible.FirstOrDefault();
				CustomChoice local = default;
				if (first != null && data.IdenticalSelection != 3) {
					local = bestPath[first.ItemInfo.Path];
					foreach (var row in eligible)
						if (Matches(row, first)) local = Better(local, Choice(row));
				}
				foreach (var row in group) {
					bool value = row.Checked;
					string path = row.ItemInfo.Path;
					if (ids.Contains(row.IndexedResultId)) {
						if (data.IdenticalSelection == 3) {
							foreach (var pass in last) {
								if (!Matches(row, pass.First)) continue;
								var outside = best.Group == pass.First.ItemInfo.GroupId ? second : best;
								value = Better(pass.Best, outside).Id != row.IndexedResultId;
								break;
							}
						}
						else {
							bool own = Matches(row, first!);
							if (latest.TryGetValue(path, out var pass) && (!own || pass.Order > Choice(first!).Order))
								value = Better(pass.Best, bestPath[path]).Id != row.IndexedResultId;
							else if (own) value = local.Id != row.IndexedResultId;
						}
					}
					if (!value) keep.Add(path);
				}
			}
			var changes = new List<SelectionChange>();
			foreach (var group in groups)
				foreach (var row in group)
					if (row.Checked == keep.Contains(row.ItemInfo.Path)) changes.Add(SelectionChange.Capture(row, true));
			return changes;
		}
	}
}
