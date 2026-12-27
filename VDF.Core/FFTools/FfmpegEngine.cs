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

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;

namespace VDF.Core.FFTools {
	internal static partial class FfmpegEngine {
		static string _FFmpegPath = string.Empty;
		// Re-probes when unresolved (or the binary vanished): a once-only static cache made
		// an FFmpeg installed/downloaded while the app was running invisible until restart,
		// so the GUI kept offering the download forever (issue #788).
		public static string FFmpegPath {
			get {
				if (_FFmpegPath.Length == 0 || !File.Exists(_FFmpegPath))
					_FFmpegPath = FFToolsUtils.GetPath(FFToolsUtils.FFTool.FFmpeg) ?? string.Empty;
				return _FFmpegPath;
			}
		}
		const int TimeoutDuration = 15_000; //15 seconds
		public static FFHardwareAccelerationMode HardwareAccelerationMode;
		public static string CustomFFArguments = string.Empty;
		static int _hardwareAccelerationDisabledForSession;

		internal static FFHardwareAccelerationMode EffectiveHardwareAccelerationMode =>
			Volatile.Read(ref _hardwareAccelerationDisabledForSession) == 0
				? HardwareAccelerationMode
				: FFHardwareAccelerationMode.none;

		internal static void BeginHardwareAccelerationSession() =>
			Interlocked.Exchange(ref _hardwareAccelerationDisabledForSession, 0);

		static readonly SemaphoreSlim HardwareDecoder = new(1, 1);
		sealed class DecoderLease : IDisposable {
			public void Dispose() => HardwareDecoder.Release();
		}

		internal static async ValueTask<IDisposable?> EnterHardwareDecoderAsync(CancellationToken token) {
			token.ThrowIfCancellationRequested();
			if (ScanEngine.ResolveGatherParallelism(-1, EffectiveHardwareAccelerationMode) != 1) return null;
			await HardwareDecoder.WaitAsync(token).ConfigureAwait(false);
			if (EffectiveHardwareAccelerationMode != FFHardwareAccelerationMode.none)
				return new DecoderLease();
			HardwareDecoder.Release();
			return null;
		}

		static IDisposable? EnterHardwareDecoder(CancellationToken token) =>
			EnterHardwareDecoderAsync(token).AsTask().GetAwaiter().GetResult();

		internal static bool IsFatalHardwareAccelerationError(string diagnostic) =>
			!string.IsNullOrEmpty(diagnostic) && (
				diagnostic.Contains("CUDA_ERROR_ILLEGAL_ADDRESS", StringComparison.OrdinalIgnoreCase) ||
				diagnostic.Contains("CUDA_ERROR_MAP_FAILED", StringComparison.OrdinalIgnoreCase) ||
				diagnostic.Contains("CUDA_ERROR_OUT_OF_MEMORY", StringComparison.OrdinalIgnoreCase) ||
				diagnostic.Contains("cuvidMapVideoFrame", StringComparison.OrdinalIgnoreCase) ||
				diagnostic.Contains("cuMemcpy2DAsync", StringComparison.OrdinalIgnoreCase));

		internal static bool TryDisableHardwareAccelerationAfterFailure(
			string diagnostic,
			string file,
			Exception? exception = null,
			FFHardwareAccelerationMode? attemptedMode = null) {
			if (exception is OperationCanceledException)
				return false;

			FFHardwareAccelerationMode mode = attemptedMode ?? EffectiveHardwareAccelerationMode;
			bool fatalError = IsFatalHardwareAccelerationError(diagnostic);
			bool decoderTimeout = exception is TimeoutException &&
				mode is FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto;
			if (mode == FFHardwareAccelerationMode.none || (!fatalError && !decoderTimeout))
				return false;

			DisableHardwareAccelerationForSession(
				decoderTimeout && !fatalError ? "decoder timeout" : "fatal decoder error", file);
			return true;
		}

		static void DisableHardwareAccelerationForSession(string reason, string file) {
			if (Interlocked.Exchange(ref _hardwareAccelerationDisabledForSession, 1) != 0)
				return;
			Logger.Instance.Info(
				$"Hardware acceleration disabled for the rest of this scan after a {reason} on '{file}'. " +
				"The current operation will retry with software decoding.");
		}

		static bool _useNativeBinding;
		public static bool UseNativeBinding {
			get => _useNativeBinding;
			set {
				_useNativeBinding = value;
				// Reset the per-scan native-health state whenever native binding is (re)configured,
				// i.e. at the start of each scan.
				_nativeConsecutiveFailures = 0;
				_nativeDisabledForSession = false;
				_vulkanNativeWarningLogged = false;
			}
		}

		// Native-binding health. When the libraries load but native operations keep failing
		// (e.g. a hardware-decode mismatch — issue #795), fall back to process mode for the
		// rest of the scan after a few consecutive failures, with one summary message instead
		// of a per-file stack-trace storm. A native success resets the counter so an isolated
		// bad file doesn't disable native for the whole library.
		static int _nativeConsecutiveFailures;
		static bool _nativeDisabledForSession;
		const int NativeFailureThreshold = 5;

		/// <summary>True when a native FFmpeg operation should be attempted.</summary>
		static bool ShouldUseNativeBinding =>
			UseNativeBinding && !_nativeDisabledForSession && FFmpegNative.FFmpegHelper.CanLoadNativeLibraries;

		static void RecordNativeSuccess() => _nativeConsecutiveFailures = 0;

		internal static void RecordNativeFailure(string file, Exception e, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			if (e is OperationCanceledException) return;
			TryDisableHardwareAccelerationAfterFailure(e.ToString(), file, e);
			if (_nativeDisabledForSession)
				return;
			int n = ++_nativeConsecutiveFailures;
			if (n >= NativeFailureThreshold) {
				_nativeDisabledForSession = true;
				Logger.Instance.Info(
					$"Native FFmpeg binding failed on {n} consecutive files; using process mode for the rest of this scan. " +
					$"Last error on '{file}': {e.GetType().Name}: {e.Message}. " +
					$"If this persists, set hardware acceleration to 'none' or disable 'Use native FFmpeg binding'.");
			}
			else {
				Logger.Instance.Info($"Failed using native FFmpeg binding on '{file}', switching to process mode. Exception: {e}");
			}
		}

		const int DefaultJpegQuality = 90;
		const string SimpleComplexFilterConflict = "Simple and complex filtering cannot be used together for the same stream";


		// Vulkan hardware decoding through the native FFmpeg binding segfaults the whole
		// process on at least some NVIDIA setups (#799) — a native crash we cannot catch.
		// The CLI path runs FFmpeg out-of-process, so a crash there is isolated and merely
		// fails the file, but the native path takes the app down with it. Guard the native
		// binding by decoding in software when Vulkan is requested; the warning is emitted
		// once per scan instead of once per file.
		static bool _vulkanNativeWarningLogged;

		internal static AVHWDeviceType GetConfiguredHardwareDeviceType() {
			FFHardwareAccelerationMode effectiveMode = EffectiveHardwareAccelerationMode;
			if (effectiveMode == FFHardwareAccelerationMode.vulkan) {
				if (!_vulkanNativeWarningLogged) {
					_vulkanNativeWarningLogged = true;
					Logger.Instance.Info(
						"Vulkan hardware acceleration is not supported with the native FFmpeg binding " +
						"(it crashes the process on some drivers, #799); decoding in software instead. " +
						"Disable 'Use native FFmpeg binding' to run Vulkan via the CLI, or pick another " +
						"hardware acceleration mode such as 'cuda'.");
				}
				return AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
			}
			return effectiveMode switch {
				FFHardwareAccelerationMode.vdpau => AVHWDeviceType.AV_HWDEVICE_TYPE_VDPAU,
				FFHardwareAccelerationMode.dxva2 => AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2,
				FFHardwareAccelerationMode.vaapi => AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI,
				FFHardwareAccelerationMode.qsv => AVHWDeviceType.AV_HWDEVICE_TYPE_QSV,
				FFHardwareAccelerationMode.cuda => AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA,
				FFHardwareAccelerationMode.videotoolbox => AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX,
				FFHardwareAccelerationMode.d3d11va => AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA,
				FFHardwareAccelerationMode.drm => AVHWDeviceType.AV_HWDEVICE_TYPE_DRM,
				//FFHardwareAccelerationMode.opencl => AVHWDeviceType.AV_HWDEVICE_TYPE_OPENCL, OpenCL support is irrelevant for frame extraction
				FFHardwareAccelerationMode.mediacodec => AVHWDeviceType.AV_HWDEVICE_TYPE_MEDIACODEC,
				_ => AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
			};
		}

		internal static void AddHardwareAccelerationArgument(ICollection<string> arguments) {
			FFHardwareAccelerationMode effectiveMode = EffectiveHardwareAccelerationMode;
			if (effectiveMode == FFHardwareAccelerationMode.none)
				return;
			arguments.Add("-hwaccel");
			arguments.Add(effectiveMode.ToString());
		}

		internal static void CopyOutputAndWaitForExit(
			Process process,
			Stream output,
			TimeSpan timeout,
			CancellationToken cancellationToken = default,
			ReadOnlyMemory<byte> input = default) {
			Task copyOutput = process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
			Task waitForExit = process.WaitForExitAsync(cancellationToken);
			// Anonymous-pipe writes can block synchronously. Keep them under the same
			// deadline as stdout and exit, including when the child never reads stdin.
			Task writeInput = input.IsEmpty ? Task.CompletedTask : Task.Run(async () => {
				using var writer = process.StandardInput;
				var stdin = writer.BaseStream;
				await stdin.WriteAsync(input, cancellationToken).ConfigureAwait(false);
				await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
			});
			Task completion = Task.WhenAll(copyOutput, waitForExit, writeInput);
			try {
				// This caller is synchronous. Enforce the deadline on the waiting
				// thread even when the thread pool is saturated by blocked pipes.
				try {
					if (!completion.Wait(timeout, cancellationToken))
						throw new TimeoutException("FFmpeg did not finish processing its pipes before the deadline.");
				}
				catch (AggregateException) {
					// Preserve the original I/O or cancellation exception for callers.
					completion.GetAwaiter().GetResult();
					throw;
				}
			}
			catch {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				try { completion.Wait(TimeSpan.FromSeconds(2)); } catch { }
				throw;
			}
			// Because of asynchronous error handlers, see:
			// https://github.com/dotnet/runtime/issues/18789
			process.WaitForExit();
		}

		/// <summary>
		/// Copies a 32x32 GRAY8 frame produced by <see cref="VideoFrameConverter"/> into a
		/// freshly-allocated 1024-byte buffer. swscale uses an aligned padded destination
		/// (linesize >= width); the common case is linesize == 32 because we asked for
		/// align=0 and 32 is already aligned, in which case a single copy is enough.
		/// </summary>
		static unsafe byte[] ExtractGray32FromFrame(AVFrame convertedFrame) {
			const int N = 32;
			int width = convertedFrame.width;
			int height = convertedFrame.height;
			if (width != N || height != N)
				throw new Exception($"Unexpected size {width}x{height}, expected {N}x{N}.");
			if (convertedFrame.data[0] == null)
				throw new Exception("Converted frame has no data[0] (null).");
			int srcStride = convertedFrame.linesize[0];
			if (srcStride < width)
				throw new Exception($"Invalid linesize ({srcStride}) for width {width}.");

			byte[] outBuf = new byte[width * height];
			fixed (byte* destPtr = outBuf) {
				byte* sourcePtr = convertedFrame.data[0];
				if (srcStride == width) {
					Buffer.MemoryCopy(sourcePtr, destPtr, width * height, width * height);
				}
				else {
					for (int y = 0; y < height; y++)
						Buffer.MemoryCopy(sourcePtr + (y * srcStride), destPtr + (y * width), width, width);
				}
			}
			return outBuf;
		}

		static int CountMissingGrayBytePositions(FileEntry videoFile, List<float> positions, double maxSamplingDurationSeconds) {
			int missing = 0;
			lock (DatabaseUtils.SyncRoot) {
				for (int i = 0; i < positions.Count; i++) {
					double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
					if (!videoFile.grayBytes.ContainsKey(position))
						missing++;
				}
			}
			return missing;
		}

		static bool IsGrayBytesPositionCached(FileEntry videoFile, double position) {
			lock (DatabaseUtils.SyncRoot)
				return videoFile.grayBytes.ContainsKey(position);
		}

		static void PublishGrayBytesAndPHash(FileEntry videoFile, double position, byte[] grayBytes) {
			ulong? hash = pHash.PerceptualHash.ComputePHashFromGray32x32(grayBytes);
			lock (DatabaseUtils.SyncRoot) {
				if (videoFile.grayBytes.ContainsKey(position))
					return;
				videoFile.grayBytes.Add(position, grayBytes);
				videoFile.PHashes[position] = hash;
				DatabaseUtils.MarkDirty();
			}
		}

		static bool UpdateTooDarkFlag(FileEntry videoFile, List<float> positions, double maxSamplingDurationSeconds) {
			bool allTooDark = positions.Count > 0;
			lock (DatabaseUtils.SyncRoot) {
				for (int i = 0; i < positions.Count; i++) {
					double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
					if (!videoFile.grayBytes.TryGetValue(position, out byte[]? data) || data == null ||
						GrayBytesUtils.VerifyGrayScaleValues(data)) {
						allTooDark = false;
						break;
					}
				}
				if (videoFile.Flags.Has(EntryFlags.TooDark) != allTooDark) {
					videoFile.Flags.Set(EntryFlags.TooDark, allTooDark);
					DatabaseUtils.MarkDirty();
				}
			}
			if (allTooDark)
				Logger.Instance.Info($"ERROR: Graybytes too dark of: {videoFile.Path}");
			return allTooDark;
		}

		/// <summary>
		/// Opens a single <see cref="VideoStreamDecoder"/> and a single <see cref="VideoFrameConverter"/>
		/// for the file, then walks the requested positions reusing both. This avoids the per-position
		/// avformat_open_input + sws_getContext cost of looping <see cref="GetThumbnail"/>.
		///
		/// On any FFmpeg error we abort and return false; the caller falls back to the per-sample
		/// CLI/native path so partial extraction still succeeds. Already-cached positions are skipped.
		/// </summary>
		static unsafe bool TryGetGrayBytesFromVideoNativeBatch(
			FileEntry videoFile,
			List<float> positions,
			double maxSamplingDurationSeconds,
			Action<int>? onSampleComplete,
			CancellationToken cancellationToken) {
			const int N = 32;
			using var lease = EnterHardwareDecoder(cancellationToken);
			try {
				cancellationToken.ThrowIfCancellationRequested();
				using var vsd = new VideoStreamDecoder(videoFile.Path, GetConfiguredHardwareDeviceType(),
					cancellationToken: cancellationToken);
				VideoFrameConverter? converter = null;
				Size converterSourceSize = default;
				AVPixelFormat converterSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
				try {
					for (int i = 0; i < positions.Count; i++) {
						cancellationToken.ThrowIfCancellationRequested();
						double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
						if (IsGrayBytesPositionCached(videoFile, position)) {
							onSampleComplete?.Invoke(i + 1);
							continue;
						}

						if (!vsd.TryDecodeFrame(out var srcFrame, TimeSpan.FromSeconds(position)))
							throw new Exception($"TryDecodeFrame failed at pos={position} for '{videoFile.Path}'");
						cancellationToken.ThrowIfCancellationRequested();

						// HW decode reports the real (downloaded) sw_format on the frame itself,
						// not on the codec context, so we read it post-decode. SW decode keeps it
						// stable on the codec context.
						Size sourceSize = new(
							srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
							srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
						AVPixelFormat srcPixFmt = vsd.IsHardwareDecode ? (AVPixelFormat)srcFrame.format : vsd.PixelFormat;
						if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB)
							throw new Exception($"Invalid source pixel format {srcPixFmt}");
						if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
							throw new Exception($"Invalid source frame dimensions {sourceSize.Width}x{sourceSize.Height}");

						// Reuse the SwsContext across positions when the source layout is unchanged.
						// In practice this is the common case for the same file; the rebuild branch
						// only fires if HW decode hands us a different sw_format on a later frame.
						if (converter == null || sourceSize != converterSourceSize || srcPixFmt != converterSrcFmt) {
							converter?.Dispose();
							converter = new VideoFrameConverter(
								sourceSize, srcPixFmt,
								new Size(N, N), AVPixelFormat.AV_PIX_FMT_GRAY8,
								VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
							converterSourceSize = sourceSize;
							converterSrcFmt = srcPixFmt;
						}

						AVFrame convertedFrame = converter.Convert(srcFrame);
						byte[] data = ExtractGray32FromFrame(convertedFrame);

						PublishGrayBytesAndPHash(videoFile, position, data);
						onSampleComplete?.Invoke(i + 1);
					}
				}
				finally {
					converter?.Dispose();
				}
				cancellationToken.ThrowIfCancellationRequested();
				RecordNativeSuccess();
				return true;
			}
			catch (DatabaseSaveException) { throw; }
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception e) {
				if (cancellationToken.IsCancellationRequested)
					throw new OperationCanceledException(cancellationToken);
				// One failure recorded per video file (not per position) so the session
				// circuit breaker reflects per-file native health (issues #793/#795). The
				// per-sample fallback below still re-attempts native but does not record.
				RecordNativeFailure(videoFile.Path, e, cancellationToken);
				return false;
			}
		}

		/// <summary>
		/// Extracts one 32x32 grayscale frame per position, opening a single decoder and
		/// reusing one sws context for the whole file instead of paying the open/seek/teardown
		/// cost per frame. Returns an array aligned with <paramref name="positionsSeconds"/>;
		/// entries are null when that frame could not be decoded. Positions the native batch
		/// could not produce (or all of them, without the native binding) fall back to the
		/// per-frame <see cref="GetThumbnail"/> path, which itself falls back to the FFmpeg process.
		/// </summary>
		internal static unsafe byte[]?[] GetGrayFrames(
			string filePath,
			IReadOnlyList<double> positionsSeconds,
			bool extendedLogging,
			CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			const int N = 32;
			var frames = new byte[]?[positionsSeconds.Count];
			if (ShouldUseNativeBinding) {
				using var lease = EnterHardwareDecoder(cancellationToken);
				try {
					using var vsd = new VideoStreamDecoder(
						filePath, GetConfiguredHardwareDeviceType(), cancellationToken: cancellationToken);
					VideoFrameConverter? converter = null;
					Size converterSourceSize = default;
					AVPixelFormat converterSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
					try {
						for (int i = 0; i < positionsSeconds.Count; i++) {
							cancellationToken.ThrowIfCancellationRequested();
							if (!vsd.TryDecodeFrame(out var srcFrame, TimeSpan.FromSeconds(positionsSeconds[i])))
								continue;
							cancellationToken.ThrowIfCancellationRequested();

							Size sourceSize = new(
								srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
								srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
							AVPixelFormat srcPixFmt = vsd.IsHardwareDecode ? (AVPixelFormat)srcFrame.format : vsd.PixelFormat;
							if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB ||
								sourceSize.Width <= 0 || sourceSize.Height <= 0)
								continue;

							if (converter == null || sourceSize != converterSourceSize || srcPixFmt != converterSrcFmt) {
								converter?.Dispose();
								converter = new VideoFrameConverter(
									sourceSize, srcPixFmt,
									new Size(N, N), AVPixelFormat.AV_PIX_FMT_GRAY8,
									VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
								converterSourceSize = sourceSize;
								converterSrcFmt = srcPixFmt;
							}

							frames[i] = ExtractGray32FromFrame(converter.Convert(srcFrame));
						}
					}
					finally {
						converter?.Dispose();
					}
					cancellationToken.ThrowIfCancellationRequested();
					RecordNativeSuccess();
				}
				catch (OperationCanceledException) {
					throw;
				}
				catch (Exception e) {
					// One failure recorded per video file; the per-frame fallback below still
					// re-attempts native but does not record (issues #793/#795).
					RecordNativeFailure(filePath, e, cancellationToken);
				}
			}

			for (int i = 0; i < positionsSeconds.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested();
				frames[i] ??= GetThumbnail(new FfmpegSettings {
					File = filePath,
					Position = TimeSpan.FromSeconds(positionsSeconds[i]),
					GrayScale = 1
				}, extendedLogging, cancellationToken);
			}
			return frames;
		}

		internal static bool ShouldNormalizeImageThumbnail(FfmpegSettings settings, string diagnostic) =>
			settings.SoftwareDecodeOnly &&
			FileUtils.ImageExtensions.Contains(Path.GetExtension(settings.File), StringComparer.OrdinalIgnoreCase) &&
			!string.IsNullOrEmpty(diagnostic) &&
			diagnostic.Contains(SimpleComplexFilterConflict, StringComparison.OrdinalIgnoreCase);

		internal static bool ShouldSeekThumbnailInput(FfmpegSettings settings) =>
			settings.Position != TimeSpan.Zero ||
			!FileUtils.ImageExtensions.Contains(Path.GetExtension(settings.File), StringComparer.OrdinalIgnoreCase);

		internal static string? BuildThumbnailFilter(FfmpegSettings settings, string? userVfFilter) {
			bool isGrayByte = settings.GrayScale == 1;
			if (isGrayByte) {
				string vfChain = $"scale=32:32:flags=bicubic,format=gray";
				return userVfFilter != null ? $"{userVfFilter},{vfChain}" : vfChain;
			}

			if (settings.Fullsize == 1)
				return userVfFilter;

			int maxWidth = settings.MaxWidth > 0 ? settings.MaxWidth : 100;
			string thumbnailFilter = $"scale=min({maxWidth}\\,iw):min({maxWidth}\\,ih):force_original_aspect_ratio=decrease";
			return userVfFilter != null ? $"{thumbnailFilter},{userVfFilter}" : thumbnailFilter;
		}

		internal static byte[]? RetryThumbnailWithNormalizedPng(
			FfmpegSettings settings,
			CancellationToken cancellationToken,
			Func<string, string, CancellationToken, bool> normalize,
			Func<FfmpegSettings, CancellationToken, byte[]?> retry) {
			string normalizedPath = Path.Combine(Path.GetTempPath(), $"vdf-{Guid.NewGuid():N}.png");
			try {
				cancellationToken.ThrowIfCancellationRequested();
				if (!normalize(settings.File, normalizedPath, cancellationToken))
					return null;

				FfmpegSettings normalizedSettings = settings;
				normalizedSettings.File = normalizedPath;
				return retry(normalizedSettings, cancellationToken);
			}
			finally {
				try { File.Delete(normalizedPath); }
				catch (Exception e) {
					Logger.Instance.Info($"Failed to remove temporary normalized image '{normalizedPath}': {e.Message}");
				}
			}
		}

		internal static IReadOnlyList<string> BuildImageNormalizationArguments(string sourcePath) => new[] {
			"-hide_banner", "-loglevel", "error", "-nostdin",
			"-i", FFToolsUtils.LongPathFix(sourcePath),
			"-frames:v", "1", "-c:v", "png", "-compression_level", "0", "-f", "image2pipe", "pipe:1"
		};

		static bool NormalizeImageToPng(string sourcePath, string outputPath, CancellationToken cancellationToken) {
			string ffmpegPath = FFmpegPath;
			var psi = new ProcessStartInfo {
				FileName = ffmpegPath,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = Path.GetDirectoryName(ffmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			foreach (string argument in BuildImageNormalizationArguments(sourcePath))
				psi.ArgumentList.Add(argument);

			using var process = new Process { StartInfo = psi };
			var stderr = new StringBuilder();
			object stderrLock = new();
			try {
				process.Start();
				process.ErrorDataReceived += (_, e) => {
					if (e.Data == null) return;
					lock (stderrLock)
						stderr.AppendLine(e.Data);
				};
				process.BeginErrorReadLine();
				long outputLength;
				using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					CopyOutputAndWaitForExit(
						process, output, TimeSpan.FromMinutes(2), cancellationToken);
					outputLength = output.Length;
				}
				string diagnostic = stderr.ToString();
				if (process.ExitCode == 0 && outputLength > 0)
					return true;

				Logger.Instance.Info($"FFmpeg image normalization failed for '{sourcePath}': " +
					$"exit={process.ExitCode}, bytes={outputLength}. {diagnostic}");
				return false;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				throw;
			}
			catch (Exception e) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				Logger.Instance.Info($"FFmpeg image normalization failed for '{sourcePath}': {e.Message}");
				return false;
			}
		}

		public static unsafe byte[]? GetThumbnail(
			FfmpegSettings settings,
			bool extendedLogging,
			CancellationToken cancellationToken = default) {
			using var lease = settings.SoftwareDecodeOnly ? null : EnterHardwareDecoder(cancellationToken);
			return GetThumbnailCore(settings, extendedLogging, cancellationToken, allowNormalizationFallback: true);
		}

		static unsafe byte[]? GetThumbnailCore(
			FfmpegSettings settings,
			bool extendedLogging,
			CancellationToken cancellationToken,
			bool allowNormalizationFallback) {

			const int N = 32;
			const int ExpectedBytes = N * N;
			cancellationToken.ThrowIfCancellationRequested();
			bool isGrayByte = settings.GrayScale == 1;
			Exception? processFailure = null;

			try {
				if (ShouldUseNativeBinding) {


					AVHWDeviceType HWDevice = settings.SoftwareDecodeOnly
						? AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
						: GetConfiguredHardwareDeviceType();

					using var vsd = new VideoStreamDecoder(
						settings.File, HWDevice, cancellationToken: cancellationToken);

					Size sourceSize = vsd.FrameSize;

					// Decode first so we know the real source pixel format. For HW decode
					// we can't know this up front — the downloaded sw_format depends on
					// the stream's bit depth (NV12 for 8-bit, P010LE for 10-bit HEVC, etc.).
					if (!vsd.TryDecodeFrame(out var srcFrame, settings.Position))
						throw new Exception($"TryDecodeFrame failed at pos={settings.Position} for '{settings.File}'. size={sourceSize.Width}x{sourceSize.Height}");
					cancellationToken.ThrowIfCancellationRequested();

					AVPixelFormat srcPixFmt = vsd.IsHardwareDecode
						? (AVPixelFormat)srcFrame.format
						: vsd.PixelFormat;
					if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB)
						throw new Exception($"Invalid source pixel format {srcPixFmt}");

					if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
						throw new Exception($"Invalid source frame dimensions {sourceSize.Width}x{sourceSize.Height}.");

					Size destinationSize = isGrayByte ? new Size(N, N) :
						settings.Fullsize == 1 ?
							sourceSize :
							ScaleToMaxWidth(sourceSize, settings.MaxWidth > 0 ? settings.MaxWidth : 100);

					AVPixelFormat destinationPixelFrmt = isGrayByte ?
						AVPixelFormat.AV_PIX_FMT_GRAY8 :
						AVPixelFormat.AV_PIX_FMT_YUVJ420P;

					using var vfc = new VideoFrameConverter(
										sourceSize: sourceSize,
										sourcePixelFormat: srcPixFmt,
										destinationSize: destinationSize,
										destinationPixelFormat: destinationPixelFrmt,
										quality: VideoFrameConverter.ScaleQuality.Bicubic,
										bitExact: false);

					AVFrame convertedFrame = vfc.Convert(srcFrame);

					if (convertedFrame.data[0] == null)
						throw new Exception("Converted frame has no data[0] (null).");


					if (isGrayByte) {
						int width = convertedFrame.width; // should be 32
						if (convertedFrame.linesize[0] < width)
							throw new Exception($"Invalid linesize ({convertedFrame.linesize[0]}) for width {width}.");
						int height = convertedFrame.height; // should be 32
						int srcStride = convertedFrame.linesize[0]; // can be >= width (padding)
						IntPtr srcPtr = (IntPtr)convertedFrame.data[0];

						if (width != N || height != N)
							throw new Exception($"Unexpected size {width}x{height}, expected {N}x{N}.");

						byte[] outBuf = new byte[width * height]; // 1024
						fixed (byte* destPtr = outBuf) {
							byte* sourcePtr = (byte*)srcPtr;
							for (int y = 0; y < height; y++) {
								// Source: y*stride bytes offset; Target: y*width bytes
								Buffer.MemoryCopy(sourcePtr + (y * srcStride), destPtr + (y * width), width, width);
							}
						}
						return outBuf;
					}
					else {
						if (convertedFrame.width <= 0 || convertedFrame.height <= 0)
							throw new Exception($"Invalid converted frame dimensions {convertedFrame.width}x{convertedFrame.height}.");
						return JpegFrameEncoder.Encode(convertedFrame,
							settings.JpegQuality > 0 ? settings.JpegQuality : DefaultJpegQuality);
					}
				}
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception e) {
				if (cancellationToken.IsCancellationRequested)
					throw new OperationCanceledException(cancellationToken);
				Logger.Instance.Info($"Failed using native FFmpeg binding on '{settings.File}', try switching to process mode. Exception: {e}");
				TryDisableHardwareAccelerationAfterFailure(e.ToString(), settings.File, e);
			}

			FFHardwareAccelerationMode processHardwareMode = settings.SoftwareDecodeOnly
				? FFHardwareAccelerationMode.none
				: EffectiveHardwareAccelerationMode;

			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardInput = false,
				RedirectStandardOutput = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				// Always capture stderr: when FFmpeg fails, its error output is the only
				// diagnostic there is. Logged on failure regardless of the logging setting
				// (issue #780 — 'exited with: 134' with no further detail is undebuggable).
				RedirectStandardError = true,
				WindowStyle = ProcessWindowStyle.Hidden
			};

			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");

			psi.ArgumentList.Add("-nostdin");

			if (processHardwareMode != FFHardwareAccelerationMode.none) {
				psi.ArgumentList.Add("-hwaccel");
				psi.ArgumentList.Add(processHardwareMode.ToString());
			}

			// -ss before -i (faster seek, may be less accurate; OK for frame sampling)
			// Seeking an image2 input to zero can consume its only frame in FFmpeg.
			if (ShouldSeekThumbnailInput(settings)) {
				psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(settings.Position.ToString(null, CultureInfo.InvariantCulture));
			}
			psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(FFToolsUtils.LongPathFix(settings.File));

			// Parse CustomFFArguments up front so we can detect a user-supplied -vf and merge it
			// into our own filter chain rather than letting a second -vf silently override the
			// scale filter (last -vf wins in ffmpeg). See: https://github.com/0x90d/videoduplicatefinder/issues/588
			string? userVfFilter = null;
			var remainingCustomArgs = new List<string>();
			if (!string.IsNullOrWhiteSpace(CustomFFArguments)) {
				var tokens = TokenizeArgs(CustomFFArguments);
				for (int ti = 0; ti < tokens.Count; ti++) {
					if ((tokens[ti] == "-vf" || tokens[ti] == "-filter:v") && ti + 1 < tokens.Count)
						userVfFilter = tokens[++ti];
					else
						remainingCustomArgs.Add(tokens[ti]);
				}
			}

			// Filter chain: scale + gray
			if (isGrayByte) {
				psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add(BuildThumbnailFilter(settings, userVfFilter)!);
				psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("rawvideo");
				psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("gray");
			}
			else {
				string? vfChain = BuildThumbnailFilter(settings, userVfFilter);
				if (vfChain != null) {
					// Downscale-only fit to maxWidth x maxWidth; small sources keep their size.
					psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add(vfChain);
				}
				psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("mjpeg");
				// Map 1-100 quality onto MJPEG's 2-31 qscale (lower = better), same curve
				// as JpegFrameEncoder so CLI and native output comparable quality.
				int quality = settings.JpegQuality > 0 ? settings.JpegQuality : DefaultJpegQuality;
				psi.ArgumentList.Add("-q:v"); psi.ArgumentList.Add(Math.Clamp(2 + (100 - quality) / 10, 2, 31).ToString(CultureInfo.InvariantCulture));
			}

			psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");

			foreach (var item in remainingCustomArgs)
				psi.ArgumentList.Add(item);
			psi.ArgumentList.Add("pipe:1"); // stdout

			////https://docs.microsoft.com/en-us/dotnet/csharp/how-to/concatenate-multiple-strings#string-literals
			//string ffmpegArguments = $" -hide_banner -loglevel {(extendedLogging ? "error" : "quiet")}" +
			//	$" -y -hwaccel {HardwareAccelerationMode} -ss {settings.Position} -i \"{FFToolsUtils.LongPathFix(settings.File)}\"" +
			//	$" -t 1 -f {(isGrayByte ? "rawvideo -pix_fmt gray" : "mjpeg")} -vframes 1" +
			//	$" {(isGrayByte ? "-s 16x16" : (settings.Fullsize == 1 ? string.Empty : "-vf scale=100:-1"))} {CustomFFArguments} \"-\"";

			using var process = new Process {
				StartInfo = psi
			};
			string errOut = string.Empty;
			// Collapse consecutive identical stderr lines: a single broken HEVC/H.264
			// stream can emit the same decoder error tens of thousands of times per
			// file (e.g. "[hevc] Error constructing the frame RPS"), turning the log
			// into noise. Track the last line and a repeat count, then flush.
			string lastErrLine = string.Empty;
			int repeatCount = 0;
			byte[]? bytes = null;
			try {
				process.EnableRaisingEvents = true;
				process.Start();
				process.ErrorDataReceived += new DataReceivedEventHandler((sender, e) => {
					if (e.Data?.Length > 0) {
						if (e.Data == lastErrLine) {
							repeatCount++;
						}
						else {
							if (repeatCount > 0) {
								errOut += $" (repeated {repeatCount} more time{(repeatCount == 1 ? string.Empty : "s")})";
								repeatCount = 0;
							}
							errOut += Environment.NewLine + e.Data;
							lastErrLine = e.Data;
						}
					}
				});
				process.BeginErrorReadLine();
				using var ms = new MemoryStream();
				CopyOutputAndWaitForExit(
					process, ms, settings.SoftwareDecodeOnly ? TimeSpan.FromMinutes(2) : TimeSpan.FromMilliseconds(TimeoutDuration), cancellationToken);

				if (process.ExitCode != 0)
					throw new FFInvalidExitCodeException($"FFmpeg exited with: {process.ExitCode}");

				bytes = ms.ToArray();
				if (bytes.Length == 0)
					bytes = null;   // Makes subsequent checks easier
				else if (isGrayByte && bytes.Length != ExpectedBytes) {
					errOut += $"{Environment.NewLine}graybytes length != {ExpectedBytes} (got {bytes.Length})";
					bytes = null;
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				try {
					if (process.HasExited == false)
						process.Kill(entireProcessTree: true);
				}
				catch { }
				throw;
			}
			catch (Exception e) {
				processFailure = e;
				errOut += $"{Environment.NewLine}{e.Message}";
				try {
					if (process.HasExited == false)
						process.Kill(entireProcessTree: true);
				}
				catch { }
				bytes = null;
			}
			if (repeatCount > 0)
				errOut += $" (repeated {repeatCount} more time{(repeatCount == 1 ? string.Empty : "s")})";
			bool shouldNormalize = bytes == null && allowNormalizationFallback &&
				ShouldNormalizeImageThumbnail(settings, errOut);
			// Failures always log (including FFmpeg's stderr); success-with-warnings only
			// when extended logging is enabled, to avoid noise from benign decoder chatter.
			if (bytes == null || (extendedLogging && errOut.Length > 0)) {
				if (shouldNormalize) {
					Logger.Instance.Info($"FFmpeg reported a simple/complex filter conflict for still image '{settings.File}'. " +
						$"Retrying once through a temporary PNG.{errOut}");
				}
				else {
					string message = $"{((bytes == null) ? "ERROR: Failed to retrieve" : "WARNING: Problems while retrieving")} {(isGrayByte ? "graybytes" : "thumbnail")} from: {settings.File}";
					if (extendedLogging) {
						var args = string.Join(" ", psi.ArgumentList);
						message += $":{Environment.NewLine}{FFmpegPath} {args}";
					}
					Logger.Instance.Info($"{message}{errOut}");
				}
			}
			if (bytes == null &&
				processHardwareMode is FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto &&
				TryDisableHardwareAccelerationAfterFailure(errOut, settings.File, processFailure, processHardwareMode)) {
				settings.SoftwareDecodeOnly = true;
				return GetThumbnail(settings, extendedLogging, cancellationToken);
			}
			if (shouldNormalize) {
				return RetryThumbnailWithNormalizedPng(
					settings,
					cancellationToken,
					NormalizeImageToPng,
					(normalizedSettings, token) => GetThumbnailCore(
						normalizedSettings, extendedLogging, token, allowNormalizationFallback: false));
			}
			return bytes;
		}

		internal static bool GetGrayBytesFromVideo(
			FileEntry videoFile,
			List<float> positions,
			double maxSamplingDurationSeconds,
			bool extendedLogging,
			Action<int>? onSampleComplete = null,
			CancellationToken cancellationToken = default,
			Action<int>? onShortBatch = null) {
			cancellationToken.ThrowIfCancellationRequested();
			// Count missing up front to skip FFmpeg entirely when every requested position
			// is already cached. TooDark is evaluated against every requested cached frame.
			int missingPositions = CountMissingGrayBytePositions(videoFile, positions, maxSamplingDurationSeconds);
			if (missingPositions == 0) {
				for (int i = 0; i < positions.Count; i++)
					onSampleComplete?.Invoke(i + 1);
				return !UpdateTooDarkFlag(videoFile, positions, maxSamplingDurationSeconds);
			}

			// Native batch path: open file + decoder + sws context once, walk all positions.
			// The for-loop fallback below recreates them per position, so on a 4-position scan
			// this avoids ~3x of the per-file FFmpeg setup cost.
			if (ShouldUseNativeBinding && TryGetGrayBytesFromVideoNativeBatch(
				videoFile, positions, maxSamplingDurationSeconds,
				onSampleComplete, cancellationToken)) {
				return !UpdateTooDarkFlag(videoFile, positions, maxSamplingDurationSeconds);
			}

			if (missingPositions >= 2 && CanBatchShortVideo(videoFile.Path, videoFile.mediaInfo)) {
				var indices = new List<double>(Math.Min(missingPositions, 6));
				foreach (var sample in positions) {
					double index = videoFile.GetGrayBytesIndex(sample, maxSamplingDurationSeconds);
					if (IsGrayBytesPositionCached(videoFile, index) || indices.Contains(index)) continue;
					indices.Add(index);
					if (indices.Count > 5) break;
				}
				if (indices.Count is >= 2 and <= 5) {
					var frames = TryShortGrayBatch(videoFile.Path, indices.ConvertAll(TimeSpan.FromSeconds), cancellationToken);
					onShortBatch?.Invoke(frames?.Length ?? 0);
					if (frames != null) {
						cancellationToken.ThrowIfCancellationRequested();
						for (int i = 0; i < indices.Count; i++)
							PublishGrayBytesAndPHash(videoFile, indices[i], frames[i]);
						for (int i = 0; i < positions.Count; i++) {
							cancellationToken.ThrowIfCancellationRequested();
							onSampleComplete?.Invoke(i + 1);
						}
						return !UpdateTooDarkFlag(videoFile, positions, maxSamplingDurationSeconds);
					}
				}
			}

			if (missingPositions is >= 2 and <= 5 && !ShouldUseNativeBinding &&
				EffectiveHardwareAccelerationMode == FFHardwareAccelerationMode.none &&
				SupportsIndependentSeeks(videoFile.mediaInfo)) {
				var indices = new List<double>(missingPositions);
				foreach (var sample in positions) {
					double index = videoFile.GetGrayBytesIndex(sample, maxSamplingDurationSeconds);
					if (!IsGrayBytesPositionCached(videoFile, index)) indices.Add(index);
				}
				var frames = TryVideoBatch(videoFile.Path, indices.ConvertAll(TimeSpan.FromSeconds),
					gray: true, maxWidth: 0, cancellationToken);
				if (frames != null) {
					for (int i = 0; i < indices.Count; i++) {
						cancellationToken.ThrowIfCancellationRequested();
						PublishGrayBytesAndPHash(videoFile, indices[i], frames[i]);
					}
					for (int i = 0; i < positions.Count; i++) onSampleComplete?.Invoke(i + 1);
					return !UpdateTooDarkFlag(videoFile, positions, maxSamplingDurationSeconds);
				}
			}

			// Re-count: the batch path may have populated some positions before throwing.
			missingPositions = CountMissingGrayBytePositions(videoFile, positions, maxSamplingDurationSeconds);
			if (missingPositions == 0)
				return !UpdateTooDarkFlag(videoFile, positions, maxSamplingDurationSeconds);

			for (int i = 0; i < positions.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested();
				double position = videoFile.GetGrayBytesIndex(positions[i], maxSamplingDurationSeconds);
				if (IsGrayBytesPositionCached(videoFile, position)) {
					onSampleComplete?.Invoke(i + 1);
					continue;
				}

				var data = GetThumbnail(new FfmpegSettings {
					File = videoFile.Path,
					Position = TimeSpan.FromSeconds(position),
					GrayScale = 1,
				}, extendedLogging, cancellationToken);
				if (data == null) {
					videoFile.Flags.Set(EntryFlags.ThumbnailError);
					return false;
				}
				PublishGrayBytesAndPHash(videoFile, position, data);
				onSampleComplete?.Invoke(i + 1);
			}
			return !UpdateTooDarkFlag(videoFile, positions, maxSamplingDurationSeconds);
		}

		private static List<string> TokenizeArgs(string args) {
			var tokens = new List<string>();
			var current = new System.Text.StringBuilder();
			bool inQuotes = false;
			foreach (char c in args) {
				if (c == '"') {
					inQuotes = !inQuotes;
				}
				else if (c == ' ' && !inQuotes) {
					if (current.Length > 0) {
						tokens.Add(current.ToString());
						current.Clear();
					}
				}
				else {
					current.Append(c);
				}
			}
			if (current.Length > 0)
				tokens.Add(current.ToString());
			return tokens;
		}

		/// <summary>
		/// Extracts a single JPEG thumbnail from a video or image file at the given
		/// position (ignored for images). FFmpeg does the scaling and encoding directly.
		/// Returns null if extraction fails.
		/// </summary>
		public static byte[]? ExtractThumbnailJpeg(string filePath, TimeSpan position, int maxWidth = 0, bool extendedLogging = false, int jpegQuality = 0, CancellationToken cancellationToken = default) {
			return GetThumbnail(new FfmpegSettings {
				File = filePath,
				Position = position,
				GrayScale = 0,
				Fullsize = (byte)(maxWidth == 0 ? 1 : 0),
				MaxWidth = maxWidth,
				JpegQuality = jpegQuality,
			}, extendedLogging, cancellationToken);
		}

		/// <summary>
		/// Extracts one frame as an exact-size 8-bit grayscale plane. Unlike the 32x32
		/// comparison hash, this retains enough spatial detail for cross-resolution
		/// provenance analysis. The caller supplies a cancellation token because these
		/// frames are loaded interactively from the results UI.
		/// </summary>
		internal static async Task<byte[]?> ExtractGrayFrameAsync(
			string filePath,
			TimeSpan position,
			int width,
			int height,
			CancellationToken cancellationToken = default) {
			if (width <= 0 || height <= 0 || string.IsNullOrEmpty(FFmpegPath)) return null;
			using var lease = await EnterHardwareDecoderAsync(cancellationToken).ConfigureAwait(false);
			FFHardwareAccelerationMode processHardwareMode = EffectiveHardwareAccelerationMode;
			int expectedBytes = checked(width * height);
			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardInput = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel");
			psi.ArgumentList.Add("error");
			psi.ArgumentList.Add("-nostdin");
			psi.ArgumentList.Add("-filter_threads");
			psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("-threads");
			psi.ArgumentList.Add("1");
			AddHardwareAccelerationArgument(psi.ArgumentList);
			psi.ArgumentList.Add("-ss");
			psi.ArgumentList.Add(position.ToString(null, CultureInfo.InvariantCulture));
			psi.ArgumentList.Add("-i");
			psi.ArgumentList.Add(FFToolsUtils.LongPathFix(filePath));
			psi.ArgumentList.Add("-vf");
			psi.ArgumentList.Add($"scale={width}:{height}:flags=lanczos,setsar=1,format=gray");
			psi.ArgumentList.Add("-frames:v");
			psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("-threads");
			psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("-f");
			psi.ArgumentList.Add("rawvideo");
			psi.ArgumentList.Add("-pix_fmt");
			psi.ArgumentList.Add("gray");
			psi.ArgumentList.Add("pipe:1");

			using var process = new Process { StartInfo = psi };
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromSeconds(30));
			try {
				process.Start();
				Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
				using var output = new MemoryStream(expectedBytes);
				await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
				await process.WaitForExitAsync(timeout.Token);
				string stderr = await stderrTask;
				if (process.ExitCode != 0 || output.Length != expectedBytes) {
					if (processHardwareMode != FFHardwareAccelerationMode.none &&
						TryDisableHardwareAccelerationAfterFailure(stderr, filePath, attemptedMode: processHardwareMode))
						return await ExtractGrayFrameAsync(
							filePath, position, width, height, cancellationToken);
					Logger.Instance.Info($"AI-upscale frame extraction failed for '{filePath}' at {position}: " +
						$"exit={process.ExitCode}, bytes={output.Length}/{expectedBytes}. {stderr}");
					return null;
				}
				return GetExactOutput(output, expectedBytes);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				Logger.Instance.Info($"AI-upscale frame extraction timed out for '{filePath}' at {position}.");
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				if (processHardwareMode is FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto) {
					DisableHardwareAccelerationForSession("CUDA extraction timeout", filePath);
					return await ExtractGrayFrameAsync(
						filePath, position, width, height, cancellationToken);
				}
				return null;
			}
			catch (OperationCanceledException) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				throw;
			}
			catch (Exception e) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				Logger.Instance.Info($"AI-upscale frame extraction failed for '{filePath}' at {position}: {e.Message}");
				return null;
			}
		}

		// MemoryStream(int) exposes its exact initial buffer. The fixed-size frame
		// paths already validate the byte count, so return that buffer directly when
		// FFmpeg produced exactly the requested payload. This avoids a second large
		// allocation and copy for multi-frame AI/deep-review extraction. Keep the
		// ToArray fallback for streams that expanded or are not exposable.
		static byte[] GetExactOutput(MemoryStream output, int expectedBytes) {
			if (output.Length == expectedBytes && output.TryGetBuffer(out ArraySegment<byte> segment) &&
				segment.Offset == 0 && segment.Array is { Length: var length } && length == expectedBytes)
				return segment.Array;
			return output.ToArray();
		}

		/// <summary>
		/// Extracts several exact-size grayscale frames in one FFmpeg process. Each
		/// timestamp is a separately seeked input, avoiding one process launch per
		/// frame while retaining fast random access in long videos.
		/// </summary>
		public static async Task<List<byte[]>?> ExtractGrayFramesAsync(
			string filePath,
			IReadOnlyList<TimeSpan> positions,
			int width,
			int height,
			CancellationToken cancellationToken = default) {
			if (positions.Count == 0 || width <= 0 || height <= 0 || string.IsNullOrEmpty(FFmpegPath)) return null;
			FFHardwareAccelerationMode processHardwareMode = EffectiveHardwareAccelerationMode;
			if (processHardwareMode != FFHardwareAccelerationMode.none) {
				// Each seeked input gets its own hardware decoder and surface pool. Keep
				// the configured accelerator and sample positions, using one pool at a time.
				var samples = new List<byte[]>(positions.Count);
				foreach (var position in positions) {
					cancellationToken.ThrowIfCancellationRequested();
					var sample = await ExtractGrayFrameAsync(filePath, position, width, height, cancellationToken);
					if (sample == null) return null;
					samples.Add(sample);
				}
				return samples;
			}
			int frameBytes = checked(width * height);
			int expectedBytes = checked(frameBytes * positions.Count);
			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardInput = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel");
			psi.ArgumentList.Add("error");
			psi.ArgumentList.Add("-nostdin");
			foreach (TimeSpan position in positions) {
				// Each seek opens its own decoder. Bound each decoder independently.
				psi.ArgumentList.Add("-threads");
				psi.ArgumentList.Add("1");
				AddHardwareAccelerationArgument(psi.ArgumentList);
				psi.ArgumentList.Add("-ss");
				psi.ArgumentList.Add(position.ToString(null, CultureInfo.InvariantCulture));
				psi.ArgumentList.Add("-i");
				psi.ArgumentList.Add(FFToolsUtils.LongPathFix(filePath));
			}

			var filter = new StringBuilder();
			for (int index = 0; index < positions.Count; index++)
				filter.Append(CultureInfo.InvariantCulture,
					$"[{index}:v:0]trim=start_frame=0:end_frame=1,setpts=PTS-STARTPTS," +
					$"scale={width}:{height}:flags=lanczos,setsar=1,format=gray[v{index}];");
			for (int index = 0; index < positions.Count; index++)
				filter.Append($"[v{index}]");
			filter.Append(CultureInfo.InvariantCulture, $"concat=n={positions.Count}:v=1:a=0[out]");
			psi.ArgumentList.Add("-filter_complex_threads");
			psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("-filter_complex");
			psi.ArgumentList.Add(filter.ToString());
			psi.ArgumentList.Add("-map");
			psi.ArgumentList.Add("[out]");
			psi.ArgumentList.Add("-frames:v");
			psi.ArgumentList.Add(positions.Count.ToString(CultureInfo.InvariantCulture));
			psi.ArgumentList.Add("-fps_mode");
			psi.ArgumentList.Add("passthrough");
			psi.ArgumentList.Add("-threads");
			psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("-f");
			psi.ArgumentList.Add("rawvideo");
			psi.ArgumentList.Add("-pix_fmt");
			psi.ArgumentList.Add("gray");
			psi.ArgumentList.Add("pipe:1");

			using var process = new Process { StartInfo = psi };
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromSeconds(90));
			try {
				process.Start();
				Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
				using var output = new MemoryStream(expectedBytes);
				await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
				await process.WaitForExitAsync(timeout.Token);
				string stderr = await stderrTask;
				if (process.ExitCode != 0 || output.Length != expectedBytes) {
					if (processHardwareMode != FFHardwareAccelerationMode.none &&
						TryDisableHardwareAccelerationAfterFailure(stderr, filePath, attemptedMode: processHardwareMode))
						return await ExtractGrayFramesAsync(
							filePath, positions, width, height, cancellationToken);
					Logger.Instance.Info($"AI-upscale multi-frame extraction failed for '{filePath}': " +
						$"exit={process.ExitCode}, bytes={output.Length}/{expectedBytes}. {stderr}");
					return null;
				}
				byte[] bytes = GetExactOutput(output, expectedBytes);
				var frames = new List<byte[]>(positions.Count);
				for (int index = 0; index < positions.Count; index++) {
					var frame = new byte[frameBytes];
					Buffer.BlockCopy(bytes, index * frameBytes, frame, 0, frameBytes);
					frames.Add(frame);
				}
				return frames;
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				Logger.Instance.Info($"AI-upscale multi-frame extraction timed out for '{filePath}'.");
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				if (processHardwareMode is FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto) {
					DisableHardwareAccelerationForSession("CUDA extraction timeout", filePath);
					return await ExtractGrayFramesAsync(
						filePath, positions, width, height, cancellationToken);
				}
				return null;
			}
			catch (OperationCanceledException) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				throw;
			}
			catch (Exception e) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				Logger.Instance.Info($"AI-upscale multi-frame extraction failed for '{filePath}': {e.Message}");
				return null;
			}
		}

		/// <summary>
		/// Extracts several BGRA frames in one process for durable review caches. The
		/// caller can derive both grayscale comparison data and a colour contact sheet
		/// from this single source-media pass. A concat-demuxer script is supplied on
		/// stdin so FFmpeg has exactly one input and opens each seek window serially;
		/// this avoids 21 simultaneous demuxer contexts hammering one mechanical disk.
		/// </summary>
		public static async Task<List<byte[]>?> ExtractBgraFramesAsync(
			string filePath,
			IReadOnlyList<TimeSpan> positions,
			int width,
			int height,
			CancellationToken cancellationToken = default) {
			if (positions.Count == 0 || width <= 0 || height <= 0 || string.IsNullOrEmpty(FFmpegPath)) return null;
			int frameBytes = checked(width * height * 4);
			int expectedBytes = checked(frameBytes * positions.Count);
			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			foreach (string argument in BuildBgraFrameArguments(positions.Count, width, height))
				psi.ArgumentList.Add(argument);
			string concatScript = BuildBgraConcatScript(filePath, positions);

			using var process = new Process { StartInfo = psi };
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromMinutes(5));
			try {
				process.Start();
				Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
				await process.StandardInput.WriteAsync(concatScript.AsMemory(), timeout.Token);
				await process.StandardInput.FlushAsync(timeout.Token);
				process.StandardInput.Close();
				using var output = new MemoryStream(expectedBytes);
				await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
				await process.WaitForExitAsync(timeout.Token);
				string stderr = await stderrTask;
				if (process.ExitCode != 0 || output.Length != expectedBytes) {
					Logger.Instance.Info($"Deep-review frame extraction failed for '{filePath}': " +
						$"exit={process.ExitCode}, bytes={output.Length}/{expectedBytes}. {stderr} " +
						"Retrying with serial single-frame seeks.");
					return await ExtractBgraFramesSerialAsync(
						filePath, positions, width, height, cancellationToken);
				}
				byte[] bytes = GetExactOutput(output, expectedBytes);
				var frames = new List<byte[]>(positions.Count);
				for (int index = 0; index < positions.Count; index++) {
					var frame = new byte[frameBytes];
					Buffer.BlockCopy(bytes, index * frameBytes, frame, 0, frameBytes);
					frames.Add(frame);
				}
				return frames;
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				Logger.Instance.Info($"Deep-review frame extraction timed out for '{filePath}'.");
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				return await ExtractBgraFramesSerialAsync(
					filePath, positions, width, height, cancellationToken);
			}
			catch (OperationCanceledException) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				throw;
			}
			catch (Exception e) {
				try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
				Logger.Instance.Info($"Deep-review frame extraction failed for '{filePath}': {e.Message}. " +
					"Retrying with serial single-frame seeks.");
				return await ExtractBgraFramesSerialAsync(
					filePath, positions, width, height, cancellationToken);
			}
		}

		static async Task<List<byte[]>?> ExtractBgraFramesSerialAsync(
			string filePath,
			IReadOnlyList<TimeSpan> positions,
			int width,
			int height,
			CancellationToken cancellationToken) {
			int frameBytes = checked(width * height * 4);
			var frames = new List<byte[]>(positions.Count);
			foreach (TimeSpan position in positions) {
				cancellationToken.ThrowIfCancellationRequested();
				var psi = new ProcessStartInfo {
					FileName = FFmpegPath,
					CreateNoWindow = true,
					RedirectStandardInput = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
					WindowStyle = ProcessWindowStyle.Hidden
				};
				foreach (string argument in BuildSerialBgraFrameArguments(
					filePath, position, width, height))
					psi.ArgumentList.Add(argument);

				using var process = new Process { StartInfo = psi };
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeout.CancelAfter(TimeSpan.FromMinutes(2));
				try {
					process.Start();
					Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
					using var output = new MemoryStream(frameBytes);
					await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
					await process.WaitForExitAsync(timeout.Token);
					string stderr = await stderrTask;
					if (process.ExitCode != 0 || output.Length != frameBytes) {
						Logger.Instance.Info($"Deep-review serial frame extraction failed for '{filePath}' " +
							$"at {position}: exit={process.ExitCode}, bytes={output.Length}/{frameBytes}. {stderr}");
						return null;
					}
					frames.Add(GetExactOutput(output, frameBytes));
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
					try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
					Logger.Instance.Info(
						$"Deep-review serial frame extraction timed out for '{filePath}' at {position}.");
					return null;
				}
				catch (OperationCanceledException) {
					try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
					throw;
				}
				catch (Exception ex) {
					try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
					Logger.Instance.Info($"Deep-review serial frame extraction failed for '{filePath}' " +
						$"at {position}: {ex.Message}");
					return null;
				}
			}
			return frames;
		}

		internal static IReadOnlyList<string> BuildBgraFrameArguments(int frameCount, int width, int height) {
			if (frameCount <= 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
			if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
			if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

			return new[] {
				"-hide_banner", "-loglevel", "error", "-nostdin",
				// Decoder, simple filters and the raw-video encoder each stay single-threaded.
				"-threads", "1",
				"-protocol_whitelist", "file,pipe,crypto,data",
				"-f", "concat", "-safe", "0", "-segment_time_metadata", "1", "-copyts",
				// The concat demuxer is the only FFmpeg input. It opens the repeated source
				// entries one after another instead of retaining one context per sample.
				"-i", "pipe:0",
				"-an", "-filter_threads", "1", "-filter_complex_threads", "1",
				"-vf", $"select=concatdec_select,setpts=PTS-STARTPTS," +
					$"fps=fps=1:start_time=0:round=near:eof_action=pass," +
					$"scale={width}:{height}:flags=lanczos,setsar=1,format=bgra",
				"-frames:v", frameCount.ToString(CultureInfo.InvariantCulture),
				"-fps_mode", "passthrough", "-threads", "1",
				"-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"
			};
		}

		internal static IReadOnlyList<string> BuildSerialBgraFrameArguments(
			string filePath, TimeSpan position, int width, int height) {
			if (string.IsNullOrWhiteSpace(filePath))
				throw new ArgumentException("A source path is required.", nameof(filePath));
			if (position < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(position));
			if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
			if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
			return new[] {
				"-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
				"-ss", position.ToString(null, CultureInfo.InvariantCulture),
				"-i", FFToolsUtils.LongPathFix(filePath),
				"-an", "-frames:v", "1", "-filter_threads", "1",
				"-vf", $"scale={width}:{height}:flags=lanczos,setsar=1,format=bgra",
				"-threads", "1", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"
			};
		}

		internal static string BuildBgraConcatScript(string filePath, IReadOnlyList<TimeSpan> positions) {
			if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("A source path is required.", nameof(filePath));
			if (positions.Count == 0) throw new ArgumentException("At least one position is required.", nameof(positions));

			string escapedPath = EscapeFfconcatPath(FFToolsUtils.LongPathFix(Path.GetFullPath(filePath)));
			var script = new StringBuilder("ffconcat version 1.0\n");
			foreach (TimeSpan requestedPosition in positions) {
				double startSeconds = Math.Max(0, requestedPosition.TotalSeconds);
				double endSeconds = startSeconds + 1;
				script.Append("file '").Append(escapedPath).Append("'\n");
				script.Append(CultureInfo.InvariantCulture, $"inpoint {startSeconds:0.0000000}\n");
				script.Append(CultureInfo.InvariantCulture, $"outpoint {endSeconds:0.0000000}\n");
				// A fixed virtual duration gives the fps filter one output slot per seek
				// window even when the last window reaches beyond the physical EOF.
				script.Append("duration 1.0000000\n");
			}
			return script.ToString();
		}

		static string EscapeFfconcatPath(string path) => path.Replace("'", "'\\''", StringComparison.Ordinal);

		/// <summary>Downscale-only fit into a maxDim x maxDim bounding box, preserving aspect ratio.</summary>
		static Size ScaleToMaxWidth(Size source, int maxDim) {
			if (source.Width <= maxDim && source.Height <= maxDim)
				return source;
			double factor = Math.Max(source.Width / (double)maxDim, source.Height / (double)maxDim);
			return new Size(
				Math.Max(1, (int)Math.Round(source.Width / factor)),
				Math.Max(1, (int)Math.Round(source.Height / factor)));
		}

		/// <summary>
		/// Native fast path for hashing a still image: decodes the (single) frame once and
		/// returns both the 32x32 gray bytes and the source dimensions, avoiding a separate
		/// ffprobe call. Returns false when the native binding is unavailable or decoding
		/// fails — callers fall back to the CLI path.
		/// </summary>
		internal static unsafe bool TryGetImageInfoAndGrayBytes(
			string path,
			out byte[]? grayBytes,
			out int width,
			out int height,
			bool extendedLogging,
			CancellationToken cancellationToken = default) {
			const int N = 32;
			grayBytes = null;
			width = 0;
			height = 0;
			if (!ShouldUseNativeBinding)
				return false;
			try {
				cancellationToken.ThrowIfCancellationRequested();
				// Stills never benefit from HW decoders (and some HW paths reject them).
				using var vsd = new VideoStreamDecoder(path, cancellationToken: cancellationToken);
				if (!vsd.TryDecodeFrame(out var srcFrame, TimeSpan.Zero))
					throw new Exception($"TryDecodeFrame failed for image '{path}'");
				cancellationToken.ThrowIfCancellationRequested();

				Size sourceSize = new(
					srcFrame.width > 0 ? srcFrame.width : vsd.FrameSize.Width,
					srcFrame.height > 0 ? srcFrame.height : vsd.FrameSize.Height);
				AVPixelFormat srcPixFmt = vsd.IsHardwareDecode ? (AVPixelFormat)srcFrame.format : vsd.PixelFormat;
				if (srcPixFmt < 0 || srcPixFmt >= AVPixelFormat.AV_PIX_FMT_NB)
					throw new Exception($"Invalid source pixel format {srcPixFmt}");
				if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
					throw new Exception($"Invalid source dimensions {sourceSize.Width}x{sourceSize.Height}");

				using var converter = new VideoFrameConverter(
					sourceSize, srcPixFmt,
					new Size(N, N), AVPixelFormat.AV_PIX_FMT_GRAY8,
					VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
				AVFrame convertedFrame = converter.Convert(srcFrame);
				grayBytes = ExtractGray32FromFrame(convertedFrame);
				width = sourceSize.Width;
				height = sourceSize.Height;
				return true;
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception e) {
				if (cancellationToken.IsCancellationRequested)
					throw new OperationCanceledException(cancellationToken);
				if (extendedLogging)
					Logger.Instance.Info($"Native image decode failed on '{path}', falling back to process mode. Exception: {e}");
				return false;
			}
		}

		/// <summary>
		/// Encodes raw BGRA pixels into a JPEG, optionally downscaling to
		/// <paramref name="maxWidth"/>. Used by the GUI to encode composed thumbnail
		/// strips for the on-disk cache. Native binding preferred; falls back to an
		/// FFmpeg process fed via stdin.
		/// </summary>
		public static unsafe byte[]? EncodeJpegFromBgra(byte[] bgra, int width, int height, int maxWidth = 0, int quality = 0,
			CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			if (bgra == null || width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4)
				return null;
			if (quality <= 0) quality = DefaultJpegQuality;
			Size destSize = maxWidth > 0 ? ScaleToMaxWidth(new Size(width, height), maxWidth) : new Size(width, height);

			if (ShouldUseNativeBinding) {
				try {
					AVFrame* srcFrame = ffmpeg.av_frame_alloc();
					if (srcFrame == null) throw new FFInvalidExitCodeException("Failed to allocate AVFrame.");
					try {
						srcFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
						srcFrame->width = width;
						srcFrame->height = height;
						ffmpeg.av_frame_get_buffer(srcFrame, 0).ThrowExceptionIfError();
						int srcStride = srcFrame->linesize[0];
						int rowBytes = width * 4;
						fixed (byte* src = bgra) {
							for (int y = 0; y < height; y++)
								Buffer.MemoryCopy(src + (long)y * rowBytes, srcFrame->data[0] + (long)y * srcStride, rowBytes, rowBytes);
						}
						using var converter = new VideoFrameConverter(
							new Size(width, height), AVPixelFormat.AV_PIX_FMT_BGRA,
							destSize, AVPixelFormat.AV_PIX_FMT_YUVJ420P,
							VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
						AVFrame converted = converter.Convert(*srcFrame);
						return JpegFrameEncoder.Encode(converted, quality);
					}
					finally {
						ffmpeg.av_frame_free(&srcFrame);
					}
				}
				catch (Exception e) {
					Logger.Instance.Info($"Native BGRA->JPEG encode failed, falling back to process mode. Exception: {e}");
				}
			}

			// CLI fallback: raw BGRA via stdin -> mjpeg via stdout.
			var psi = new ProcessStartInfo {
				FileName = FFmpegPath,
				CreateNoWindow = true,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				WorkingDirectory = Path.GetDirectoryName(FFmpegPath)!,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("quiet");
			psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("rawvideo");
			psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("bgra");
			psi.ArgumentList.Add("-video_size"); psi.ArgumentList.Add($"{width}x{height}");
			psi.ArgumentList.Add("-i"); psi.ArgumentList.Add("pipe:0");
			if (destSize.Width != width)
				{ psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add($"scale={destSize.Width}:-1"); }
			psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("mjpeg");
			psi.ArgumentList.Add("-q:v"); psi.ArgumentList.Add(Math.Clamp(2 + (100 - quality) / 10, 2, 31).ToString(CultureInfo.InvariantCulture));
			psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");
			psi.ArgumentList.Add("pipe:1");

			using var process = new Process { StartInfo = psi };
			try {
				process.Start();
				using var ms = new MemoryStream();
				CopyOutputAndWaitForExit(process, ms, TimeSpan.FromMilliseconds(TimeoutDuration),
					cancellationToken, bgra.AsMemory(0, checked(width * height * 4)));
				if (process.ExitCode != 0)
					throw new FFInvalidExitCodeException($"FFmpeg exited with: {process.ExitCode}");
				byte[] jpeg = ms.ToArray();
				return jpeg.Length > 0 ? jpeg : null;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
			catch (Exception e) {
				Logger.Instance.Info($"BGRA->JPEG encode via FFmpeg process failed: {e.Message}");
				try { if (!process.HasExited) process.Kill(); } catch { }
				return null;
			}
		}
	}

	internal struct FfmpegSettings {
		public byte GrayScale;
		public byte Fullsize;
		public string File;
		public TimeSpan Position;
		/// <summary>Target max width for non-fullsize thumbnails; 0 = default (100). Downscale only.</summary>
		public int MaxWidth;
		/// <summary>JPEG quality 1-100; 0 = default (90).</summary>
		public int JpegQuality;
		/// <summary>Skip hardware acceleration (used for still images).</summary>
		public bool SoftwareDecodeOnly;
	}
}
