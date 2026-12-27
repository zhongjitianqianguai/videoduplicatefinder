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


using System.Reflection;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.Web.Services;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class WebThumbnailEfficiencyTests {
	[Fact]
	public async Task ConcurrentRequestsShareDecode_OneViewerCanCancel_AndByteEvictionKeepsHotItems() {
		var cache = new ThumbnailCache(new SemaphoreSlim(2), 4, 6);
		using var release = new ManualResetEventSlim(false);
		using var stop = new CancellationTokenSource();
		int starts = 0;
		byte[] Decode(CancellationToken token) {
			Interlocked.Increment(ref starts);
			Assert.True(release.Wait(TimeSpan.FromSeconds(5), token));
			return [1, 2, 3];
		}
		var a = cache.GetAsync("same", Decode, stop.Token);
		var b = cache.GetAsync("same", Decode, default);
		stop.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await a);
		release.Set();
		Assert.Equal(new byte[] { 1, 2, 3 }, await b);
		Assert.Equal(1, starts);
		await cache.GetAsync("other", Decode, default);
		await cache.GetAsync("same", Decode, default);
		await cache.GetAsync("third", Decode, default);
		Assert.Equal(3, starts);
		Assert.True(cache.Frames.ContainsKey("same"));
		Assert.False(cache.Frames.ContainsKey("other"));
		Assert.True(cache.Frames.ContainsKey("third"));
		cache.Clear();
		Assert.Empty(cache.Frames);
	}

	[Fact]
	public async Task FinalViewerCancelStopsDecoderAndFailedRequestsCanBeRetried() {
		var cache = new ThumbnailCache(new SemaphoreSlim(1), 4, 64);
		using var stop = new CancellationTokenSource();
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var decode = cache.GetAsync("same", token => {
			started.SetResult();
			if (token.WaitHandle.WaitOne(5000)) canceled.SetResult();
			token.ThrowIfCancellationRequested();
			return [1];
		}, stop.Token);
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
		stop.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await decode);
		await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Null(await cache.GetAsync("same", _ => null, default));
		Assert.Equal(new byte[] { 7 }, await cache.GetAsync("same", _ => [7], default));
	}

	[Fact]
	public async Task PressureTrimsBothCachesAndPreservesNormalCapacityAndLruOrder() {
		using var decoders = new SemaphoreSlim(1);
		var hq = new ThumbnailCache(decoders, 4, 16);
		var full = new ThumbnailCache(decoders, 4, 16);
		foreach (var cache in new[] { hq, full }) {
			await cache.GetAsync("hot", _ => new byte[4], default);
			await cache.GetAsync("cold", _ => new byte[12], default);
			Assert.Equal(2, cache.Frames.Count);
			await cache.GetAsync("hot", _ => throw new Exception("Unexpected decode"), default);
		}
		ThumbnailCache.TrimUnderPressure(hq, full);
		foreach (var cache in new[] { hq, full }) {
			Assert.Equal("hot", Assert.Single(cache.Frames).Key);
			await cache.GetAsync("new", _ => new byte[12], default);
			Assert.Equal(2, cache.Frames.Count);
		}
	}

	[Fact]
	public async Task BatchMove_UpdatesSnapshotAndLookupForOverlappingRowsWithoutDroppingFailures() {
		var root = Directory.CreateTempSubdirectory("vdf-web-batch-");
		try {
			using var svc = new ScanService(new WebSettingsService());
			svc.Settings.CustomDatabaseFolder = root.FullName;
			Assert.True(DatabaseUtils.LoadDatabase(root.FullName, false));
			var engine = (ScanEngine)typeof(ScanService).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc)!;
			var g1 = Guid.NewGuid();
			var g2 = Guid.NewGuid();
			DuplicateItem Add(Guid id, string name) {
				var row = new DuplicateItem { Path = Path.Combine(root.FullName, name), GroupId = id };
				engine.Duplicates.Add(row);
				return row;
			}
			var ok = Add(g1, "ok.mp4");
			Add(g2, "ok.mp4");
			var missing = Add(g1, "missing.mp4");
			var keeper = Add(g1, "keep.mp4");
			var singleton = Add(g2, "singleton.mp4");
			File.WriteAllText(ok.Path, "data");
			svc.RemoveFromResults([]);
			Assert.Same(ok, svc.FindResult(ok.Path));
			var snapshot = svc.Duplicates;
			var version = svc.ResultsVersion;
			var result = await svc.MoveItemsAsync([ok, missing], Path.Combine(root.FullName, "moved"));
			Assert.Equal(1, result.Done);
			Assert.Equal(1, result.Failed);
			Assert.True(svc.ResultsVersion > version);
			Assert.Equal(5, snapshot.Count);
			Assert.Equal(2, svc.Duplicates.Count);
			Assert.Null(svc.FindResult(ok.Path));
			Assert.Null(svc.FindResult(singleton.Path));
			Assert.Same(missing, svc.FindResult(missing.Path));
			Assert.Same(keeper, svc.FindResult(keeper.Path));
			svc.Reset();
			Assert.Null(svc.FindResult(keeper.Path));
		}
		finally {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			DatabaseUtils.InvalidateLoadedDatabaseState();
			root.Delete(true);
		}
	}
}
