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

using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ReactiveUI;
using VDF.Core.FFTools;
using VDF.GUI.Data;
using VDF.GUI.Utils;

namespace VDF.GUI.ViewModels {
	public enum CompareMode { Single, Swipe, SideBySide, Stacked }
	public sealed class ThumbnailComparerVM : ReactiveObject, IDisposable {
		public ObservableCollection<LargeThumbnailDuplicateItem> Items { get; }

		private LargeThumbnailDuplicateItem? _selectedItemA;
		public LargeThumbnailDuplicateItem? SelectedItemA {
			get => _selectedItemA;
			set {
				if (_selectedItemA == value) return;
				if (_selectedItemA != null) _selectedItemA.IsSourceA = false;
				this.RaiseAndSetIfChanged(ref _selectedItemA, value);
				if (_selectedItemA != null) _selectedItemA.IsSourceA = true;
				OnSelectionChanged();
			}
		}

		private LargeThumbnailDuplicateItem? _selectedItemB;
		public LargeThumbnailDuplicateItem? SelectedItemB {
			get => _selectedItemB;
			set {
				if (_selectedItemB == value) return;
				if (_selectedItemB != null) _selectedItemB.IsSourceB = false;
				this.RaiseAndSetIfChanged(ref _selectedItemB, value);
				if (_selectedItemB != null) _selectedItemB.IsSourceB = true;
				OnSelectionChanged();
			}
		}

		private Bitmap? _imageA;
		public Bitmap? ImageA { get => _imageA; set => this.RaiseAndSetIfChanged(ref _imageA, value); }

		private Bitmap? _imageB;
		public Bitmap? ImageB { get => _imageB; set => this.RaiseAndSetIfChanged(ref _imageB, value); }
		public Bitmap? ImageSingle => ImageA ?? ImageB;

		public ReadOnlyObservableCollection<CompareMode> CompareModes { get; }
		readonly ObservableCollection<CompareMode> compareModes = new();
		private CompareMode _selectedCompareMode = SettingsFile.Instance.ThumbnailComparerMode;
		public CompareMode SelectedCompareMode {
			get => _selectedCompareMode;
			set {
				bool forced = false;
				if ((value != CompareMode.Single) && (SelectedItemA is null || SelectedItemB is null)) {
					ShowMessage(App.Lang["ThumbnailComparerDialog.SelectTwoElementsMessage"]);
					value = CompareMode.Single;
					forced = true;
				}
				this.RaiseAndSetIfChanged(ref _selectedCompareMode, value);
				if (!forced)
					SettingsFile.Instance.ThumbnailComparerMode = value;
				this.RaisePropertyChanged(nameof(IsSwipe));
				this.RaisePropertyChanged(nameof(IsSideBySide));
				this.RaisePropertyChanged(nameof(IsStacked));
				this.RaisePropertyChanged(nameof(IsSingle));
				this.RaisePropertyChanged(nameof(IsDualView));
				this.RaisePropertyChanged(nameof(SwipeHintVisible));
				UpdateImages();
			}
		}

		private bool _isLoadingThumbnails;
		public bool IsLoadingThumbnails { get => _isLoadingThumbnails; set => this.RaiseAndSetIfChanged(ref _isLoadingThumbnails, value); }

		private double _loadProgress;
		public double LoadProgress { get => _loadProgress; set => this.RaiseAndSetIfChanged(ref _loadProgress, value); }
		public string LoadProgressText => $"{Math.Round(LoadProgress * 100)}%";

		private string? _userMessage;
		public string? UserMessage { get => _userMessage; set => this.RaiseAndSetIfChanged(ref _userMessage, value); }

		private bool _isMessageVisible;
		public bool IsMessageVisible { get => _isMessageVisible; set => this.RaiseAndSetIfChanged(ref _isMessageVisible, value); }

		CancellationTokenSource? _messageCts;
		public void ShowMessage(string msg, int millis = 3000) {
			_messageCts?.Cancel();
			_messageCts?.Dispose();
			_messageCts = new CancellationTokenSource();
			UserMessage = msg;
			IsMessageVisible = true;
			var token = _messageCts.Token;
			_ = Task.Run(async () => {
				try {
					await Task.Delay(millis, token);
					RxSchedulers.MainThreadScheduler.Schedule(() => IsMessageVisible = false);
				}
				catch { }
			});
		}

		public bool IsSwipe => SelectedCompareMode == CompareMode.Swipe;
		public bool IsSideBySide => SelectedCompareMode == CompareMode.SideBySide;
		public bool IsStacked => SelectedCompareMode == CompareMode.Stacked;
		public bool IsSingle => SelectedCompareMode == CompareMode.Single;
		// True for SideBySide or Stacked (both show two images with labels)
		public bool IsDualView => IsSideBySide || IsStacked;
		public bool SwipeHintVisible => IsSwipe;

		private double _modeSliderValue = 0.5;
		public double ModeSliderValue {
			get => _modeSliderValue;
			set {
				this.RaiseAndSetIfChanged(ref _modeSliderValue, value);
				Recalc();
			}
		}

		// --- Frame stepping (works in ALL modes) ---

		private bool _showFrameControls;
		public bool ShowFrameControls {
			get => _showFrameControls;
			private set => this.RaiseAndSetIfChanged(ref _showFrameControls, value);
		}

		// Only show position slider when there are multiple base positions to choose from
		private bool _showPositionControls;
		public bool ShowPositionControls {
			get => _showPositionControls;
			private set => this.RaiseAndSetIfChanged(ref _showPositionControls, value);
		}

		// Selects which pre-extracted thumbnail position to start from
		private int _baseThumbnailIndex;
		public int BaseThumbnailIndex {
			get => _baseThumbnailIndex;
			set {
				this.RaiseAndSetIfChanged(ref _baseThumbnailIndex, Math.Clamp(value, 0, Math.Max(BaseThumbnailIndexMax, 0)));
				StepA = 0;
				StepB = 0;
			}
		}
		private int _baseThumbnailIndexMax;
		public int BaseThumbnailIndexMax {
			get => _baseThumbnailIndexMax;
			private set => this.RaiseAndSetIfChanged(ref _baseThumbnailIndexMax, value);
		}

		// Independent frame step for A
		private int _stepA;
		public int StepA {
			get => _stepA;
			set {
				this.RaiseAndSetIfChanged(ref _stepA, value);
				UpdateFrameImages();
			}
		}

		// Independent frame step for B
		private int _stepB;
		public int StepB {
			get => _stepB;
			set {
				this.RaiseAndSetIfChanged(ref _stepB, value);
				UpdateFrameImages();
			}
		}

		// Display labels (visible in ALL modes)
		private string _frameLabelA = string.Empty;
		public string FrameLabelA { get => _frameLabelA; set => this.RaiseAndSetIfChanged(ref _frameLabelA, value); }

		private string _frameLabelB = string.Empty;
		public string FrameLabelB { get => _frameLabelB; set => this.RaiseAndSetIfChanged(ref _frameLabelB, value); }

		private bool _isExtractingFrame;
		public bool IsExtractingFrame { get => _isExtractingFrame; set => this.RaiseAndSetIfChanged(ref _isExtractingFrame, value); }

		private double _zoom = 1.0;
		public double Zoom { get => _zoom; set => this.RaiseAndSetIfChanged(ref _zoom, value); }

		private double _panOffsetX;
		public double PanOffsetX { get => _panOffsetX; set => this.RaiseAndSetIfChanged(ref _panOffsetX, value); }

		private double _panOffsetY;
		public double PanOffsetY { get => _panOffsetY; set => this.RaiseAndSetIfChanged(ref _panOffsetY, value); }

		public ReactiveCommand<Unit, Unit> FitToViewCommand { get; }
		public ReactiveCommand<Unit, Unit> ResetZoomCommand { get; }
		public ReactiveCommand<Unit, Unit> ZoomInCommand { get; }
		public ReactiveCommand<Unit, Unit> ZoomOutCommand { get; }

		public ReactiveCommand<Unit, Unit> PrevBaseCommand { get; }
		public ReactiveCommand<Unit, Unit> NextBaseCommand { get; }
		public ReactiveCommand<Unit, Unit> StepAMinusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepAPlusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepBMinusCommand { get; }
		public ReactiveCommand<Unit, Unit> StepBPlusCommand { get; }
		public ReactiveCommand<Unit, Unit> ResetStepsCommand { get; }

		public double DisplayWidth { get => _dispW; private set => this.RaiseAndSetIfChanged(ref _dispW, value); }
		public double DisplayHeight { get => _dispH; private set => this.RaiseAndSetIfChanged(ref _dispH, value); }
		public double LeftOffset { get => _left; private set => this.RaiseAndSetIfChanged(ref _left, value); }
		public double TopOffset { get => _top; private set => this.RaiseAndSetIfChanged(ref _top, value); }
		double _dispW, _dispH, _left, _top;

		private Geometry? _swipeClip;
		public Geometry? SwipeClip { get => _swipeClip; private set => this.RaiseAndSetIfChanged(ref _swipeClip, value); }

		public Thickness SeparatorMargin => new(SeparatorX, TopOffset, 0, 0);
		private double _separatorX;
		public double SeparatorX {
			get => _separatorX;
			private set { this.RaiseAndSetIfChanged(ref _separatorX, value); this.RaisePropertyChanged(nameof(SeparatorMargin)); }
		}

		private double _separatorY;
		public double SeparatorY {
			get => _separatorY;
			private set => this.RaiseAndSetIfChanged(ref _separatorY, value);
		}

		private double _viewportWidth;
		public double ViewportWidth {
			get => _viewportWidth;
			set { this.RaiseAndSetIfChanged(ref _viewportWidth, value); Recalc(); }
		}

		private double _viewportHeight;
		public double ViewportHeight {
			get => _viewportHeight;
			set { this.RaiseAndSetIfChanged(ref _viewportHeight, value); Recalc(); }
		}

		readonly IDisposable layoutSubscription;
		bool disposed;
		// Decode may be non-interruptible for still images. Rapid selection changes
		// must not start a new pair of full-size allocations for every click.
		static readonly SemaphoreSlim fullFrameSlots = new(2, 2);
		// Only the currently selected frames are retained at original resolution.
		FrameRequest? displayedA, displayedB;
		readonly record struct FrameRequest(LargeThumbnailDuplicateItem Item, int Index, int Offset);
		CancellationTokenSource? _frameExtractCts;
		CancellationTokenSource? _loadCts;

		readonly Func<Guid, bool, Task<(Guid GroupId, List<LargeThumbnailDuplicateItem> Items)?>>? _groupNavigator;
		Guid? _currentGroupId;
		public bool CanNavigateGroups => _groupNavigator != null && _currentGroupId.HasValue;

		public ReactiveCommand<Unit, Unit>? PreviousGroupCommand { get; }
		public ReactiveCommand<Unit, Unit>? NextGroupCommand { get; }

		public ThumbnailComparerVM(List<LargeThumbnailDuplicateItem> duplicateItemVMs)
			: this(duplicateItemVMs, null, null) { }

		[System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = MainWindowVM.WhenAnyValueTrimJustification)]
		public ThumbnailComparerVM(
			List<LargeThumbnailDuplicateItem> duplicateItemVMs,
			Guid? currentGroupId,
			Func<Guid, bool, Task<(Guid GroupId, List<LargeThumbnailDuplicateItem> Items)?>>? groupNavigator) {
			Items = new(duplicateItemVMs);
			_currentGroupId = currentGroupId;
			_groupNavigator = groupNavigator;

			var modes = new ObservableCollection<CompareMode> {
				CompareMode.Single, CompareMode.Swipe, CompareMode.SideBySide, CompareMode.Stacked
			};
			foreach (var mode in modes)
				compareModes.Add(mode);
			CompareModes = new ReadOnlyObservableCollection<CompareMode>(compareModes);

			layoutSubscription = this.WhenAnyValue(vm => vm.ModeSliderValue, vm => vm.SelectedCompareMode, vm => vm.ImageA, vm => vm.ImageB)
				.Throttle(TimeSpan.FromMilliseconds(16))
				.ObserveOn(RxSchedulers.MainThreadScheduler)
				.Subscribe(_ => Recalc());

			FitToViewCommand = ReactiveCommand.Create(() => { Zoom = 1.0; PanOffsetX = 0; PanOffsetY = 0; });
			ResetZoomCommand = ReactiveCommand.Create(() => { Zoom = 1.0; PanOffsetX = 0; PanOffsetY = 0; });
			ZoomInCommand = ReactiveCommand.Create(() => { Zoom = Math.Min(Zoom * 1.25, 8.0); });
			ZoomOutCommand = ReactiveCommand.Create(() => { Zoom = Math.Max(Zoom / 1.25, 0.1); });

			PrevBaseCommand = ReactiveCommand.Create(() => { if (BaseThumbnailIndex > 0) BaseThumbnailIndex--; });
			NextBaseCommand = ReactiveCommand.Create(() => { if (BaseThumbnailIndex < BaseThumbnailIndexMax) BaseThumbnailIndex++; });
			StepAMinusCommand = ReactiveCommand.Create(() => { StepA--; });
			StepAPlusCommand = ReactiveCommand.Create(() => { StepA++; });
			StepBMinusCommand = ReactiveCommand.Create(() => { StepB--; });
			StepBPlusCommand = ReactiveCommand.Create(() => { StepB++; });
			ResetStepsCommand = ReactiveCommand.Create(() => { StepA = 0; StepB = 0; });

			if (_groupNavigator != null && _currentGroupId.HasValue) {
				PreviousGroupCommand = ReactiveCommand.CreateFromTask(() => SwitchGroupAsync(forward: false));
				NextGroupCommand = ReactiveCommand.CreateFromTask(() => SwitchGroupAsync(forward: true));
			}
		}

		async Task SwitchGroupAsync(bool forward) {
			if (_groupNavigator is null || _currentGroupId is null) return;
			var result = await _groupNavigator(_currentGroupId.Value, forward);
			if (disposed || result is null) return;

			// Cancel any in-flight thumbnail / frame work for the previous group
			_loadCts?.Cancel();
			_frameExtractCts?.Cancel();
			IsExtractingFrame = false;

			_suppressSelectionUpdates = true;
			try {
				if (_selectedItemA != null) _selectedItemA.IsSourceA = false;
				if (_selectedItemB != null) _selectedItemB.IsSourceB = false;
				_selectedItemA = null;
				_selectedItemB = null;
				this.RaisePropertyChanged(nameof(SelectedItemA));
				this.RaisePropertyChanged(nameof(SelectedItemB));

				ReleaseImages();
				foreach (var item in result.Value.Items)
					Items.Add(item);
			}
			finally {
				_suppressSelectionUpdates = false;
			}

			_currentGroupId = result.Value.GroupId;
			ImageA = null;
			ImageB = null;
			this.RaisePropertyChanged(nameof(ImageSingle));

			await LoadThumbnailsAsync();
		}

		void ReleaseImages() {
			SetFrame(true, null, null);
			SetFrame(false, null, null);
			var previous = Items.ToArray();
			Items.Clear();
			foreach (var item in previous) item.PublishPreview(null);
		}

		public void Dispose() {
			if (disposed) return;
			disposed = true;
			layoutSubscription.Dispose();
			_messageCts?.Cancel();
			_messageCts?.Dispose();
			_loadCts?.Cancel();
			_frameExtractCts?.Cancel();
			ReleaseImages();
		}

		bool _suppressSelectionUpdates;

		public void AssignDefaultSelections() {
			_suppressSelectionUpdates = true;
			try {
				if (Items.Count >= 2) {
					SelectedItemA = Items[0];
					SelectedItemB = Items[1];
				}
				else if (Items.Count == 1) {
					SelectedItemA = Items[0];
				}
			}
			finally {
				_suppressSelectionUpdates = false;
			}
			UpdateShowFrameControls();
			UpdateImages();
		}

		void OnSelectionChanged() {
			if (_suppressSelectionUpdates) return;
			UpdateShowFrameControls();
			UpdateImages();
		}

		// Auto-fallback to Single when only one image is available. Must not write to
		// settings — otherwise the persisted user preference gets clobbered on every open.
		void ForceSingleViewWithoutPersist() {
			if (_selectedCompareMode == CompareMode.Single) return;
			this.RaiseAndSetIfChanged(ref _selectedCompareMode, CompareMode.Single, nameof(SelectedCompareMode));
			this.RaisePropertyChanged(nameof(IsSwipe));
			this.RaisePropertyChanged(nameof(IsSideBySide));
			this.RaisePropertyChanged(nameof(IsStacked));
			this.RaisePropertyChanged(nameof(IsSingle));
			this.RaisePropertyChanged(nameof(IsDualView));
			this.RaisePropertyChanged(nameof(SwipeHintVisible));
		}

		void UpdateShowFrameControls() {
			var a = SelectedItemA;
			var b = SelectedItemB;
			bool hasVideoA = a != null && !a.Item.ItemInfo.IsImage && a.FrameCount > 0;
			bool hasVideoB = b != null && !b.Item.ItemInfo.IsImage && b.FrameCount > 0;
			ShowFrameControls = hasVideoA || hasVideoB;

			int maxA = hasVideoA ? a!.FrameCount : 0;
			int maxB = hasVideoB ? b!.FrameCount : 0;
			if (maxA > 0 && maxB > 0)
				BaseThumbnailIndexMax = Math.Min(maxA, maxB) - 1;
			else if (maxA > 0)
				BaseThumbnailIndexMax = maxA - 1;
			else if (maxB > 0)
				BaseThumbnailIndexMax = maxB - 1;
			else
				BaseThumbnailIndexMax = 0;

			if (BaseThumbnailIndex > BaseThumbnailIndexMax)
				BaseThumbnailIndex = BaseThumbnailIndexMax;

			ShowPositionControls = BaseThumbnailIndexMax > 0;
		}

		void UpdateImages() {
			if (SelectedCompareMode != CompareMode.Single && (SelectedItemA == null || SelectedItemB == null))
				ForceSingleViewWithoutPersist();
			UpdateFrameImages();
		}

		void UpdateFrameImages() {
			if (disposed || _suppressSelectionUpdates) return;
			_frameExtractCts?.Cancel();
			FrameRequest? Request(LargeThumbnailDuplicateItem? item, int offset) =>
				item == null ? null : item.Item.ItemInfo.IsImage ? new(item, 0, 0) : new(item, BaseThumbnailIndex, offset);
			var a = Request(SelectedItemA, StepA);
			var b = Request(SelectedItemB, StepB);
			bool replaceA = a != displayedA;
			bool replaceB = b != displayedB;
			if (replaceA) SetFrame(true, null, null);
			if (replaceB) SetFrame(false, null, null);
			UpdateFrameLabels();
			IsExtractingFrame = (replaceA && a.HasValue) || (replaceB && b.HasValue);
			if (!IsExtractingFrame) return;

			_frameExtractCts = new CancellationTokenSource();
			_ = ExtractAsync(replaceA ? a : null, replaceB ? b : null, _frameExtractCts);
		}

		void SetFrame(bool first, FrameRequest? key, Bitmap? bitmap) {
			var old = first ? ImageA : ImageB;
			if (first) {
				displayedA = key;
				ImageA = bitmap;
			}
			else {
				displayedB = key;
				ImageB = bitmap;
			}
			this.RaisePropertyChanged(nameof(ImageSingle));
			old?.Dispose();
		}

		// Cancellation also guards against publishing stale non-cancelable image decodes.
		async Task ExtractAsync(FrameRequest? first, FrameRequest? second, CancellationTokenSource source) {
			var token = source.Token;
			try {
				await Task.WhenAll(Load(first, true), Load(second, false));
			}
			finally {
				if (ReferenceEquals(source, _frameExtractCts)) {
					_frameExtractCts = null;
					IsExtractingFrame = false;
				}
				source.Dispose();
			}

			async Task Load(FrameRequest? key, bool side) {
				if (key is not { } request) return;
				Bitmap? frame = null;
				bool entered = false;
				try {
					await fullFrameSlots.WaitAsync(token);
					entered = true;
					frame = await Task.Run(() => request.Item.DecodeFrame(request.Index, request.Offset, token), token);
					if (token.IsCancellationRequested) return;
					if (frame == null) {
						ShowMessage(string.Format(App.Lang["ThumbnailComparerDialog.ThumbnailLoadFailed"], 1));
						// A seek outside the decodable range must leave the base frame
						// available, with the label describing the actual frame shown.
						if (request.Offset == 0) return;
						frame = await Task.Run(() => request.Item.DecodeFrame(request.Index, 0, token), token);
						if (frame == null || token.IsCancellationRequested) return;
						key = request with { Offset = 0 };
						if (side) this.RaiseAndSetIfChanged(ref _stepA, 0, nameof(StepA));
						else this.RaiseAndSetIfChanged(ref _stepB, 0, nameof(StepB));
						UpdateFrameLabels();
					}
					SetFrame(side, key, frame);
					frame = null;
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested) { }
				catch (Exception) {
					if (!token.IsCancellationRequested)
						ShowMessage(string.Format(App.Lang["ThumbnailComparerDialog.ThumbnailLoadFailed"], 1));
				}
				finally {
					frame?.Dispose();
					if (entered) fullFrameSlots.Release();
				}
			}
		}

		string FormatFrameLabel(LargeThumbnailDuplicateItem item, int baseIdx, int step) {
			var name = item.FileName;
			if (item.Item.ItemInfo.IsImage || item.FrameCount == 0)
				return name;

			var fps = item.Item.ItemInfo.Fps;
			if (fps <= 0) fps = 30;

			if (baseIdx >= 0 && baseIdx < item.Item.ItemInfo.ThumbnailTimestamps.Count) {
				var baseTs = item.Item.ItemInfo.ThumbnailTimestamps[baseIdx];
				var currentTs = baseTs + TimeSpan.FromSeconds(step / (double)fps);
				if (currentTs < TimeSpan.Zero) currentTs = TimeSpan.Zero;
				var approxFrame = (int)Math.Round(currentTs.TotalSeconds * fps);
				var stepStr = step == 0 ? "" : $"  (step {(step > 0 ? "+" : "")}{step})";
				return $"{name}  |  ~Frame {approxFrame}  |  {currentTs:hh\\:mm\\:ss\\.ff}{stepStr}";
			}

			return name;
		}

		void UpdateFrameLabels() {
			if (SelectedItemA != null && ShowFrameControls)
				FrameLabelA = FormatFrameLabel(SelectedItemA, BaseThumbnailIndex, StepA);
			else
				FrameLabelA = SelectedItemA?.FileName ?? string.Empty;

			if (SelectedItemB != null && ShowFrameControls)
				FrameLabelB = FormatFrameLabel(SelectedItemB, BaseThumbnailIndex, StepB);
			else
				FrameLabelB = SelectedItemB?.FileName ?? string.Empty;
		}

		void Recalc() {
			if ((!IsSwipe && !IsStacked) || ImageA is null || ImageB is null || ViewportWidth <= 0 || ViewportHeight <= 0) {
				SwipeClip = null;
				return;
			}

			var wa = ImageA.PixelSize.Width;
			var ha = ImageA.PixelSize.Height;

			var scale = Math.Min(ViewportWidth / wa, ViewportHeight / ha);
			var frameW = wa * scale;
			var frameH = ha * scale;
			var frameLeft = (ViewportWidth - frameW) / 2.0;
			var frameTop = (ViewportHeight - frameH) / 2.0;

			DisplayWidth = frameW;
			DisplayHeight = frameH;
			LeftOffset = frameLeft;
			TopOffset = frameTop;

			if (IsSwipe) {
				var w = frameW * ModeSliderValue;
				SwipeClip = new RectangleGeometry(new Rect(0, 0, w, frameH));
				SeparatorX = frameLeft + Math.Max(0, w - 1);
			}
			else if (IsStacked) {
				var h = frameH * ModeSliderValue;
				SwipeClip = new RectangleGeometry(new Rect(0, 0, frameW, h));
				SeparatorY = frameTop + Math.Max(0, h - 1);
			}
		}

		public async Task LoadThumbnailsAsync(int maxParallel = 2) {
			if (disposed || Items.Count == 0) return;

			_loadCts?.Cancel();
			var cts = new CancellationTokenSource();
			_loadCts = cts;
			var ct = cts.Token;

			IsLoadingThumbnails = true;
			LoadProgress = 0;
			this.RaisePropertyChanged(nameof(LoadProgressText));

			try {
				await LoadItemsWithRetry(maxParallel, 3, ct);
				ct.ThrowIfCancellationRequested();

				// Check for still-failed items
				var failed = Items.Where(i => i.Thumbnail == null).ToList();
				if (failed.Count > 0) {
					// Show notification and wait for main window thumbnail retrieval to finish
					ShowMessage(string.Format(App.Lang["ThumbnailComparerDialog.ThumbnailLoadFailed"], failed.Count), 60000);

					while (!ct.IsCancellationRequested) {
						try {
							if (!ApplicationHelpers.MainWindowDataContext.ShowThumbnailRetrievalProgressBar &&
								!ApplicationHelpers.MainWindowDataContext.IsScanning) break;
							await Task.Delay(1000, ct);
						}
						catch { break; }
					}
					ct.ThrowIfCancellationRequested();

					// Final retry now that main window is done
					IsLoadingThumbnails = true;
					LoadProgress = 0;
					this.RaisePropertyChanged(nameof(LoadProgressText));
					IsMessageVisible = false;

					await LoadItemsWithRetry(maxParallel, 1, ct, failed);
				}

				ct.ThrowIfCancellationRequested();
				AssignDefaultSelections();
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
			finally {
				if (ReferenceEquals(_loadCts, cts)) {
					_loadCts = null;
					IsLoadingThumbnails = false;
				}
				cts.Dispose();
			}
		}

		async Task LoadItemsWithRetry(int maxParallel, int maxRetries, CancellationToken ct, List<LargeThumbnailDuplicateItem>? subset = null) {
			var itemsToLoad = subset ?? Items.ToList();
			for (int attempt = 0; attempt <= maxRetries; attempt++) {
				if (attempt > 0) {
					itemsToLoad = itemsToLoad.Where(i => i.Thumbnail == null).ToList();
					if (itemsToLoad.Count == 0) break;
				}

				int done = 0;
				var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
				await Parallel.ForEachAsync(itemsToLoad, options, async (item, token) => {
					Bitmap? preview = null;
					try {
						try { preview = item.DecodePreview(token); }
						catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
						catch { /* Retry missing previews below. */ }
						await Dispatcher.UIThread.InvokeAsync(() => {
							if (ct.IsCancellationRequested) return;
							item.PublishPreview(preview);
							preview = null;
							LoadProgress = (double)++done / itemsToLoad.Count;
							this.RaisePropertyChanged(nameof(LoadProgressText));
						}, DispatcherPriority.Background);
					}
					finally { preview?.Dispose(); }
				});
			}
		}
	}

	public sealed class LargeThumbnailDuplicateItem : ReactiveObject {
		public DuplicateItemVM Item { get; }
		public Bitmap? Thumbnail { get; private set; }
		internal int FrameCount => Item.ItemInfo.IsImage ? 1 : Item.ItemInfo.ThumbnailTimestamps.Count;

		public string FileName => System.IO.Path.GetFileName(Item.ItemInfo.Path);

		bool _IsLoadingThumbnail = true;
		public bool IsLoadingThumbnail {
			get => _IsLoadingThumbnail;
			set => this.RaiseAndSetIfChanged(ref _IsLoadingThumbnail, value);
		}

		bool _isSourceA;
		public bool IsSourceA { get => _isSourceA; set => this.RaiseAndSetIfChanged(ref _isSourceA, value); }

		bool _isSourceB;
		public bool IsSourceB { get => _isSourceB; set => this.RaiseAndSetIfChanged(ref _isSourceB, value); }

		public LargeThumbnailDuplicateItem(DuplicateItemVM duplicateItem) {
			Item = duplicateItem;
		}

		internal void PublishPreview(Bitmap? preview) {
			var old = Thumbnail;
			Thumbnail = preview;
			IsLoadingThumbnail = false;
			this.RaisePropertyChanged(nameof(Thumbnail));
			old?.Dispose();
		}

		// The sidebar is 160x80 logical pixels. Decode its filmstrip at double
		// density; full frames for either selected side are fetched independently.
		internal Bitmap? DecodePreview(CancellationToken token) {
			token.ThrowIfCancellationRequested();
			if (Item.ItemInfo.IsImage) {
				using var stream = File.OpenRead(Item.ItemInfo.Path);
				using var codec = SkiaSharp.SKCodec.Create(stream);
				if (codec == null) return null;
				var size = codec.Info;
				using var input = File.OpenRead(Item.ItemInfo.Path);
				if (size.Width <= 320 && size.Height <= 160) return new Bitmap(input);
				return size.Width > size.Height * 2L ? Bitmap.DecodeToWidth(input, 320) : Bitmap.DecodeToHeight(input, 160);
			}
			var count = FrameCount;
			var previews = new List<Bitmap>(count);
			try {
				for (int i = 0; i < count; i++) {
					token.ThrowIfCancellationRequested();
					var preview = DecodeVideo(i, 0, Math.Max(1, 320 / count), token);
					if (preview != null) previews.Add(preview);
				}
				return ImageUtils.JoinImages(previews);
			}
			finally { foreach (var preview in previews) preview.Dispose(); }
		}

		internal Bitmap? DecodeFrame(int index, int offset, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			if (Item.ItemInfo.IsImage) return new Bitmap(Item.ItemInfo.Path);
			return DecodeVideo(index, offset, 0, token);
		}

		internal TimeSpan? FramePosition(int index, int offset) {
			var info = Item.ItemInfo;
			if (index < 0 || index >= info.ThumbnailTimestamps.Count) return null;
			var position = info.ThumbnailTimestamps[index];
			if (offset != 0) {
				double fps = info.Fps > 0 ? info.Fps : 30;
				position += TimeSpan.FromSeconds(offset / fps);
				if (position < TimeSpan.Zero) position = TimeSpan.Zero;
				if (info.Duration > TimeSpan.Zero && position > info.Duration) position = info.Duration;
			}
			return position;
		}

		Bitmap? DecodeVideo(int index, int offset, int maxWidth, CancellationToken token) {
			if (FramePosition(index, offset) is not { } position) return null;
			var data = FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = Item.ItemInfo.Path,
				Position = position,
				MaxWidth = maxWidth,
				Fullsize = (byte)(maxWidth == 0 ? 1 : 0)
			}, SettingsFile.Instance.ExtendedFFToolsLogging, token);
			token.ThrowIfCancellationRequested();
			if (data is not { Length: > 0 }) return null;
			using var stream = new MemoryStream(data);
			return new Bitmap(stream);
		}
	}
}
