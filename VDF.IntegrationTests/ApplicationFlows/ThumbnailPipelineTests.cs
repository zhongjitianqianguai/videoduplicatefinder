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

using VDF.Core;
using VDF.Core.ViewModels;
using VDF.GUI.Utils;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class ThumbnailPipelineTests : IDisposable {
	readonly string directory = Directory.CreateTempSubdirectory("vdf-thumbnail-pipeline-").FullName;
	public void Dispose() => Directory.Delete(directory, true);

	[Fact]
	public void SmallAppendsAreVisibleToReadersAndPublishedBeforeTheirIndex() {
		var pack = ThumbPack.Open(directory);
		try {
			for (int i = 0; i < 20; i++)
				Assert.Equal(((long)i, 1), pack.AppendIfMissing(i.ToString(), output => output.WriteByte((byte)i)));
			using (var last = pack.OpenKey("19"))
				Assert.Equal(19, last!.ReadByte());
			pack.AppendIfMissing("extra", output => output.WriteByte(20));
			pack.FlushIndex();
			using var file = new FileStream(Path.Combine(directory, "thumbs.pack"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			Assert.Equal(21, file.Length);
			file.Position = 20;
			Assert.Equal(20, file.ReadByte());
		}
		finally { pack.Dispose(); }
	}

	[Fact]
	public void F13_RamKeysAreUniqueAcrossProvidersWhilePersistedKeysStayStable() {
		var first = ThumbPack.Open(directory);
		var key = first.BitmapKey("same-path-width");
		try { first.AppendIfMissing(key.Key, stream => stream.WriteByte(1)); }
		finally { first.Dispose(); }
		var next = ThumbPack.Open(directory);
		try {
			Assert.NotEqual(key, next.BitmapKey(key.Key));
			Assert.True(next.Contains(key.Key));
		}
		finally { next.Dispose(); }
	}

	[Fact]
	public async Task F13_EncodingDoesNotBlockReadsAndSameKeyWritesOnlyOnce() {
		var pack = ThumbPack.Open(directory);
		using var resume = new ManualResetEventSlim();
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		int calls = 0;
		void Encode(Stream target) {
			Interlocked.Increment(ref calls);
			started.TrySetResult();
			if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
			target.Write(new byte[] { 4, 5 });
		}
		try {
			pack.AppendIfMissing("old", stream => stream.WriteByte(1));
			var first = Task.Run(() => pack.AppendIfMissing("new", Encode));
			await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var other = Task.Run(() => pack.AppendIfMissing("new", Encode));
			try {
				int previous = await Task.Run(() => {
					using var stream = pack.OpenKey("old");
					return stream!.ReadByte();
				}).WaitAsync(TimeSpan.FromSeconds(3));
				Assert.Equal(1, previous);
				Assert.False(pack.Contains("new"));
			}
			finally { resume.Set(); }
			Assert.Equal((1L, 2), await first);
			Assert.Equal((1L, 2), await other);
			Assert.Equal(1, calls);
		}
		finally {
			resume.Set();
			pack.Dispose();
		}
	}

	[Fact]
	public void F13_CanceledEmptyAndTruncatedWritesAreRetryable() {
		using var cancellation = new CancellationTokenSource();
		var pack = ThumbPack.Open(directory);
		try {
			Assert.ThrowsAny<OperationCanceledException>(() => pack.AppendIfMissing("key", stream => {
				stream.WriteByte(1);
				cancellation.Cancel();
			}, cancellation.Token));
			Assert.False(pack.Contains("key"));
			Assert.Equal((0L, 0), pack.AppendIfMissing("key", _ => { }));
			Assert.False(pack.Contains("key"));
			Assert.Equal((0L, 2), pack.AppendIfMissing("key", stream => stream.Write(new byte[] { 1, 2 })));
		}
		finally { pack.Dispose(); }
		File.WriteAllBytes(Path.Combine(directory, "thumbs.pack"), []);
		pack = ThumbPack.Open(directory);
		try {
			Assert.False(pack.TryGetReadableEntry("key", out _, out _));
			Assert.Equal((0L, 1), pack.AppendIfMissing("key", stream => stream.WriteByte(3)));
			pack.ReportFailedDecode(0, 1);
			Assert.Null(pack.OpenKey("key"));
			Assert.Equal((1L, 1), pack.AppendIfMissing("key", stream => stream.WriteByte(3)));
			pack.ReportFailedDecode(0, 1);
			using var restored = pack.OpenKey("key");
			Assert.Equal(3, restored!.ReadByte());
		}
		finally { pack.Dispose(); }
	}

	[Fact]
	public void F13_RawFramesReleaseOnlyAfterSuccessfulPackAndRespectWidthAndRetry() {
		var row = new DuplicateItem { ThumbnailWidth = 100 };
		bool packed = false;
		row.ThumbnailsUpdated = () => row.HasPackedThumbnail = () => packed;
		row.SetThumbnails([[1, 2]], [TimeSpan.Zero]);
		Assert.NotEmpty(row.ImageList);
		Assert.True(ScanEngine.ShouldRetryThumbnails(row, null, 100));
		packed = true;
		row.SetThumbnails([[1, 2]], [TimeSpan.Zero]);
		Assert.Empty(row.ImageList);
		Assert.False(ScanEngine.ShouldRetryThumbnails(row, null, 100));
		Assert.True(ScanEngine.ShouldRetryThumbnails(row, null, 200));
		packed = false;
		Assert.True(ScanEngine.ShouldRetryThumbnails(row, null, 100));
		packed = true;
		row.ThumbnailsUpdated += () => Assert.NotEmpty(row.ImageList);
		row.SetThumbnails([[1, 2]], [TimeSpan.Zero]);
		Assert.NotEmpty(row.ImageList);
	}

	[Fact]
	public async Task F13_SessionChangeWaitsForPriorPreviewAndNewGenerationCanRun() {
		var scanner = new ScanEngine { NoThumbnailImage = [1] };
		scanner.Settings.IncludeNonExistingFiles = true;
		var row = new DuplicateItem { Path = Path.Combine(directory, "absent.mp4") };
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		bool ended = false;
		row.ThumbnailsUpdated = () => {
			started.TrySetResult();
			if (!row.ThumbnailCancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
			ended = true;
			row.ThumbnailCancellation.ThrowIfCancellationRequested();
		};
		var prior = scanner.RetrieveThumbnailsForItems([row]);
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
		await scanner.CancelThumbnailWorkAsync().WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(ended);
		await prior;
		Assert.True(ScanEngine.ShouldRetryThumbnails(row, scanner.NoThumbnailImage));
		int writes = 0;
		row.ThumbnailsUpdated = () => writes++;
		await scanner.RetrieveThumbnailsForItems([row]);
		Assert.Equal(1, writes);
	}
}
