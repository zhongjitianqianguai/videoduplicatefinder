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
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.ViewModels;
using VDF.GUI.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

[Collection("Ffmpeg")]
public sealed class VideoBatchTests(FfmpegFixture fixture) {
	[SkippableFact]
	public void F13_SameLengthCorruptJpegIsReplacedBeforeReleasingFreshFrames() {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		Skip.If(fixture.H264_8bit == null, "No H264 encoder");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		var valid = FfmpegEngine.ExtractThumbnailJpeg(fixture.H264_8bit!, TimeSpan.FromSeconds(1), 100);
		Assert.NotNull(valid);
		var pack = ThumbPack.Open(Path.Combine(fixture.TempDir, "same-length-pack"));
		try {
			var damaged = new byte[valid.Length];
			damaged[0] = damaged[^2] = 255;
			damaged[1] = 216;
			damaged[^1] = 217;
			pack.AppendIfMissing("key", stream => stream.Write(damaged));
			int encodes = 0;
			void Write(Stream target) {
				encodes++;
				target.Write(valid);
			}
			var replaced = pack.AppendIfMissing("key", Write, default, verifyJpeg: true);
			Assert.Equal(((long)damaged.Length, valid.Length), replaced);
			Assert.Equal(replaced, pack.AppendIfMissing("key", Write, default, verifyJpeg: true));
			Assert.Equal(1, encodes);
			using var stream = pack.OpenKey("key");
			var read = new byte[valid.Length];
			stream!.ReadExactly(read);
			Assert.Equal(valid, read);
		}
		finally { pack.Dispose(); }
	}

	[SkippableTheory]
	[InlineData("h264")]
	[InlineData("hevc")]
	[InlineData("vp9")]
	public void F10_FiveFrameBatchMatchesIndependentGrayHashAndJpegSamples(string codec) {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		var file = codec switch { "h264" => fixture.H264_8bit, "hevc" => fixture.HEVC_10bit, _ => fixture.VP9 };
		Skip.If(file == null, $"No {codec} encoder");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		var info = FFProbeEngine.GetMediaInfo(file!, false);
		Assert.NotNull(info);
		Assert.True(FfmpegEngine.SupportsIndependentSeeks(info));
		var entry = new FileEntry(file!) { mediaInfo = info };
		float position = 0;
		var samples = Enumerable.Range(0, 5).Select(_ => position += 1f / 6).ToList();
		var times = samples.Select(p => TimeSpan.FromSeconds(entry.GetGrayBytesIndex(p))).ToArray();
		var gray = FfmpegEngine.TryVideoBatch(file!, times, true, 0, default);
		var jpeg = FfmpegEngine.TryVideoBatch(file!, times, false, 100, default);
		Assert.NotNull(gray);
		Assert.NotNull(jpeg);
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, samples, 0, false));
		for (int i = 0; i < times.Length; i++) {
			var expected = FfmpegEngine.GetThumbnail(new FfmpegSettings { File = file!, Position = times[i], GrayScale = 1 }, false);
			Assert.NotNull(expected);
			Assert.Equal(expected, gray[i]);
			double key = entry.GetGrayBytesIndex(samples[i]);
			Assert.Equal(expected, entry.grayBytes[key]);
			Assert.Equal(VDF.Core.pHash.PerceptualHash.ComputePHashFromGray32x32(expected), entry.PHashes[key]);
			Assert.Equal(FfmpegEngine.ExtractThumbnailJpeg(file!, times[i], 100), jpeg[i]);
		}
	}

	[SkippableFact]
	public async Task F10_PreviousSamplesAndPreviewTimesRetainTheirIndependentDurationLimits() {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		Skip.If(fixture.H264_8bit == null, "No H264 encoder");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		var file = fixture.H264_8bit!;
		var entry = new FileEntry(file) { mediaInfo = FFProbeEngine.GetMediaInfo(file, false) };
		List<float> samples = [0.25f, 0.5f, 0.75f];
		var cached = Enumerable.Repeat((byte)117, 1024).ToArray();
		entry.grayBytes.Add(0.25, cached);
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, samples, 1d, false));
		Assert.Same(cached, entry.grayBytes[0.25]);
		Assert.Equal(FfmpegEngine.GetThumbnail(new FfmpegSettings {
			File = file, Position = TimeSpan.FromSeconds(0.75), GrayScale = 1 }, false), entry.grayBytes[0.75]);
		var scanner = new ScanEngine { Settings = new Settings { ThumbnailCount = 3, MaxSamplingDurationSeconds = 1 } };
		var row = new DuplicateItem(entry, 0, Guid.NewGuid(), DuplicateFlags.None);
		var other = row.CloneForGroup(Guid.NewGuid());
		await scanner.RetrieveThumbnailsForItems([row, other]);
		Assert.Equal(new[] { 0.5, 1, 1.5 }, row.ThumbnailTimestamps.Select(t => t.TotalSeconds));
		Assert.Equal(3, row.ImageList.Count);
		Assert.Same(row.ImageList[0], other.ImageList[0]);
	}

	[Fact]
	public void F10_InvalidBatchesAndIncompatibleSettingsKeepThePerPositionPath() {
		using var guard = new FfmpegStaticStateGuard();
		Assert.Null(FfmpegEngine.SplitBatch(new byte[1024], 2, true));
		Assert.Null(FfmpegEngine.SplitBatch([255,216,255,217,255,216], 2, false));
		Assert.Null(FfmpegEngine.SplitBatch([255,216,255,217,0], 1, false));
		FfmpegEngine.CustomFFArguments = "-vf hflip";
		Assert.Null(FfmpegEngine.TryVideoBatch("video.mp4", [TimeSpan.Zero, TimeSpan.FromSeconds(1)],
			true, 0, default));
		FfmpegEngine.CustomFFArguments = "";
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.auto;
		FfmpegEngine.BeginHardwareAccelerationSession();
		Assert.Null(FfmpegEngine.TryVideoBatch("video.mp4", [TimeSpan.Zero, TimeSpan.FromSeconds(1)],
			true, 0, default));
	}

	[SkippableTheory]
	[InlineData(24)]
	[InlineData(30)]
	public void F10_MillisecondTimeBaseAndSubMicrosecondSampleLimitMatchIndependentSeeks(int fps) {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		var file = Path.Combine(fixture.TempDir, $"timescale-{fps}.mp4");
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) {
			CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
		};
		foreach (var argument in new[] {
			"-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"nullsrc=size=32x32:rate={fps}:duration=2",
			"-vf", "geq=lum='16+mod(N*8,220)':cb=128:cr=128", "-c:v", "libx264", "-threads", "1",
			"-bf", "0", "-video_track_timescale", "1000", "-crf", "0", "-y", file
		}) psi.ArgumentList.Add(argument);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
		float position = 0;
		var samples = Enumerable.Range(0, 5).Select(_ => position += 1f / 6).ToList();
		foreach (double limit in new[] { 0, 1.5000015 }) {
			var entry = new FileEntry(file) { mediaInfo = FFProbeEngine.GetMediaInfo(file, false) };
			Assert.True(FfmpegEngine.SupportsIndependentSeeks(entry.mediaInfo));
			var times = samples.Select(p => TimeSpan.FromSeconds(entry.GetGrayBytesIndex(p, limit))).ToArray();
			var gray = FfmpegEngine.TryVideoBatch(file, times, true, 0, default);
			var jpeg = FfmpegEngine.TryVideoBatch(file, times, false, 100, default);
			Assert.NotNull(gray);
			Assert.NotNull(jpeg);
			// Encoder scheduling used to make the last one-frame segment
			// intermittently fail with "Invalid pts (0) <= last (0)".
			for (int repeat = 0; repeat < 6; repeat++) {
				var repeated = FfmpegEngine.TryVideoBatch(file, times, false, 100, default);
				Assert.NotNull(repeated);
				Assert.Equal(jpeg.Length, repeated.Length);
				for (int i = 0; i < times.Length; i++) Assert.Equal(jpeg[i], repeated[i]);
			}
			Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, samples, limit, false));
			for (int i = 0; i < times.Length; i++) {
				var expected = FfmpegEngine.GetThumbnail(new FfmpegSettings { File = file, Position = times[i], GrayScale = 1 }, false);
				Assert.NotNull(expected);
				Assert.Equal(expected, gray[i]);
				Assert.Equal(expected, entry.grayBytes[entry.GetGrayBytesIndex(samples[i], limit)]);
				Assert.Equal(FfmpegEngine.ExtractThumbnailJpeg(file, times[i], 100), jpeg[i]);
			}
		}
	}
}
