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

using System.Security.Cryptography;
using VDF.Core.FFTools;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

[Collection("Ffmpeg")]
public class BgraFrameExtractionTests {
	readonly FfmpegFixture _fixture;

	public BgraFrameExtractionTests(FfmpegFixture fixture) => _fixture = fixture;

	[SkippableFact]
	public async Task GrayReviewBatchPreservesSingleFramePixelsAndTimestampOrder() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		var positions = new[] { TimeSpan.FromSeconds(.15), TimeSpan.FromSeconds(.75), TimeSpan.FromSeconds(1.5) };
		var frames = await FfmpegEngine.ExtractGrayFramesAsync(_fixture.H264_8bit!, positions, 128, 72);
		Assert.NotNull(frames);
		Assert.Equal(positions.Length, frames.Count);
		for (int i = 0; i < positions.Length; i++) {
			var frame = await FfmpegEngine.ExtractGrayFrameAsync(_fixture.H264_8bit!, positions[i], 128, 72);
			Assert.NotNull(frame);
			Assert.Equal(128 * 72, frame.Length);
			Assert.Equal(frame, frames[i]);
		}
	}

	[SkippableFact]
	public async Task ExtractBgraFrames_Returns21FramesAndBuildsContactSheet() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		const int frameWidth = 160;
		const int frameHeight = 90;
		var positions = Enumerable.Range(1, 21)
			.Select(index => TimeSpan.FromSeconds(index * 2 / 22d)).ToList();
		string quotedPath = Path.Combine(_fixture.TempDir, "中文 owner's h264 sample.mp4");
		File.Copy(_fixture.H264_8bit!, quotedPath, overwrite: true);

		List<byte[]>? frames = await FfmpegEngine.ExtractBgraFramesAsync(
			quotedPath, positions, frameWidth, frameHeight);

		Assert.NotNull(frames);
		Assert.Equal(21, frames.Count);
		Assert.All(frames, frame => Assert.Equal(frameWidth * frameHeight * 4, frame.Length));
		Assert.True(frames.Select(SHA256.HashData).Select(Convert.ToHexString).Distinct().Count() > 10);

		byte[] contactSheet = BuildContactSheet(frames, frameWidth, frameHeight, columns: 3);
		byte[]? jpeg = FfmpegEngine.EncodeJpegFromBgra(
			contactSheet, frameWidth * 3, frameHeight * 7);
		Assert.NotNull(jpeg);
		Assert.True(jpeg.Length > 2);
		Assert.Equal(0xFF, jpeg[0]);
		Assert.Equal(0xD8, jpeg[1]);
	}

	static byte[] BuildContactSheet(IReadOnlyList<byte[]> frames, int width, int height, int columns) {
		int rows = (frames.Count + columns - 1) / columns;
		int sheetWidth = checked(width * columns);
		var result = new byte[checked(sheetWidth * height * rows * 4)];
		for (int frameIndex = 0; frameIndex < frames.Count; frameIndex++) {
			int destinationX = frameIndex % columns * width;
			int destinationY = frameIndex / columns * height;
			for (int row = 0; row < height; row++)
				Buffer.BlockCopy(frames[frameIndex], row * width * 4,
					result, ((destinationY + row) * sheetWidth + destinationX) * 4, width * 4);
		}
		return result;
	}
}
