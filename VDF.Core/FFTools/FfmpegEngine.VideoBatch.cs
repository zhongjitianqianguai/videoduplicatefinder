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
	internal static byte[][]? SplitBatch(ReadOnlySpan<byte> data, int count, bool gray) {
		var frames = new byte[count][];
		for (int i = 0; i < count; i++) {
			int length = 32 * 32;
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
