// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GPLv3 as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU General Public License for more details.
//     You should have received a copy of the GNU General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.ComponentModel;
using System.Linq;
using Avalonia.Collections;
using ReactiveUI;
using VDF.GUI.Data;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM : ReactiveObject {

		DataGridCollectionView? view;
		Dictionary<Guid, (long TotalSize, int Count)> groupSortStatistics = new();

		void UpdateGroupSortStatistics(System.Collections.Specialized.NotifyCollectionChangedEventArgs change) {
			if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) {
				RebuildGroupSortStatistics();
				return;
			}
			if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move) return;
			if (change.OldItems != null)
				foreach (DuplicateItemVM item in change.OldItems) {
					var groupId = item.ItemInfo.GroupId;
					if (!groupSortStatistics.TryGetValue(groupId, out var current)) continue;
					if (current.Count <= 1) groupSortStatistics.Remove(groupId);
					else groupSortStatistics[groupId] = (checked(current.TotalSize - item.ItemInfo.SizeLong), current.Count - 1);
				}
			if (change.NewItems != null)
				foreach (DuplicateItemVM item in change.NewItems) {
					var groupId = item.ItemInfo.GroupId;
					groupSortStatistics.TryGetValue(groupId, out var current);
					groupSortStatistics[groupId] = (checked(current.TotalSize + item.ItemInfo.SizeLong), checked(current.Count + 1));
				}
		}

		(long TotalSize, int Count) GetGroupSortStatistics(Guid groupId) =>
			groupSortStatistics.TryGetValue(groupId, out var statistics) ? statistics : default;

		void RebuildGroupSortStatistics() {
			var statistics = new Dictionary<Guid, (long TotalSize, int Count)>();
			foreach (DuplicateItemVM item in Duplicates) {
				Guid groupId = item.ItemInfo.GroupId;
				long size = item.ItemInfo.SizeLong;
				if (statistics.TryGetValue(groupId, out var current))
					statistics[groupId] = (checked(current.TotalSize + size), checked(current.Count + 1));
				else
					statistics[groupId] = (size, 1);
			}
			groupSortStatistics = statistics;
		}

		public SortOrderOption[] SortOrders { get; private set; }

		public sealed class CheckedGroupsComparer : System.Collections.IComparer {
			readonly MainWindowVM mainVM;
			public CheckedGroupsComparer(MainWindowVM vm) => mainVM = vm;
			public int Compare(object? x, object? y) {
				if (x is not DuplicateItemVM dx || y is not DuplicateItemVM dy) return -1;
				return mainVM.GroupHasCheckedItems(dx.ItemInfo.GroupId)
					.CompareTo(mainVM.GroupHasCheckedItems(dy.ItemInfo.GroupId));
			}
		}
		public sealed class GroupTotalSizeComparer : System.Collections.IComparer {
		readonly MainWindowVM mainVM;
		public GroupTotalSizeComparer(MainWindowVM vm) => mainVM = vm;
		public int Compare(object? x, object? y) {
			if (x == null || y == null)
				return -1;
			var dupX = (DuplicateItemVM)x;
			var dupY = (DuplicateItemVM)y;
			return mainVM.GetGroupSortStatistics(dupX.ItemInfo.GroupId).TotalSize
				.CompareTo(mainVM.GetGroupSortStatistics(dupY.ItemInfo.GroupId).TotalSize);
		}
	}
	public sealed class GroupSizeComparer : System.Collections.IComparer {
			readonly MainWindowVM mainVM;
			public GroupSizeComparer(MainWindowVM vm) => mainVM = vm;
			public int Compare(object? x, object? y) {
				if (x == null || y == null)
					return -1;
				var dupX = (DuplicateItemVM)x;
				var dupY = (DuplicateItemVM)y;
				return mainVM.GetGroupSortStatistics(dupX.ItemInfo.GroupId).Count
					.CompareTo(mainVM.GetGroupSortStatistics(dupY.ItemInfo.GroupId).Count);
			}
		}
		public FileTypeFilterOption[] TypeFilters { get; } = {
			new FileTypeFilterOption("All", FileTypeFilter.All),
			new FileTypeFilterOption("Videos", FileTypeFilter.Videos),
			new FileTypeFilterOption("Images", FileTypeFilter.Images),
		};

		FileTypeFilterOption _FileType;

		public FileTypeFilterOption FileType {
			get => _FileType;
			set {
				if (value.Name == _FileType.Name) return;
				_FileType = value;
				this.RaisePropertyChanged(nameof(FileType));
				if (RefreshIndexedQuery()) return;
				view?.Refresh();
			}
		}
		SortOrderOption _SortOrder;

		public SortOrderOption SortOrder {
			get => _SortOrder;
			set {
				if (value.Name == _SortOrder.Name) return;
				if (indexedResults != null) {
					_SortOrder = value;
					SettingsFile.Instance.LastSortOrder = value.Name;
					this.RaisePropertyChanged(nameof(SortOrder));
					RefreshIndexedQuery();
					return;
				}
				EnsureGeneralGrouping();
				RebuildGroupSortStatistics();
				_SortOrder = value;
				SettingsFile.Instance.LastSortOrder = value.Name;
				this.RaisePropertyChanged(nameof(SortOrder));
				view?.SortDescriptions.Clear();
				if (_SortOrder.Sort != null)
					view?.SortDescriptions.Add(_SortOrder.Sort);
				view?.Refresh();
			}
		}

		bool _FilterGroupsWithCheckedItems;
		public bool FilterGroupsWithCheckedItems {
			get => _FilterGroupsWithCheckedItems;
			set {
				if (value == _FilterGroupsWithCheckedItems) return;
				this.RaiseAndSetIfChanged(ref _FilterGroupsWithCheckedItems, value);
				if (RefreshIndexedQuery()) return;
				view?.Refresh();
			}
		}

		bool _IsFilterEnabled;
		public bool IsFilterEnabled {
			get => _IsFilterEnabled;
			set {
				if (value == _IsFilterEnabled) return;
				this.RaiseAndSetIfChanged(ref _IsFilterEnabled, value);
				if (RefreshIndexedQuery()) return;
				view?.Refresh();
			}
		}

		private HashSet<Guid> _groupsWithPathHit = new();
		void RebuildSearchPathIndex() {
			var needle = FilterByPath;
			if (string.IsNullOrEmpty(needle)) { _groupsWithPathHit.Clear(); return; }

			_groupsWithPathHit = Duplicates
				.Where(d => PathMatchesFilter(d.ItemInfo.Path, needle))
				.Select(d => d.ItemInfo.GroupId)
				.ToHashSet();
		}

		/// <summary>
		/// Substring match by default; when the needle contains * or ? it is treated
		/// as a wildcard pattern instead (unanchored, so "*season?\ep*" works without
		/// the user having to wrap it in stars themselves).
		/// </summary>
		internal static bool PathMatchesFilter(string path, string needle) {
			if (needle.IndexOfAny(['*', '?']) < 0)
				return path.Contains(needle, StringComparison.OrdinalIgnoreCase);
			string pattern = needle;
			if (!pattern.StartsWith('*')) pattern = "*" + pattern;
			if (!pattern.EndsWith('*')) pattern += "*";
			return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, path);
		}

		string _FilterByPath = string.Empty;
		public string FilterByPath {
			get => _FilterByPath;
			set {
				if (value == _FilterByPath) return;
				_FilterByPath = value;
				this.RaisePropertyChanged(nameof(FilterByPath));
			}
		}
		int _FilterSimilarityFrom = 0;
		public int FilterSimilarityFrom {
			get => _FilterSimilarityFrom;
			set {
				if (value == _FilterSimilarityFrom) return;
				this.RaiseAndSetIfChanged(ref _FilterSimilarityFrom, value);
				if (RefreshIndexedQuery()) return;
				view?.Refresh();
			}
		}
		int _FilterSimilarityTo = 100;
		public int FilterSimilarityTo {
			get => _FilterSimilarityTo;
			set {
				if (value == _FilterSimilarityTo) return;
				this.RaiseAndSetIfChanged(ref _FilterSimilarityTo, value);
				if (RefreshIndexedQuery()) return;
				view?.Refresh();
			}
		}

		bool DuplicatesFilter(object obj) {
			if (obj is not DuplicateItemVM data) return false;
			if (!IsFilterEnabled) {
				data.IsVisibleInFilter = true;
				return true;
			}
			bool ok = true;
			if (!string.IsNullOrEmpty(FilterByPath)) {
				ok = PathMatchesFilter(data.ItemInfo.Path, FilterByPath)
					 || _groupsWithPathHit.Contains(data.ItemInfo.GroupId);
			}

			if (ok && FileType.Value != FileTypeFilter.All)
				ok = FileType.Value == FileTypeFilter.Images ? data.ItemInfo.IsImage : !data.ItemInfo.IsImage;

			if (ok)
				ok = data.ItemInfo.Similarity >= FilterSimilarityFrom && data.ItemInfo.Similarity <= FilterSimilarityTo;

			if (ok && FilterGroupsWithCheckedItems)
				ok = GroupHasCheckedItems(data.ItemInfo.GroupId);

			data.IsVisibleInFilter = ok;
			return ok;
		}
	}
}
