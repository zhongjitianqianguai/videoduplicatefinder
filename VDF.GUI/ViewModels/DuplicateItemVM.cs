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

using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Threading;
using ReactiveUI;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.Utils;

namespace VDF.GUI.ViewModels {

	public sealed record AiReviewBadge(string Text, string Details, IBrush Color);

	[DebuggerDisplay("{ItemInfo.Path,nq} - {ItemInfo.GroupId}")]
	public sealed class DuplicateItemVM : ReactiveObject, IJsonOnDeserialized {
		// Decoding on the UI thread makes every newly realized row block wheel input.
		// A small shared limit keeps fast scrolling from turning into a burst of disk IO.
		static readonly SemaphoreSlim ThumbnailDecodeSlots = new(2, 2);
		readonly object thumbnailLoadGate = new();
		CancellationTokenSource? thumbnailLoadCancellation;
		ThumbnailLru<Bitmap>.Lease? visibleBitmap;
		bool unloaded;

		//For JSON deserialization only
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
		public DuplicateItemVM() { }

		public DuplicateItemVM(DuplicateItem item) {
			ItemInfo = item;
			WireThumbnailUpdates();
		}

		// When a DuplicateItemVM is restored from a saved scan results backup it is created
		// through the parameterless constructor, so the ThumbnailsUpdated handler below would
		// never be attached. Without it an explicit "load thumbnails" pass fills ItemInfo.ImageList
		// but never writes the thumbnail pack, sets ThumbnailKey, or raises the UI, leaving restored
		// rows blank forever (issue #775). Re-wire it once deserialization has populated ItemInfo.
		public void OnDeserialized() => WireThumbnailUpdates();

		void WireThumbnailUpdates() {
			if (ItemInfo == null) return;
			ItemInfo.ThumbnailsUpdated += () => {
				var token = ItemInfo.ThumbnailCancellation;
				ItemInfo.HasPackedThumbnail = static () => false;
				try {
					token.ThrowIfCancellationRequested();
					var provider = ThumbCacheHelpers.Provider;
					if (provider == null) return;
					// Width is part of the key so thumbnails generated at different
					// ThumbnailMaxWidth values don't collide. Without it, re-scanning at a
					// larger width keeps serving the old, lower-resolution JPEG (AppendIfMissing
					// never overwrites), which the UI then upscales -> fuzzy/pixelated (issue #776).
					int width = ItemInfo.ThumbnailWidth;
					var key = ThumbCacheHelpers.XxHash64Hex(ItemInfo.Path + "|w=" + width + IncrementalThumbnailSuffix +
						(width == 0 ? "|placeholder" : ""));

					Bitmap? uiBmp = null;
					try {
						bool produced = false;
						var stored = provider.AppendIfMissing(key, stream => {
							produced = true;
							uiBmp = ImageUtils.JoinImages(ItemInfo.ImageList, stream, token);
						}, token, verifyJpeg: true);
						token.ThrowIfCancellationRequested();
						if (!ReferenceEquals(provider, ThumbCacheHelpers.Provider)) return;
						if (produced && uiBmp == null) return;
						if (uiBmp != null) {
							var producedBitmap = uiBmp;
							uiBmp = null;
							using var cached = provider.CacheDecoded(key, producedBitmap);
							if (cached == null) return;
						}
						ThumbnailKey = key;
						if (width > 0 && stored.len > 0)
							ItemInfo.HasPackedThumbnail = () => ReferenceEquals(provider, ThumbCacheHelpers.Provider) &&
								ThumbnailKey == key && provider.TryGetReadableEntry(key, out _, out _);
					}
					finally { uiBmp?.Dispose(); }
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
				catch { /* ignore */ }
				Dispatcher.UIThread.Post(() => this.RaisePropertyChanged(nameof(Thumbnail)), DispatcherPriority.Render);

			};
		}
		public DuplicateItem ItemInfo { get; set; }

		[JsonInclude]
		public string ThumbnailKey { get; set; }

		internal void RefreshThumbnail() => this.RaisePropertyChanged(nameof(Thumbnail));

		[JsonIgnore]
		public Bitmap? Thumbnail {
			get {
				if (unloaded || string.IsNullOrEmpty(ThumbnailKey)) return null;
				var provider = ThumbCacheHelpers.Provider;
				if (provider == null)
#if DEBUG
					throw new InvalidOperationException("No active thumbnail provider");
#else
					return null;
#endif
				var key = provider.BitmapKey(ThumbnailKey);
				if (visibleBitmap?.Key != key) {
					var previous = visibleBitmap;
					visibleBitmap = LRUBitmapCache.Instance.TryAcquire(key);
					// Allow both bindings to switch before releasing the old image.
					if (previous != null) Dispatcher.UIThread.Post(previous.Dispose, DispatcherPriority.Background);
				}
				return visibleBitmap?.Value;
			}
		}

		[JsonIgnore]
		public bool HasAiUpscaleResult => IsAiUpscaleDetectionPending || ItemInfo.AiUpscaleDetectionCompleted ||
			ItemInfo.AiUpscaleSourcePath.Length > 0 || ItemInfo.AiUpscalePreferredOriginal;
		[JsonIgnore]
		public string AiUpscaleDisplay => IsAiUpscaleDetectionPending
			? App.Lang["AiUpscale.Status.Analysing"]
			: ItemInfo.IsLikelyAiUpscale
			? string.Format(App.Lang["AiUpscale.Status.Suspected"], ItemInfo.AiUpscaleProbability)
			: ItemInfo.AiUpscalePreferredOriginal
				? App.Lang["AiUpscale.Status.Original"]
				: ItemInfo.AiUpscaleSourcePath.Length > 0
					? string.Format(App.Lang[ItemInfo.AiUpscaleProbability >= 60
						? "AiUpscale.Status.Review"
						: "AiUpscale.Status.LowRisk"], ItemInfo.AiUpscaleProbability)
					: string.Empty;
		[JsonIgnore]
		public IBrush AiUpscaleForeground => IsAiUpscaleDetectionPending
			? Brushes.Gray
			: ItemInfo.IsLikelyAiUpscale
			? Brushes.OrangeRed
			: ItemInfo.AiUpscalePreferredOriginal ? Brushes.LightGreen : Brushes.Goldenrod;
		[JsonIgnore]
		public string AiUpscaleToolTip => ItemInfo.AiUpscaleReason;
		bool _IsAiUpscaleDetectionPending;
		[JsonIgnore]
		public bool IsAiUpscaleDetectionPending {
			get => _IsAiUpscaleDetectionPending;
			private set => this.RaiseAndSetIfChanged(ref _IsAiUpscaleDetectionPending, value);
		}

		internal void SetAiUpscaleDetectionPending(bool value) {
			IsAiUpscaleDetectionPending = value;
			RefreshAiUpscaleStatus();
		}

		internal void RefreshAiUpscaleStatus() {
			this.RaisePropertyChanged(nameof(HasAiUpscaleResult));
			this.RaisePropertyChanged(nameof(AiUpscaleDisplay));
			this.RaisePropertyChanged(nameof(AiUpscaleForeground));
			this.RaisePropertyChanged(nameof(AiUpscaleToolTip));
		}

		AiReviewBadge? aiReview;
		[JsonIgnore]
		public AiReviewBadge? AiReview {
			get => aiReview;
			internal set => this.RaiseAndSetIfChanged(ref aiReview, value);
		}

		[JsonIgnore]
		public bool HasDeepReviewResult => ItemInfo.DeepReviewKind != DeepReviewDisplayKind.None;
		[JsonIgnore]
		public string DeepReviewDisplay {
			get {
				if (!HasDeepReviewResult) return string.Empty;
				string display = GetDeepReviewKindLabel(ItemInfo.DeepReviewKind);
				if (ItemInfo.DeepReviewConfidence is double confidence)
					display = string.Format(App.Lang["DeepReview.Display.Score"], display, confidence * 100d);
				if (ItemInfo.DeepReviewPairCount > 1)
					display = string.Format(App.Lang["DeepReview.Display.PairCount"],
						display, ItemInfo.DeepReviewPairCount);
				return display;
			}
		}
		[JsonIgnore]
		public IBrush DeepReviewForeground => ItemInfo.DeepReviewKind switch {
			DeepReviewDisplayKind.Equivalent => Brushes.LightGreen,
			DeepReviewDisplayKind.RelatedKeepBoth => Brushes.DeepSkyBlue,
			DeepReviewDisplayKind.Unrelated => Brushes.OrangeRed,
			DeepReviewDisplayKind.ManualReview => Brushes.Gray,
			DeepReviewDisplayKind.Mixed => Brushes.Goldenrod,
			_ => Brushes.Transparent,
		};
		[JsonIgnore]
		public string DeepReviewToolTip => HasDeepReviewResult
			? App.Lang["DeepReview.Tooltip.Disclaimer"] +
				(ItemInfo.DeepReviewDetails.Length > 0
					? Environment.NewLine + Environment.NewLine + ItemInfo.DeepReviewDetails
					: string.Empty)
			: string.Empty;

		internal static string GetDeepReviewKindLabel(DeepReviewDisplayKind kind) =>
			App.Lang[kind switch {
				DeepReviewDisplayKind.Equivalent => "DeepReview.Status.Equivalent",
				DeepReviewDisplayKind.RelatedKeepBoth => "DeepReview.Status.RelatedKeepBoth",
				DeepReviewDisplayKind.Unrelated => "DeepReview.Status.Unrelated",
				DeepReviewDisplayKind.ManualReview => "DeepReview.Status.ManualReview",
				DeepReviewDisplayKind.Mixed => "DeepReview.Status.Mixed",
				_ => "DeepReview.Status.None",
			}];

		internal void RefreshDeepReviewStatus() {
			this.RaisePropertyChanged(nameof(HasDeepReviewResult));
			this.RaisePropertyChanged(nameof(DeepReviewDisplay));
			this.RaisePropertyChanged(nameof(DeepReviewForeground));
			this.RaisePropertyChanged(nameof(DeepReviewToolTip));
		}

		internal void BeginVisibleThumbnailLoad() {
			var key = ThumbnailKey;
			var provider = ThumbCacheHelpers.Provider;
			unloaded = false;
			if (string.IsNullOrEmpty(key) || provider == null) return;
			if (Thumbnail != null) {
				RefreshThumbnail();
				return;
			}

			CancellationTokenSource cancellation;
			lock (thumbnailLoadGate) {
				if (thumbnailLoadCancellation is { IsCancellationRequested: false })
					return;
				cancellation = new CancellationTokenSource();
				thumbnailLoadCancellation = cancellation;
			}
			_ = LoadVisibleThumbnailAsync(key, provider, cancellation);
		}

		internal void CancelVisibleThumbnailLoad() {
			lock (thumbnailLoadGate)
				thumbnailLoadCancellation?.Cancel();
			unloaded = true;
			var previous = visibleBitmap;
			visibleBitmap = null;
			if (previous == null) return;
			RefreshThumbnail();
			previous.Dispose();
		}

		async Task LoadVisibleThumbnailAsync(string key, ThumbPack provider, CancellationTokenSource cancellation) {
			var token = cancellation.Token;
			var enteredDecodeSlot = false;
			try {
				await ThumbnailDecodeSlots.WaitAsync(token);
				enteredDecodeSlot = true;
				token.ThrowIfCancellationRequested();

				var lease = await Task.Run(() => {
					token.ThrowIfCancellationRequested();
					var cacheKey = provider.BitmapKey(key);
					if (LRUBitmapCache.Instance.TryAcquire(cacheKey) is { } cached) return cached;
					using var stream = provider.OpenKey(key, out var offset);
					if (stream == null || stream.Length == 0) return null;
					Bitmap decoded;
					try { decoded = new Bitmap(stream); }
					catch {
						if (!token.IsCancellationRequested) provider.ReportFailedDecode(offset, checked((int)stream.Length));
						throw;
					}
					return provider.CacheDecoded(key, decoded);
				}, token);
				if (lease == null) return;
				if (token.IsCancellationRequested || unloaded || ThumbnailKey != key || !ReferenceEquals(provider, ThumbCacheHelpers.Provider)) {
					lease.Dispose();
					return;
				}
				var previous = visibleBitmap;
				visibleBitmap = lease;
				RefreshThumbnail();
				previous?.Dispose();
			}
			catch (OperationCanceledException) { }
			catch { /* A damaged thumbnail must not interrupt scrolling. */ }
			finally {
				if (enteredDecodeSlot)
					ThumbnailDecodeSlots.Release();
				lock (thumbnailLoadGate) {
					if (ReferenceEquals(thumbnailLoadCancellation, cancellation))
						thumbnailLoadCancellation = null;
				}
				cancellation.Dispose();
			}
		}
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.

		bool _Checked;
		public bool Checked {
			get => _Checked;
			set => this.RaiseAndSetIfChanged(ref _Checked, value);
		}

		// Hover-diff display: when non-null, shown instead of the normal value
		string? _DurationDiff;
		[JsonIgnore]
		public string? DurationDiff {
			get => _DurationDiff;
			set => this.RaiseAndSetIfChanged(ref _DurationDiff, value);
		}

		string? _FrameSizeDiff;
		[JsonIgnore]
		public string? FrameSizeDiff {
			get => _FrameSizeDiff;
			set => this.RaiseAndSetIfChanged(ref _FrameSizeDiff, value);
		}

		string? _SizeDiff;
		[JsonIgnore]
		public string? SizeDiff {
			get => _SizeDiff;
			set => this.RaiseAndSetIfChanged(ref _SizeDiff, value);
		}

		string? _FpsDiff;
		[JsonIgnore]
		public string? FpsDiff {
			get => _FpsDiff;
			set => this.RaiseAndSetIfChanged(ref _FpsDiff, value);
		}

		string? _BitRateDiff;
		[JsonIgnore]
		public string? BitRateDiff {
			get => _BitRateDiff;
			set => this.RaiseAndSetIfChanged(ref _BitRateDiff, value);
		}

		string? _AudioSampleRateDiff;
		[JsonIgnore]
		public string? AudioSampleRateDiff {
			get => _AudioSampleRateDiff;
			set => this.RaiseAndSetIfChanged(ref _AudioSampleRateDiff, value);
		}

		string? _AudioBitRateDiff;
		[JsonIgnore]
		public string? AudioBitRateDiff {
			get => _AudioBitRateDiff;
			set => this.RaiseAndSetIfChanged(ref _AudioBitRateDiff, value);
		}

		/// <summary>
		///   Returns if item matches the filter conditions
		/// </summary>
		[JsonIgnore]
		internal bool IsVisibleInFilter = true;
		internal long IndexedResultId;
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
		public string? IncrementalThumbnailSuffix { get; set; }
		internal bool IndexedResultVisible = true;
		internal bool IndexedOriginalChecked;

		public bool EqualsFull(DuplicateItemVM other) {
			if (ReferenceEquals(null, other)) return false;
			if (ReferenceEquals(this, other)) return true;
			return ItemInfo.SizeLong == other.ItemInfo.SizeLong &&
				   ItemInfo.GroupId.Equals(other.ItemInfo.GroupId) &&
				   ItemInfo.Duration.Equals(other.ItemInfo.Duration) &&
				   ItemInfo.FrameSizeInt == other.ItemInfo.FrameSizeInt &&
				   string.Equals(ItemInfo.Format, other.ItemInfo.Format) &&
				   string.Equals(ItemInfo.AudioFormat, other.ItemInfo.AudioFormat) &&
				   string.Equals(ItemInfo.AudioChannel, other.ItemInfo.AudioChannel) &&
				   ItemInfo.AudioSampleRate == other.ItemInfo.AudioSampleRate &&
				   ItemInfo.BitRateKbs == other.ItemInfo.BitRateKbs && ItemInfo.Fps.Equals(other.ItemInfo.Fps);
		}
		public bool EqualsButSize(DuplicateItemVM other) {
			if (ReferenceEquals(null, other)) return false;
			if (ReferenceEquals(this, other)) return true;
			return ItemInfo.GroupId.Equals(other.ItemInfo.GroupId) &&
				   ItemInfo.Duration.Equals(other.ItemInfo.Duration) &&
				   ItemInfo.FrameSizeInt == other.ItemInfo.FrameSizeInt &&
				   string.Equals(ItemInfo.Format, other.ItemInfo.Format) &&
				   string.Equals(ItemInfo.AudioFormat, other.ItemInfo.AudioFormat) &&
				   string.Equals(ItemInfo.AudioChannel, other.ItemInfo.AudioChannel) &&
				   ItemInfo.AudioSampleRate == other.ItemInfo.AudioSampleRate &&
				   ItemInfo.BitRateKbs == other.ItemInfo.BitRateKbs &&
				   ItemInfo.Fps.Equals(other.ItemInfo.Fps);
		}
		public bool EqualsButQuality(DuplicateItemVM other) {
			if (ReferenceEquals(null, other)) return false;
			if (ReferenceEquals(this, other)) return true;
			return ItemInfo.GroupId.Equals(other.ItemInfo.GroupId);
		}
		public bool EqualsOnlyLength(DuplicateItemVM other) {
			if (ReferenceEquals(null, other)) return false;
			if (ReferenceEquals(this, other)) return true;
			return ItemInfo.GroupId.Equals(other.ItemInfo.GroupId) && ItemInfo.Duration.Equals(other.ItemInfo.Duration);
		}

	}
}
