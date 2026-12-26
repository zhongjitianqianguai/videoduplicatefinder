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

using VDF.CLI.Output;

namespace VDF.CLI.Tests.Output;

public sealed class VideoReviewFeatureCacheTests : IDisposable {
	readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"vdf-review-cache-{Guid.NewGuid():N}");

	public VideoReviewFeatureCacheTests() => Directory.CreateDirectory(_tempDir);

	[Fact]
	public void SaveAndLoad_RoundTripsFramesAndContactSheet() {
		var cache = new VideoReviewFeatureCache(_tempDir);
		var identity = CreateIdentity(fileSize: 123_456, lastWriteTimeUtcTicks: 638_900_000_000_000_000, algorithmVersion: 3);
		var expected = CreateEntry(identity);

		cache.Save(expected);
		var actual = cache.Load(identity);

		Assert.NotNull(actual);
		Assert.Equal(identity, actual.Identity);
		Assert.Equal(expected.ContactSheetJpeg, actual.ContactSheetJpeg);
		Assert.Equal(VideoReviewFeatureCache.FrameCount, actual.GrayFrames.Count);
		for (int index = 0; index < VideoReviewFeatureCache.FrameCount; index++)
			Assert.Equal(expected.GrayFrames[index], actual.GrayFrames[index]);
		Assert.Single(Directory.GetFiles(_tempDir, "*.vdf-review-cache"));
		Assert.Equal(expected.ContactSheetJpeg,
			File.ReadAllBytes(cache.GetContactSheetFilePath(identity)));
		Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
	}

	[Fact]
	public void Load_ChangedIdentityFields_AreCacheMisses() {
		var cache = new VideoReviewFeatureCache(_tempDir);
		var identity = CreateIdentity(fileSize: 100, lastWriteTimeUtcTicks: 638_900_000_000_000_000, algorithmVersion: 1);
		cache.Save(CreateEntry(identity));

		Assert.Null(cache.Load(CreateIdentity(101, identity.LastWriteTimeUtcTicks, identity.AlgorithmVersion)));
		Assert.Null(cache.Load(CreateIdentity(identity.FileSize, identity.LastWriteTimeUtcTicks + 1, identity.AlgorithmVersion)));
		Assert.Null(cache.Load(CreateIdentity(identity.FileSize, identity.LastWriteTimeUtcTicks, identity.AlgorithmVersion + 1)));
	}

	[Fact]
	public void Load_MissingContactSheet_RestoresItWithoutSourceMedia() {
		var cache = new VideoReviewFeatureCache(_tempDir);
		var identity = CreateIdentity(100, 638_900_000_000_000_000, 1);
		var entry = CreateEntry(identity);
		cache.Save(entry);
		string contactSheetPath = cache.GetContactSheetFilePath(identity);
		File.Delete(contactSheetPath);

		var loaded = cache.Load(identity);

		Assert.NotNull(loaded);
		Assert.Equal(entry.ContactSheetJpeg, File.ReadAllBytes(contactSheetPath));
	}

	[Fact]
	public void Save_SamePathWithNewIdentity_AtomicallyReplacesOldEntry() {
		var cache = new VideoReviewFeatureCache(_tempDir);
		var oldIdentity = CreateIdentity(fileSize: 100, lastWriteTimeUtcTicks: 638_900_000_000_000_000, algorithmVersion: 1);
		var newIdentity = CreateIdentity(fileSize: 200, lastWriteTimeUtcTicks: 638_900_000_000_000_001, algorithmVersion: 2);
		cache.Save(CreateEntry(oldIdentity));

		cache.Save(CreateEntry(newIdentity));

		Assert.Null(cache.Load(oldIdentity));
		Assert.NotNull(cache.Load(newIdentity));
		Assert.Single(Directory.GetFiles(_tempDir, "*.vdf-review-cache"));
		Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void Load_TruncatedOrCorruptCache_IsMissAndLeavesCacheFile(bool truncate) {
		var cache = new VideoReviewFeatureCache(_tempDir);
		var identity = CreateIdentity(fileSize: 100, lastWriteTimeUtcTicks: 638_900_000_000_000_000, algorithmVersion: 1);
		cache.Save(CreateEntry(identity));
		string cachePath = cache.GetCacheFilePath(identity);
		byte[] bytes = File.ReadAllBytes(cachePath);
		if (truncate)
			File.WriteAllBytes(cachePath, bytes[..(bytes.Length / 2)]);
		else {
			bytes[bytes.Length / 2] ^= 0x5a;
			File.WriteAllBytes(cachePath, bytes);
		}
		long damagedLength = new FileInfo(cachePath).Length;

		Assert.Null(cache.Load(identity));
		Assert.True(File.Exists(cachePath));
		Assert.Equal(damagedLength, new FileInfo(cachePath).Length);
	}

	VideoReviewFileIdentity CreateIdentity(long fileSize, long lastWriteTimeUtcTicks, int algorithmVersion) =>
		VideoReviewFileIdentity.Create(
			Path.Combine(_tempDir, "video.mp4"), fileSize, lastWriteTimeUtcTicks, algorithmVersion);

	static VideoReviewFeatureCacheEntry CreateEntry(VideoReviewFileIdentity identity) {
		var frames = Enumerable.Range(0, VideoReviewFeatureCache.FrameCount)
			.Select(frameIndex => Enumerable.Range(0, VideoReviewFeatureCache.FrameByteLength)
				.Select(pixelIndex => (byte)((frameIndex * 17 + pixelIndex * 3) & 0xff))
				.ToArray())
			.ToArray();
		byte[] contactSheetJpeg = [0xff, 0xd8, 0xff, 0xe0, 1, 2, 3, 4, 0xff, 0xd9];
		return new VideoReviewFeatureCacheEntry(identity, frames, contactSheetJpeg);
	}

	public void Dispose() {
		if (Directory.Exists(_tempDir))
			Directory.Delete(_tempDir, recursive: true);
	}
}
