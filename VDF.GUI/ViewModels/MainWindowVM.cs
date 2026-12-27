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

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FFmpeg.AutoGen;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM : ReactiveObject {
		public ScanEngine Scanner { get; } = new();
		public SessionLog LogItems { get; } = new();
		List<HashSet<string>> GroupBlacklist = new();
		HashSet<PathPair> PairBlacklist = new();
		DeepReviewDisplayIndex deepReviewIndex = DeepReviewDisplayIndex.Empty;
		readonly SemaphoreSlim scanResultsExportGate = new(1, 1);
		public string BackupScanResultsFile =>
			Path.Combine(CoreUtils.ResolveDatabaseFolder(SettingsFile.Instance.CustomDatabaseFolder), "backup.scanresults");
		public string BlacklistedGroupsFile =>
			Path.Combine(CoreUtils.ResolveDatabaseFolder(SettingsFile.Instance.CustomDatabaseFolder), "BlacklistedGroups.json");
		public string BlacklistedPairsFile =>
			Path.Combine(CoreUtils.ResolveDatabaseFolder(SettingsFile.Instance.CustomDatabaseFolder), "BlacklistedPairs.json");

		// Older builds wrote BlacklistedGroups.json next to the executable; current
		// code keeps it alongside the rest of the per-user database state. Move
		// the file once if a legacy copy is present and the new location is empty.
		void MigrateLegacyBlacklistLocation() {
			try {
				string legacy = Path.Combine(CoreUtils.CurrentFolder, "BlacklistedGroups.json");
				string current = BlacklistedGroupsFile;
				var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
				if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(current), cmp)) return;
				if (File.Exists(legacy) && !File.Exists(current)) {
					Directory.CreateDirectory(Path.GetDirectoryName(current)!);
					File.Move(legacy, current);
					Logger.Instance.Info($"Migrated BlacklistedGroups.json from {legacy} to {current}");
				}
			}
			catch (Exception ex) {
				Logger.Instance.Info($"Failed to migrate BlacklistedGroups.json: {ex.Message}");
			}
		}

		public AvaloniaList<DuplicateItemVM> Duplicates { get; } = new();

		private TempDir? TempDirectory;

		static readonly string[] BusyMessages =
		{
			App.Lang["BusyMessages1"],
			App.Lang["BusyMessages2"],
			App.Lang["BusyMessages3"],
			App.Lang["BusyMessages4"],
			App.Lang["BusyMessages5"],
			App.Lang["BusyMessages6"],
			App.Lang["BusyMessages7"],
			App.Lang["BusyMessages8"],
			App.Lang["BusyMessages9"],
			App.Lang["BusyMessages10"],
			App.Lang["BusyMessages11"],
			App.Lang["BusyMessages12"],
			App.Lang["BusyMessages13"],
			App.Lang["BusyMessages14"],
			App.Lang["BusyMessages15"],
			App.Lang["BusyMessages16"],
			App.Lang["BusyMessages17"],
			App.Lang["BusyMessages18"],
			App.Lang["BusyMessages19"],
			App.Lang["BusyMessages20"]
		};
		private void ChangeIsBusyMessage() => IsBusyOverlayText = BusyMessages[Random.Shared.Next(BusyMessages.Length)];

		readonly DispatcherTimer scheduledScanTimer = new();
		DateTime lastScheduledScanDate = DateTime.MinValue;
		bool scheduledScanInProgress;
		bool incrementalScanInProgress;
		bool scheduleTimeInvalidNotified;

		bool _IsScanning;
		IDisposable? scanExclusionSubscription;
		public bool IsScanning {
			get => _IsScanning;
			set {
				if (_IsScanning == value) return;
				scanExclusionSubscription?.Dispose();
				scanExclusionSubscription = value ? WatchExclusions(Scanner, SettingsFile.Instance.Blacklists, HideExcludedProgress) : null;
				ResetScanProgress();
				if (value) TimeElapsed = TimeSpan.Zero.Format();
				this.RaiseAndSetIfChanged(ref _IsScanning, value);
			}
		}

		internal static IDisposable WatchExclusions(ScanEngine scanner, ObservableCollection<string> directories, Action? onAdded = null) {
			void Changed(object? sender, NotifyCollectionChangedEventArgs e) {
				if (e.NewItems == null) return;
				scanner.LiveBlacklist = new(directories.ToArray());
				onAdded?.Invoke();
			}
			directories.CollectionChanged += Changed;
			return System.Reactive.Disposables.Disposable.Create(() => directories.CollectionChanged -= Changed);
		}

		string _IsBusyOverlayText = string.Empty;
		public string IsBusyOverlayText {
			get => isLoadingDatabase && !_IsBusy ? App.Lang["Busy.LoadingDatabase"] : _IsBusyOverlayText;
			set => this.RaiseAndSetIfChanged(ref _IsBusyOverlayText, value);
		}
		bool _IsReadyToCompare;
		public bool IsReadyToCompare {
			get => _IsReadyToCompare;
			set => this.RaiseAndSetIfChanged(ref _IsReadyToCompare, value);
		}
		bool _IsGathered;
		public bool IsGathered {
			get => _IsGathered;
			set => this.RaiseAndSetIfChanged(ref _IsGathered, value);
		}
		bool _IsPaused;
		public bool IsPaused {
			get => _IsPaused;
			set => this.RaiseAndSetIfChanged(ref _IsPaused, value);
		}
		bool _ShowThumbnailRetrievalProgressBar;
		public bool ShowThumbnailRetrievalProgressBar {
			get => _ShowThumbnailRetrievalProgressBar;
			set => this.RaiseAndSetIfChanged(ref _ShowThumbnailRetrievalProgressBar, value);
		}
		public bool ShowThumbnailRetrievalProgress => !string.IsNullOrEmpty(ThumbnailRetrievalProgressText);
		string _ThumbnailRetrievalProgressText = string.Empty;
		public string ThumbnailRetrievalProgressText {
			get => _ThumbnailRetrievalProgressText;
			set {
				this.RaiseAndSetIfChanged(ref _ThumbnailRetrievalProgressText, value);
				this.RaisePropertyChanged(nameof(ShowThumbnailRetrievalProgress));
			}
		}
		string _ScanProgressText = string.Empty;
		public string ScanProgressText {
			get => _ScanProgressText;
			set => this.RaiseAndSetIfChanged(ref _ScanProgressText, value);
		}
		string _RemainingTime = string.Empty;
		public string RemainingTime {
			get => _RemainingTime;
			set => this.RaiseAndSetIfChanged(ref _RemainingTime, value);
		}

		string _TimeElapsed = string.Empty;
		public string TimeElapsed {
			get => _TimeElapsed;
			set => this.RaiseAndSetIfChanged(ref _TimeElapsed, value);
		}
		int _ScanProgressValue;
		public int ScanProgressValue {
			get => _ScanProgressValue;
			set => this.RaiseAndSetIfChanged(ref _ScanProgressValue, value);
		}
		bool _IsBusy;
		bool isLoadingDatabase;
		public bool IsBusy {
			get => _IsBusy || isLoadingDatabase;
			set {
				if (_IsBusy == value) return;
				this.RaiseAndSetIfChanged(ref _IsBusy, value);
				if (isLoadingDatabase)
					this.RaisePropertyChanged(nameof(IsBusyOverlayText));
			}
		}
		int _ScanProgressMaxValue = 100;
		public int ScanProgressMaxValue {
			get => _ScanProgressMaxValue;
			set => this.RaiseAndSetIfChanged(ref _ScanProgressMaxValue, value);
		}
		int _TotalDuplicates;
		public int TotalDuplicates {
			get => _TotalDuplicates;
			set => this.RaiseAndSetIfChanged(ref _TotalDuplicates, value);
		}
		int _TotalDuplicateGroups;
		public int TotalDuplicateGroups {
			get => _TotalDuplicateGroups;
			set => this.RaiseAndSetIfChanged(ref _TotalDuplicateGroups, value);
		}
		string _TotalDuplicatesSize = string.Empty;
		public string TotalDuplicatesSize {
			get => _TotalDuplicatesSize;
			set => this.RaiseAndSetIfChanged(ref _TotalDuplicatesSize, value);
		}
		string _PotentialSavings = string.Empty;
		/// <summary>Space freed if only the largest file of every group were kept.</summary>
		public string PotentialSavings {
			get => _PotentialSavings;
			set => this.RaiseAndSetIfChanged(ref _PotentialSavings, value);
		}
		long _TotalSizeRemovedInternal;
		long TotalSizeRemovedInternal {
			get => _TotalSizeRemovedInternal;
			set {
				_TotalSizeRemovedInternal = value;
				this.RaisePropertyChanged(nameof(TotalSizeRemoved));
			}
		}
		int _DuplicatesCheckedCounter;
		public int DuplicatesCheckedCounter {
			get => _DuplicatesCheckedCounter;
			set => this.RaiseAndSetIfChanged(ref _DuplicatesCheckedCounter, value);
		}
		long _DuplicatesCheckedSizeInternal;
		long DuplicatesCheckedSizeInternal {
			get => _DuplicatesCheckedSizeInternal;
			set {
				_DuplicatesCheckedSizeInternal = value;
				this.RaisePropertyChanged(nameof(DuplicatesCheckedSize));
			}
		}
		public string DuplicatesCheckedSize => DuplicatesCheckedSizeInternal.BytesToString();
		// SizeLong is -1 when the file no longer exists on disk; don't let those
		// items distort the checked-size total.
		static long CheckedSizeOf(DuplicateItemVM item) => Math.Max(0, item.ItemInfo.SizeLong);

		// ---- Selection undo (Ctrl+Z) ----
		// Each step holds the items whose Checked state changed in one gesture and
		// the value to restore. Bulk selection commands group their changes via
		// BeginSelectionUndoBatch(); ungrouped changes (single checkbox clicks)
		// become one step each.
		const int MaxSelectionUndoSteps = 200;
		readonly List<UndoStep> selectionUndoStack = new();
		List<SelectionChange>? activeSelectionUndoBatch;
		bool suppressSelectionUndoRecording;

		internal IDisposable BeginSelectionUndoBatch() {
			// Nested scopes (e.g. a preset auto-applied from another command) fold
			// into the outer step so one Ctrl+Z reverts the whole gesture.
			if (activeSelectionUndoBatch != null)
				return System.Reactive.Disposables.Disposable.Empty;
			var batch = activeSelectionUndoBatch = new();
			return System.Reactive.Disposables.Disposable.Create(() => {
				activeSelectionUndoBatch = null;
				if (batch.Count > 0)
					PushSelectionUndoStep(batch);
			});
		}

		void RecordCheckedChangeForUndo(DuplicateItemVM item) {
			if (suppressSelectionUndoRecording) return;
			var entry = SelectionChange.Capture(item, indexedResults != null) with { OldChecked = !item.Checked }; // PropertyChanged fires after the change
			if (activeSelectionUndoBatch != null) {
				activeSelectionUndoBatch.Add(entry);
				return;
			}
			PushSelectionUndoStep(new() { entry });
		}

		void PushSelectionUndoStep(List<SelectionChange> step) {
			selectionUndoStack.Add(new UndoStep(step));
			if (selectionUndoStack.Count > MaxSelectionUndoSteps)
				selectionUndoStack.RemoveAt(0);
		}

		public ReactiveCommand<Unit, Unit> UndoSelectionCommand => ReactiveCommand.Create(() => {
			if (selectionUndoStack.Count == 0) return;
			var step = selectionUndoStack[^1].Read();
			selectionUndoStack.RemoveAt(selectionUndoStack.Count - 1);
			suppressSelectionUndoRecording = true;
			try {
				// Restore in reverse so items touched twice in one step end up
				// at their original state.
				if (indexedResults is { } session) ApplyIndexedChecks(session, step, undo: true);
				else for (int i = step.Count - 1; i >= 0; i--)
					if (step[i].Item is { } row) row.Checked = step[i].OldChecked;
			}
			finally {
				suppressSelectionUndoRecording = false;
			}
		});

		// Live count of checked items per group, maintained alongside the checked
		// counters. The "groups with checked items" filter and sort previously
		// rescanned the whole duplicates list per row, which is quadratic on
		// large result sets.
		readonly Dictionary<Guid, int> checkedCountByGroup = new();
		internal bool GroupHasCheckedItems(Guid groupId) => checkedCountByGroup.ContainsKey(groupId);
		void AdjustCheckedGroupIndex(DuplicateItemVM item, int delta) {
			Guid groupId = item.ItemInfo.GroupId;
			checkedCountByGroup.TryGetValue(groupId, out int count);
			count += delta;
			if (count <= 0)
				checkedCountByGroup.Remove(groupId);
			else
				checkedCountByGroup[groupId] = count;
		}
		public bool IsMultiOpenSupported => !string.IsNullOrEmpty(SettingsFile.Instance.CustomCommands.OpenMultiple);
		public bool IsMultiOpenInFolderSupported => !string.IsNullOrEmpty(SettingsFile.Instance.CustomCommands.OpenMultipleInFolder);

		public bool IsWindows => CoreUtils.IsWindows;

		public string TotalSizeRemoved => TotalSizeRemovedInternal.BytesToString();
#if DEBUG
		public static bool IsDebug => true;
#else
		public static bool IsDebug => false;
#endif

		// ILLink flags every WhenAnyValue call (IL2026): it reflects over the member
		// chain in the expression. All chains here target view-model properties that
		// are also statically referenced (compiled bindings and code), so they are
		// preserved and the warning is a false positive — suppressed per call site.
		internal const string WhenAnyValueTrimJustification =
			"WhenAnyValue reflects over view-model properties that are also statically referenced (compiled bindings and code), so they are preserved.";

		[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
		public MainWindowVM() {
			MigrateLegacyBlacklistLocation();
			GroupBlacklist = BlacklistStore.Load(BlacklistedGroupsFile, msg => Logger.Instance.Info(msg));
			PairBlacklist = PairBlacklistStore.Load(BlacklistedPairsFile, msg => Logger.Instance.Info(msg));
			Scanner.PairBlacklist = PairBlacklist;
			_FileType = TypeFilters[0];
			Scanner.ScanAborted += Scanner_ScanAborted;
			Scanner.ScanDone += Scanner_ScanDone;
			Scanner.Progress += Scanner_Progress;
			Scanner.ThumbnailProgress += Scanner_ThumbnailProgress;
			Scanner.ThumbnailsRetrieved += Scanner_ThumbnailsRetrieved;
			Scanner.DatabaseCleaned += Scanner_DatabaseCleaned;
			Scanner.FilesEnumerated += Scanner_FilesEnumerated;
			using (var assetStream = AssetLoader.Open(new Uri("avares://VDF.GUI/Assets/icon.png")))
			using (var assetMs = new MemoryStream()) {
				assetStream.CopyTo(assetMs);
				Scanner.NoThumbnailImage = assetMs.ToArray();
			}

			try {
				TempDirectory = TempExtractionManager.Register(new("VDF-"));
				// Invalidate thumbnail cache if the configured width has changed
				Utils.ThumbCacheHelpers.InvalidateIfWidthChanged(TempDirectory.Path, SettingsFile.Instance.ThumbnailMaxWidth);
				Utils.ThumbCacheHelpers.Provider = Utils.ThumbPack.Open(TempDirectory.Path);
			}
			catch { Utils.ThumbCacheHelpers.Provider = null; }

			try {
				File.Delete(Path.Combine(CoreUtils.CurrentFolder, "log.txt"));
			}
			catch { }
			Logger.Instance.LogItemAdded += Instance_LogItemAdded;
			//Ensure items added before GUI was ready will be shown
			Instance_LogItemAdded(string.Empty);

			Duplicates.CollectionChanged += Duplicates_CollectionChanged;

			scheduledScanTimer.Interval = TimeSpan.FromMinutes(1);
			scheduledScanTimer.Tick += (_, __) => CheckScheduledScan();
			scheduledScanTimer.Start();
			CheckScheduledScan();

			SortOrders = new SortOrderOption[] {
				new SortOrderOption("None", null),
				new SortOrderOption("Size Ascending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.SizeLong)}", ListSortDirection.Ascending)),
				new SortOrderOption("Size Descending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.SizeLong)}", ListSortDirection.Descending)),
				new SortOrderOption("Resolution Ascending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.FrameSizeInt)}", ListSortDirection.Ascending)),
				new SortOrderOption("Resolution Descending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.FrameSizeInt)}", ListSortDirection.Descending)),
				new SortOrderOption("Duration Ascending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.Duration)}", ListSortDirection.Ascending)),
				new SortOrderOption("Duration Descending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.Duration)}", ListSortDirection.Descending)),
				new SortOrderOption("Date Created Ascending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.DateCreated)}", ListSortDirection.Ascending)),
				new SortOrderOption("Date Created Descending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.DateCreated)}", ListSortDirection.Descending)),
				new SortOrderOption("Similarity Ascending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.Similarity)}", ListSortDirection.Ascending)),
				new SortOrderOption("Similarity Descending",
				DataGridSortDescription.FromPath($"{nameof(DuplicateItemVM.ItemInfo)}.{nameof(DuplicateItem.Similarity)}", ListSortDirection.Descending)),
				new SortOrderOption("Group Has Selected Items Ascending",
				DataGridSortDescription.FromComparer(new CheckedGroupsComparer(this), ListSortDirection.Ascending)),
				new SortOrderOption("Group Has Selected Items Descending",
				DataGridSortDescription.FromComparer(new CheckedGroupsComparer(this), ListSortDirection.Descending)),
				new SortOrderOption("Group Size Ascending",
				DataGridSortDescription.FromComparer(new GroupSizeComparer(this), ListSortDirection.Ascending)),
				new SortOrderOption("Group Size Descending",
				DataGridSortDescription.FromComparer(new GroupSizeComparer(this), ListSortDirection.Descending)),
				new SortOrderOption("Group Total Size Ascending",
				DataGridSortDescription.FromComparer(new GroupTotalSizeComparer(this), ListSortDirection.Ascending)),
				new SortOrderOption("Group Total Size Descending",
				DataGridSortDescription.FromComparer(new GroupTotalSizeComparer(this), ListSortDirection.Descending)),
			};
			// Show the largest duplicate groups first unless the user previously chose another order.
			_SortOrder = SortOrders[16];
			if (!string.IsNullOrEmpty(SettingsFile.Instance.LastSortOrder)) {
				foreach (var order in SortOrders)
					if (order.Name == SettingsFile.Instance.LastSortOrder) {
						_SortOrder = order;
						break;
					}
			}

			this.WhenAnyValue(vm => vm.FilterByPath)
					.Throttle(TimeSpan.FromMilliseconds(500), RxSchedulers.MainThreadScheduler)
					.Subscribe(_ => { if (!RefreshIndexedQuery()) { RebuildSearchPathIndex(); view?.Refresh(); } });
		}

		void Duplicates_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
			if (bulkDuplicatesPublication) {
				// Prepared rows already have their handlers installed off the UI thread.
				if (e.Action == NotifyCollectionChangedAction.Reset) {
					activeDuplicateItems.Clear();
					duplicateRowsByGroup = new();
					groupSortStatistics.Clear();
					checkedCountByGroup.Clear();
					DuplicatesCheckedCounter = 0;
					DuplicatesCheckedSizeInternal = 0;
					selectionUndoStack.Clear();
				}
				MirrorDuplicatesCollectionChange(e);
				return;
			}
			UpdateGroupSortStatistics(e);
			duplicateRowsByGroup.ApplyCollectionChange(Duplicates, e);
			if (e.OldItems != null) {
				foreach (INotifyPropertyChanged item in e.OldItems) {
					activeDuplicateItems.Remove((DuplicateItemVM)item);
					item.PropertyChanged -= DuplicateItemVM_PropertyChanged;
					if (((DuplicateItemVM)item).Checked) {
						DuplicatesCheckedCounter--;
						DuplicatesCheckedSizeInternal -= CheckedSizeOf((DuplicateItemVM)item);
						AdjustCheckedGroupIndex((DuplicateItemVM)item, -1);
					}
				}
			}
			if (e.NewItems != null) {
				foreach (INotifyPropertyChanged item in e.NewItems) {
					activeDuplicateItems.Add((DuplicateItemVM)item);
					item.PropertyChanged -= DuplicateItemVM_PropertyChanged;
					item.PropertyChanged += DuplicateItemVM_PropertyChanged;
					// Items can arrive already checked (restored backups); count them
					// so the counters and the per-group index stay accurate.
					if (((DuplicateItemVM)item).Checked) {
						DuplicatesCheckedCounter++;
						DuplicatesCheckedSizeInternal += CheckedSizeOf((DuplicateItemVM)item);
						AdjustCheckedGroupIndex((DuplicateItemVM)item, +1);
					}
				}
			}
			if (e.Action == NotifyCollectionChangedAction.Reset) {
				activeDuplicateItems.Clear();
				DuplicatesCheckedCounter = 0;
				DuplicatesCheckedSizeInternal = 0;
				checkedCountByGroup.Clear();
				selectionUndoStack.Clear();
			}
			// Update live filter/sort statistics before notifying the bound snapshot source.
			// Its view may synchronously sort and filter during the collection event.
			MirrorDuplicatesCollectionChange(e);
		}

		void DuplicateItemVM_PropertyChanged(object? sender, PropertyChangedEventArgs e) {
			if (sender is DuplicateItemVM indexed && activeDuplicateItems.Contains(indexed))
				RememberIndexedRowEdit(indexed, e.PropertyName);
			if (e.PropertyName != nameof(DuplicateItemVM.Checked) || sender == null) return;
			if (!activeDuplicateItems.Contains((DuplicateItemVM)sender)) return;
			checkedStateVersion++;
			RecordCheckedChangeForUndo((DuplicateItemVM)sender);
			if (((DuplicateItemVM)sender).Checked) {
				DuplicatesCheckedCounter++;
				DuplicatesCheckedSizeInternal += CheckedSizeOf((DuplicateItemVM)sender);
				AdjustCheckedGroupIndex((DuplicateItemVM)sender, +1);
			}
			else {
				DuplicatesCheckedCounter--;
				DuplicatesCheckedSizeInternal -= CheckedSizeOf((DuplicateItemVM)sender);
				AdjustCheckedGroupIndex((DuplicateItemVM)sender, -1);
			}
		}

		public async void Thumbnails_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e) {
			bool isReadyToCompare = IsGathered;
			isReadyToCompare &= Scanner.Settings.ThumbnailCount == e.NewValue;
			if (!isReadyToCompare && ApplicationHelpers.MainWindowDataContext.IsReadyToCompare)
				await MessageBoxService.Show($"Number of thumbnails can't be changed between quick rescans. Full scan will be required.");
			ApplicationHelpers.MainWindowDataContext.IsReadyToCompare = isReadyToCompare;
		}

		private void Scanner_ThumbnailProgress(int arg1, int arg2) => Dispatcher.UIThread.Post(() => {
			ThumbnailRetrievalProgressText = $"Retrieving thumbnails for preview: {arg1}/{arg2}";
		});

		void Scanner_ThumbnailsRetrieved(object? sender, EventArgs e) {
			//Reset properties
			ScanProgressText = string.Empty;
			RemainingTime = new TimeSpan().Format();
			ScanProgressValue = 0;
			ScanProgressMaxValue = 100;
			ThumbnailRetrievalProgressText = string.Empty;
			ShowThumbnailRetrievalProgressBar = false;
#pragma warning disable CS4014
			if (SettingsFile.Instance.BackupAfterListChanged)
				ExportScanResults(BackupScanResultsFile);
#pragma warning restore CS4014
		}

		void Scanner_FilesEnumerated(object? sender, EventArgs e) {
			// Enumeration identifies video work without decoding anything. Stop
			// synchronously here so GatherInfos cannot start with a missing component.
			if (StopIfRefinementComponentMissing(Scanner, DeepReviewCliPath))
				Dispatcher.UIThread.Post(async () => await MessageBoxService.Show(
					$"自动精修组件 {Path.GetFileName(DeepReviewCliPath)} 不存在；请将同版本 CLI 放在 GUI 目录。尚未开始视频采样，增量任务已保留。"));
			ChangeIsBusyMessage();
		}

		async void Scanner_DatabaseCleaned(object? sender, EventArgs e) {
			IsBusy = false;
			await MessageBoxService.Show(App.Lang["Message.DatabaseCleaned"]);
		}

		public async Task<bool> SaveScanResults() {
			// Closing during a shell operation or database flush must not export
			// the old list before the successful subset is published.
			if (pendingDeletion is { } completion) await completion.Task;
			CancelResultWork();
			indexedResults?.PathScan?.Cancel();
			// Closing the GUI must also stop ordinary automatic AI-upscale sampling;
			// otherwise its child FFmpeg process can outlive the window or overlap the
			// next launch after a fast restart.
			await CancelAutomaticAiUpscaleDetection();
			// A close request must stop the hidden refinement process first. Its
			// checkpoints remain on disk, so the next incremental scan can resume
			// without committing a partial result list.
			if (IsDeepReviewInProgress)
				await CancelIncrementalDeepReviewAsync();
			if (indexedResults is { } indexed) {
				await StopThumbnailWorkAsync();
				return await SaveIndexedResultsOnExitAsync(indexed);
			}
			if (preserveBackupUntilResultsPublished && Duplicates.Count == 0) {
				await StopThumbnailWorkAsync();
				// A pending or failed import has not replaced the current result set.
				// Keep the prior backup intact when the window closes in this state.
				abortPendingResultImport = true;
				var provider = Utils.ThumbCacheHelpers.Provider;
				if (provider != null)
					try { await Task.Run(provider.FlushIndex); } catch { }
				return true;
			}
			if (Duplicates.Count == 0 || !SettingsFile.Instance.AskToSaveResultsOnExit) {
				await StopThumbnailWorkAsync();
				try { Utils.ThumbCacheHelpers.Provider?.FlushIndex(); } catch { }
				DeleteBackupScanResults();
				return true;
			}
			MessageBoxButtons? result = await MessageBoxService.Show(App.Lang["Message.SaveResultsPrompt"],
				MessageBoxButtons.Yes | MessageBoxButtons.No | MessageBoxButtons.Cancel);
			if (result == null || result == MessageBoxButtons.Cancel) {
				return false;
			}
			await StopThumbnailWorkAsync();
			if (result != MessageBoxButtons.Yes) {
				DeleteBackupScanResults();
				return true;
			}
			return await ExportScanResults(BackupScanResultsFile);
		}

		void DeleteBackupScanResults() {
			try {
				if (!File.Exists(BackupScanResultsFile)) return;
				using var snapshot = ResultDeltaLog.Open(BackupScanResultsFile);
				snapshot.DeleteBase();
				inMemoryBackup = null;
			}
			catch { /* preserve the previous best-effort close behavior */ }
		}

		public void RestoreBackupScanResults() {
			if (File.Exists(BackupScanResultsFile))
				_ = RestoreIndexedResultsAsync(BackupScanResultsFile);
			else
				LoadDatabase();
		}

		public async void LoadDatabase() {
			SetDatabaseLoading(true);
			try { await EnsureConfiguredDatabase(); }
			finally { SetDatabaseLoading(false); }
		}

		void SetDatabaseLoading(bool value) {
			// The database and saved results load concurrently at startup.
			isLoadingDatabase = value;
			if (_IsBusy) return;
			this.RaisePropertyChanged(nameof(IsBusyOverlayText));
			this.RaisePropertyChanged(nameof(IsBusy));
		}

		internal static async Task<bool> EnsureConfiguredDatabase() {
			try {
				if (await ScanEngine.EnsureDatabaseLoaded(SettingsFile.Instance.CustomDatabaseFolder))
					return true;
				await MessageBoxService.Show(App.Lang["Message.LoadDatabaseFailed"]);
			}
			catch (Exception ex) {
				await MessageBoxService.Show($"{App.Lang["Message.LoadDatabaseFailed"]}\n{ex.Message}");
			}
			return false;
		}

		void CheckScheduledScan() {
			if (!SettingsFile.Instance.EnableScheduledScan || IsScanning || scheduledScanInProgress)
				return;
			if (!TryParseScheduledTime(SettingsFile.Instance.ScheduledScanTime, out var scheduledTime)) {
				if (!scheduleTimeInvalidNotified) {
					Logger.Instance.Info(App.Lang["Log.InvalidScheduledScanTime"]);
					scheduleTimeInvalidNotified = true;
				}
				return;
			}
			scheduleTimeInvalidNotified = false;
			var now = DateTime.Now;
			if (lastScheduledScanDate.Date == now.Date)
				return;
			if (now.TimeOfDay < scheduledTime)
				return;
			TryStartScheduledScan();
		}

		static bool TryParseScheduledTime(string value, out TimeSpan time) {
			time = default;
			if (string.IsNullOrWhiteSpace(value)) return false;
			if (TimeSpan.TryParse(value, out time))
				return true;
			return TimeSpan.TryParseExact(value, "hh\\:mm", null, out time);
		}

		void TryStartScheduledScan() {
			if (IsScanning || IsBusy) return;
			if (!string.IsNullOrEmpty(SettingsFile.Instance.CustomDatabaseFolder) && !Directory.Exists(SettingsFile.Instance.CustomDatabaseFolder)) {
				Logger.Instance.Info(App.Lang["Log.ScheduledScanSkippedMissingDatabaseFolder"]);
				return;
			}
			if (Duplicates.Count > 0) {
				Logger.Instance.Info(App.Lang["Log.ScheduledScanSkippedWithResults"]);
				return;
			}
			if ((SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists) ||
				(!SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.FFmpegExists)) {
				Logger.Instance.Info(App.Lang["Log.ScheduledScanSkippedMissingFfmpeg"]);
				return;
			}
			if (!ScanEngine.FFprobeExists) {
				Logger.Instance.Info(App.Lang["Log.ScheduledScanSkippedMissingFfprobe"]);
				return;
			}
			if (SettingsFile.Instance.Includes.Count == 0) {
				Logger.Instance.Info(App.Lang["Log.ScheduledScanSkippedNoFolders"]);
				return;
			}
			scheduledScanInProgress = true;
			lastScheduledScanDate = DateTime.Now.Date;
			Dispatcher.UIThread.Post(() => StartScanCommand.Execute("FullScan").Subscribe());
		}

		string progressFile = string.Empty;

		void ResetScanProgress() {
			progressFile = ScanProgressText = string.Empty;
			RemainingTime = "—";
			ScanProgressValue = 0;
			ScanProgressMaxValue = 100;
		}

		void HideExcludedProgress() {
			if (progressFile.Length != 0 && Scanner.LiveBlacklist?.MatchesFile(progressFile) == true) {
				progressFile = string.Empty;
				ScanProgressText = VDF.Core.LanguageService.Instance.Get(Scanner.Settings.LanguageCode, "Scan.Stage.Skipped");
			}
		}

		internal static string FormatScanProgress(ScanProgressChangedEventArgs e) {
			if (string.IsNullOrEmpty(e.CurrentFile))
				return e.MaxPosition > 0 && e.CurrentPosition > 0
					? $"{e.CurrentStage}  {e.CurrentPosition:N0}/{e.MaxPosition:N0}" : e.CurrentStage;
			if (string.IsNullOrEmpty(e.CurrentStage)) return e.CurrentFile;
			return e.StageMax > 0
				? $"{e.CurrentFile}  [{e.CurrentStage} {e.StageCurrent}/{e.StageMax}]" : $"{e.CurrentFile}  [{e.CurrentStage}]";
		}

		void Scanner_Progress(object? sender, ScanProgressChangedEventArgs e) =>
			Dispatcher.UIThread.InvokeAsync(() => {
				if (!IsScanning || IsDeepReviewInProgress) return;
				progressFile = e.CurrentFile;
				ScanProgressText = FormatScanProgress(e);
				HideExcludedProgress();
				RemainingTime = e.Remaining > TimeSpan.Zero ? e.Remaining.Format() : "—";
				ScanProgressMaxValue = Math.Max(1, e.MaxPosition);
				ScanProgressValue = e.CurrentPosition;
				TimeElapsed = e.Elapsed.Format();
			});

		void Scanner_ScanAborted(object? sender, EventArgs e) {
			var scanError = Scanner.LastScanError;
			Dispatcher.UIThread.Post(async () => {
				IsScanning = false;
				IsPaused = false;
				IsBusy = false;
				if (scanError == null)
					ScanProgressText = VDF.Core.LanguageService.Instance.Get(Scanner.Settings.LanguageCode, "Log.ScanAborted");
				if (!incrementalScanInProgress) {
					IsReadyToCompare = false;
					IsGathered = false;
				}
				incrementalScanInProgress = false;
				scheduledScanInProgress = false;
				if (scanError != null) {
					string message = string.Format(
						App.Lang["Message.ScanFailed"], scanError.GetBaseException().Message);
					await MessageBoxService.Show(message);
				}
			});
		}

		void Scanner_ScanDone(object? sender, EventArgs e) =>
			Dispatcher.UIThread.InvokeAsync(async () => {
				IsScanning = false;
				IsBusy = false;
				IsReadyToCompare = true;
				IsGathered = true;
				Scanner.PruneExcludedResults();
				var completedScheduledScan = scheduledScanInProgress;
				scheduledScanInProgress = false;
				var completedIncrementalScan = incrementalScanInProgress;
				incrementalScanInProgress = false;

				var blacklistedGids = ComputeBlacklistedGroupIds(
					Scanner.Duplicates.Select(d => (d.GroupId, d.Path)));
				if (blacklistedGids.Count > 0)
					Scanner.Duplicates.RemoveWhere(d => blacklistedGids.Contains(d.GroupId));

				if (completedIncrementalScan) {
					// Scanner.Duplicates contains only raw comparison candidates at this
					// point. Keep them out of the curated list until the hidden CLI has
					// completed its frame-based review and emitted Equivalent edges.
					var rawCandidates = Scanner.Duplicates.ToList();
					var affectedPaths = new HashSet<string>(Scanner.LastIncrementalPaths, PathComparer.ForCurrentPlatform);
					affectedPaths.UnionWith(Scanner.LastRemovedPaths);
					Logger.Instance.Info(
						$"Incremental candidates held for deep review: candidates={rawCandidates.Count:N0}, " +
						$"changed paths={Scanner.LastIncrementalPaths.Count:N0}, " +
						$"removed paths={Scanner.LastRemovedPaths.Count:N0}.");
					BeginIncrementalDeepReview(rawCandidates, affectedPaths);
					return;
				}
				// Prepare one detached set and publish it in bulk. Adding each row
				// to the previous live view first builds a second group index and
				// wires every notification twice. Prepared views already include
				// path hits, sort statistics, totals and potential savings.
				var rows = CreateScanRows(Scanner.Duplicates);
				var prepared = PrepareDetachedRows(rows, CaptureViewConfiguration(),
					duplicatesCollectionVersion, checkedStateVersion);
				ReplaceDuplicatesCollection(prepared.Source, prepared.Members);
				InstallPreparedView(prepared);
				if (SettingsFile.Instance.GeneratePreviewThumbnails) {
					ShowThumbnailRetrievalProgressBar = true;
					ThumbnailRetrievalProgressText = "Starting to retrieve thumbnails for preview";
					Scanner.RetrieveThumbnails();
				}
				BindPreparedView(prepared, GetDataGrid);
				preserveBackupUntilResultsPublished = false;
				abortPendingResultImport = false;

				if (SettingsFile.Instance.AutoApplySelectionPresetEnabled &&
					!string.IsNullOrEmpty(SettingsFile.Instance.AutoApplySelectionPreset)) {
					var preset = SettingsFile.Instance.CustomSelectionPresets
						.FirstOrDefault(p => p.Name == SettingsFile.Instance.AutoApplySelectionPreset);
					if (preset != null) {
						await RunCustomSelectionAsync(preset.Data);
						Logger.Instance.Info(string.Format(App.Lang["Log.AutoAppliedPreset"], preset.Name));
					}
					else {
						Logger.Instance.Info(string.Format(App.Lang["Log.AutoApplyPresetMissing"], SettingsFile.Instance.AutoApplySelectionPreset));
					}
				}

				if (completedScheduledScan && SettingsFile.Instance.NotifyOnScheduledScanComplete) {
					_ = MessageBoxService.Show(App.Lang["Message.ScheduledScanCompleted"]);
				}

				if (SettingsFile.Instance.NotifyOnScanComplete) {
					VDF.GUI.Utils.DesktopNotificationHelper.Notify(
						App.Lang["Notification.ScanComplete.Title"],
						string.Format(App.Lang["Notification.ScanComplete.Message"], TotalDuplicateGroups));
				}
			});

		internal static AvaloniaList<DuplicateItemVM> CreateScanRows(IReadOnlyCollection<DuplicateItem> matches) {
			var rows = new AvaloniaList<DuplicateItemVM>(matches.Count);
			foreach (var match in matches) rows.Add(new DuplicateItemVM(match));
			return rows;
		}

		static DataGrid GetDataGrid => ApplicationHelpers.MainWindow.FindControl<DataGrid>("dataGridGrouping")!;

		void RefreshGroupStats() {
			RebuildGroupSortStatistics();
			TotalDuplicates = Duplicates.Count;
			int groupCount = 0;
			long totalSize = 0;
			long savings = 0;
			foreach (var group in Duplicates.GroupBy(x => x.ItemInfo.GroupId)) {
				groupCount++;
				long groupTotal = 0;
				long largest = 0;
				foreach (var item in group) {
					long size = Math.Max(0, item.ItemInfo.SizeLong);
					groupTotal += size;
					if (size > largest) largest = size;
				}
				totalSize += groupTotal;
				savings += groupTotal - largest;
			}
			TotalDuplicatesSize = totalSize.BytesToString();
			TotalDuplicateGroups = groupCount;
			PotentialSavings = savings.BytesToString();
		}

		private DuplicateItemVM? GetSelectedDuplicateItem() {
			return GetDataGrid.SelectedItem as DuplicateItemVM;
		}

		private List<DuplicateItemVM> GetSelectedDuplicates() {
			return GetDataGrid.SelectedItems?.Cast<DuplicateItemVM>().ToList() ?? new();
		}

		public static ReactiveCommand<Unit, Unit> LatestReleaseCommand => ReactiveCommand.CreateFromTask(async () => {
			try {
				Process.Start(new ProcessStartInfo {
					FileName = "https://github.com/0x90d/videoduplicatefinder/releases",
					UseShellExecute = true
				});
			}
			catch {
				await MessageBoxService.Show(App.Lang["Message.OpenReleaseFailed"]);
			}
		});

		public static ReactiveCommand<Unit, Unit> OpenOwnFolderCommand => ReactiveCommand.Create(() => {
			Process.Start(new ProcessStartInfo {
				FileName = CoreUtils.CurrentFolder,
				UseShellExecute = true,
			});
		});

		public ReactiveCommand<Unit, Unit> CleanDatabaseCommand => ReactiveCommand.CreateFromTask(async () => {
			if (!await EnsureConfiguredDatabase()) return;
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.CleaningDatabase"];
			try { await Scanner.CleanupDatabase(); }
			catch (Exception ex) { await MessageBoxService.Show(ex.Message); }
			finally { IsBusy = false; }
		});

		public ReactiveCommand<Unit, Unit> ClearDatabaseCommand => ReactiveCommand.CreateFromTask(async () => {
			if (!await EnsureConfiguredDatabase()) return;
			MessageBoxButtons? dlgResult = await MessageBoxService.Show(
				App.Lang["Message.ClearDatabaseWarning"],
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (dlgResult != MessageBoxButtons.Yes) return;
			ScanEngine.ClearDatabase();
			await MessageBoxService.Show(App.Lang["Message.Done"]);
		});

		public static ReactiveCommand<Unit, Unit> EditDataBaseCommand => ReactiveCommand.CreateFromTask(async () => {
			if (!await EnsureConfiguredDatabase()) return;
			DatabaseViewer dlg = new();
			bool res = await dlg.ShowDialog<bool>(ApplicationHelpers.MainWindow);
		});
		public static ReactiveCommand<Unit, Unit> ImportDataBaseFromJsonCommand => ReactiveCommand.CreateFromTask(async () => {
			if (!await EnsureConfiguredDatabase()) return;
			var result = await Utils.PickerDialogUtils.OpenFilePicker(new FilePickerOpenOptions() {
				SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
				FileTypeFilter = [new FilePickerFileType("Json File") { Patterns = ["*.json"] }]
			});
			if (string.IsNullOrEmpty(result)) return;

			bool success = ScanEngine.ImportDataBaseFromJson(result, new JsonSerializerOptions {
				IncludeFields = true,
			});
			if (!success)
				await MessageBoxService.Show(App.Lang["Message.ImportDatabaseFailed"]);
			else
				ScanEngine.SaveDatabase();
		});

		public static ReactiveCommand<Unit, Unit> ExportDataBaseToJsonCommand => ReactiveCommand.Create(() => {
			ExportDbToJson(new JsonSerializerOptions {
				IncludeFields = true,
			});
		});

		public static ReactiveCommand<Unit, Unit> ExportDataBaseToJsonPrettyCommand => ReactiveCommand.Create(() => {
			ExportDbToJson(new JsonSerializerOptions {
				IncludeFields = true,
				WriteIndented = true,
			});
		});

		async static void ExportDbToJson(JsonSerializerOptions options) {
			if (!await EnsureConfiguredDatabase()) return;
			var result = await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions() {
				DefaultExtension = ".json",
				FileTypeChoices = [new FilePickerFileType("Json Files") { Patterns = ["*.json"] }]
			});
			if (string.IsNullOrEmpty(result)) return;

			if (!ScanEngine.ExportDataBaseToJson(result, options))
				await MessageBoxService.Show(App.Lang["Message.ExportDatabaseFailed"]);
		}

		public ReactiveCommand<Unit, Unit> ExportScanResultsCommand => ReactiveCommand.CreateFromTask(async () => {
			await ExportScanResults();
		});

		public ReactiveCommand<Unit, Unit> ExportScanResultsPrettyCommand => ReactiveCommand.CreateFromTask(async () => {
			await ExportScanResults(envelopeTypeInfo: GuiJsonFieldsPrettyContext.Default.ScanResultsEnvelope);
		});

		public ReactiveCommand<Unit, Unit> ExportScanResultsToFileCommand => ReactiveCommand.CreateFromTask(async () => {
			await ExportScanResults();
		});

		public ReactiveCommand<Unit, Unit> ExportScanResultsToCsvCommand => ReactiveCommand.CreateFromTask(async () => {
			if (indexedResults == null && Duplicates.Count == 0) return;
			var path = await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions() {
				DefaultExtension = ".csv",
				FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
			});
			if (string.IsNullOrEmpty(path)) return;
			try {
				if (indexedResults is { } session) {
					await ReadIndexedOperationAsync(session, (groups, token) => {
						WriteScanResultsCsv(path, groups.SelectMany(group => group));
						return true;
					});
				}
				else {
					var snapshot = Duplicates.ToList();
					await Task.Run(() => WriteScanResultsCsv(path, snapshot.GroupBy(row => row.ItemInfo.GroupId).SelectMany(group => group)));
				}
			}
			catch (Exception ex) {
				string error = string.Format(App.Lang["Message.ExportScanResultsFailed"], ex);
				Logger.Instance.Info(error);
				await MessageBoxService.Show(error);
			}
		});

		internal static void WriteScanResultsCsv(string path, IEnumerable<DuplicateItemVM> items) {
			static string Escape(string? s) {
				s ??= string.Empty;
				return s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
					? "\"" + s.Replace("\"", "\"\"") + "\""
					: s;
			}
			var inv = System.Globalization.CultureInfo.InvariantCulture;
			// UTF-8 BOM so Excel detects the encoding.
			using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
			writer.WriteLine("GroupId,Path,SizeBytes,Duration,Resolution,Fps,BitrateKbs,AudioFormat,AudioSampleRate,Similarity,DateCreated,IsImage,Checked");
			// Keep group members on adjacent rows regardless of list order.
			foreach (var item in items) {
					var info = item.ItemInfo;
					writer.WriteLine(string.Join(',',
						info.GroupId.ToString(),
						Escape(info.Path),
						info.SizeLong.ToString(inv),
						info.Duration.ToString(null, inv),
						Escape(info.FrameSize),
						info.Fps.ToString(inv),
						info.BitRateKbs.ToString(inv),
						Escape(info.AudioFormat),
						info.AudioSampleRate.ToString(inv),
						info.Similarity.ToString(inv),
						info.DateCreated.ToString("yyyy-MM-dd HH:mm:ss", inv),
						info.IsImage.ToString(),
						item.Checked.ToString()));
				}
		}

		internal static List<DuplicateItemVM> ReadScanResultsItems(ZipArchiveEntry entry) {
			int token;
			using (var prefix = new StreamReader(entry.Open(), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false)) {
				do { token = prefix.Read(); }
				while (token is ' ' or '\t' or '\r' or '\n');
			}

			// Reopen the ZIP entry so the serializer can read both formats incrementally.
			using var stream = entry.Open();
			var context = GuiJsonFieldsContext.Default;
			return (token switch {
				'[' => JsonSerializer.Deserialize(stream, context.ListDuplicateItemVM),
				'{' => JsonSerializer.Deserialize(stream, context.ImportedScanResultsEnvelope)?.Items,
				_ => null
			}) ?? throw new JsonException("Unknown scan results format");
		}

		internal static (ImportResultFilter.BlacklistFilterResult<DuplicateItemVM> Rows,
			DeepReviewDisplayIndex ReviewIndex, Utils.ThumbPack Provider) ReadScanResultsPackage(
			string path, string tempDirectoryPath, string[] blacklists) {
			ImportResultFilter.BlacklistFilterResult<DuplicateItemVM>? rows = null;
			var reviewIndex = DeepReviewDisplayIndex.Empty;
			var revision = ResultPackageRevision.Read(path);
			using var snapshot = ResultDeltaLog.Open(path);
			var provider = OpenIndexedPreviews(path, tempDirectoryPath, CancellationToken.None, zip => {
				var entry = zip.GetEntry("scan.json") ?? throw new InvalidDataException("scan.json missing");
				if (snapshot.Generation == 0 && blacklists.Length == 0)
					rows = new(ReadScanResultsItems(entry), 0, 0);
				else
					rows = ReadFilteredImportRows(ResultDeltaReplay.ReadRows(zip, snapshot, CancellationToken.None)
						.Select(row => row.Payload), blacklists);
				if (zip.GetEntry("review/pairs.jsonl") is { } reviewEntry) {
					using var reviewStream = reviewEntry.Open();
					reviewIndex = DeepReviewDisplayIndex.ReadJsonLines(reviewStream);
				}
			}, snapshot);
			try {
				if (snapshot.Generation != revision.Generation || revision != ResultPackageRevision.Read(path))
					throw new IOException("The result package changed during import.");
				return (rows!, reviewIndex, provider);
			}
			catch { provider.Dispose(); throw; }
		}

		static ImportResultFilter.BlacklistFilterResult<DuplicateItemVM> ReadFilteredImportRows(
			IEnumerable<byte[]> payloads, string[] blacklists) {
			var exclusions = new ScanEngine.LiveExclusions(blacklists);
			var affected = new HashSet<Guid>();
			var retained = new List<DuplicateItemVM>();
			int ignored = 0;
			foreach (var payload in payloads) {
				// Avoid creating reactive rows, thumbnail handlers and large review
				// detail strings for paths excluded by the import snapshot.
				var info = JsonSerializer.Deserialize(payload, PreviewInputContext.Default.PreviewInput)?.ItemInfo;
				if (blacklists.Length != 0 && info?.Path is { Length: > 0 } path && MatchesExclusion(path)) {
					affected.Add(info.GroupId);
					ignored++;
					continue;
				}
				retained.Add(JsonSerializer.Deserialize(payload, GuiJsonFieldsContext.Default.DuplicateItemVM)!);
			}

			// Groups need not occupy contiguous rows. Remove only singletons
			// created by exclusions, leaving unrelated singletons as imported.
			var counts = new Dictionary<Guid, int>();
			foreach (var row in retained)
				if (row?.ItemInfo is { } info && affected.Contains(info.GroupId))
					counts[info.GroupId] = counts.GetValueOrDefault(info.GroupId) + 1;
			int removed = retained.RemoveAll(row => row?.ItemInfo is { } info && counts.GetValueOrDefault(info.GroupId) == 1);
			return new(retained, ignored, removed);

			bool MatchesExclusion(string path) {
				if (string.IsNullOrWhiteSpace(path)) return false;
				try { return exclusions.MatchesFile(Path.GetFullPath(path)); }
				catch (Exception ex) when (FileAvailability.IsUnavailableException(ex)) {
					return exclusions.MatchesFile(path);
				}
			}
		}

		async Task<bool> ExportScanResults(string? path = null, bool includeThumbnails = true, int thumbMaxEdge = 160,
			System.Text.Json.Serialization.Metadata.JsonTypeInfo<ScanResultsEnvelope>? envelopeTypeInfo = null,
			List<DuplicateItemVM>? incrementalItems = null, Func<string, bool>? commitIncremental = null) {
			path ??= await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions() {
				SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
				DefaultExtension = includeThumbnails ? ".zip" : ".json",
				FileTypeChoices = [new FilePickerFileType("Scan Results") { Patterns = [includeThumbnails ? "*.zip" : ".scanresults"] }]
			});

			if (string.IsNullOrEmpty(path)) return false;

			if (indexedResults is { } indexed && incrementalItems == null)
				return await ExportIndexedResultsAsync(indexed, path, includeThumbnails,
					ReferenceEquals(envelopeTypeInfo, GuiJsonFieldsPrettyContext.Default.ScanResultsEnvelope));

			var dir = Path.GetDirectoryName(path)!;
			var tmp = Path.Combine(dir, Path.GetFileName(path) + $".{Guid.NewGuid():N}.tmp");
			bool success = false;
			await scanResultsExportGate.WaitAsync();

			try {
				var exportState = await Dispatcher.UIThread.InvokeAsync(() => {
					IsBusy = true;
					IsBusyOverlayText = App.Lang["Busy.SavingScanResults"];
					return (Items: incrementalItems ?? Duplicates.ToList(), TempDirectory, Provider: Utils.ThumbCacheHelpers.Provider);
				});

				long boundary = exportState.Provider?.CaptureDeltaBoundary() ?? 0;
				await Task.Run(() => {
					var envelope = new ScanResultsEnvelope {
						Version = ScanResultsEnvelope.CurrentVersion,
						Items = exportState.Items
					};

					if (!includeThumbnails) {
						using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024);
						JsonSerializer.Serialize(fs, envelope, envelopeTypeInfo ?? GuiJsonFieldsContext.Default.ScanResultsEnvelope);
					}
					else {
						using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024);
						using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
						var jsonEntry = zip.CreateEntry("scan.json", CompressionLevel.NoCompression);
						using (var es = jsonEntry.Open())
							JsonSerializer.Serialize(es, envelope, envelopeTypeInfo ?? GuiJsonFieldsContext.Default.ScanResultsEnvelope);

						exportState.Provider?.FlushIndex();

						if (exportState.TempDirectory != null) {
							var packPath = Path.Combine(exportState.TempDirectory.Path, "thumbs.pack");
							var idxPath = Path.Combine(exportState.TempDirectory.Path, "thumbs.idx");

							if (File.Exists(packPath) && exportState.Provider != null) {
								var packEntry = zip.CreateEntry("thumbs.pack", CompressionLevel.NoCompression);
								using var es = packEntry.Open();
								exportState.Provider.CopyTo(es);
							}

							if (File.Exists(idxPath)) {
								var idxEntry = zip.CreateEntry("thumbs.idx", CompressionLevel.NoCompression);
								using var es = idxEntry.Open();
								using var fs2 = File.OpenRead(idxPath);
								fs2.CopyTo(es);
							}
						}
					}
					if (commitIncremental == null)
						ResultPackageRevision.ReplaceExport(tmp, path);
				});
				success = commitIncremental == null || await Dispatcher.UIThread.InvokeAsync(() => commitIncremental(tmp));
				if (success && includeThumbnails && PathComparer.ForCurrentPlatform.Equals(BackupScanResultsFile, path)) {
					exportState.Provider?.MarkDeltaBoundary(boundary);
					inMemoryBackup = new InMemoryResultSnapshot(path, ResultPackageRevision.Read(path), exportState.Provider);
				}
			}
			catch (Exception ex) {
				if (incrementalItems == null)
					await Dispatcher.UIThread.InvokeAsync(() => { IsBusy = false; });
				string error = string.Format(App.Lang["Message.ExportScanResultsFailed"], ex);
				Logger.Instance.Info(error);
				await MessageBoxService.Show(error);
			}
			finally {
				try {
					await Task.Run(() => {
						try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* preserve the prior backup on failure */ }
					});
				}
				finally {
					try {
						if (incrementalItems == null)
							await Dispatcher.UIThread.InvokeAsync(() => { IsBusy = false; });
					}
					finally {
						scanResultsExportGate.Release();
					}
				}
			}
			return success;
		}

		public ReactiveCommand<Unit, Unit> ImportScanResultsFromFileCommand => ReactiveCommand.CreateFromTask(async () => {
			var result = await Utils.PickerDialogUtils.OpenFilePicker(new FilePickerOpenOptions {
				SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
				FileTypeFilter = [new FilePickerFileType("Scan Results") { Patterns = ["*.zip"] }]
			});
			if (string.IsNullOrEmpty(result)) return;
			ImportScanResultsIncludingThumbnails(result);
		});

		public async void ImportScanResultsIncludingThumbnails(string? path = null) {
			if ((indexedResults?.Index.Totals.Rows ?? Duplicates.Count) > 0) {
				MessageBoxButtons? result = await MessageBoxService.Show(App.Lang["Message.ImportScanResultsClearConfirm"], MessageBoxButtons.Yes | MessageBoxButtons.No);
				if (result != MessageBoxButtons.Yes) return;
			}

			if (path == null) {
				path = await Utils.PickerDialogUtils.OpenFilePicker(new FilePickerOpenOptions() {
					SuggestedStartLocation = await ApplicationHelpers.MainWindow.StorageProvider.TryGetFolderFromPathAsync(CoreUtils.CurrentFolder),
					FileTypeFilter = [new FilePickerFileType("Scan Results") { Patterns = ["*.zip"] }]
				});
			}
			if (string.IsNullOrEmpty(path)) return;
			var importSnapshot = await Dispatcher.UIThread.InvokeAsync(() => {
				preserveBackupUntilResultsPublished = true;
				abortPendingResultImport = false;
				return (
					CollectionVersion: duplicatesCollectionVersion,
					CheckedVersion: checkedStateVersion,
					Blacklists: SettingsFile.Instance.Blacklists.ToArray(),
					GroupBlacklist: GroupBlacklist.Select(group => new HashSet<string>(group, group.Comparer)).ToList(),
					PairBlacklist: new HashSet<PathPair>(PairBlacklist),
					ExcludeGeneratedFrames: SettingsFile.Instance.ExcludeGeneratedFrames);
			});
			Logger.Instance.Info($"Importing scan-results package: '{path}'");

			Utils.ThumbPack? importedProvider = null;
			TempDir? importTempDirectory = null;
			bool published = false;
			try {
				IsBusyOverlayText = App.Lang["Busy.ImportScanResults"];
				IsBusy = true;
				await StopThumbnailWorkAsync();
				string importPath = path;
				importTempDirectory = await Task.Run(() => TempExtractionManager.Register(new("VDF-")));
				// Stored previews keep a read-only handle. All generated previews,
				// index changes and compressed-entry fallback files stay in the temp folder.
				var preparationStopwatch = Stopwatch.StartNew();
				var imported = await Task.Run(() => ReadScanResultsPackage(importPath, importTempDirectory.Path,
					importSnapshot.Blacklists));
				importedProvider = imported.Provider;
				var preparedItems = await Task.Run(() => PrepareImportedResultItems(imported.Rows.Items,
					imported.ReviewIndex, importSnapshot.Blacklists, importSnapshot.GroupBlacklist,
					importSnapshot.PairBlacklist, importSnapshot.ExcludeGeneratedFrames, filteredRows: imported.Rows));
				if (imported.ReviewIndex.RecordCount > 0)
					Logger.Instance.Info($"Loaded {imported.ReviewIndex.RecordCount:N0} deep-review pair score(s); " +
						$"skipped {imported.ReviewIndex.SkippedRecords:N0} malformed record(s).");
				preparationStopwatch.Stop();
				Logger.Instance.Info($"Import package filters, deep-review summaries, and thumbnail index prepared " +
					$"in background: rows={preparedItems.Items.Count:N0}, elapsed={preparationStopwatch.ElapsedMilliseconds:N0} ms.");
				IsBusyOverlayText = string.Format(App.Lang["Busy.PreparingImportedResults"], preparedItems.Items.Count);

				PreparedDuplicatesView preparedView;
				while (true) {
					bool importWasAborted = await Dispatcher.UIThread.InvokeAsync(() => abortPendingResultImport);
					if (importWasAborted) {
						IsBusy = false;
						return;
					}
					preparedView = await PrepareDuplicatesViewAsync(preparedItems.Items,
						importSnapshot.CollectionVersion, importSnapshot.CheckedVersion);
					var publishResult = await Dispatcher.UIThread.InvokeAsync(() => {
						if (abortPendingResultImport) return (Published: false, Aborted: true);
						return (Published: TryPublishImportedDuplicatesView(preparedView, imported.ReviewIndex,
							importTempDirectory, importedProvider!, GetDataGrid), Aborted: false);
					});
					if (publishResult.Aborted) {
						IsBusy = false;
						return;
					}
					published = publishResult.Published;
					if (published) break;
					var currentVersions = await Dispatcher.UIThread.InvokeAsync(() =>
						(CollectionVersion: duplicatesCollectionVersion, CheckedVersion: checkedStateVersion));
					if (currentVersions.CollectionVersion != importSnapshot.CollectionVersion ||
						currentVersions.CheckedVersion != importSnapshot.CheckedVersion)
						throw new InvalidOperationException("The result list or selection changed during import; the import was cancelled to preserve those changes.");
					// Filter or sort controls changed while the candidate was being built.
					// Rebuild using the latest UI snapshot before publishing.
				}
				Logger.Instance.Info($"Imported {preparedItems.Items.Count:N0} scan-result item(s) from '{path}'.");
				IsBusy = false;

				_ = CleanupMissingImportedResultsAsync(preparedItems.Paths);
				await PromptLoadMissingThumbnails();
			}
			catch (JsonException) {
				IsBusy = false;
				string error = App.Lang["Message.ImportScanResultsCorrupt"];
				Logger.Instance.Info(error);
				await MessageBoxService.Show(error);
			}
			catch (Exception ex) {
				IsBusy = false;
				string error = string.Format(App.Lang["Message.ImportScanResultsFailed"], ex);
				Logger.Instance.Info(error);
				await MessageBoxService.Show(error);
			}
			finally {
				if (!published && importTempDirectory != null &&
					(importedProvider == null || !ReferenceEquals(Utils.ThumbCacheHelpers.Provider, importedProvider)))
					await Task.Run(() => {
						try { importedProvider?.Dispose(); } catch { }
						importTempDirectory.Dispose();
					});
			}
		}

		internal static (List<DuplicateItemVM> Items, string[] Paths) PrepareImportedResultItems(
			List<DuplicateItemVM> items,
			DeepReviewDisplayIndex reviewIndex,
			string[] blacklists,
			List<HashSet<string>> groupBlacklist,
			HashSet<PathPair> pairBlacklist,
			bool excludeGeneratedFrames,
			bool log = true,
			bool forceRecluster = false,
			ImportResultFilter.BlacklistFilterResult<DuplicateItemVM>? filteredRows = null) {
			int skipped = items.RemoveAll(it => it?.ItemInfo == null);
			if (log && skipped > 0)
				Logger.Instance.Info($"Skipped {skipped} corrupt scan result entries (missing ItemInfo)");
			if (items.Count == 0 && (filteredRows?.IgnoredRows ?? 0) == 0)
				throw new JsonException("All scan result entries were corrupt");

			// Restored results do not pass through ScanEngine's normal enumeration
			// filters. Apply the captured import filters before missing-path cleanup.
			var blacklistFilter = filteredRows ?? ImportResultFilter.FilterBlacklisted(
				items,
				blacklists,
				item => item.ItemInfo.Path,
				item => item.ItemInfo.GroupId,
				ScanEngine.IsBlackListed);
			items = blacklistFilter.Items;
			if (log)
				Logger.Instance.Info($"Import blacklist filter: ignored={blacklistFilter.IgnoredRows:N0}, " +
					$"singleton={blacklistFilter.SingletonRowsRemoved:N0}.");

			var blacklistedGroups = GroupBlacklistFilter.ComputeBlacklistedGroupIds(
				items.Select(item => (item.ItemInfo.GroupId, item.ItemInfo.Path)), groupBlacklist);
			if (blacklistedGroups.Count > 0) {
				int removed = items.RemoveAll(item => blacklistedGroups.Contains(item.ItemInfo.GroupId));
				if (log && removed > 0)
					Logger.Instance.Info($"Filtered out {removed} items in {blacklistedGroups.Count} blacklisted groups during import");
			}
			int beforeGeneratedFramesFilter = items.Count;
			items = GeneratedFramesFilter.RemoveGeneratedFramesAndAffectedSingletonGroups(
				items,
				item => item.ItemInfo.Path,
				item => item.ItemInfo.GroupId,
				excludeGeneratedFrames);
			if (log && items.Count != beforeGeneratedFramesFilter)
				Logger.Instance.Info($"Filtered out {beforeGeneratedFramesFilter - items.Count} generated-frame result item(s) during import");
			items = ReclusterImportedItems(items, pairBlacklist, forceRecluster);
			ApplyDeepReviewSummaries(items, reviewIndex);
			var paths = items.Select(item => item.ItemInfo.Path).ToArray();
			return (items, paths);
		}

		async Task CleanupMissingImportedResultsAsync(IReadOnlyCollection<string> importedPaths) {
			if (importedPaths.Count == 0) return;
			try {
				Logger.Instance.Info($"Import missing-path check started: {importedPaths.Count:N0} unique path(s).");
				var checkedResult = await Task.Run(() => ImportResultFilter.FindMissingPathsByRoot(
					importedPaths,
					Directory.Exists,
					File.Exists,
					(root, completed, total) => Logger.Instance.Info(
						$"Import missing-path progress: root {completed:N0}/{total:N0} ({root})")));

				int removedRows = 0;
				int singletonRowsRemoved = 0;
				if (checkedResult.MissingPaths.Count > 0)
					await Dispatcher.UIThread.InvokeAsync(() => {
						var missingPaths = checkedResult.MissingPaths;
						using var refresh = view?.DeferRefresh();
						for (int i = Duplicates.Count - 1; i >= 0; i--) {
							if (!missingPaths.Contains(Duplicates[i].ItemInfo.Path)) continue;
							Duplicates.RemoveAt(i);
							removedRows++;
						}

						int beforeSingletonCleanup = Duplicates.Count;
						DropSingletonGroups();
						singletonRowsRemoved = beforeSingletonCleanup - Duplicates.Count;
						RefreshGroupStats();
						view?.Refresh();
					});

				Logger.Instance.Info(
					$"Import missing-path check completed: checked={checkedResult.PathsChecked:N0}, " +
					$"missing={checkedResult.MissingPaths.Count:N0}, " +
					$"unavailable roots kept={checkedResult.UnavailableRoots:N0}, " +
					$"rows removed={removedRows:N0}, singleton={singletonRowsRemoved:N0}.");
				if (checkedResult.MissingPaths.Count > 0 && SettingsFile.Instance.BackupAfterListChanged)
					await ExportScanResults(BackupScanResultsFile);
			}
			catch (Exception ex) {
				Logger.Instance.Info($"Import missing-path check failed: {ex}");
			}
		}

		static void ApplyDeepReviewSummaries(
			List<DuplicateItemVM> items,
			DeepReviewDisplayIndex index) {
			if (index.RecordCount == 0) return;
			foreach (DuplicateItemVM item in items) {
				item.ItemInfo.ClearDeepReviewSummary();
			}

			foreach (IGrouping<Guid, DuplicateItemVM> group in items.GroupBy(item => item.ItemInfo.GroupId)) {
				var groupPaths = new HashSet<string>(
					group.Select(item => item.ItemInfo.Path), PathComparer.ForCurrentPlatform);
				foreach (DuplicateItemVM item in group) {
					DeepReviewItemDisplaySummary? summary = index.Summarize(item.ItemInfo.Path, groupPaths);
					if (summary == null) continue;
					item.ItemInfo.DeepReviewKind = summary.Kind;
					item.ItemInfo.DeepReviewConfidence = summary.Confidence;
					item.ItemInfo.DeepReviewPairCount = summary.Pairs.Count;
					item.ItemInfo.DeepReviewDetails = FormatDeepReviewDetails(item.ItemInfo.Path, summary.Pairs);
				}
			}
		}

		static string FormatDeepReviewDetails(
			string currentPath,
			IReadOnlyList<DeepReviewPairDisplayRecord> pairs) {
			var builder = new StringBuilder();
			foreach (DeepReviewPairDisplayRecord pair in pairs) {
				if (builder.Length > 0) builder.AppendLine().AppendLine();
				string label = DuplicateItemVM.GetDeepReviewKindLabel(pair.DisplayKind);
				if (pair.IsCompleted && pair.Confidence is double confidence)
					label = string.Format(App.Lang["DeepReview.Display.Score"], label, confidence * 100d);
				string otherPath = pair.OtherPath(currentPath);
				string otherName = Path.GetFileName(otherPath);
				builder.Append(string.Format(App.Lang["DeepReview.Tooltip.Pair"], otherName, label));
				if (!string.IsNullOrWhiteSpace(pair.Reason))
					builder.AppendLine().Append(pair.Reason);
			}
			return builder.ToString();
		}

		/// <summary>
		/// A restored item is considered missing its preview when no usable thumbnail is cached
		/// for it — either it never got a key (thumbnails hadn't loaded before the backup was
		/// saved) or the pack has no non-empty entry for that key.
		/// </summary>
		static bool IsThumbnailMissing(DuplicateItemVM item) {
			if (string.IsNullOrEmpty(item.ThumbnailKey)) return true;
			var provider = Utils.ThumbCacheHelpers.Provider;
			if (provider == null) return true;
			return !provider.TryGetReadableEntry(item.ThumbnailKey, out _, out _);
		}

		/// <summary>
		/// After restoring a saved scan that was interrupted before all thumbnails loaded, offer
		/// to generate the missing previews in one pass instead of leaving rows blank (issue #775).
		/// </summary>
		async Task PromptLoadMissingThumbnails() {
			var snapshot = Duplicates.ToArray();
			var missing = await Task.Run(() => snapshot.Where(IsThumbnailMissing).ToList());
			missing.RemoveAll(item => !activeDuplicateItems.Contains(item) || !IsThumbnailMissing(item));
			if (missing.Count == 0) return;

			MessageBoxButtons? result = await MessageBoxService.Show(
				string.Format(App.Lang["Message.LoadMissingThumbnailsPrompt"], missing.Count),
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (result != MessageBoxButtons.Yes) return;

			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.LoadMissingThumbnails"];
			try {
				SyncCoreSettings();
				await Scanner.RetrieveThumbnailsForItems(missing.Select(d => d.ItemInfo));
				if (SettingsFile.Instance.BackupAfterListChanged) {
					var provider = Utils.ThumbCacheHelpers.Provider;
					bool hasLoadedThumbnail = provider != null && missing.Any(item => {
						if (item.ItemInfo.ThumbnailWidth <= 0 ||
							!File.Exists(item.ItemInfo.Path) ||
							string.IsNullOrEmpty(item.ThumbnailKey)) return false;
						return provider.TryGetEntry(item.ThumbnailKey, out _, out int length) && length > 0;
					});
					if (hasLoadedThumbnail)
						await ExportScanResults(BackupScanResultsFile);
				}
			}
			finally {
				IsBusy = false;
			}
		}

		public ReactiveCommand<DuplicateItemVM, Unit> OpenItemCommand => ReactiveCommand.Create<DuplicateItemVM>(currentItem => {
			OpenItems();
		});

		public ReactiveCommand<Unit, Unit> OpenItemsByColIdCommand => ReactiveCommand.Create(() => {
			var tag = GetDataGrid.CurrentColumn?.Tag as string;
			if (tag == "Thumbnail")
				OpenItems();
			else if (tag == "Path")
				OpenItemsInFolder();
		});

		public ReactiveCommand<Unit, Unit> ThumbnailDoubleClickCommand => ReactiveCommand.Create(() => {
			if (SettingsFile.Instance.ThumbnailDoubleClickAction == Data.ThumbnailDoubleClickAction.OpenThumbnailComparer)
				ShowGroupInThumbnailComparerCommand.Execute().Subscribe();
			else
				OpenItems();
		});

		public Data.ThumbnailDoubleClickOption[] ThumbnailDoubleClickOptions { get; } = {
			new(App.Lang["MainWindow.Settings.ThumbnailDoubleClick.OpenFile"], Data.ThumbnailDoubleClickAction.OpenFile),
			new(App.Lang["MainWindow.Settings.ThumbnailDoubleClick.OpenThumbnailComparer"], Data.ThumbnailDoubleClickAction.OpenThumbnailComparer),
		};

		public ReactiveCommand<Unit, Unit> OpenItemInFolderCommand => ReactiveCommand.Create(OpenItemsInFolder);

		public ReactiveCommand<string, Unit> OpenGroupCommand => ReactiveCommand.Create<string>(openInFolder => {
			if (GetSelectedDuplicateItem() is DuplicateItemVM currentItem) {
				List<DuplicateItemVM> items = Duplicates.Where(d => d.ItemInfo.GroupId == currentItem.ItemInfo.GroupId).ToList();
				if (openInFolder == "0")
					AlternativeOpen(String.Empty, SettingsFile.Instance.CustomCommands.OpenMultiple, items);
				else
					AlternativeOpen(String.Empty, SettingsFile.Instance.CustomCommands.OpenMultipleInFolder, items);
			}
		});

		public async void OpenItems() {
			if (AlternativeOpen(SettingsFile.Instance.CustomCommands.OpenItem,
								SettingsFile.Instance.CustomCommands.OpenMultiple))
				return;

			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			try {
				if (CoreUtils.IsWindows) {
					Process.Start(new ProcessStartInfo {
						FileName = currentItem.ItemInfo.Path,
						UseShellExecute = true
					});
				}
				else {
					Process.Start(new ProcessStartInfo {
						FileName = currentItem.ItemInfo.Path,
						UseShellExecute = true,
						Verb = "open"
					});
				}
			}
			catch (Exception ex) {
				await MessageBoxService.Show(string.Format(App.Lang["Message.OpenFilesFailed"], ex.Message));
				return;
			}
		}

		public async void OpenItemsInFolder() {
			if (AlternativeOpen(SettingsFile.Instance.CustomCommands.OpenItemInFolder,
								SettingsFile.Instance.CustomCommands.OpenMultipleInFolder))
				return;

			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			try {
				if (OperatingSystem.IsWindows()) {
					try {
						Utils.ShellUtils.ShowInExplorer(currentItem.ItemInfo.Path);
					}
					catch {
						// Fallback to explorer.exe if shell API fails (Notepad++/Electron pattern)
						var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
						psi.ArgumentList.Add($"/select,{currentItem.ItemInfo.Path}");
						Process.Start(psi);
					}
				}
				else if (OperatingSystem.IsMacOS()) {
					var psi = new ProcessStartInfo("open") { UseShellExecute = false };
					psi.ArgumentList.Add("-R");
					psi.ArgumentList.Add(currentItem.ItemInfo.Path);
					Process.Start(psi);
				}
				else {
					Process.Start(new ProcessStartInfo {
						FileName = currentItem.ItemInfo.Folder,
						UseShellExecute = true,
						Verb = "open"
					});
				}
			}
			catch (Exception ex) {
				await MessageBoxService.Show(string.Format(App.Lang["Message.OpenFilesFailed"], ex.Message));
				return;
			}
		}

		private bool AlternativeOpen(string cmdSingle, string cmdMulti, List<DuplicateItemVM>? items = null) {
			if (string.IsNullOrEmpty(cmdSingle) && string.IsNullOrEmpty(cmdMulti))
				return false;

			if (items == null) {
				items = new();
				if (!string.IsNullOrEmpty(cmdMulti)) {
					foreach (var selectedItem in GetSelectedDuplicates())
						if (selectedItem is DuplicateItemVM item)
							items.Add(item);
				}
				else {
					if (GetSelectedDuplicateItem() is DuplicateItemVM duplicateItem)
						items.Add(duplicateItem);
				}
			}

			string[]? cmd = null;
			string command = string.Empty;
			if (!string.IsNullOrEmpty(cmdSingle) && (string.IsNullOrEmpty(cmdMulti) || items.Count == 1))
				command = cmdSingle;
			else if (items.Count > 1)
				command = cmdMulti;
			if (!string.IsNullOrEmpty(command)) {
				if (command[0] == '"' || command[0] == '\'') {
					cmd = command.Split(command[0] + " ", 2);
					cmd[0] += command[0];
				}
				else
					cmd = command.Split(' ', 2);
			}
			if (string.IsNullOrEmpty(cmd?[0]))
				return false;

			command = cmd[0];
			var psi = new ProcessStartInfo {
				FileName = command,
				UseShellExecute = false,
				RedirectStandardError = true,
			};

			if (cmd.Length == 2 && cmd[1].Contains("%f")) {
				// When the user has a %f placeholder, substitute file paths into the argument template.
				// Each file gets its own copy of the template as a separate argument to avoid injection.
				foreach (var item in items) {
					psi.ArgumentList.Add(cmd[1].Replace("%f", item.ItemInfo.Path));
				}
			}
			else {
				if (cmd.Length == 2)
					psi.ArgumentList.Add(cmd[1]);
				foreach (var item in items)
					psi.ArgumentList.Add(item.ItemInfo.Path);
			}

			try {
				Process.Start(psi);
			}
			catch (Exception e) {
				Logger.Instance.Info(string.Format(App.Lang["Log.CustomCommandFailed"], command,
					string.Join(" ", psi.ArgumentList), e.Message));
			}

			return true;
		}

		public ReactiveCommand<Unit, Unit> RenameFileCommand => ReactiveCommand.CreateFromTask(async () => {
			var session = indexedResults;
			if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
			if (!await EnsureConfiguredDatabase()) return;
			if (!File.Exists(currentItem.ItemInfo.Path)) {
				await MessageBoxService.Show(App.Lang["Message.FileNoLongerExists"]);
				return;
			}
			var oldPath = currentItem.ItemInfo.Path;
			var fi = new FileInfo(oldPath);
			Debug.Assert(fi.Directory != null, "fi.Directory != null");
			string newName = await InputBoxService.Show("Enter new name", Path.GetFileNameWithoutExtension(fi.FullName), title: "Rename File", readOnlyInfo: fi.FullName);
			if (string.IsNullOrEmpty(newName)) return;
			newName = FileUtils.SafePathCombine(fi.DirectoryName!, newName + fi.Extension);
			while (File.Exists(newName) && !string.Equals(fi.FullName, newName, StringComparison.OrdinalIgnoreCase)) {
				MessageBoxButtons? result = await MessageBoxService.Show($"A file with the name '{Path.GetFileName(newName)}' already exists. Do you want to overwrite this file? Click on 'No' to enter a new name", MessageBoxButtons.Yes | MessageBoxButtons.No | MessageBoxButtons.Cancel);
				if (result == null || result == MessageBoxButtons.Cancel)
					return;
				if (result == MessageBoxButtons.Yes)
					break;
				newName = await InputBoxService.Show("Enter new name", Path.GetFileNameWithoutExtension(newName), title: "Rename File", readOnlyInfo: fi.FullName);
				if (string.IsNullOrEmpty(newName))
					return;
				newName = FileUtils.SafePathCombine(fi.DirectoryName!, newName + fi.Extension);
			}
			if (pendingDeletion != null || session != indexedResults || session?.RefreshRequired == true ||
				!activeDuplicateItems.Contains(currentItem) || currentItem.ItemInfo.Path != oldPath) return;
			var completion = pendingDeletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
			try {
				IsBusy = true;
				if (session != null) await EnsurePrivateIndexAsync(session);
				if (session != indexedResults) return;
				RenameResultFile(Duplicates, oldPath, newName);
				try {
					if (session != null)
						await EditIndexedRowsAsync(session, moves: new Dictionary<string, string>(PathComparer.ForCurrentPlatform) { [oldPath] = newName });
				}
				finally { await Task.Run(ScanEngine.SaveDatabase); }
			}
			catch (Exception e) {
				await MessageBoxService.Show(e.Message);
			}
			finally { pendingDeletion = null; completion.TrySetResult(); IsBusy = false; if (session != null) StartIndexedPathsIfIdle(session); }
		});

		internal static void RenameResultFile(IEnumerable<DuplicateItemVM> rows, string oldPath, string newPath) {
			ScanEngine.GetFromDatabase(oldPath, out var dbEntry);
			File.Move(oldPath, newPath, overwrite: true);
			foreach (var row in rows.Where(row => PathComparer.ForCurrentPlatform.Equals(row.ItemInfo.Path, oldPath)))
				row.ItemInfo.Path = newPath;
			if (dbEntry != null)
				ScanEngine.UpdateFilePathInDatabase(newPath, dbEntry);
		}

		public ReactiveCommand<Unit, Unit> ToggleCheckboxCommand => ReactiveCommand.Create(() => {
			using var _ = BeginSelectionUndoBatch();
			foreach (var item in GetSelectedDuplicates()) {
				if (item is not DuplicateItemVM currentItem) return;
				currentItem.Checked = !currentItem.Checked;
			}
		});

		static int MapToFfmpegMajor(int avcodecMajor, int avformatMajor, int avutilMajor) {
			int[] majors = { avcodecMajor, avformatMajor, avutilMajor };
			int want = 0;
			foreach (var m in majors) {
				int v = m switch {
					62 => 8,
					61 => 7,
					60 => 6,
					59 => 5,
					_ => 0
				};
				if (v > want) want = v;
			}
			return want;
		}

		static string ArchString(Architecture a) => a switch {
			Architecture.X64 => "x64 (64-bit)",
			Architecture.X86 => "x86 (32-bit)",
			Architecture.Arm64 => "arm64 (64-bit ARM)",
			Architecture.Arm => "arm (32-bit ARM)",
			_ => a.ToString()
		};

		public static string GetRequiredFfmpegPackage(string? vdfFolderPath = null) {
			int avcodec = ffmpeg.LIBAVCODEC_VERSION_MAJOR;
			int avformat = ffmpeg.LIBAVFORMAT_VERSION_MAJOR;
			int avutil = ffmpeg.LIBAVUTIL_VERSION_MAJOR;

			int ffMajor = MapToFfmpegMajor(avcodec, avformat, avutil);

			string platform =
				OperatingSystem.IsWindows() ? "Windows" :
				OperatingSystem.IsMacOS() ? "macOS" :
				OperatingSystem.IsLinux() ? "Linux" : "Unknown";

			var osArch = RuntimeInformation.OSArchitecture;
			var procArch = RuntimeInformation.ProcessArchitecture;
			string versionPart = ffMajor == 0 ? "unknown (old headers?)" : $"{ffMajor}.x";
			string archPart = ArchString(procArch);

			var msg =
$@"FFmpeg was not found.

Which FFmpeg you need:
  • Version: FFmpeg {versionPart}
  • Architecture: {archPart}

Platform/OS:
  • {platform} · OS arch: {ArchString(osArch)} · Process arch: {ArchString(procArch)}

Notes:
  • On ARM64 systems (e.g., Windows/macOS ARM): if your app runs as x64 (emulation/Rosetta), use x64 FFmpeg.
    If it runs natively as ARM64, use ARM64 FFmpeg.";

			if (OperatingSystem.IsWindows()) {
				string target = string.IsNullOrWhiteSpace(vdfFolderPath)
					? @"<YourApp>\VDF\bin"
					: System.IO.Path.Combine(vdfFolderPath, "bin");

				msg +=
	$@"

Windows setup:
  1) Create a folder named 'bin' inside your VDF folder:
       {target}
  2) Download the FFmpeg {versionPart} shared build for {archPart}.
  3) Extract these DLLs into that 'bin' folder:
       avcodec-*.dll, avformat-*.dll, avutil-*.dll, swresample-*.dll, swscale-*.dll";
			}
			else {
				msg +=
	@"

Non-Windows setup:
  • Recommended: Check Github instructions
  • Use the shared libraries matching the required version/architecture.
  • Make sure the dynamic loader can find them (e.g., alongside your app binary,
    via rpath, or environment variables like LD_LIBRARY_PATH/DYLD_LIBRARY_PATH).
  • Typical library names:
      - Linux: libavcodec.so.*, libavformat.so.*, libavutil.so.*, libswresample.so.*, libswscale.so.*
      - macOS: libavcodec.*.dylib, libavformat.*.dylib, libavutil.*.dylib, libswresample.*.dylib, libswscale.*.dylib";
			}

			return msg;
		}

		/// <summary>
		/// Message for the specific case where 'Use native FFmpeg binding' is on and the
		/// FFmpeg/FFprobe executables were found, but the matching shared libraries were not.
		/// The native binding cannot use the executable, so "FFmpeg was not found" is wrong and
		/// confusing here — guide the user to either disable native binding or install the libs.
		/// </summary>
		public static string GetNativeLibrariesMissingMessage() {
			int ffMajor = MapToFfmpegMajor(ffmpeg.LIBAVCODEC_VERSION_MAJOR, ffmpeg.LIBAVFORMAT_VERSION_MAJOR, ffmpeg.LIBAVUTIL_VERSION_MAJOR);
			string versionPart = ffMajor == 0 ? "FFmpeg" : $"FFmpeg {ffMajor}.x";
			string archPart = ArchString(RuntimeInformation.ProcessArchitecture);

			// Library file names are platform-specific but not translatable (filenames).
			string libNames = OperatingSystem.IsWindows()
				? "avcodec-*.dll, avformat-*.dll, avutil-*.dll, swresample-*.dll, swscale-*.dll"
				: OperatingSystem.IsMacOS()
					? "libavcodec.*.dylib, libavformat.*.dylib, libavutil.*.dylib, libswresample.*.dylib, libswscale.*.dylib"
					: "libavcodec.so.*, libavformat.so.*, libavutil.so.*, libswresample.so.*, libswscale.so.*";

			return string.Format(App.Lang["Message.NativeFfmpegLibrariesMissing"], versionPart, archPart, libNames);
		}

		public ReactiveCommand<string, Unit> StartScanCommand => ReactiveCommand.CreateFromTask(async (string command) => {
			bool isIncrementalScan = command == "IncrementalScan";
			if (pendingDeletion != null) return;
			if (isIncrementalScan && indexedResults is { RefreshRequired: true } stale) {
				await QueryIndexedResultsAsync(stale, false, stale.Lifetime.Token, stale.RemovedRows);
				if (stale.RefreshRequired || stale != indexedResults) return;
			}
			if (!string.IsNullOrEmpty(SettingsFile.Instance.CustomDatabaseFolder) && !Directory.Exists(SettingsFile.Instance.CustomDatabaseFolder)) {
				await MessageBoxService.Show(App.Lang["Message.CustomDatabaseFolderMissing"]);
				return;
			}
			if (!isIncrementalScan && (indexedResults?.Index.Totals.Rows ?? Duplicates.Count) > 0) {
				if (await MessageBoxService.Show(App.Lang["Message.DiscardResultsPrompt"], MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes) {
					return;
				}
			}

			if ((SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists) ||
				(!SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.FFmpegExists) ||
				!ScanEngine.FFprobeExists) {
				await DownloadSharedFfmpegAsync();
			}
			// Native binding on, shared libraries still missing, but the ffmpeg/ffprobe
			// executables ARE present: don't claim "FFmpeg was not found" — point the user
			// at the actual distinction (native needs shared libs) and the one-click way out
			// (disable native binding to use the executable). See issue #788.
			if (SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists &&
				ScanEngine.FFmpegExists && ScanEngine.FFprobeExists) {
				await MessageBoxService.Show(GetNativeLibrariesMissingMessage());
				return;
			}
			if ((SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.NativeFFmpegExists) ||
				(!SettingsFile.Instance.UseNativeFfmpegBinding && !ScanEngine.FFmpegExists)) {
				await MessageBoxService.Show(GetRequiredFfmpegPackage(CoreUtils.CurrentFolder));
				return;
			}
			if (!ScanEngine.FFprobeExists) {
				if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
					await MessageBoxService.Show(App.Lang["Message.FFprobeMissingWithHint"]);
				}
				else {
					await MessageBoxService.Show(App.Lang["Message.FFprobeMissing"]);
				}
				return;
			}
			if (SettingsFile.Instance.UseNativeFfmpegBinding && SettingsFile.Instance.HardwareAccelerationMode == Core.FFTools.FFHardwareAccelerationMode.auto) {
				await MessageBoxService.Show(App.Lang["Message.NativeFfmpegAutoNotSupported"]);
				return;
			}
			if (SettingsFile.Instance.Includes.Count == 0) {
				await MessageBoxService.Show(App.Lang["Message.NoScanFolders"]);
				return;
			}
			if (SettingsFile.Instance.MaxDegreeOfParallelism == 0) {
				await MessageBoxService.Show(App.Lang["Message.MaxDegreeOfParallelismInvalid"]);
				return;
			}
			if (SettingsFile.Instance.FilterByFileSize && SettingsFile.Instance.MaximumFileSize <= SettingsFile.Instance.MinimumFileSize) {
				await MessageBoxService.Show(App.Lang["Message.FileSizeFilterInvalid"]);
				return;
			}
			bool isFreshScan = true;
			switch (command) {
			case "FullScan":
				isFreshScan = true;
				break;
			case "CompareOnly":
				isFreshScan = false;
				if (await MessageBoxService.Show(App.Lang["Message.RescanConfirm"], MessageBoxButtons.Yes | MessageBoxButtons.No) != MessageBoxButtons.Yes)
					return;
				break;
			case "IncrementalScan":
				isFreshScan = true;
				break;
			default:
				await MessageBoxService.Show(App.Lang["Message.CommandNotImplemented"]);
				return;
			}

			IsBusy = true;
			await StopThumbnailWorkAsync();
			if (!isIncrementalScan) await EndIndexedResultsAsync();
			else if (indexedResults is { } baseline) {
				// Keep the published pages and disk snapshot alive for the delta commit.
				baseline.PendingQuery?.Cancel();
				baseline.PathScan?.Cancel();
			}

			// Visible result rows can have an automatic AI-upscale FFmpeg job in flight.
			// Stop it before a scan configures and starts its own decoder workload; the
			// two previously overlapped and could destabilize the CUDA driver.
			ChangeIsBusyMessage();
			IsBusy = true;
			await CancelAutomaticAiUpscaleDetection();

			Scanner.LiveBlacklist = null;
			incrementalScanInProgress = isIncrementalScan;
			if (!isIncrementalScan) {
				deepReviewIndex = DeepReviewDisplayIndex.Empty;
				Duplicates.Clear();

				TempDirectory = TempExtractionManager.Register(new("VDF-"));
				Utils.ThumbCacheHelpers.SetActiveProvider(Utils.ThumbPack.Open(TempDirectory.Path));
			}

			IsScanning = true;
			if (!isIncrementalScan) {
				IsReadyToCompare = false;
				IsGathered = false;
				TotalDuplicateGroups = 0;
				TotalDuplicates = 0;
				TotalDuplicatesSize = string.Empty;
			}

			SettingsFile.SaveSettings();
			SyncCoreSettings();

			ChangeIsBusyMessage();
			IsBusy = true;

			if (isIncrementalScan) {
				Scanner.StartIncrementalSearch();
			}
			else if (isFreshScan) {
				Scanner.StartSearch();
			}
			else {
				Scanner.StartCompare();
			}
		}, CanStartScan);

		async Task StopThumbnailWorkAsync() {
			await Scanner.CancelThumbnailWorkAsync();
			ShowThumbnailRetrievalProgressBar = false;
			ThumbnailRetrievalProgressText = string.Empty;
		}

		IObservable<bool> CanStartScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsBusy, busy => !busy);
		}

		/// <summary>
		/// Copies the GUI settings into the Core engine. Must run before any engine
		/// operation that reads <see cref="ScanEngine.Settings"/> — not just scans:
		/// explicit thumbnail loading after a backup restore otherwise runs with Core
		/// defaults (e.g. ThumbnailMaxWidth 100 instead of the configured value),
		/// producing pixelated thumbnails (issue #778).
		/// </summary>
		void SyncCoreSettings() {
			Scanner.Settings.IncludeSubDirectories = SettingsFile.Instance.IncludeSubDirectories;
			Scanner.Settings.IncludeImages = SettingsFile.Instance.IncludeImages;
			Scanner.Settings.ExcludeGeneratedFrames = SettingsFile.Instance.ExcludeGeneratedFrames;
			Scanner.Settings.GeneratePreviewThumbnails = SettingsFile.Instance.GeneratePreviewThumbnails;
			Scanner.Settings.IgnoreReadOnlyFolders = SettingsFile.Instance.IgnoreReadOnlyFolders;
			Scanner.Settings.IgnoreReparsePoints = SettingsFile.Instance.IgnoreReparsePoints;
			Scanner.Settings.ExcludeHardLinks = SettingsFile.Instance.ExcludeHardLinks;
			Scanner.Settings.HardwareAccelerationMode = SettingsFile.Instance.HardwareAccelerationMode;
			Scanner.Settings.Percent = SettingsFile.Instance.Percent;
			Scanner.Settings.PercentDurationDifference = SettingsFile.Instance.PercentDurationDifference;
			Scanner.Settings.DurationDifferenceMinSeconds = SettingsFile.Instance.DurationDifferenceMinSeconds;
			Scanner.Settings.DurationDifferenceMaxSeconds = SettingsFile.Instance.DurationDifferenceMaxSeconds;
			Scanner.Settings.MaxSamplingDurationSeconds = SettingsFile.Instance.MaxSamplingDurationSeconds;
			Scanner.Settings.MaxDegreeOfParallelism = SettingsFile.Instance.MaxDegreeOfParallelism;
			Scanner.Settings.ThumbnailCount = SettingsFile.Instance.Thumbnails;
			Scanner.Settings.ThumbnailMaxWidth = SettingsFile.Instance.ThumbnailMaxWidth;
			Scanner.Settings.ExtendedFFToolsLogging = SettingsFile.Instance.ExtendedFFToolsLogging;
			Scanner.Settings.LogExcludedFiles = SettingsFile.Instance.LogExcludedFiles;
			Scanner.Settings.AlwaysRetryFailedSampling = SettingsFile.Instance.AlwaysRetryFailedSampling;
			Scanner.Settings.CustomFFArguments = SettingsFile.Instance.CustomFFArguments;
			Scanner.Settings.UseNativeFfmpegBinding = SettingsFile.Instance.UseNativeFfmpegBinding;
			Scanner.Settings.IgnoreBlackPixels = SettingsFile.Instance.IgnoreBlackPixels;
			Scanner.Settings.IgnoreWhitePixels = SettingsFile.Instance.IgnoreWhitePixels;
			Scanner.Settings.CompareHorizontallyFlipped = SettingsFile.Instance.CompareHorizontallyFlipped;
			Scanner.Settings.CustomDatabaseFolder = SettingsFile.Instance.CustomDatabaseFolder;
			Scanner.Settings.DatabaseCheckpointIntervalMinutes = SettingsFile.Instance.DatabaseCheckpointIntervalMinutes;
			SettingsFile.Instance.LanguageCode = App.Lang.CurrentLanguage;
			Scanner.Settings.LanguageCode = SettingsFile.Instance.LanguageCode;
			Scanner.Settings.IncludeNonExistingFiles = SettingsFile.Instance.IncludeNonExistingFiles;
			Scanner.Settings.FilterByFilePathContains = SettingsFile.Instance.FilterByFilePathContains;
			Scanner.Settings.FilePathContainsTexts = SettingsFile.Instance.FilePathContainsTexts.ToList();
			Scanner.Settings.FilterByFilePathNotContains = SettingsFile.Instance.FilterByFilePathNotContains;
			Scanner.Settings.ScanAgainstEntireDatabase = SettingsFile.Instance.ScanAgainstEntireDatabase;
			Scanner.Settings.FolderMatchMode = SettingsFile.Instance.FolderMatchMode;
			Scanner.Settings.SameFolderDepth = SettingsFile.Instance.SameFolderDepth;
			Scanner.Settings.UsePHashing = SettingsFile.Instance.UsePHash;
			Scanner.Settings.UseExifCreationDate = SettingsFile.Instance.UseExifCreationDate;
			Scanner.Settings.FilePathNotContainsTexts = SettingsFile.Instance.FilePathNotContainsTexts.ToList();
			Scanner.Settings.FilterByFileSize = SettingsFile.Instance.FilterByFileSize;
			Scanner.Settings.MaximumFileSize = SettingsFile.Instance.MaximumFileSize;
			Scanner.Settings.MinimumFileSize = SettingsFile.Instance.MinimumFileSize;
			Scanner.Settings.EnablePartialClipDetection = SettingsFile.Instance.EnablePartialClipDetection;
			Scanner.Settings.PartialClipMinRatio = SettingsFile.Instance.PartialClipMinRatioPercent / 100.0;
			Scanner.Settings.PartialClipSimilarityThreshold = SettingsFile.Instance.PartialClipSimilarityThresholdPercent / 100.0;
			Scanner.Settings.PartialClipRequireVisualMatch = SettingsFile.Instance.PartialClipRequireVisualMatch;
			Scanner.Settings.PartialClipVisualThreshold = SettingsFile.Instance.PartialClipVisualThresholdPercent / 100.0;
			Scanner.Settings.IncludeList.Clear();
			foreach (var s in SettingsFile.Instance.Includes)
				Scanner.Settings.IncludeList.Add(s);
			Scanner.Settings.BlackList.Clear();
			foreach (var s in SettingsFile.Instance.Blacklists)
				Scanner.Settings.BlackList.Add(s);

			// Apply the FFmpeg engine statics as well — PrepareSearch does this at scan
			// start, but thumbnail-only flows never reach PrepareSearch.
			VDF.Core.FFTools.FfmpegEngine.HardwareAccelerationMode = Scanner.Settings.HardwareAccelerationMode;
			VDF.Core.FFTools.FfmpegEngine.CustomFFArguments = Scanner.Settings.CustomFFArguments;
			VDF.Core.FFTools.FfmpegEngine.UseNativeBinding = Scanner.Settings.UseNativeFfmpegBinding;
		}

		public ReactiveCommand<Unit, Unit> PauseScanCommand => ReactiveCommand.Create(() => {
			Scanner.Pause();
			IsPaused = true;
		}, CanPauseScan);

		IObservable<bool> CanPauseScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsScanning, x => x.IsPaused, x => x.IsDeepReviewInProgress,
				(scanning, paused, reviewing) => scanning && !paused && !reviewing);
		}

		public ReactiveCommand<Unit, Unit> ResumeScanCommand => ReactiveCommand.Create(() => {
			IsPaused = false;
			Scanner.Resume();
		}, CanResumeScan);

		IObservable<bool> CanResumeScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsScanning, x => x.IsPaused, x => x.IsDeepReviewInProgress,
				(scanning, paused, reviewing) => scanning && paused && !reviewing);
		}

		public ReactiveCommand<Unit, Unit> StopScanCommand => ReactiveCommand.Create(() => {
			IsPaused = false;
			IsBusy = true;
			IsBusyOverlayText = IsDeepReviewInProgress ? "正在停止自动精修..." : "Stopping all scan threads...";
			Scanner.Stop();
			if (IsDeepReviewInProgress)
				_ = CancelIncrementalDeepReviewAsync();
		}, CanStopScan);

		IObservable<bool> CanStopScan {
			[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = WhenAnyValueTrimJustification)]
			get => this.WhenAnyValue(x => x.IsScanning, x => x.IsDeepReviewInProgress,
				(scanning, reviewing) => scanning || reviewing);
		}

		public ReactiveCommand<Unit, Unit> MarkGroupAsNotAMatchCommand => ReactiveCommand.CreateFromTask(async () => {
			if (pendingDeletion != null || indexedResults?.RefreshRequired == true) return;
			var origin = indexedResults;
			try {
				var selected = GetSelectedDuplicates();
				if (selected.Count != 2 || selected[0].ItemInfo.GroupId != selected[1].ItemInfo.GroupId) {
					await MessageBoxService.Show(App.Lang["Message.SelectExactlyTwoNotMatch"]);
					return;
				}
				var pair = new PathPair(selected[0].ItemInfo.Path, selected[1].ItemInfo.Path);
				if (!PairBlacklist.Add(pair)) return;
				try {
					await PairBlacklistStore.SaveAsync(BlacklistedPairsFile, PairBlacklist);
				}
				catch (Exception e) {
					PairBlacklist.Remove(pair);
					await MessageBoxService.Show(e.Message);
					return;
				}
				if (origin != indexedResults) return;
				if (origin is { } session) {
					IsBusy = true;
					try {
						var gid = selected[0].ItemInfo.GroupId;
						var rows = Duplicates.Where(row => row.ItemInfo.GroupId == gid).OrderBy(row => row.IndexedResultId).ToList();
						if (rows.Count < 2 || selected.Any(row => !activeDuplicateItems.Contains(row)))
							throw new InvalidOperationException("The selection changed. Reopen the results to apply the saved exclusion.");
						var replacements = ReclusterImportedItems(rows, PairBlacklist, force: true);
						ApplyDeepReviewSummaries(replacements, deepReviewIndex);
						await EditIndexedRowsAsync(session, replaceGroup: gid, replacement: replacements);
					}
					finally { IsBusy = false; }
				}
				else {
					ReclusterVisibleGroup(selected[0].ItemInfo.GroupId);
					DropSingletonGroups();
					RefreshGroupStats();
					view?.Refresh();
				}

				// Mirror the deletion path: keep backup.scanresults in sync so the mark
				// survives a crash before the user gets to a clean exit.
				if (SettingsFile.Instance.BackupAfterListChanged)
					await ExportScanResults(BackupScanResultsFile);
			}
			catch (Exception ex) {
				Logger.Instance.Info($"MarkPairAsNotAMatch failed: {ex}");
				await MessageBoxService.Show(ex.Message);
			}
		});

		private HashSet<Guid> ComputeBlacklistedGroupIds(IEnumerable<(Guid GroupId, string Path)> items) =>
			GroupBlacklistFilter.ComputeBlacklistedGroupIds(items, GroupBlacklist);

		public ReactiveCommand<Unit, Unit> OpenBlacklistManagerCommand => ReactiveCommand.Create(() => {
			var vm = new BlacklistManagerVM(PairBlacklist,
				() => PairBlacklistStore.SaveAsync(BlacklistedPairsFile, PairBlacklist));
			new BlacklistManagerView(vm).Show();
		});

		internal static List<DuplicateItemVM> ReclusterImportedItems(List<DuplicateItemVM> items, HashSet<PathPair> pairBlacklist, bool force = false) {
			if (!force && pairBlacklist.Count == 0 &&
				!items.Any(item => RetentionVariantPairFilter.IsMarkedVariantPath(item.ItemInfo.Path))) return items;
			var retained = new List<DuplicateItemVM>(items.Count);
			foreach (var group in items.GroupBy(item => item.ItemInfo.GroupId)) {
				var members = group.ToList();
				var paths = members.Select(item => item.ItemInfo.Path).ToList();
				var components = PairBlacklistFilter.EnumerateCompatibleGroups(paths, pairBlacklist);
				foreach (var component in components.Where(component => component.Count >= 2)) {
					bool unchanged = component.Count == members.Count;
					Guid groupId = unchanged ? group.Key : Guid.NewGuid();
					foreach (int index in component) {
						if (unchanged) {
							retained.Add(members[index]);
							continue;
						}
						retained.Add(new DuplicateItemVM(members[index].ItemInfo.CloneForGroup(groupId)) {
							IndexedResultId = members[index].IndexedResultId,
							IncrementalThumbnailSuffix = members[index].IncrementalThumbnailSuffix,
							ThumbnailKey = members[index].ThumbnailKey,
							Checked = members[index].Checked
						});
					}
				}
			}
			return retained;
		}

		void ReclusterVisibleGroup(Guid groupId) {
			var members = Duplicates.Where(item => item.ItemInfo.GroupId == groupId).ToList();
			if (members.Count < 2) return;
			var paths = members.Select(item => item.ItemInfo.Path).ToList();
			var components = PairBlacklistFilter.EnumerateCompatibleGroups(paths, PairBlacklist);
			foreach (var member in members)
				Duplicates.Remove(member);
			var reclustered = new List<DuplicateItemVM>();
			foreach (var component in components.Where(component => component.Count >= 2)) {
				Guid newGroupId = Guid.NewGuid();
				foreach (int index in component) {
					var item = new DuplicateItemVM(members[index].ItemInfo.CloneForGroup(newGroupId)) {
						IncrementalThumbnailSuffix = members[index].IncrementalThumbnailSuffix,
						ThumbnailKey = members[index].ThumbnailKey,
						Checked = members[index].Checked
					};
					reclustered.Add(item);
					Duplicates.Add(item);
				}
			}
			ApplyDeepReviewSummaries(reclustered, deepReviewIndex);
		}

		public ReactiveCommand<Unit, Unit> ShowGroupInThumbnailComparerCommand => ReactiveCommand.Create(() => {
			if (GetSelectedDuplicateItem() is not DuplicateItemVM data) return;
			List<LargeThumbnailDuplicateItem> items = new();
			Guid? groupId = null;

			if (GetSelectedDuplicates().Count == 1) {
				foreach (DuplicateItemVM duplicateItem in Duplicates.Where(d => d.ItemInfo.GroupId == data.ItemInfo.GroupId))
					items.Add(new LargeThumbnailDuplicateItem(duplicateItem));
				groupId = data.ItemInfo.GroupId;
			}
			else {
				foreach (DuplicateItemVM duplicateItem in GetSelectedDuplicates())
					items.Add(new LargeThumbnailDuplicateItem(duplicateItem));
			}

			ThumbnailComparer thumbnailComparer = new(items, groupId, NavigateGroupForComparer);
			thumbnailComparer.Show();
		});

		public void CompareGroup(Guid groupId) {
			var items = Duplicates
				.Where(d => d.ItemInfo.GroupId == groupId)
				.Select(d => new LargeThumbnailDuplicateItem(d))
				.ToList();
			if (items.Count == 0) return;
			new ThumbnailComparer(items, groupId, NavigateGroupForComparer).Show();
		}

		public void KeepBestInGroup(Guid groupId) {
			var groupItems = GetDuplicateRowsByGroup(groupId).ToList();
			if (groupItems.Count < 2) return;

			var keep = VDF.Core.Utils.QualityRanker.PickKeeper(
				groupItems,
				ResolveCriteria(QualityCriteriaOrder),
				d => d.ItemInfo.IsImage);

			using var _ = BeginSelectionUndoBatch();
			keep.Checked = false;
			foreach (var item in groupItems)
				if (item.ItemInfo.Path != keep.ItemInfo.Path)
					item.Checked = true;
		}

		public void ToggleGroupSelection(Guid groupId) {
			var groupItems = GetDuplicateRowsByGroup(groupId);
			if (groupItems.Count == 0) return;

			bool shouldCheck = groupItems.Any(item => !item.Checked);
			using var _ = BeginSelectionUndoBatch();
			foreach (var item in groupItems)
				item.Checked = shouldCheck;
		}

	public ReactiveCommand<Unit, Unit> LoadThumbnailsForCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
		if (indexedResults is { } session) {
			SyncCoreSettings();
			await LoadIndexedCheckedThumbnailsAsync(session);
			return;
		}
		var items = Duplicates.Where(d => d.Checked).Select(vm => vm.ItemInfo).ToList();
		if (items.Count == 0) return;
		SyncCoreSettings();
		await Scanner.RetrieveThumbnailsForItems(items);
	});

	public ReactiveCommand<Unit, Unit> LoadThumbnailsForGroupCommand => ReactiveCommand.CreateFromTask(async () => {
		if (GetSelectedDuplicateItem() is not DuplicateItemVM currentItem) return;
		var items = Duplicates.Where(d => d.ItemInfo.GroupId == currentItem.ItemInfo.GroupId).ToArray();
		var indexed = indexedResults;
		var previews = indexed != null
			? items.Select(row => (Missing: IsThumbnailMissing(row), Key: row.ThumbnailKey, Width: row.ItemInfo.ThumbnailWidth)).ToArray()
			: [];
		SyncCoreSettings();
		await Scanner.RetrieveThumbnailsForItems(items.Select(d => d.ItemInfo));
		if (indexed != null && ReferenceEquals(indexed, indexedResults))
			for (int i = 0; i < items.Length; i++)
				if (previews[i].Missing || previews[i].Key != items[i].ThumbnailKey ||
					previews[i].Width != items[i].ItemInfo.ThumbnailWidth)
					RememberIndexedThumbnail(indexed, items[i]);
	});

		List<DuplicateItemVM> CheckedItemsToDelete => ScopedDuplicates().Where(d => d.Checked && d.IsVisibleInFilter).ToList();

		static void LogDeletion(string message, Action<string>? log = null) {
			// A full or locked log must not abort a partially completed batch,
			// prevent saving the successful subset or swallow a database warning.
			try { (log ?? Logger.Instance.Info)(message); }
			catch (Exception) { }
		}

		internal static async Task SaveAfterDeletionAsync(Action save, Func<string, Task> notify, Action<string>? log = null) {
			try { await Task.Run(save); }
			catch (Exception ex) {
				LogDeletion($"Database save after deletion failed: {ex}", log);
				await notify(ex.Message);
			}
		}

		TaskCompletionSource? pendingDeletion;
		async Task DeleteInternal(bool fromDisk,
									List<DuplicateItemVM>? toDelete = null,
									bool blackList = false,
									bool createSymbolLinksInstead = false,
									bool permanently = false,
									bool createHardLinksInstead = false) {
			if ((indexedResults == null && Duplicates.Count == 0) || pendingDeletion != null) return;
			var session = indexedResults;
			toDelete ??= await ReadCheckedItemsAsync(forDeletion: true);
			if (toDelete.Count == 0 || session != indexedResults || session?.RefreshRequired == true) return;
			if (!await EnsureConfiguredDatabase()) return;
			// Compatible pair groups may overlap, so the same physical file can have
			// more than one result row. Perform destructive/database work once per path.
			toDelete = toDelete
				.GroupBy(item => item.ItemInfo.Path, PathComparer.ForCurrentPlatform)
				.Select(group => group.First())
				.ToList();
			if (toDelete.Count == 0) return;
			bool createLinks = createSymbolLinksInstead || createHardLinksInstead;
			var pathsToDelete = new HashSet<string>(
				toDelete.Select(item => item.ItemInfo.Path), PathComparer.ForCurrentPlatform);

			long totalSizeToDelete = 0;
			foreach (var item in toDelete)
				totalSizeToDelete += CheckedSizeOf(item);

			string confirmMessage = createLinks
					? App.Lang["Message.ReplaceWithLinksConfirm"]
					: fromDisk
					? (!permanently ? App.Lang["Message.DeleteToTrashConfirm"] : App.Lang["Message.DeletePermanentlyConfirm"])
					: (blackList ? App.Lang["Message.DeleteFromListBlacklistConfirm"] : App.Lang["Message.DeleteFromListConfirm"]);
			confirmMessage += Environment.NewLine + Environment.NewLine +
				string.Format(App.Lang["Message.DeleteConfirmStats"], toDelete.Count, totalSizeToDelete.BytesToString());

			MessageBoxButtons? dlgResult = await MessageBoxService.Show(confirmMessage,
				MessageBoxButtons.Yes | MessageBoxButtons.No);
			if (dlgResult != MessageBoxButtons.Yes || pendingDeletion != null || session != indexedResults || session?.RefreshRequired == true) return;

			var snapshot = Duplicates.ToArray();
			var actuallyDeleted = new HashSet<DuplicateItemVM>(toDelete.Count, ReferenceEqualityComparer<DuplicateItemVM>.Instance);
			long freedBytes = 0;
			int total = toDelete.Count;
			IsBusy = true;
			IsBusyOverlayText = string.Format(App.Lang["Busy.Deleting"], 0, total);

			var completion = pendingDeletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
			try {
				// Automatic AI-upscale analysis may have FFmpeg reading a selected file.
				// Cancel it first so Windows can move/delete the file immediately.
				await CancelAutomaticAiUpscaleDetection();
				if (session != null && createLinks) {
					var ids = toDelete.Select(row => row.ItemInfo.GroupId).ToHashSet();
					snapshot = await RunIndexedBulkAsync(session, () => session.Index.ReadKeepers(ids, pathsToDelete, session.Lifetime.Token));
				}
				// File I/O and database updates run off the UI thread; thousands of
				// deletions previously froze the window for their full duration.
				await Task.Run(() => {
					var keepByGroup = createLinks ? snapshot.GroupBy(d => d.ItemInfo.GroupId)
						.ToDictionary(g => g.Key, g => g.FirstOrDefault(x => !pathsToDelete.Contains(x.ItemInfo.Path))) : null;
					var progressTimer = Stopwatch.StartNew();
					int done = 0;
					void ReportProgress() {
						if (progressTimer.ElapsedMilliseconds < 300) return;
						progressTimer.Restart();
						int current = done;
						Dispatcher.UIThread.Post(() =>
							IsBusyOverlayText = string.Format(App.Lang["Busy.Deleting"], current, total));
					}

					// Windows recycle-bin deletes go through a single batched shell
					// operation — one SHFileOperation per file pays the full shell
					// round-trip each time and is dramatically slower for big batches.
					// Per-file success is determined afterwards by re-checking existence.
					bool batchedRecycle = fromDisk && !permanently && !createLinks && CoreUtils.IsWindows;
					var batchRecycled = new HashSet<DuplicateItemVM>(ReferenceEqualityComparer<DuplicateItemVM>.Instance);
					if (batchedRecycle) {
						var existing = toDelete.Where(d => File.Exists(d.ItemInfo.Path)).ToList();
						if (existing.Count > 0) {
							var fs = new FileUtils.SHFILEOPSTRUCT {
								wFunc = FileUtils.FileOperationType.FO_DELETE,
								pFrom = string.Join('\0', existing.Select(d => d.ItemInfo.Path)) + "\0\0",
								fFlags = FileUtils.FileOperationFlags.FOF_ALLOWUNDO |
										 FileUtils.FileOperationFlags.FOF_NOCONFIRMATION |
										 FileUtils.FileOperationFlags.FOF_NOERRORUI |
										 FileUtils.FileOperationFlags.FOF_SILENT
							};
							int result = FileUtils.SHFileOperation(ref fs);
							if (result != 0)
							LogDeletion($"SHFileOperation returned {result:X} for a batch of {existing.Count} file(s); checking which files were actually recycled.");
							foreach (var d in existing)
								batchRecycled.Add(d);
						}
					}

					var listings = new Dictionary<string, HashSet<string>>(PathComparer.ForCurrentPlatform);
					foreach (var dub in toDelete) {
						try {
							// Path-only entry for the database lookup; FileEntry(string)
							// stats the file and throws once it's gone.
							var fe = new FileEntry { Path = dub.ItemInfo.Path };
							bool exists = fromDisk || createLinks
								? FileAvailability.Probe(dub.ItemInfo.Path, listings) ?? throw new IOException($"Cannot confirm file availability: {dub.ItemInfo.Path}")
								: false;

							if (createLinks) {
								if (!exists) {
								LogDeletion($"'{dub.ItemInfo.Path}' no longer exists on disk; removing entry only.");
								}
								else {
									var keeper = keepByGroup!.TryGetValue(dub.ItemInfo.GroupId, out var k) ? k : null;
									if (keeper == null)
										throw new Exception($"Cannot create a link for '{dub.ItemInfo.Path}' because all items in this group are selected");
									if (!File.Exists(keeper.ItemInfo.Path))
										throw new Exception($"Cannot create a link for '{dub.ItemInfo.Path}' because the file to keep ('{keeper.ItemInfo.Path}') does not exist");
									HardLinkUtils.ReplaceWithLink(dub.ItemInfo.Path, keeper.ItemInfo.Path, createHardLinksInstead);
									freedBytes += CheckedSizeOf(dub);
								}
							}
							else if (fromDisk) {
								if (!exists) {
									if (batchRecycled.Contains(dub)) {
										freedBytes += CheckedSizeOf(dub);
									}
									else {
										// File was already gone — treat as successfully deleted
										// so the entry is still removed from the list and database.
									LogDeletion($"'{dub.ItemInfo.Path}' no longer exists on disk; removing entry only.");
									}
								}
								else if (batchedRecycle) {
									// Batch ran but this file is still there.
									throw new Exception("the shell did not move the file to the recycle bin");
								}
								else if (!permanently) {
									if (!FileUtils.MoveToTrash(dub.ItemInfo.Path))
										throw new IOException("Could not move the file to trash. The original was retained; use permanent deletion explicitly if intended.");
									freedBytes += CheckedSizeOf(dub);
								}
								else {
									File.Delete(dub.ItemInfo.Path);
									freedBytes += CheckedSizeOf(dub);
								}
							}

							if (blackList)
								ScanEngine.BlackListFileEntry(dub.ItemInfo.Path);
							else
								ScanEngine.RemoveFromDatabase(fe);

							actuallyDeleted.Add(dub);
						}
						catch (Exception ex) {
						LogDeletion($"Failed to delete '{dub.ItemInfo.Path}': {ex.Message}\n{ex.StackTrace}");
						}
						finally {
							done++;
							ReportProgress();
						}
					}
				});
				if (freedBytes > 0) TotalSizeRemovedInternal += freedBytes;
				int failedCount = toDelete.Count - actuallyDeleted.Count;
				if (failedCount > 0)
					await MessageBoxService.Show(string.Format(App.Lang["Message.DeleteCompletedWithFailures"],
						actuallyDeleted.Count, toDelete.Count, failedCount));
				if (actuallyDeleted.Count == 0) return;

				// Persist the processed subset even if a later view refresh fails.
				await SaveAfterDeletionAsync(ScanEngine.SaveDatabase, message => MessageBoxService.Show(message));
				var deletedPaths = actuallyDeleted.Select(item => item.ItemInfo.Path).ToHashSet(PathComparer.ForCurrentPlatform);
				pathsToDelete.ExceptWith(deletedPaths);
				var excludeHardLinks = SettingsFile.Instance.ExcludeHardLinks;
				if (session != null) {
					await RemoveDeletedIndexedPathsAsync(session, deletedPaths, pathsToDelete, excludeHardLinks);
					if (SettingsFile.Instance.BackupAfterListChanged)
						await ExportScanResults(BackupScanResultsFile);
					return;
				}
				// Rebuild once, preserving overlapping rows for every failed path.
				// A concurrent list/filter change invalidates only this projection.
				while (true) {
					snapshot = Duplicates.ToArray();
					int version = duplicatesCollectionVersion, checkedVersion = checkedStateVersion;
					var config = CaptureViewConfiguration() with { GroupsWithCheckedItems = false };
					var prepared = await Task.Run(() => {
						var rows = RemainingAfterDeletion(snapshot, deletedPaths, pathsToDelete, excludeHardLinks);
						var retained = new HashSet<DuplicateItemVM>(rows, ReferenceEqualityComparer.Instance);
						return BuildPreparedDuplicatesView(rows, config, version, checkedVersion, retained);
					});
					if (version != duplicatesCollectionVersion || checkedVersion != checkedStateVersion ||
						config != (CaptureViewConfiguration() with { GroupsWithCheckedItems = false })) continue;
					if (_FilterGroupsWithCheckedItems) {
						_FilterGroupsWithCheckedItems = false;
						this.RaisePropertyChanged(nameof(FilterGroupsWithCheckedItems));
					}
					var undo = selectionUndoStack.ToArray();
					var freed = TotalSizeRemovedInternal;
					if (!TryApplyPreparedDuplicatesView(prepared, GetDataGrid, replaceDuplicates: true)) continue;
					TotalSizeRemovedInternal = freed;
					foreach (var saved in undo) {
						var step = saved.Read();
						step.RemoveAll(change => change.Item == null || !prepared.Members.Contains(change.Item));
						if (step.Count != 0) selectionUndoStack.Add(new UndoStep(step));
					}
					break;
				}
				if (SettingsFile.Instance.BackupAfterListChanged)
					await ExportScanResults(BackupScanResultsFile);
			}
			catch (Exception ex) {
				LogDeletion($"Delete operation failed: {ex}");
				await MessageBoxService.Show(ex.Message);
			}
			finally {
				pendingDeletion = null;
				completion.TrySetResult();
				IsBusy = false;
				if (session != null) StartIndexedPathsIfIdle(session);
			}
		}

		private void DropSingletonGroups() {
			var singletonGroups = Duplicates
				.GroupBy(d => d.ItemInfo.GroupId)
				.Where(g => g.Count() <= 1)
				.Select(g => g.Key)
				.ToHashSet();

			if (singletonGroups.Count == 0) return;

			for (int i = Duplicates.Count - 1; i >= 0; i--)
				if (singletonGroups.Contains(Duplicates[i].ItemInfo.GroupId))
					Duplicates.RemoveAt(i);
		}

		internal static List<DuplicateItemVM> RemainingAfterDeletion(IEnumerable<DuplicateItemVM> snapshot,
			IReadOnlySet<string> deleted, IReadOnlySet<string> failed, bool excludeHardLinks) {
			var rows = new List<DuplicateItemVM>();
			var counts = new Dictionary<Guid, int>();
			var bySize = new Dictionary<(Guid, long), List<string>>();
			foreach (var row in snapshot) {
				var info = row.ItemInfo;
				if (deleted.Contains(info.Path)) continue;
				if (excludeHardLinks) {
					var key = (info.GroupId, info.SizeLong);
					if (!bySize.TryGetValue(key, out var kept)) bySize[key] = kept = new();
					if (!failed.Contains(info.Path) && kept.Any(other => HardLinkUtils.AreSameFile(info.Path, other))) continue;
					kept.Add(info.Path);
				}
				rows.Add(row);
				counts[info.GroupId] = counts.GetValueOrDefault(info.GroupId) + 1;
			}
			rows.RemoveAll(row => counts[row.ItemInfo.GroupId] < 2 && !failed.Contains(row.ItemInfo.Path));
			return rows;
		}

		public ReactiveCommand<Unit, Unit> ExpandAllGroupsCommand => ReactiveCommand.Create(() => {
			if (indexedResults is { } session) {
				session.CollapseGroups = false;
				session.GroupExpansion.Clear();
			}
			if (view == null) return;
			foreach (var group in view.Groups ?? Enumerable.Empty<object>())
				if (group is DataGridCollectionViewGroup g)
					GetDataGrid.ExpandRowGroup(g, true);
		});

		public ReactiveCommand<Unit, Unit> CollapseAllGroupsCommand => ReactiveCommand.Create(() => {
			if (indexedResults is { } session) {
				session.CollapseGroups = true;
				session.GroupExpansion.Clear();
			}
			if (view == null) return;
			foreach (var group in view.Groups ?? Enumerable.Empty<object>())
				if (group is DataGridCollectionViewGroup g)
					GetDataGrid.CollapseRowGroup(g, true);
		});

		public ReactiveCommand<Unit, Unit> NavigateNextGroupCommand => ReactiveCommand.CreateFromTask(async () => {
			await NavigateGroupAsync(forward: true);
		});

		// Keyboard triage (Alt+K): keep the highlighted item — check everything
		// else in its group — then advance to the next group.
		public ReactiveCommand<Unit, Unit> KeepHighlightedAndAdvanceCommand => ReactiveCommand.CreateFromTask(async () => {
			if (GetSelectedDuplicateItem() is DuplicateItemVM keeper) {
				using var _ = BeginSelectionUndoBatch();
				keeper.Checked = false;
				foreach (var item in Duplicates)
					if (item.ItemInfo.GroupId == keeper.ItemInfo.GroupId && !ReferenceEquals(item, keeper))
						item.Checked = true;
			}
			await NavigateGroupAsync(forward: true);
		});

		public ReactiveCommand<Unit, Unit> NavigatePreviousGroupCommand => ReactiveCommand.CreateFromTask(async () => {
			await NavigateGroupAsync(forward: false);
		});

		async Task<Guid?> NavigateGroupAsync(bool forward, Guid? fromGroupId = null) {
			if (view?.Groups == null) return null;
			var groups = view.Groups.OfType<DataGridCollectionViewGroup>().ToList();
			if (groups.Count == 0) return null;

			var dataGrid = GetDataGrid;
			Guid? referenceGroupId = fromGroupId
				?? (dataGrid.SelectedItem as DuplicateItemVM)?.ItemInfo.GroupId;
			int currentGroupIndex = -1;

			if (referenceGroupId.HasValue) {
				for (int i = 0; i < groups.Count; i++) {
					if (groups[i].Items.OfType<DuplicateItemVM>()
						.Any(item => item.ItemInfo.GroupId == referenceGroupId.Value)) {
						currentGroupIndex = i;
						break;
					}
				}
			}

			int targetIndex = currentGroupIndex + (forward ? 1 : -1);
			if (targetIndex < 0 || targetIndex >= groups.Count || currentGroupIndex < 0 && forward) {
				if (indexedResults is { } session && session.Window.Count != 0 && !session.LoadingQuery) {
					long targetPage = currentGroupIndex < 0
						? (forward ? 0 : session.PageCount - 1)
						: (forward ? session.Window.Keys.Last() + 1 : session.Window.Keys.First() - 1);
					if (targetPage < 0) targetPage = session.PageCount - 1;
					if (targetPage >= session.PageCount) targetPage = 0;
					if (!session.Window.ContainsKey(targetPage)) {
						if (!await ShowIndexedNavigationPageAsync(session, targetPage) || view?.Groups == null) return null;
						groups = view.Groups.OfType<DataGridCollectionViewGroup>().ToList();
						if (groups.Count == 0) return null;
					}
				}
				targetIndex = forward ? 0 : groups.Count - 1;
			}

			var targetGroup = groups[targetIndex];
			dataGrid.ExpandRowGroup(targetGroup, true);
			var firstItem = targetGroup.Items.OfType<DuplicateItemVM>().FirstOrDefault();
			if (firstItem != null) {
				dataGrid.SelectedItem = firstItem;
				dataGrid.ScrollIntoView(firstItem, null);
				return firstItem.ItemInfo.GroupId;
			}
			return null;
		}

		// Used by ThumbnailComparer to walk to the sibling group without closing the dialog.
		// Also moves the main grid's selection so state stays consistent when the dialog closes.
		internal async Task<(Guid GroupId, List<LargeThumbnailDuplicateItem> Items)?> NavigateGroupForComparer(Guid currentGroupId, bool forward) {
			var newGroupId = await NavigateGroupAsync(forward, currentGroupId);
			if (newGroupId is null) return null;
			var items = Duplicates
				.Where(d => d.ItemInfo.GroupId == newGroupId.Value)
				.Select(d => new LargeThumbnailDuplicateItem(d))
				.ToList();
			if (items.Count == 0) return null;
			return (newGroupId.Value, items);
		}

		public ReactiveCommand<Unit, Unit> CopyPathsToClipboardCommand => ReactiveCommand.CreateFromTask(async () => {
			StringBuilder sb = new();
			foreach (var item in GetSelectedDuplicates()) {
				if (item is not DuplicateItemVM currentItem) return;
				sb.AppendLine($"\"{currentItem.ItemInfo.Path}\"");
			}
			if (ApplicationHelpers.MainWindow.Clipboard is { } clipboard)
				await clipboard.SetTextAsync(sb.ToString().TrimEnd(new char[2] { '\r', '\n' }));
		});

		public ReactiveCommand<Unit, Unit> CopyFilenamesToClipboardCommand => ReactiveCommand.CreateFromTask(async () => {
			StringBuilder sb = new();
			foreach (var item in GetSelectedDuplicates()) {
				if (item is not DuplicateItemVM currentItem) return;
				sb.AppendLine(Path.GetFileName(currentItem.ItemInfo.Path));
			}
			if (ApplicationHelpers.MainWindow.Clipboard is { } clipboard)
				await clipboard.SetTextAsync(sb.ToString().TrimEnd(new char[2] { '\r', '\n' }));
		});

		public ReactiveCommand<Unit, Unit> RelocateDatabaseFilesCommand => ReactiveCommand.CreateFromTask(async () => {
			if (!await EnsureConfiguredDatabase()) return;
			var dlg = new RelocateFilesDialog();
			await dlg.ShowDialog(ApplicationHelpers.MainWindow);
		});
	}
}
