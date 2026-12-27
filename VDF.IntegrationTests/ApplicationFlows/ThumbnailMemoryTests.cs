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

using Avalonia;
using Avalonia.Skia;
using SkiaSharp;
using VDF.Core.ViewModels;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;
using VDF.Web.Services;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class ThumbnailMemoryTests {
	static readonly Lazy<bool> skia = new(() => {
		SkiaPlatform.Initialize();
		return true;
	});

	sealed class Resource(long bytes) : IDisposable {
		internal long Bytes => bytes;
		internal int Releases;
		public void Dispose() => Interlocked.Increment(ref Releases);
	}

	[Fact]
	public void M04_PreviewIsSmall_ComparisonKeepsOriginalPixels_AndCancelDoesNotPublish() {
		_ = skia.Value;
		var dir = Directory.CreateTempSubdirectory("vdf-comparer-test-");
		try {
			string path = Path.Combine(dir.FullName, "source.png");
			using (var bmp = new SKBitmap(640, 480)) {
				bmp.Erase(SKColors.Purple);
				using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
				using var file = File.Create(path);
				encoded.SaveTo(file);
			}
			var item = new LargeThumbnailDuplicateItem(new DuplicateItemVM(new DuplicateItem { IsImage = true, Path = path }));
			item.PublishPreview(item.DecodePreview(default));
			try {
				Assert.NotNull(item.Thumbnail);
				Assert.InRange(item.Thumbnail.PixelSize.Width, 1, 320);
				Assert.InRange(item.Thumbnail.PixelSize.Height, 1, 160);
				using var original = item.DecodeFrame(0, 0, default);
				Assert.NotNull(original);
				Assert.Equal(new PixelSize(640, 480), original.PixelSize);
				var stopped = new CancellationToken(true);
				Assert.Throws<OperationCanceledException>(() => item.DecodeFrame(0, 1, stopped));
				Assert.Throws<OperationCanceledException>(() => item.DecodePreview(stopped));
			}
			finally { item.PublishPreview(null); }
			Assert.Null(item.Thumbnail);
		}
		finally { dir.Delete(true); }
	}

	[Fact]
	public void M04_AllFramePositionsRemainAvailableAndOffsetsAreClamped() {
		var row = new DuplicateItem {
			Path = "clip.mp4", Fps = 25, Duration = TimeSpan.FromSeconds(10),
			ThumbnailTimestamps = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(7)]
		};
		var item = new LargeThumbnailDuplicateItem(new DuplicateItemVM(row));
		Assert.Equal(2, item.FrameCount);
		Assert.Equal(TimeSpan.FromSeconds(1), item.FramePosition(0, 0));
		Assert.Equal(TimeSpan.FromSeconds(7.04), item.FramePosition(1, 1));
		Assert.Equal(TimeSpan.FromSeconds(6.96), item.FramePosition(1, -1));
		Assert.Equal(TimeSpan.Zero, item.FramePosition(0, -100));
		Assert.Equal(row.Duration, item.FramePosition(1, 100));
		Assert.Null(item.FramePosition(2, 0));
	}

	[Fact]
	public void M11_PackSwitchReleasesCacheWithoutInvalidatingSharedDisplayedRows() {
		_ = skia.Value;
		var dir = Directory.CreateTempSubdirectory("vdf-lease-test-");
		var pack = ThumbPack.Open(dir.FullName);
		var prior = ThumbCacheHelpers.Provider;
		try {
			ThumbCacheHelpers.Provider = pack;
			Avalonia.Media.Imaging.Bitmap Decode() {
				using var bmp = new SKBitmap(100, 100);
				bmp.Erase(SKColors.Green);
				using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
				using var stream = encoded.AsStream();
				return new Avalonia.Media.Imaging.Bitmap(stream);
			}
			using (pack.CacheDecoded("key", Decode())) { }
			var a = new DuplicateItemVM(new DuplicateItem()) { ThumbnailKey = "key" };
			var b = new DuplicateItemVM(new DuplicateItem()) { ThumbnailKey = "key" };
			a.BeginVisibleThumbnailLoad();
			b.BeginVisibleThumbnailLoad();
			Assert.NotNull(a.Thumbnail);
			Assert.Same(a.Thumbnail, b.Thumbnail);
			a.CancelVisibleThumbnailLoad();
			pack.Dispose();
			Assert.Null(a.Thumbnail);
			Assert.Null(pack.CacheDecoded("key", Decode()));
			Assert.Null(LRUBitmapCache.Instance.TryAcquire(pack.BitmapKey("key")));
			Assert.NotNull(b.Thumbnail);
			using var validation = new MemoryStream();
			b.Thumbnail.Save(validation);
			Assert.True(validation.Length > 0);
			b.CancelVisibleThumbnailLoad();
			Assert.Null(b.Thumbnail);
		}
		finally {
			ThumbCacheHelpers.Provider = prior;
			pack.Dispose();
			dir.Delete(true);
		}
	}

	[Fact]
	public void M11_EvictionKeepsDisplayedRowsAndDisposesLosingDecoderExactlyOnce() {
		var cache = new ThumbnailLru<Resource>(6, x => x.Bytes);
		var first = new Resource(5);
		var losing = new Resource(5);
		using var a = cache.Add((1, "key"), first);
		using var b = cache.Add((1, "key"), losing);
		Assert.Same(first, b.Value);
		Assert.Equal(1, losing.Releases);
		var other = new Resource(5);
		using (cache.Add((2, "key"), other)) { }
		Assert.Null(cache.TryAcquire((1, "key")));
		a.Dispose();
		Assert.Equal(0, first.Releases);
		cache.RemoveGeneration(1);
		Assert.Equal(0, other.Releases);
		b.Dispose();
		b.Dispose();
		Assert.Equal(1, first.Releases);
		cache.RemoveGeneration(2);
		Assert.Equal(1, other.Releases);
	}

	[Fact]
	public void M11_ConcurrentLoadsAndOversizeFramesAlwaysRelease() {
		var cache = new ThumbnailLru<Resource>(8, x => x.Bytes);
		var frames = Enumerable.Range(0, 1000).Select(i => new Resource(i % 5 == 0 ? 10 : 1)).ToArray();
		Parallel.For(0, frames.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => {
			using var lease = cache.Add((1, (i % 17).ToString()), frames[i]);
			Assert.Equal(0, lease.Value.Releases);
		});
		cache.RemoveGeneration(1);
		Assert.All(frames, frame => Assert.Equal(1, frame.Releases));
	}

	[Fact]
	public async Task M16_PrunesOrphansAndCancelsInflightDecodeWithoutAffectingSurvivors() {
		var cache = new ThumbnailCache(new SemaphoreSlim(2), 8, 128);
		await cache.GetAsync("a", _ => [1], default, "gone");
		await cache.GetAsync("b", _ => [2], default, "keep");
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var stale = cache.GetAsync("c", token => {
			started.SetResult();
			Assert.True(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
			token.ThrowIfCancellationRequested();
			return [3];
		}, default, "gone");
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
		cache.RemoveMissing(path => path == "keep");
		await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stale);
		Assert.Equal("b", Assert.Single(cache.Frames).Key);
	}

	[Fact]
	public async Task M16_MemoryPressureEvictsColdBytesWithoutChangingOutputOrNormalBudget() {
		bool pressure = false;
		var cache = new ThumbnailCache(new SemaphoreSlim(2), 8, 16, () => pressure);
		await cache.GetAsync("old", _ => new byte[12], default);
		pressure = true;
		byte[] bytes = [1, 2, 3, 4, 5];
		Assert.Same(bytes, await cache.GetAsync("large", _ => bytes, default));
		Assert.Empty(cache.Frames);
		pressure = false;
		Assert.Same(bytes, await cache.GetAsync("large", _ => bytes, default));
		Assert.Same(bytes, cache.Frames["large"]);
	}
}
