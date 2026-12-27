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
	[SkippableTheory]
	[InlineData(1)]
	[InlineData(12)]
	public async Task IncrementalPreviews_MatchEveryOriginalJpegAndTimeIncludingRepeatedPositions(int frames) {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		string file = Path.Combine(fixture.TempDir, $"incremental-preview-{frames}.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateShortVideo(FfmpegEngine.FFmpegPath, file, frames));
		var info = FFProbeEngine.GetMediaInfo(file, false);
		Assert.NotNull(info);
		var original = new DuplicateItem { Path = file, Fps = 15, Duration = info.Duration };
		var restored = original.CloneForGroup(Guid.NewGuid());
		var scanner = new ScanEngine();
		scanner.Settings.ThumbnailCount = 5;
		scanner.Settings.ThumbnailMaxWidth = 100;
		await scanner.RetrieveThumbnailsForItems([original]);
		Assert.Equal(5, original.ImageList.Count);
		var batch = FfmpegEngine.TryShortPreviewBatch(file, original.ThumbnailTimestamps, 100, default);
		Assert.NotNull(batch);
		await scanner.RetrieveIncrementalThumbnails([restored], default);
		Assert.Equal(original.ThumbnailTimestamps, restored.ThumbnailTimestamps);
		Assert.Equal(100, restored.ThumbnailWidth);
		for (int i = 0; i < 5; i++) {
			Assert.Equal(original.ImageList[i], batch[i]);
			Assert.Equal(original.ImageList[i], restored.ImageList[i]);
		}
	}

	[SkippableFact]
	public async Task IncrementalUpscale_PreservesNineLanczosFramesAndRejectsIncompleteBatches() {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		string file = Path.Combine(fixture.TempDir, "incremental-analysis.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateShortVideo(FfmpegEngine.FFmpegPath, file, 12));
		var times = Enumerable.Range(1, 9).Select(i => TimeSpan.FromMilliseconds(i * 80)).ToArray();
		var batch = FfmpegEngine.TryShortAnalysisBatch(file, times, 480, 360, default);
		Assert.NotNull(batch);
		Assert.Equal(9, batch.Length);
		for (int i = 0; i < times.Length; i++) {
			var expected = await FfmpegEngine.ExtractGrayFrameAsync(file, times[i], 480, 360);
			Assert.NotNull(expected);
			Assert.Equal(expected, batch[i]);
		}
		times[^1] = TimeSpan.FromMilliseconds(950);
		Assert.Null(FfmpegEngine.TryShortAnalysisBatch(file, times, 480, 360, default));
		Assert.Null(FfmpegEngine.TryShortPreviewBatch(file, [times[0], times[^1]], 100, default));
	}

	[Fact]
	public async Task IncrementalPreviews_DoNotChangeCustomFiltersLimitsOrCancellation() {
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.CustomFFArguments = "-vf hflip";
		var times = Enumerable.Range(1, 9).Select(i => TimeSpan.FromMilliseconds(i * 80)).ToArray();
		Assert.Null(FfmpegEngine.TryShortPreviewBatch("a.mp4", times[..5], 100, default));
		Assert.Null(FfmpegEngine.TryShortAnalysisBatch("a.mp4", times, 480, 360, default));
		FfmpegEngine.CustomFFArguments = "";
		Assert.Null(FfmpegEngine.TryShortAnalysisBatch("a.mp4", times, 1920, 1082, default));
		Assert.Null(FfmpegEngine.TryShortPreviewBatch("a.mp4", times[..5], 961, default));
		var stop = new CancellationToken(true);
		Assert.Throws<OperationCanceledException>(() => FfmpegEngine.TryShortAnalysisBatch("a.mp4", times, 480, 360, stop));
		var item = new DuplicateItem { Path = "a.mp4", Duration = TimeSpan.FromSeconds(.8) };
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ScanEngine().RetrieveIncrementalThumbnails([item], stop));
		Assert.Empty(item.ImageList);
	}

	[SkippableTheory]
	[InlineData("mpeg4", 15, 1, false)]
	[InlineData("mpeg4", 15, 2, true)]
	[InlineData("mpeg4", 15, 3, false)]
	[InlineData("mpeg4", 15, 9, true)]
	[InlineData("mpeg4", 60, 59, false)]
	[InlineData("libx264", 24, 19, false)]
	[InlineData("libx264", 30, 28, true)]
	[InlineData("libx265", 25, 9, false)]
	[InlineData("libvpx-vp9", 30, 16, false)]
	public void ShortVideo_OneDecodeMatchesOriginalSeeksAndCacheKeys(string encoder, int fps, int frames, bool audioTail) {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		Skip.If(encoder == "libx265" && !fixture.HasLibx265, "HEVC encoder unavailable");
		Skip.If(encoder == "libvpx-vp9" && !fixture.HasLibvpxVp9, "VP9 encoder unavailable");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		string file = Path.Combine(fixture.TempDir, $"short batch-{encoder}-{fps}-{frames}.mp4");
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) {
			CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
		};
		foreach (var arg in new[] { "-v", "error", "-y", "-f", "lavfi", "-i",
			$"testsrc2=size=320x180:rate={fps},trim=end_frame={frames}" })
			psi.ArgumentList.Add(arg);
		if (audioTail)
			foreach (var arg in new[] { "-f", "lavfi", "-i", "sine=duration=0.95", "-c:a", "aac" }) psi.ArgumentList.Add(arg);
		if (encoder == "libx265")
			foreach (var arg in new[] { "-x265-params", "pools=1:frame-threads=1" }) psi.ArgumentList.Add(arg);
		foreach (var arg in new[] { "-c:v", encoder, "-threads", "1", "-video_track_timescale", "1000", file })
			psi.ArgumentList.Add(arg);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
		var info = FFProbeEngine.GetMediaInfo(file, false);
		Assert.NotNull(info);
		Assert.True(FfmpegEngine.CanBatchShortVideo(file, info));
		var entry = new FileEntry(file) { mediaInfo = info };
		float position = 0;
		var samples = Enumerable.Range(0, 5).Select(_ => position += 1f / 6).ToList();
		var keys = samples.Select(p => entry.GetGrayBytesIndex(p)).Distinct().ToArray();
		var times = keys.Select(TimeSpan.FromSeconds).ToArray();
		var expected = times.Select(t => FfmpegEngine.GetThumbnail(new FfmpegSettings {
			File = file, GrayScale = 1, Position = t }, false)).ToArray();
		Assert.All(expected, data => Assert.NotNull(data));
		if (keys.Length >= 2) {
			var direct = FfmpegEngine.TryShortGrayBatch(file, times, default);
			Assert.NotNull(direct);
			for (int i = 0; i < keys.Length; i++) Assert.Equal(expected[i], direct[i]);
		}
		if (keys.Length >= 3) {
			entry.grayBytes[keys[1]] = expected[1];
			entry.PHashes[keys[1]] = VDF.Core.pHash.PerceptualHash.ComputePHashFromGray32x32(expected[1]!);
		}
		var callbacks = new List<int>();
		var batches = new List<int>();
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, samples, 0, false, callbacks.Add, onShortBatch: batches.Add));
		if (keys.Length == 1) Assert.Empty(batches);
		else Assert.Equal(keys.Length >= 3 ? keys.Length - 1 : keys.Length, Assert.Single(batches));
		Assert.Equal(Enumerable.Range(1, 5), callbacks);
		Assert.Equal(keys.Length, entry.grayBytes.Count);
		Assert.Equal(keys.Length, entry.PHashes.Count);
		if (keys.Length >= 3) Assert.Same(expected[1], entry.grayBytes[keys[1]]);
		for (int i = 0; i < keys.Length; i++) {
			Assert.Equal(expected[i], entry.grayBytes[keys[i]]);
			Assert.Equal(VDF.Core.pHash.PerceptualHash.ComputePHashFromGray32x32(expected[i]!), entry.PHashes[keys[i]]);
		}
		var cached = keys.Select(k => entry.grayBytes[k]).ToArray();
		callbacks.Clear();
		batches.Clear();
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, samples, 0, false, callbacks.Add, onShortBatch: batches.Add));
		Assert.Empty(batches);
		Assert.Equal(Enumerable.Range(1, 5), callbacks);
		for (int i = 0; i < keys.Length; i++) Assert.Same(cached[i], entry.grayBytes[keys[i]]);
	}

	[Fact]
	public async Task ShortVideo_RejectsUnsafeInputsAndHonoursDecoderPermitAndCancellation() {
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
		FfmpegEngine.BeginHardwareAccelerationSession();
		FfmpegEngine.CustomFFArguments = "";
		var video = new MediaInfo.StreamInfo { CodecType = "video", CodecName = "mpeg4", Width = 320, Height = 180, FrameRate = 30 };
		var info = new MediaInfo { Duration = TimeSpan.FromSeconds(.5), Streams = [video] };
		Assert.False(FfmpegEngine.CanBatchShortVideo("a.mp4", info));
		info.ZeroBasedVideoTimeline = true;
		Assert.True(FfmpegEngine.CanBatchShortVideo("a.MP4", info));
		Assert.False(FfmpegEngine.CanBatchShortVideo("a.mkv", info));
		info.Streams = [video, video];
		Assert.False(FfmpegEngine.CanBatchShortVideo("a.mp4", info));
		info.Streams = [video];
		info.Duration = TimeSpan.FromSeconds(1);
		Assert.False(FfmpegEngine.CanBatchShortVideo("a.mp4", info));
		info.Duration = TimeSpan.Zero;
		Assert.False(FfmpegEngine.CanBatchShortVideo("a.mp4", info));
		info.Duration = TimeSpan.FromSeconds(.5);
		FfmpegEngine.CustomFFArguments = "-vf hflip";
		Assert.False(FfmpegEngine.CanBatchShortVideo("a.mp4", info));
		FfmpegEngine.CustomFFArguments = "";
		Assert.Null(FfmpegEngine.TryShortGrayBatch("a.mp4", [TimeSpan.Zero, TimeSpan.FromSeconds(1)], default));
		using var lease = await FfmpegEngine.EnterHardwareDecoderAsync(default);
		Assert.NotNull(lease);
		using var stop = new CancellationTokenSource();
		var entry = new FileEntry { Path = "a.mp4", mediaInfo = info };
		var work = Task.Run(() => FfmpegEngine.GetGrayBytesFromVideo(entry, [.2f,.8f], 0, false, cancellationToken: stop.Token));
		stop.CancelAfter(100);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(5)));
		Assert.Empty(entry.grayBytes);
		Assert.Empty(entry.PHashes);
		Assert.Equal(FFHardwareAccelerationMode.cuda, FfmpegEngine.EffectiveHardwareAccelerationMode);
	}

	[SkippableFact]
	public void ShortVideo_EmptyBranchDoesNotPublishMisalignedFrames() {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = "";
		var file = Path.Combine(fixture.TempDir, "short-incomplete.mp4");
		Assert.True(VDF.TestSupport.TestVideoGenerator.GenerateShortVideo(FfmpegEngine.FFmpegPath, file, 3));
		Assert.Null(FfmpegEngine.TryShortGrayBatch(file, [TimeSpan.Zero, TimeSpan.FromSeconds(.8)], default));
		var entry = new FileEntry(file) { mediaInfo = FFProbeEngine.GetMediaInfo(file, false) };
		entry.mediaInfo!.Duration = TimeSpan.FromSeconds(.9);
		var batches = new List<int>();
		Assert.False(FfmpegEngine.GetGrayBytesFromVideo(entry, [.05f, .9f], 0, false, onShortBatch: batches.Add));
		Assert.Equal(0, Assert.Single(batches));
		Assert.True(entry.Flags.Has(EntryFlags.ThumbnailError));
		Assert.Single(entry.grayBytes);
		Assert.True(entry.grayBytes.ContainsKey(0));
	}

	[SkippableTheory]
	[InlineData("dark")]
	[InlineData("variable")]
	[InlineData("custom")]
	[InlineData("long-list")]
	[InlineData("offset")]
	public void ShortVideo_SpecialTimelinesAndFiltersPreserveSingleFrameResults(string variant) {
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = variant == "custom" ? "-vf hflip" : "";
		string path = Path.Combine(fixture.TempDir, $"short-{variant}.mp4");
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) {
			CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
		};
		foreach (var arg in new[] { "-v", "error", "-y", "-f", "lavfi", "-i",
			variant == "dark" ? "color=black:size=160x120:rate=30:duration=0.8" : "testsrc2=size=160x120:rate=30:duration=0.8" })
			psi.ArgumentList.Add(arg);
		if (variant == "variable")
			foreach (var arg in new[] { "-vf", "select='not(eq(mod(n,4),2))'", "-fps_mode", "vfr" }) psi.ArgumentList.Add(arg);
		if (variant == "offset")
			foreach (var arg in new[] { "-output_ts_offset", "0.1" }) psi.ArgumentList.Add(arg);
		foreach (var arg in new[] { "-c:v", "mpeg4", "-threads", "1", path }) psi.ArgumentList.Add(arg);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
		var entry = new FileEntry(path) { mediaInfo = FFProbeEngine.GetMediaInfo(path, false) };
		Assert.NotNull(entry.mediaInfo);
		List<float> positions = variant == "long-list" ? [.1f,.2f,.3f,.4f,.5f,.6f,.7f] : [.75f,.25f,.5f,.25f];
		var batches = new List<int>();
		var callbacks = new List<int>();
		bool success = FfmpegEngine.GetGrayBytesFromVideo(entry, positions, .77, false, callbacks.Add, onShortBatch: batches.Add);
		Assert.Equal(variant != "dark", success);
		Assert.Equal(variant == "dark", entry.Flags.Has(EntryFlags.TooDark));
		Assert.Equal(Enumerable.Range(1, positions.Count), callbacks);
		if (variant is "custom" or "long-list" or "offset") Assert.Empty(batches);
		else Assert.Equal(3, Assert.Single(batches));
		foreach (double key in positions.Select(p => entry.GetGrayBytesIndex(p, .77)).Distinct()) {
			var expected = FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = path, Position = TimeSpan.FromSeconds(key), GrayScale = 1 }, false);
			Assert.NotNull(expected);
			Assert.Equal(expected, entry.grayBytes[key]);
			Assert.Equal(VDF.Core.pHash.PerceptualHash.ComputePHashFromGray32x32(expected), entry.PHashes[key]);
		}
	}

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
