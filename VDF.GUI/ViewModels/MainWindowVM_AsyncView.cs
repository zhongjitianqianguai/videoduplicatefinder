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
//     GNU General Public License for more details.
//     You should have received a copy of the GNU General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Threading;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {
		int duplicatesCollectionVersion;
		int checkedStateVersion;
		bool suspendViewMirror;
		bool bulkDuplicatesPublication;
		bool preserveBackupUntilResultsPublished;
		bool abortPendingResultImport;
		bool usesOrderedGrouping;
		DataGrid? duplicatesGrid;
		AvaloniaList<DuplicateItemVM>? viewItems;
		HashSet<DuplicateItemVM> activeDuplicateItems = new(ReferenceEqualityComparer.Instance);
		DuplicateGroupRows duplicateRowsByGroup = new();

		internal sealed class DuplicateGroupRows {
			Dictionary<Guid, List<DuplicateItemVM>> rowsByGroup = new();

			internal IReadOnlyList<DuplicateItemVM> GetRows(Guid groupId) =>
				rowsByGroup.TryGetValue(groupId, out var rows) ? rows : Array.Empty<DuplicateItemVM>();

			internal void Add(DuplicateItemVM item) {
				Guid groupId = item.ItemInfo.GroupId;
				if (!rowsByGroup.TryGetValue(groupId, out var rows))
					rowsByGroup[groupId] = rows = new List<DuplicateItemVM>();
				rows.Add(item);
			}

			internal void ApplyCollectionChange(AvaloniaList<DuplicateItemVM> source, NotifyCollectionChangedEventArgs change) {
				if (change.Action == NotifyCollectionChangedAction.Add && change.NewItems != null &&
					change.NewStartingIndex == source.Count - change.NewItems.Count) {
					foreach (DuplicateItemVM item in change.NewItems)
						Add(item);
					return;
				}
				if (change.Action == NotifyCollectionChangedAction.Remove && change.OldItems != null) {
					foreach (DuplicateItemVM item in change.OldItems) {
						Guid groupId = item.ItemInfo.GroupId;
						if (!rowsByGroup.TryGetValue(groupId, out var rows)) continue;
						int index = rows.FindIndex(row => ReferenceEquals(row, item));
						if (index < 0) continue;
						rows.RemoveAt(index);
						if (rows.Count == 0)
							rowsByGroup.Remove(groupId);
					}
					return;
				}

				// Non-tail inserts, replacements and moves can change the order within a group.
				rowsByGroup = new();
				foreach (var item in source)
					Add(item);
			}
		}

		internal sealed class PreparedDuplicatesView {
			internal required AvaloniaList<DuplicateItemVM> Source { get; init; }
			internal required HashSet<DuplicateItemVM> Members { get; init; }
			internal required DataGridCollectionView View { get; init; }
			internal required PreparedViewState State { get; init; }
			internal required Dictionary<Guid, (long TotalSize, int Count)> GroupStatistics { get; init; }
			internal required DuplicateGroupRows RowsByGroup { get; init; }
			internal required Dictionary<Guid, int> CheckedCounts { get; init; }
			internal required HashSet<Guid> GroupsWithPathHit { get; init; }
			internal required int ItemCount { get; init; }
			internal required int CheckedCount { get; init; }
			internal required long CheckedSize { get; init; }
			internal required int GroupCount { get; init; }
			internal required long TotalSize { get; init; }
			internal required long PotentialSavings { get; init; }
			internal required string SortName { get; init; }
			internal required int CollectionVersion { get; init; }
			internal required int CheckedVersion { get; init; }
			internal required bool OrderedGrouping { get; init; }
		}

		internal readonly record struct ViewConfiguration(
			bool FilterEnabled,
			string FilterByPath,
			FileTypeFilter FileType,
			int SimilarityFrom,
			int SimilarityTo,
			bool GroupsWithCheckedItems,
			string SortName,
			DataGridSortDescription? SortDescription);

		internal sealed class PreparedViewState(MainWindowVM owner, ViewConfiguration configuration,
			HashSet<Guid> groupsWithPathHit, Dictionary<Guid, (long TotalSize, int Count)> groupStatistics,
			HashSet<Guid> groupsWithCheckedItems, bool updateItemVisibility, bool indexedVisibility = false) {
			public bool UseLiveValues;
			internal bool UpdateItemVisibility = updateItemVisibility;
			internal ViewConfiguration Configuration { get; } = configuration;

			public bool Filter(object value) {
				if (indexedVisibility) {
					if (value is not DuplicateItemVM indexed) return false;
					if (UpdateItemVisibility) indexed.IsVisibleInFilter = indexed.IndexedResultVisible;
					return indexed.IndexedResultVisible;
				}
				if (UseLiveValues) return owner.DuplicatesFilter(value);
				if (value is not DuplicateItemVM item) return false;
				if (!Configuration.FilterEnabled) {
					if (UpdateItemVisibility) item.IsVisibleInFilter = true;
					return true;
				}

				bool visible = true;
				if (!string.IsNullOrEmpty(Configuration.FilterByPath))
					visible = PathMatchesFilter(item.ItemInfo.Path, Configuration.FilterByPath) ||
						groupsWithPathHit.Contains(item.ItemInfo.GroupId);
				if (visible && Configuration.FileType != FileTypeFilter.All)
					visible = Configuration.FileType == FileTypeFilter.Images
						? item.ItemInfo.IsImage
						: !item.ItemInfo.IsImage;
				if (visible)
					visible = item.ItemInfo.Similarity >= Configuration.SimilarityFrom &&
						item.ItemInfo.Similarity <= Configuration.SimilarityTo;
				if (visible && Configuration.GroupsWithCheckedItems)
					visible = groupsWithCheckedItems.Contains(item.ItemInfo.GroupId);

				if (UpdateItemVisibility) item.IsVisibleInFilter = visible;
				return visible;
			}

			internal (long TotalSize, int Count) GetGroupStatistics(Guid groupId) {
				if (UseLiveValues) return owner.GetGroupSortStatistics(groupId);
				return groupStatistics.TryGetValue(groupId, out var value) ? value : default;
			}

			internal bool GroupHasCheckedItems(Guid groupId) => UseLiveValues
				? owner.GroupHasCheckedItems(groupId)
				: groupsWithCheckedItems.Contains(groupId);
		}

		sealed class PreparedGroupComparer(PreparedViewState state, bool compareChecked, bool compareTotalSize) : IComparer {
			public int Compare(object? x, object? y) {
				if (x is not DuplicateItemVM first || y is not DuplicateItemVM second) return -1;
				Guid firstGroup = first.ItemInfo.GroupId;
				Guid secondGroup = second.ItemInfo.GroupId;
				if (compareChecked)
					return state.GroupHasCheckedItems(firstGroup).CompareTo(state.GroupHasCheckedItems(secondGroup));
				var firstStats = state.GetGroupStatistics(firstGroup);
				var secondStats = state.GetGroupStatistics(secondGroup);
				return compareTotalSize
					? firstStats.TotalSize.CompareTo(secondStats.TotalSize)
					: firstStats.Count.CompareTo(secondStats.Count);
			}
		}

		ViewConfiguration CaptureViewConfiguration() => new(
			_IsFilterEnabled,
			_FilterByPath,
			_FileType.Value,
			_FilterSimilarityFrom,
			_FilterSimilarityTo,
			_FilterGroupsWithCheckedItems,
			_SortOrder.Name,
			_SortOrder.Sort);

		bool IsViewConfigurationCurrent(ViewConfiguration configuration) {
			var current = CaptureViewConfiguration();
			return current.FilterEnabled == configuration.FilterEnabled &&
				current.FilterByPath == configuration.FilterByPath &&
				current.FileType == configuration.FileType &&
				current.SimilarityFrom == configuration.SimilarityFrom &&
				current.SimilarityTo == configuration.SimilarityTo &&
				current.GroupsWithCheckedItems == configuration.GroupsWithCheckedItems &&
				current.SortName == configuration.SortName;
		}

		internal int CaptureDuplicatesCollectionVersion() => duplicatesCollectionVersion;

		/// <summary>
		/// Prepares a detached result set off the UI thread. Callers must not pass live
		/// Duplicates items; import uses newly parsed, not-yet-published view models.
		/// </summary>
		internal async Task<PreparedDuplicatesView> PrepareDuplicatesViewAsync(
			IReadOnlyCollection<DuplicateItemVM> items,
			int? expectedCollectionVersion = null,
			int? expectedCheckedVersion = null) {
			var itemSnapshot = items.ToArray();
			var captured = await Dispatcher.UIThread.InvokeAsync(() => {
				var liveItems = Duplicates.ToHashSet(ReferenceEqualityComparer.Instance);
				if (itemSnapshot.Any(liveItems.Contains))
					throw new InvalidOperationException("Async view preparation requires detached result items.");
				if (expectedCollectionVersion is int expected && expected != duplicatesCollectionVersion)
					throw new InvalidOperationException("The result collection changed before view preparation.");
				if (expectedCheckedVersion is int expectedChecked && expectedChecked != checkedStateVersion)
					throw new InvalidOperationException("The result selection changed before view preparation.");
				return (Configuration: CaptureViewConfiguration(), CollectionVersion: duplicatesCollectionVersion,
					CheckedVersion: checkedStateVersion);
			});

			var stopwatch = Stopwatch.StartNew();
			var prepared = await Task.Run(() => BuildPreparedDuplicatesView(itemSnapshot, captured.Configuration,
				captured.CollectionVersion, captured.CheckedVersion));
			stopwatch.Stop();
			Logger.Instance.Info($"Import result view prepared in background: rows={prepared.ItemCount:N0}, " +
				$"groups={prepared.GroupCount:N0}, elapsed={stopwatch.ElapsedMilliseconds:N0} ms.");
			return prepared;
		}

		PreparedDuplicatesView BuildPreparedDuplicatesView(
			IReadOnlyCollection<DuplicateItemVM> items,
			ViewConfiguration configuration,
			int collectionVersion,
			int selectionVersion,
			IReadOnlySet<DuplicateItemVM>? reusedItems = null, bool indexedVisibility = false) =>
			PrepareDetachedRows(new AvaloniaList<DuplicateItemVM>(items), configuration, collectionVersion,
				selectionVersion, reusedItems, indexedVisibility);

		PreparedDuplicatesView PrepareDetachedRows(
			AvaloniaList<DuplicateItemVM> source, ViewConfiguration configuration, int collectionVersion,
			int selectionVersion, IReadOnlySet<DuplicateItemVM>? reusedItems = null, bool indexedVisibility = false) {
			var groupStatistics = new Dictionary<Guid, (long TotalSize, int Count)>();
			var rowsByGroup = new DuplicateGroupRows();
			var checkedCounts = new Dictionary<Guid, int>();
			var pathHits = new HashSet<Guid>();
			long checkedSize = 0;
			long totalSize = 0;
			long savings = 0;
			var largestByGroup = new Dictionary<Guid, long>();
			bool groupsAreContiguous = true;
			Guid previousGroup = default;
			foreach (var item in source) {
				Guid groupId = item.ItemInfo.GroupId;
				rowsByGroup.Add(item);
				long size = item.ItemInfo.SizeLong;
				if (groupStatistics.TryGetValue(groupId, out var stats)) {
					if (groupId != previousGroup) groupsAreContiguous = false;
					groupStatistics[groupId] = (checked(stats.TotalSize + size), checked(stats.Count + 1));
				}
				else
					groupStatistics[groupId] = (size, 1);
				previousGroup = groupId;

				long nonNegativeSize = Math.Max(0, size);
				totalSize = checked(totalSize + nonNegativeSize);
				// Keep the largest file. Each additional member increases savings
				// by the smaller of its own size and the previous maximum.
				savings = checked(savings + AddToSavings(largestByGroup, groupId, nonNegativeSize));
				if (item.Checked) {
					checkedCounts.TryGetValue(groupId, out int checkedCount);
					checkedCounts[groupId] = checked(checkedCount + 1);
					checkedSize = checked(checkedSize + nonNegativeSize);
				}
				if (!string.IsNullOrEmpty(configuration.FilterByPath) &&
					PathMatchesFilter(item.ItemInfo.Path, configuration.FilterByPath))
					pathHits.Add(groupId);
			}

			var groupsWithCheckedItems = checkedCounts.Keys.ToHashSet();
			var state = new PreparedViewState(this, configuration, pathHits, groupStatistics,
				groupsWithCheckedItems, updateItemVisibility: reusedItems == null, indexedVisibility: indexedVisibility);
			bool orderedGrouping = groupsAreContiguous &&
				(configuration.SortDescription == null || !configuration.SortDescription.HasPropertyPath);
			var preparedView = new DataGridCollectionView(source, isDataSorted: false, isDataInGroupOrder: orderedGrouping);
			using (preparedView.DeferRefresh()) {
				preparedView.GroupDescriptions.Add(new DataGridPathGroupDescription(
					$"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.GroupId)}"));
				if (configuration.SortDescription is DataGridSortDescription sort) {
					if (sort.HasPropertyPath)
						preparedView.SortDescriptions.Add(DataGridSortDescription.FromPath(sort.PropertyPath!, sort.Direction));
					else {
						bool checkedSort = configuration.SortName.StartsWith("Group Has Selected Items ", StringComparison.Ordinal);
						bool totalSizeSort = configuration.SortName.StartsWith("Group Total Size ", StringComparison.Ordinal);
						bool groupSizeSort = configuration.SortName.StartsWith("Group Size ", StringComparison.Ordinal);
						if (!checkedSort && !totalSizeSort && !groupSizeSort)
							throw new InvalidOperationException($"Unsupported duplicate sort comparer: {sort.Comparer?.GetType().FullName ?? "null"}.");
						preparedView.SortDescriptions.Add(DataGridSortDescription.FromComparer(
							new PreparedGroupComparer(state, checkedSort, totalSizeSort), sort.Direction));
					}
				}
				preparedView.Filter += state.Filter;
			}
			// Detached imported rows can be wired before publication. ReactiveObject's
			// event subscription is thread-safe; callbacks ignore rows until activated.
			PropertyChangedEventHandler onChanged = DuplicateItemVM_PropertyChanged;
			foreach (var item in source) {
				if (reusedItems?.Contains(item) == true) continue;
				item.PropertyChanged -= onChanged;
				item.PropertyChanged += onChanged;
			}

			long potentialSavings = savings;
			return new PreparedDuplicatesView {
				Source = source,
				Members = new HashSet<DuplicateItemVM>(source, ReferenceEqualityComparer.Instance),
				View = preparedView,
				State = state,
				GroupStatistics = groupStatistics,
				RowsByGroup = rowsByGroup,
				CheckedCounts = checkedCounts,
				GroupsWithPathHit = pathHits,
				ItemCount = source.Count,
				CheckedCount = checkedCounts.Values.Sum(),
				CheckedSize = checkedSize,
				GroupCount = groupStatistics.Count,
				TotalSize = totalSize,
				PotentialSavings = potentialSavings,
				SortName = configuration.SortName,
				CollectionVersion = collectionVersion,
				CheckedVersion = selectionVersion,
				OrderedGrouping = orderedGrouping
			};
		}

		internal static long AddToSavings(Dictionary<Guid, long> largestByGroup, Guid groupId, long nonNegativeSize) {
			if (!largestByGroup.TryGetValue(groupId, out long largest) || nonNegativeSize > largest)
				largestByGroup[groupId] = nonNegativeSize;
			return Math.Min(nonNegativeSize, largest);
		}

		bool PreparedViewIsCurrent(PreparedDuplicatesView prepared) =>
			prepared.CollectionVersion == duplicatesCollectionVersion &&
			prepared.CheckedVersion == checkedStateVersion &&
			IsViewConfigurationCurrent(prepared.State.Configuration);

		void InstallPreparedView(PreparedDuplicatesView prepared) {
			activeDuplicateItems = prepared.Members;
			groupSortStatistics = prepared.GroupStatistics;
			duplicateRowsByGroup = prepared.RowsByGroup;
			checkedCountByGroup.Clear();
			foreach (var pair in prepared.CheckedCounts)
				checkedCountByGroup[pair.Key] = pair.Value;
			_groupsWithPathHit = prepared.GroupsWithPathHit;
			DuplicatesCheckedCounter = prepared.CheckedCount;
			DuplicatesCheckedSizeInternal = prepared.CheckedSize;
			TotalDuplicates = prepared.ItemCount;
			TotalDuplicatesSize = prepared.TotalSize.BytesToString();
			TotalDuplicateGroups = prepared.GroupCount;
			PotentialSavings = prepared.PotentialSavings.BytesToString();
			TotalSizeRemovedInternal = 0;
			if (!prepared.State.UpdateItemVisibility) {
				prepared.State.UpdateItemVisibility = true;
				foreach (var item in prepared.Source)
					prepared.State.Filter(item);
			}
			prepared.State.UseLiveValues = true;
			viewItems = prepared.Source;
			view = prepared.View;
			usesOrderedGrouping = prepared.OrderedGrouping;
		}

		internal IReadOnlyList<DuplicateItemVM> GetDuplicateRowsByGroup(Guid groupId) => duplicateRowsByGroup.GetRows(groupId);

		internal void EnsureGeneralGrouping() {
			if (indexedResults != null) return;
			if (!usesOrderedGrouping || view == null || viewItems == null) return;
			// Item sorts or source reordering can interleave groups. Use the ordinary
			// grouping algorithm before allowing those existing operations to proceed.
			var source = new AvaloniaList<DuplicateItemVM>();
			source.AddRange(viewItems);
			var replacement = new DataGridCollectionView(source);
			using (replacement.DeferRefresh()) {
				foreach (var description in view.GroupDescriptions)
					replacement.GroupDescriptions.Add(description);
				foreach (var description in view.SortDescriptions)
					replacement.SortDescriptions.Add(description);
				replacement.Filter = view.Filter;
			}
			var grid = duplicatesGrid!;
			var selected = grid.SelectedItems?.Cast<object>().ToArray() ?? [];
			var current = view.CurrentItem;
			viewItems = source;
			view = replacement;
			usesOrderedGrouping = false;
			grid.ItemsSource = replacement;
			foreach (var item in selected)
				if (replacement.Contains(item))
					grid.SelectedItems?.Add(item);
			replacement.MoveCurrentTo(current);
		}

		long BindPreparedView(PreparedDuplicatesView prepared, DataGrid targetGrid) {
			duplicatesGrid = targetGrid;
			var bindingStopwatch = Stopwatch.StartNew();
			targetGrid.ItemsSource = prepared.View;
			bindingStopwatch.Stop();
			return bindingStopwatch.ElapsedMilliseconds;
		}

		internal bool TryApplyPreparedDuplicatesView(PreparedDuplicatesView prepared, DataGrid targetGrid,
			bool replaceDuplicates) {
			if (!Dispatcher.UIThread.CheckAccess())
				throw new InvalidOperationException("Prepared result views must be applied on the UI thread.");
			if (!PreparedViewIsCurrent(prepared)) return false;
			if (replaceDuplicates)
				ReplaceDuplicatesCollection(prepared.Source, prepared.Members);
			else if (prepared.ItemCount != Duplicates.Count ||
				!prepared.Source.SequenceEqual(Duplicates, ReferenceEqualityComparer.Instance)) return false;
			InstallPreparedView(prepared);
			BindPreparedView(prepared, targetGrid);
			return true;
		}

		void MirrorDuplicatesCollectionChange(NotifyCollectionChangedEventArgs change) {
			duplicatesCollectionVersion++;
			if (suspendViewMirror || viewItems == null) return;
			if (change.Action != NotifyCollectionChangedAction.Remove &&
				(change.Action != NotifyCollectionChangedAction.Reset || Duplicates.Count > 0))
				EnsureGeneralGrouping();

			var source = viewItems;
			switch (change.Action) {
				case NotifyCollectionChangedAction.Add:
					if (change.NewItems == null) return;
					int addIndex = change.NewStartingIndex < 0 ? source.Count : change.NewStartingIndex;
					source.InsertRange(Math.Clamp(addIndex, 0, source.Count), change.NewItems.Cast<DuplicateItemVM>());
					break;
				case NotifyCollectionChangedAction.Remove:
					if (change.OldItems == null) return;
					RemoveMirroredItems(source, change.OldStartingIndex, change.OldItems);
					break;
				case NotifyCollectionChangedAction.Replace:
					if (change.NewItems == null || change.OldItems == null) return;
					int replaceIndex = change.NewStartingIndex < 0 ? change.OldStartingIndex : change.NewStartingIndex;
					if (replaceIndex < 0 || replaceIndex > source.Count) {
						RebuildMirroredItems(source);
						break;
					}
					if (!RemoveMirroredItems(source, replaceIndex, change.OldItems)) break;
					source.InsertRange(Math.Clamp(replaceIndex, 0, source.Count), change.NewItems.Cast<DuplicateItemVM>());
					break;
				case NotifyCollectionChangedAction.Move:
					if (change.OldItems == null) return;
					if (change.OldStartingIndex < 0 || change.NewStartingIndex < 0) {
						RebuildMirroredItems(source);
						break;
					}
					var moved = change.OldItems.Cast<DuplicateItemVM>().ToArray();
					if (!RemoveMirroredItems(source, change.OldStartingIndex, change.OldItems)) break;
					int moveIndex = Math.Clamp(change.NewStartingIndex, 0, source.Count);
					source.InsertRange(moveIndex, moved);
					break;
				case NotifyCollectionChangedAction.Reset:
					RebuildMirroredItems(source);
					break;
			}
		}

		bool RemoveMirroredItems(AvaloniaList<DuplicateItemVM> source, int index, IList items) {
			if (index >= 0 && index + items.Count <= source.Count) {
				source.RemoveRange(index, items.Count);
				return true;
			}
			RebuildMirroredItems(source);
			return false;
		}

		void RebuildMirroredItems(AvaloniaList<DuplicateItemVM> source) {
			source.Clear();
			source.AddRange(Duplicates);
		}

		void ReplaceDuplicatesCollection(IReadOnlyCollection<DuplicateItemVM> items,
			IReadOnlySet<DuplicateItemVM> retainedItems) {
			foreach (var item in Duplicates)
				if (!retainedItems.Contains(item))
					item.PropertyChanged -= DuplicateItemVM_PropertyChanged;

			bulkDuplicatesPublication = true;
			suspendViewMirror = true;
			try {
				Duplicates.Clear();
				Duplicates.AddRange(items);
			}
			finally {
				bulkDuplicatesPublication = false;
				suspendViewMirror = false;
			}
		}

		internal bool TryPublishImportedDuplicatesView(PreparedDuplicatesView prepared,
			DeepReviewDisplayIndex reviewIndex, TempDir importTempDirectory, Utils.ThumbPack newProvider,
			DataGrid targetGrid) {
			if (!Dispatcher.UIThread.CheckAccess())
				throw new InvalidOperationException("Prepared result views must be applied on the UI thread.");
			if (!PreparedViewIsCurrent(prepared)) return false;
			if (indexedResults != null) _ = EndIndexedResultsAsync();

			var collectionStopwatch = Stopwatch.StartNew();
			ReplaceDuplicatesCollection(prepared.Source, prepared.Members);
			collectionStopwatch.Stop();

			deepReviewIndex = reviewIndex;
			TempDirectory = importTempDirectory;

			var oldProvider = Utils.ThumbCacheHelpers.Provider;
			string? oldProviderDirectory = oldProvider?.GetDirectory();
			Utils.ThumbCacheHelpers.Provider = newProvider;
			InstallPreparedView(prepared);
			long bindingMilliseconds = BindPreparedView(prepared, targetGrid);
			preserveBackupUntilResultsPublished = false;
			abortPendingResultImport = false;
			Logger.Instance.Info($"Import results published on UI: rows={prepared.ItemCount:N0}, " +
				$"collection={collectionStopwatch.ElapsedMilliseconds:N0} ms, " +
				$"binding={bindingMilliseconds:N0} ms.");

			if (oldProvider != null && !ReferenceEquals(oldProvider, newProvider))
				_ = Task.Run(() => {
					try { oldProvider.Dispose(); } catch { }
					Utils.ThumbCacheHelpers.DeletePackFolder(oldProviderDirectory);
				});
			return true;
		}
	}
}
