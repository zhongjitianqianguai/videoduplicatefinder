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

using VDF.Core.FFTools;
using VDF.Core;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;
using System.Diagnostics;

namespace VDF.IntegrationTests.FFTools;

[Collection("Ffmpeg")]
public class GrayBytesParityTests {
	readonly FfmpegFixture _fixture;

	public GrayBytesParityTests(FfmpegFixture fixture) => _fixture = fixture;

	byte[]? ExtractGrayBytes(string file, bool native) {
		FfmpegEngine.UseNativeBinding = native;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		return FfmpegEngine.GetThumbnail(new FfmpegSettings {
			File = file,
			Position = TimeSpan.FromSeconds(1),
			GrayScale = 1,
		}, extendedLogging: false);
	}

	[SkippableFact]
	public void GrayBytes_NativeVsProcess_H264_ProduceSimilarResults() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		var nativeBytes = ExtractGrayBytes(_fixture.H264_8bit!, native: true);
		var processBytes = ExtractGrayBytes(_fixture.H264_8bit!, native: false);

		Assert.NotNull(nativeBytes);
		Assert.NotNull(processBytes);
		Assert.Equal(1024, nativeBytes.Length);
		Assert.Equal(1024, processBytes.Length);

		float diff = GrayBytesUtils.PercentageDifference(nativeBytes, processBytes);
		Assert.True(diff < 0.05f,
			$"Native vs process graybytes differ by {diff:P2}, expected < 5%");
	}

	[SkippableFact]
	public void GrayBytes_NativeVsProcess_HEVC10bit_ProduceSimilarResults() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.HEVC_10bit == null, "HEVC 10-bit test video not generated (libx265 unavailable?)");

		using var guard = new FfmpegStaticStateGuard();
		var nativeBytes = ExtractGrayBytes(_fixture.HEVC_10bit!, native: true);
		var processBytes = ExtractGrayBytes(_fixture.HEVC_10bit!, native: false);

		Assert.NotNull(nativeBytes);
		Assert.NotNull(processBytes);
		Assert.Equal(1024, nativeBytes.Length);
		Assert.Equal(1024, processBytes.Length);

		float diff = GrayBytesUtils.PercentageDifference(nativeBytes, processBytes);
		Assert.True(diff < 0.05f,
			$"Native vs process graybytes differ by {diff:P2} for 10-bit HEVC, expected < 5%");
	}

	[SkippableFact]
	public void GrayBytes_ProcessMode_SameInput_ProducesIdenticalOutput() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		var run1 = ExtractGrayBytes(_fixture.H264_8bit!, native: false);
		var run2 = ExtractGrayBytes(_fixture.H264_8bit!, native: false);

		Assert.NotNull(run1);
		Assert.NotNull(run2);
		Assert.Equal(run1, run2);
	}

	[SkippableFact]
	public void GrayBytes_NativeMode_SameInput_ProducesIdenticalOutput() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");

		using var guard = new FfmpegStaticStateGuard();
		var run1 = ExtractGrayBytes(_fixture.H264_8bit!, native: true);
		var run2 = ExtractGrayBytes(_fixture.H264_8bit!, native: true);

		Assert.NotNull(run1);
		Assert.NotNull(run2);
		Assert.Equal(run1, run2);
	}

	[SkippableFact]
	public void GetGrayBytesFromVideo_BrightCacheAndNewBlackFrame_RemainsUsable() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		string blackClip = GenerateBlackClip();
		var entry = CreateEntry(blackClip);
		byte[] brightFrame = Enumerable.Repeat((byte)128, 32 * 32).ToArray();
		entry.grayBytes.Add(0.5d, brightFrame);
		entry.PHashes.Add(0.5d, null);
		List<float> positions = [0.25f, 0.75f];

		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 2d, false));
		Assert.False(entry.Flags.Has(EntryFlags.TooDark));
		Assert.Equal(2, entry.grayBytes.Count);
		Assert.Equal(2, entry.PHashes.Count);
		Assert.Same(brightFrame, entry.grayBytes[0.5d]);

		entry.Flags.Set(EntryFlags.TooDark);
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 2d, false));
		Assert.False(entry.Flags.Has(EntryFlags.TooDark));
	}

	[SkippableFact]
	public void GetGrayBytesFromVideo_AllBlackFrames_AreStillExcluded() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		string blackClip = GenerateBlackClip();
		var entry = CreateEntry(blackClip);

		Assert.False(FfmpegEngine.GetGrayBytesFromVideo(entry, [0.25f, 0.75f], 2d, false));
		Assert.True(entry.Flags.Has(EntryFlags.TooDark));
		Assert.Equal(2, entry.grayBytes.Count);
	}

	string GenerateBlackClip() {
		string path = Path.Combine(_fixture.TempDir, $"black_{Guid.NewGuid():N}.mkv");
		var startInfo = new ProcessStartInfo {
			FileName = FfmpegEngine.FFmpegPath,
			UseShellExecute = false,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		foreach (string argument in new[] {
			"-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=64x64:r=2:d=2",
			"-frames:v", "4", "-c:v", "ffv1", "-pix_fmt", "yuv420p", "-y", path
		})
			startInfo.ArgumentList.Add(argument);
		using var process = Process.Start(startInfo)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, $"Failed to generate black test clip: {error}");
		return path;
	}

	static FileEntry CreateEntry(string path) => new(path) {
		mediaInfo = new MediaInfo {
			Duration = TimeSpan.FromSeconds(2),
			Streams = []
		}
	};
}
