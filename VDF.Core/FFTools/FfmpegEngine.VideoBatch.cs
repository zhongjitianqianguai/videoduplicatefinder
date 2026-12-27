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
using System.Globalization;
using System.Text;

namespace VDF.Core.FFTools;

internal static partial class FfmpegEngine {
	internal static bool SupportsIndependentSeeks(MediaInfo? media) {
		if (media?.Streams == null) return false;
		MediaInfo.StreamInfo? video = null;
		foreach (var stream in media.Streams) {
			if (stream.CodecType != "video") continue;
			if (video != null) return false;
			video = stream;
		}
		return video != null && video.Width > 0 && video.Height > 0 &&
			(long)video.Width * video.Height <= 1920L * 1080 &&
			video.CodecName is "h264" or "hevc" or "vp9";
	}

	// Separate -ss inputs preserve the one-frame seek and stream-selection semantics.
	// Each input has its own decoder, so this variant is strictly software-only.
	static readonly SemaphoreSlim SoftwareBatches = new(2, 2);

	internal static bool CanBatchShortVideo(string file, MediaInfo? media) {
		if (media?.Duration.TotalSeconds is not (> 0 and < 1) || !media.ZeroBasedVideoTimeline ||
			media.Streams == null || !Path.GetExtension(file).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
			ShouldUseNativeBinding || !string.IsNullOrWhiteSpace(CustomFFArguments) ||
			EffectiveHardwareAccelerationMode is not (FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto or FFHardwareAccelerationMode.none))
			return false;
		MediaInfo.StreamInfo? video = null;
		foreach (var stream in media.Streams) {
			if (stream.CodecType != "video") continue;
			if (video != null) return false;
			video = stream;
		}
		return video is { Width: > 0, Height: > 0, FrameRate: > 0 and <= 120, CodecName: "mpeg4" or "h264" or "hevc" or "vp9" }
			&& (long)video.Width * video.Height <= 1920L * 1080;
	}

	// Decode once. Each branch takes the first frame at the requested time
	// in the original stream time base. Number frames only after selection.
	internal static byte[][]? TryShortGrayBatch(string file, IReadOnlyList<TimeSpan> times, CancellationToken token) =>
		TryShortBatch(file, times, 0, token);

	internal static byte[][]? TryShortPreviewBatch(string file, IReadOnlyList<TimeSpan> times, int width, CancellationToken token) {
		token.ThrowIfCancellationRequested();
		if (width is <= 0 or > 960 || times.Count is < 2 or > 5 || !ProbeShortBatch(file, token)) return null;
		return TryShortBatch(file, times, width, token);
	}

	internal static byte[][]? TryShortAnalysisBatch(string file, IReadOnlyList<TimeSpan> times, int width, int height, CancellationToken token) {
		token.ThrowIfCancellationRequested();
		if (times.Count != 9 || width is <= 0 or > 1920 || height is <= 0 or > 1920 ||
			width * height > 1920 * 1080 || !ProbeShortBatch(file, token)) return null;
		return TryShortBatch(file, times, width, token, height);
	}

	static bool ProbeShortBatch(string file, CancellationToken token) {
		if (ShouldUseNativeBinding || !string.IsNullOrWhiteSpace(CustomFFArguments) ||
			EffectiveHardwareAccelerationMode is not (FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto or FFHardwareAccelerationMode.none) ||
			!Path.GetExtension(file).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return false;
		// Restored candidates do not carry the stream layout or start time.
		// Never infer either from the duration or the extension alone.
		var media = FFProbeEngine.GetMediaInfo(file, false, token);
		return CanBatchShortVideo(file, media);
	}

	static byte[][]? TryShortBatch(string file, IReadOnlyList<TimeSpan> times, int width, CancellationToken token, int analysisHeight = 0) {
		token.ThrowIfCancellationRequested();
		bool analysis = analysisHeight > 0;
		if ((!analysis && times.Count is < 2 or > 5) || ShouldUseNativeBinding || !string.IsNullOrWhiteSpace(CustomFFArguments))
			return null;
		var graph = new StringBuilder($"[0:v:0]split={times.Count}");
		for (int i = 0; i < times.Count; i++) graph.Append($"[s{i}]");
		bool gray = width == 0 || analysis;
		int frameBytes = analysis ? width * analysisHeight : 1024;
		var filter = analysis ? $"scale={width}:{analysisHeight}:flags=lanczos,setsar=1,format=gray"
			: BuildThumbnailFilter(new FfmpegSettings { File = file, GrayScale = gray ? (byte)1 : (byte)0, MaxWidth = width }, null);
		for (int i = 0; i < times.Count; i++) {
			if (times[i] < TimeSpan.Zero || times[i] >= TimeSpan.FromSeconds(1)) return null;
			// FFmpeg parses input -ss to microseconds, truncating the seventh digit.
			long microseconds = times[i].Ticks / TimeSpan.TicksPerMicrosecond;
			graph.Append(CultureInfo.InvariantCulture,
				$";[s{i}]trim=start={microseconds}us,trim=end_frame=1,setpts=PTS-STARTPTS,{filter}[v{i}]");
		}
		graph.Append(';');
		for (int i = 0; i < times.Count; i++) graph.Append($"[v{i}]");
		graph.Append($"concat=n={times.Count}:v=1:a=0,settb=1/25,setpts=N[out]");

		using var lease = EnterHardwareDecoder(token);
		var mode = EffectiveHardwareAccelerationMode;
		if (mode is not (FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto or FFHardwareAccelerationMode.none))
			return null;
		bool software = mode == FFHardwareAccelerationMode.none;
		if (!software && lease == null) return null;
		if (software) SoftwareBatches.Wait(token);
		try {
			token.ThrowIfCancellationRequested();
			var psi = new ProcessStartInfo(FFmpegPath) {
				CreateNoWindow = true, UseShellExecute = false,
				RedirectStandardError = true, RedirectStandardOutput = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!
			};
			var args = psi.ArgumentList;
			foreach (string arg in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-xerror" })
				args.Add(arg);
			if (analysis) { args.Add("-threads"); args.Add("1"); }
			if (!software) { args.Add("-hwaccel"); args.Add(mode.ToString()); }
			foreach (string arg in new[] { "-ss", "0", "-i", FFToolsUtils.LongPathFix(file),
				"-filter_complex_threads", "1", "-filter_complex", graph.ToString(), "-map", "[out]",
				"-fps_mode", "passthrough", "-enc_time_base", "1:25" })
				args.Add(arg);
			if (analysis) { args.Add("-threads"); args.Add("1"); }
			foreach (string arg in new[] { "-f", gray ? "rawvideo" : "mjpeg", gray ? "-pix_fmt" : "-q:v", gray ? "gray" : "3",
				"-frames:v", times.Count.ToString(CultureInfo.InvariantCulture), "pipe:1" })
				args.Add(arg);
			using var process = new Process { StartInfo = psi };
			string? error = null;
			process.ErrorDataReceived += (_, e) => {
				if (!string.IsNullOrWhiteSpace(e.Data) && (error == null || IsFatalHardwareAccelerationError(e.Data)))
					error = e.Data;
			};
			try {
				process.Start();
				process.BeginErrorReadLine();
				using var output = new MemoryStream(times.Count * frameBytes);
				CopyOutputAndWaitForExit(process, output, TimeSpan.FromMilliseconds(TimeoutDuration), token);
				token.ThrowIfCancellationRequested();
				if (process.ExitCode == 0 && error == null)
					return SplitBatch(output.GetBuffer().AsSpan(0, (int)output.Length), times.Count, gray, frameBytes);
				if (!software && width == 0) TryDisableHardwareAccelerationAfterFailure(error ?? "", file, attemptedMode: mode);
			}
			catch (OperationCanceledException) { throw; }
			catch (Exception ex) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				token.ThrowIfCancellationRequested();
				if (!software && width == 0) TryDisableHardwareAccelerationAfterFailure(error ?? "", file, ex, mode);
			}
			return null;
		}
		finally {
			if (software) SoftwareBatches.Release();
		}
	}

	internal static byte[][]? TryVideoBatch(string file, IReadOnlyList<TimeSpan> times,
		bool gray, int maxWidth, CancellationToken token) {
		token.ThrowIfCancellationRequested();
		if (times.Count is < 2 or > 5 || ShouldUseNativeBinding ||
			EffectiveHardwareAccelerationMode != FFHardwareAccelerationMode.none ||
			!string.IsNullOrWhiteSpace(CustomFFArguments) || (!gray && maxWidth is <= 0 or > 960))
			return null;
		SoftwareBatches.Wait(token);
		try {
			token.ThrowIfCancellationRequested();
			if (EffectiveHardwareAccelerationMode != FFHardwareAccelerationMode.none) return null;
			var psi = new ProcessStartInfo(FFmpegPath) {
				CreateNoWindow = true, UseShellExecute = false,
				RedirectStandardError = true, RedirectStandardOutput = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!
			};
			var args = psi.ArgumentList;
			foreach (string arg in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-xerror" })
				args.Add(arg);
			string path = FFToolsUtils.LongPathFix(file);
			string filter = BuildThumbnailFilter(new FfmpegSettings {
				File = file, GrayScale = gray ? (byte)1 : (byte)0, MaxWidth = maxWidth
			}, null)!;
			var graph = new StringBuilder();
			for (int i = 0; i < times.Count; i++) {
				if (times[i] < TimeSpan.Zero) return null;
				args.Add("-threads"); args.Add("1");
				args.Add("-ss"); args.Add(times[i].ToString(null, CultureInfo.InvariantCulture));
				args.Add("-i"); args.Add(path);
				graph.Append($"[{i}:v:0]");
				graph.Append($"trim=end_frame=1,setpts=PTS-STARTPTS,{filter}[v{i}];");
			}
			for (int i = 0; i < times.Count; i++) graph.Append($"[v{i}]");
			graph.Append($"concat=n={times.Count}:v=1:a=0");
			// Each independent seek contributes a single frame starting at PTS 0.
			// A concat of zero-duration segments may send duplicate timestamps to
			// the MJPEG encoder. Number the already selected frames on a matching
			// encoder clock; never round or change any input seek.
			if (!gray) {
				graph.Append(",settb=1/25,setpts=N");
				args.Add("-enc_time_base");
				args.Add("1:25");
			}
			graph.Append("[out]");
			foreach (string arg in new[] { "-filter_complex_threads", "1", "-filter_complex", graph.ToString(),
				"-map", "[out]", "-fps_mode", "passthrough", "-frames:v", times.Count.ToString(CultureInfo.InvariantCulture),
				"-f", gray ? "rawvideo" : "mjpeg", gray ? "-pix_fmt" : "-q:v", gray ? "gray" : "3", "pipe:1" })
				args.Add(arg);

			using var process = new Process { StartInfo = psi };
			bool error = false;
			process.ErrorDataReceived += (_, e) => {
				if (!string.IsNullOrEmpty(e.Data)) error = true;
			};
			try {
				process.Start();
				process.BeginErrorReadLine();
				using var output = new MemoryStream();
				CopyOutputAndWaitForExit(process, output, TimeSpan.FromMilliseconds(TimeoutDuration), token);
				token.ThrowIfCancellationRequested();
				if (process.ExitCode != 0 || error) return null;
				return SplitBatch(output.GetBuffer().AsSpan(0, (int)output.Length), times.Count, gray);
			}
			catch (OperationCanceledException) { throw; }
			catch (Exception) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				return null;
			}
		}
		finally {
			SoftwareBatches.Release();
		}
	}

	// Publish only complete batches. A failed seek, short read, changing layout or
	// incomplete JPEG falls back to the original per-position path, including retries.
	internal static byte[][]? SplitBatch(ReadOnlySpan<byte> data, int count, bool gray, int frameBytes = 32 * 32) {
		var frames = new byte[count][];
		for (int i = 0; i < count; i++) {
			int length = frameBytes;
			if (!gray) {
				if (data.Length < 4 || data[0] != 0xff || data[1] != 0xd8) return null;
				int end = data.IndexOf((ReadOnlySpan<byte>)[0xff, 0xd9]);
				if (end < 2) return null;
				length = end + 2;
			}
			if (data.Length < length) return null;
			frames[i] = data[..length].ToArray();
			data = data[length..];
		}
		return data.IsEmpty ? frames : null;
	}
}
