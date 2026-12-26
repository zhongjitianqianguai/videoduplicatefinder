// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public sealed class AiUpscaleCacheTests : IDisposable {
	readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("vdf-audio-batch-");

	string Video(string name) {
		var path = Path.Combine(folder.FullName, name);
		File.WriteAllText(path, "sample");
		return path;
	}

	[Fact]
	public async Task SharesInFlightAndCompletedAudioUntilIdentityChanges() {
		string path = Video("common.mp4");
		int calls = 0;
		using var ready = new ManualResetEventSlim();
		var cache = new AiUpscaleAnalysisCache(8192, (_, token) => {
			Interlocked.Increment(ref calls);
			if (!ready.Wait(TimeSpan.FromSeconds(5), token)) throw new TimeoutException();
			return [1, 2, 3];
		});
		var jobs = Enumerable.Range(0, 10).Select(_ => cache.GetAudioFingerprintAsync(path, default)).ToList();
		ready.Set();
		var values = await Task.WhenAll(jobs);
		Assert.All(values, value => Assert.Same(values[0], value));
		Assert.Same(values[0], await cache.GetAudioFingerprintAsync(path, default));
		Assert.Equal(1, calls);

		File.AppendAllText(path, "replacement");
		Assert.NotSame(values[0], await cache.GetAudioFingerprintAsync(path, default));
		File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
		await cache.GetAudioFingerprintAsync(path, default);
		Assert.Equal(3, calls);
	}

	[Fact]
	public async Task EvictsFailedNullAndOversizedFingerprints() {
		string path = Video("retry.mp4");
		int calls = 0;
		var cache = new AiUpscaleAnalysisCache(8192, (_, _) => ++calls switch {
			1 => throw new IOException("temporarily unavailable"),
			2 => null,
			3 => new uint[8192],
			_ => [1, 2, 3]
		});
		await Assert.ThrowsAsync<IOException>(() => cache.GetAudioFingerprintAsync(path, default));
		Assert.Null(await cache.GetAudioFingerprintAsync(path, default));
		Assert.Equal(8192, (await cache.GetAudioFingerprintAsync(path, default))!.Length);
		Assert.Equal(3, (await cache.GetAudioFingerprintAsync(path, default))!.Length);
		await cache.GetAudioFingerprintAsync(path, default);
		Assert.Equal(4, calls);
	}

	[Fact]
	public async Task EvictsOldestCompletedEndpointAtBudget() {
		string first = Video("a.mp4"), second = Video("b.mp4");
		int calls = 0;
		var cache = new AiUpscaleAnalysisCache(7000, (_, _) => {
			calls++;
			return new uint[1024];
		});
		await cache.GetAudioFingerprintAsync(first, default);
		await cache.GetAudioFingerprintAsync(second, default);
		await cache.GetAudioFingerprintAsync(first, default);
		Assert.Equal(3, calls);
	}

	public void Dispose() => folder.Delete(recursive: true);
}
