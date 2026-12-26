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
using VDF.Core.Utils;

namespace VDF.Core.FFTools {
	internal enum MediaProbeFailure { None, InvalidContent, Unavailable, Timeout, Other }

	static class FFProbeEngine {
		static string _FFprobePath = string.Empty;
		// Re-probes when unresolved (or the binary vanished) — see FfmpegEngine.FFmpegPath (issue #788).
		public static string FFprobePath {
			get {
				if (_FFprobePath.Length == 0 || !File.Exists(_FFprobePath))
					_FFprobePath = FFToolsUtils.GetPath(FFToolsUtils.FFTool.FFProbe) ?? string.Empty;
				return _FFprobePath;
			}
		}
		const int TimeoutDuration = 15_000; //15 seconds

		public static MediaInfo? GetMediaInfo(string file, bool extendedLogging, CancellationToken cancellationToken = default) =>
			GetMediaInfo(file, extendedLogging, out _, cancellationToken);

		public static MediaInfo? GetMediaInfo(string file, bool extendedLogging, out MediaProbeFailure failure,
			CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			if (IsRecycleBinInfo(file)) {
				failure = MediaProbeFailure.InvalidContent;
				Logger.Instance.Info($"Skipped recycle-bin metadata record: {file}");
				return null;
			}
			var result = ProbeOnce(file, cancellationToken, TimeoutDuration, out failure, out string detail);
			if (result == null && failure != MediaProbeFailure.Unavailable &&
				IsoBmffMetadata.TryRead(file, cancellationToken) is { } recovered) {
				failure = MediaProbeFailure.None;
				Logger.Instance.Info($"Read media info from MP4 container after ffprobe failed: {file}");
				return recovered;
			}
			if (failure == MediaProbeFailure.Timeout || (failure == MediaProbeFailure.Unavailable && File.Exists(file))) {
				cancellationToken.ThrowIfCancellationRequested();
				result = ProbeOnce(file, cancellationToken, TimeoutDuration * 2, out failure, out detail);
			}
			if (result == null)
				Logger.Instance.Info($"ERROR: Failed to retrieve media info from: {file}{Environment.NewLine}{failure}: {detail}");
			else if (extendedLogging && detail.Length > 0)
				Logger.Instance.Info($"WARNING: Problems while retrieving media info from: {file}{Environment.NewLine}{detail}");
			return result;
		}

		internal static bool IsRecycleBinInfo(string file) {
			if (!OperatingSystem.IsWindows() || !Path.GetFileName(file).StartsWith("$I", StringComparison.OrdinalIgnoreCase)) return false;
			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				Span<byte> header = stackalloc byte[28];
				if (stream.Length < header.Length || stream.Length > 28 + 2 * 32768) return false;
				stream.ReadExactly(header);
				long version = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(header);
				if (System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(header[8..]) < 0 ||
					System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(header[16..]) <= 0) return false;
				if (version == 1 && stream.Length == 544) stream.Position = 24;
				else if (version == 2) {
					int chars = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
					if (chars <= 1 || stream.Length != 28L + 2L * chars) return false;
				}
				else return false;
				var bytes = new byte[checked((int)(stream.Length - stream.Position))];
				stream.ReadExactly(bytes);
				var stored = Encoding.Unicode.GetString(bytes);
				int end = stored.IndexOf('\0');
				return end > 0 && (version == 1 || end == stored.Length - 1) && Path.IsPathFullyQualified(stored.AsSpan(0, end));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
		}

		static MediaInfo? ProbeOnce(string file, CancellationToken token, int timeoutMs, out MediaProbeFailure failure, out string detail) {
			failure = MediaProbeFailure.Other;
			detail = string.Empty;
			var errors = new StringBuilder();
			try {
				var psi = new ProcessStartInfo(FFprobePath) {
					CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
					WorkingDirectory = Path.GetDirectoryName(FFprobePath)!, WindowStyle = ProcessWindowStyle.Hidden
				};
				foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-print_format", "json", "-sexagesimal",
					"-show_error", "-show_format", "-show_streams", "-i", FFToolsUtils.LongPathFix(file) })
					psi.ArgumentList.Add(arg);
				using var process = new Process { StartInfo = psi };
				process.ErrorDataReceived += (_, e) => {
					if (string.IsNullOrWhiteSpace(e.Data) || e.Data.Contains("Referenced QT chapter track not found", StringComparison.Ordinal)) return;
					lock (errors) {
						if (errors.Length >= 2048) return;
						if (errors.Length > 0) errors.Append(' ');
						errors.Append(e.Data.AsSpan(0, Math.Min(e.Data.Length, 2048 - errors.Length)));
					}
				};
				token.ThrowIfCancellationRequested();
				process.Start();
				process.BeginErrorReadLine();
				using var output = new MemoryStream();
				FfmpegEngine.CopyOutputAndWaitForExit(process, output, TimeSpan.FromMilliseconds(timeoutMs), token);
				lock (errors) detail = errors.ToString();
				byte[] json = output.ToArray();
				if (process.ExitCode != 0) {
					int? code = null;
					try {
						using var doc = System.Text.Json.JsonDocument.Parse(json);
						if (doc.RootElement.TryGetProperty("error", out var err) && err.TryGetProperty("code", out var value) && value.TryGetInt32(out int n)) {
							code = n;
							if (detail.Length == 0 && err.TryGetProperty("string", out var description)) detail = description.GetString() ?? "";
						}
					}
					catch (System.Text.Json.JsonException) { }
					failure = code switch {
						-2 or -5 or -13 or -16 or -32 or -100 or -101 or -104 or -107 or -113 => MediaProbeFailure.Unavailable,
						-110 => MediaProbeFailure.Timeout,
						-1094995529 when !detail.Contains("I/O error", StringComparison.OrdinalIgnoreCase)
							&& !detail.Contains("Input/output error", StringComparison.OrdinalIgnoreCase) => MediaProbeFailure.InvalidContent,
						_ => MediaProbeFailure.Other
					};
					detail = $"ffprobe exit={process.ExitCode}, code={code}: {detail}";
					return null;
				}
				var info = FFProbeJsonReader.Read(json, file);
				if (info.Streams.Length == 0) {
					detail = "ffprobe returned no readable streams. " + detail;
					return null;
				}
				failure = MediaProbeFailure.None;
				return info;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
			catch (Exception ex) {
				failure = ex switch {
					TimeoutException => MediaProbeFailure.Timeout,
					IOException or UnauthorizedAccessException => MediaProbeFailure.Unavailable,
					_ => MediaProbeFailure.Other
				};
				detail = ex.Message;
				return null;
			}
		}

		/// <summary>
		/// Reads the container-level <c>creation_time</c> tag from a media file. Used for HEIC/HEIF
		/// images, whose EXIF date is lost when FFmpeg transcodes them to JPEG for hashing and
		/// thumbnails. Returns <c>null</c> when the tag is absent, empty or unparseable.
		/// </summary>
		public static DateTime? GetCreationTime(
			string file,
			CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			var psi = new ProcessStartInfo {
				FileName = FFprobePath,
				CreateNoWindow = true,
				RedirectStandardInput = false,
				WorkingDirectory = Path.GetDirectoryName(FFprobePath)!,
				RedirectStandardOutput = true,
				RedirectStandardError = false,
				WindowStyle = ProcessWindowStyle.Hidden
			};

			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("quiet");
			psi.ArgumentList.Add("-show_entries"); psi.ArgumentList.Add("format_tags=creation_time");
			psi.ArgumentList.Add("-of"); psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
			psi.ArgumentList.Add(FFToolsUtils.LongPathFix(file));

			using var process = new Process { StartInfo = psi };
			try {
				process.Start();
				using var outputStream = new MemoryStream();
				FfmpegEngine.CopyOutputAndWaitForExit(
					process, outputStream, TimeSpan.FromMilliseconds(TimeoutDuration), cancellationToken);
				if (process.ExitCode != 0)
					return null;

				string output = Encoding.UTF8.GetString(outputStream.ToArray()).Trim();
				if (output.Length == 0)
					return null;

				// FFprobe emits creation_time as ISO 8601, typically UTC (e.g. "2023-08-15T12:34:56.000000Z").
				if (DateTime.TryParse(output, CultureInfo.InvariantCulture,
						DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
					return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				throw;
			}
			catch (Exception e) {
				Logger.Instance.Info($"Failed reading creation_time from '{file}': {e.Message}");
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
			}
			return null;
		}
	}
}

