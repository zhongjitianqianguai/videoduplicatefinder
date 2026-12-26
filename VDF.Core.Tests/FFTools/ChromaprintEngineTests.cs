// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools;

public class ChromaprintEngineTests {
	[Fact]
	public void CanceledAudioExtraction_DoesNotPersistAFailedFingerprint() {
		var entry = new FileEntry { Path = Path.Combine(Path.GetTempPath(), "unused-audio.mp4") };
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Assert.ThrowsAny<OperationCanceledException>(() => ScanEngine.ExtractAudioFingerprint(entry, cancellation.Token));
		Assert.Null(entry.AudioFingerprint);
		Assert.Equal(default(EntryFlags), entry.Flags);
	}

	[Fact]
	public void ExtractFingerprint_AlreadyCanceled_ThrowsOperationCanceledException() {
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();

		Assert.ThrowsAny<OperationCanceledException>(() =>
			ChromaprintEngine.ExtractFingerprint("unused.mp4", false, cancellation.Token));
	}

	[Fact]
	public void ReadChunkWithTimeout_ThrowsWhenStreamMakesNoProgress() {
		using var stream = new DelayedReadStream(TimeSpan.FromMilliseconds(200));
		using var cancellation = new CancellationTokenSource();
		var stopwatch = System.Diagnostics.Stopwatch.StartNew();

		Assert.Throws<TimeoutException>(() => ChromaprintEngine.ReadChunkWithTimeout(
			stream, new byte[32], cancellation.Token, TimeSpan.FromMilliseconds(30)));
		Assert.True(stream.ReadToken.IsCancellationRequested);
		Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
	}

	[Fact]
	public async Task ReadChunkWithTimeout_PropagatesCancellation() {
		using var stream = new DelayedReadStream(TimeSpan.FromSeconds(5));
		using var cancellation = new CancellationTokenSource();
		Task<int> read = Task.Run(() => ChromaprintEngine.ReadChunkWithTimeout(
			stream, new byte[32], cancellation.Token, TimeSpan.FromSeconds(2)));
		await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
		cancellation.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
		Assert.True(stream.ReadToken.IsCancellationRequested);
	}

	sealed class DelayedReadStream(TimeSpan delay) : Stream {
		public CancellationToken ReadToken { get; private set; }
		public TaskCompletionSource<bool> ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() => throw new NotSupportedException();
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
			ReadToken = cancellationToken;
			ReadStarted.TrySetResult(true);
			await Task.Delay(delay, cancellationToken);
			return 0;
		}
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}
}
