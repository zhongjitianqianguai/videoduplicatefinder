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

using FFmpeg.AutoGen;
using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools;

/// <summary>
/// Pins the native-binding hardware-device mapping, in particular the #799 guard:
/// Vulkan must never reach the native FFmpeg binding (it segfaults the whole process
/// on some drivers), so it is downgraded to software decoding here. Other modes map
/// straight through.
/// </summary>
public class HardwareAccelDeviceTypeTests {
	[Fact]
	public void Vulkan_DowngradesToSoftwareForNativeBinding() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.vulkan;
		FfmpegEngine.BeginHardwareAccelerationSession();
		Assert.Equal(AVHWDeviceType.AV_HWDEVICE_TYPE_NONE, FfmpegEngine.GetConfiguredHardwareDeviceType());
	}

	[Theory]
	[InlineData(FFHardwareAccelerationMode.cuda, AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA)]
	[InlineData(FFHardwareAccelerationMode.vaapi, AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI)]
	[InlineData(FFHardwareAccelerationMode.qsv, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV)]
	[InlineData(FFHardwareAccelerationMode.none, AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)]
	public void OtherModes_MapThrough(FFHardwareAccelerationMode mode, AVHWDeviceType expected) {
		FfmpegEngine.HardwareAccelerationMode = mode;
		FfmpegEngine.BeginHardwareAccelerationSession();
		Assert.Equal(expected, FfmpegEngine.GetConfiguredHardwareDeviceType());
	}

	[Fact]
	public void AddHardwareAccelerationArgument_CudaAddsMode() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
		FfmpegEngine.BeginHardwareAccelerationSession();
		var arguments = new List<string>();

		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.Equal(new[] { "-hwaccel", "cuda" }, arguments);
	}

	[Fact]
	public void AddHardwareAccelerationArgument_NoneAddsNothing() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.BeginHardwareAccelerationSession();
		var arguments = new List<string>();

		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.Empty(arguments);
	}

	[Fact]
	public void AddHardwareAccelerationArgument_IsAppliedBeforeEveryInput() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
		FfmpegEngine.BeginHardwareAccelerationSession();
		var arguments = new List<string>();
		for (int i = 0; i < 3; i++) {
			FfmpegEngine.AddHardwareAccelerationArgument(arguments);
			arguments.Add("-ss");
			arguments.Add(i.ToString());
			arguments.Add("-i");
			arguments.Add("video.mp4");
		}

		int[] inputIndexes = arguments.Select((value, index) => (value, index))
			.Where(entry => entry.value == "-i")
			.Select(entry => entry.index)
			.ToArray();
		Assert.Equal(3, inputIndexes.Length);
		for (int input = 0; input < inputIndexes.Length; input++) {
			int inputIndex = inputIndexes[input];
			int segmentStart = input == 0 ? 0 : inputIndexes[input - 1] + 1;
			int hwaccelIndex = arguments.LastIndexOf("-hwaccel", inputIndex - 1);
			Assert.InRange(hwaccelIndex, segmentStart, inputIndex - 1);
			Assert.Equal("cuda", arguments[hwaccelIndex + 1]);
		}
	}

	[Theory]
	[InlineData(-1, FFHardwareAccelerationMode.cuda, 1)]
	[InlineData(8, FFHardwareAccelerationMode.cuda, 1)]
	[InlineData(-1, FFHardwareAccelerationMode.auto, 1)]
	[InlineData(8, FFHardwareAccelerationMode.auto, 1)]
	[InlineData(-1, FFHardwareAccelerationMode.none, -1)]
	[InlineData(8, FFHardwareAccelerationMode.qsv, 8)]
	public void GatherParallelism_CudaIsSerialized(
		int configured,
		FFHardwareAccelerationMode mode,
		int expected) {
		Assert.Equal(expected, ScanEngine.ResolveGatherParallelism(configured, mode));
	}

	[Fact]
	public void FatalCudaFailure_DisablesHardwareForCurrentSession() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
		FfmpegEngine.BeginHardwareAccelerationSession();

		bool disabled = FfmpegEngine.TryDisableHardwareAccelerationAfterFailure(
			"cuvidMapVideoFrame failed -> CUDA_ERROR_MAP_FAILED", "broken.mp4");
		var arguments = new List<string>();
		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.True(disabled);
		Assert.Equal(FFHardwareAccelerationMode.none, FfmpegEngine.EffectiveHardwareAccelerationMode);
		Assert.Empty(arguments);
	}

	[Fact]
	public void OrdinaryDecodeFailure_DoesNotDisableHardware() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
		FfmpegEngine.BeginHardwareAccelerationSession();

		bool disabled = FfmpegEngine.TryDisableHardwareAccelerationAfterFailure(
			"FFmpeg timed out", "damaged.mp4", new InvalidOperationException("FFmpeg timed out"));
		var arguments = new List<string>();
		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.False(disabled);
		Assert.Equal(FFHardwareAccelerationMode.cuda, FfmpegEngine.EffectiveHardwareAccelerationMode);
		Assert.Equal(new[] { "-hwaccel", "cuda" }, arguments);
	}

	[Theory]
	[InlineData(FFHardwareAccelerationMode.cuda)]
	[InlineData(FFHardwareAccelerationMode.auto)]
	public void DecoderTimeout_DisablesCudaAndAutoForTheSession(FFHardwareAccelerationMode mode) {
		FfmpegEngine.HardwareAccelerationMode = mode;
		FfmpegEngine.BeginHardwareAccelerationSession();

		bool disabled = FfmpegEngine.TryDisableHardwareAccelerationAfterFailure(
			string.Empty, "slow.mp4", new TimeoutException("no decoder progress"));
		var arguments = new List<string>();
		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.True(disabled);
		Assert.Equal(FFHardwareAccelerationMode.none, FfmpegEngine.EffectiveHardwareAccelerationMode);
		Assert.Empty(arguments);
	}

	[Fact]
	public void Cancellation_DoesNotDisableHardwareEvenWithFatalDiagnostic() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
		FfmpegEngine.BeginHardwareAccelerationSession();

		bool disabled = FfmpegEngine.TryDisableHardwareAccelerationAfterFailure(
			"CUDA_ERROR_ILLEGAL_ADDRESS", "cancelled.mp4", new OperationCanceledException());
		var arguments = new List<string>();
		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.False(disabled);
		Assert.Equal(FFHardwareAccelerationMode.cuda, FfmpegEngine.EffectiveHardwareAccelerationMode);
		Assert.Equal(new[] { "-hwaccel", "cuda" }, arguments);
	}

	[Fact]
	public void FatalQsvFailure_StillDisablesHardware() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.qsv;
		FfmpegEngine.BeginHardwareAccelerationSession();

		bool disabled = FfmpegEngine.TryDisableHardwareAccelerationAfterFailure(
			"CUDA_ERROR_MAP_FAILED", "broken.mp4", new InvalidOperationException("fatal decoder error"));

		Assert.True(disabled);
		Assert.Equal(FFHardwareAccelerationMode.none, FfmpegEngine.EffectiveHardwareAccelerationMode);
	}

	[Fact]
	public void DecoderTimeout_DoesNotChangeQsvFatalFailurePolicy() {
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.qsv;
		FfmpegEngine.BeginHardwareAccelerationSession();

		bool disabled = FfmpegEngine.TryDisableHardwareAccelerationAfterFailure(
			string.Empty, "slow.mp4", new TimeoutException("no decoder progress"), FFHardwareAccelerationMode.qsv);
		var arguments = new List<string>();
		FfmpegEngine.AddHardwareAccelerationArgument(arguments);

		Assert.False(disabled);
		Assert.Equal(FFHardwareAccelerationMode.qsv, FfmpegEngine.EffectiveHardwareAccelerationMode);
		Assert.Equal(new[] { "-hwaccel", "qsv" }, arguments);
	}

	[Fact]
	public void CopyOutputAndWaitForExit_TimesOutWhenChildKeepsPipeOpen() {
		var startInfo = CreateLongRunningProcessStartInfo();

		using var process = new System.Diagnostics.Process { StartInfo = startInfo };
		process.Start();
		using var output = new MemoryStream();
		try {
			Assert.Throws<TimeoutException>(() => FfmpegEngine.CopyOutputAndWaitForExit(
				process, output, TimeSpan.FromMilliseconds(100)));
			Assert.True(process.WaitForExit(2_000));
		}
		finally {
			try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
		}
	}

	[Fact]
	public void CopyOutputAndWaitForExit_CancellationKillsChildImmediately() {
		var startInfo = CreateLongRunningProcessStartInfo();
		using var process = new System.Diagnostics.Process { StartInfo = startInfo };
		process.Start();
		using var output = new MemoryStream();
		using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

		var stopwatch = System.Diagnostics.Stopwatch.StartNew();
		try {
			Assert.ThrowsAny<OperationCanceledException>(() => FfmpegEngine.CopyOutputAndWaitForExit(
				process, output, TimeSpan.FromSeconds(10), cancellation.Token));
			Assert.True(process.WaitForExit(2_000));
			Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
		}
		finally {
			try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
		}
	}

	[Theory]
	[InlineData(FFHardwareAccelerationMode.auto)]
	[InlineData(FFHardwareAccelerationMode.cuda)]
	public async Task F10_OnlyOneHardwareDecoderAdmittedAndWaitingIsCancelable(FFHardwareAccelerationMode mode) {
		var before = FfmpegEngine.HardwareAccelerationMode;
		try {
			FfmpegEngine.HardwareAccelerationMode = mode;
			FfmpegEngine.BeginHardwareAccelerationSession();
			using var first = await FfmpegEngine.EnterHardwareDecoderAsync(CancellationToken.None);
			Assert.NotNull(first);
			using var cancel = new CancellationTokenSource();
			var waiting = FfmpegEngine.EnterHardwareDecoderAsync(cancel.Token).AsTask();
			Assert.False(waiting.IsCompleted);
			cancel.Cancel();
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
			Assert.True(FfmpegEngine.TryDisableHardwareAccelerationAfterFailure("CUDA_ERROR_MAP_FAILED", "fixture.mp4"));
			using var software = await FfmpegEngine.EnterHardwareDecoderAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
			Assert.Null(software);
		}
		finally {
			FfmpegEngine.HardwareAccelerationMode = before;
			FfmpegEngine.BeginHardwareAccelerationSession();
		}
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void F13_BlockedStandardInputIsCoveredByTimeoutAndCancellation(bool cancel) {
		var startInfo = CreateLongRunningProcessStartInfo();
		startInfo.RedirectStandardInput = true;
		using var process = System.Diagnostics.Process.Start(startInfo)!;
		using var output = new MemoryStream();
		using var cancellation = new CancellationTokenSource();
		if (cancel) cancellation.CancelAfter(150);
		var watch = System.Diagnostics.Stopwatch.StartNew();
		try {
			void Pump() => FfmpegEngine.CopyOutputAndWaitForExit(process, output,
				TimeSpan.FromMilliseconds(cancel ? 10000 : 150), cancellation.Token, new byte[1024 * 1024]);
			if (cancel) Assert.ThrowsAny<OperationCanceledException>(Pump);
			else Assert.Throws<TimeoutException>(Pump);
			Assert.True(process.WaitForExit(2000));
			Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
		}
		finally {
			if (!process.HasExited) process.Kill(entireProcessTree: true);
		}
	}

	[Fact]
	public void F10_NativeFailureTripsSessionBeforeRetryButCancellationDoesNot() {
		var before = FfmpegEngine.HardwareAccelerationMode;
		var native = FfmpegEngine.UseNativeBinding;
		try {
			FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.cuda;
			FfmpegEngine.BeginHardwareAccelerationSession();
			var error = new IOException("CUDA_ERROR_MAP_FAILED");
			Assert.ThrowsAny<OperationCanceledException>(() =>
				FfmpegEngine.RecordNativeFailure("file", error, new CancellationToken(true)));
			Assert.Equal(FFHardwareAccelerationMode.cuda, FfmpegEngine.EffectiveHardwareAccelerationMode);
			FfmpegEngine.RecordNativeFailure("file", error, CancellationToken.None);
			Assert.Equal(FFHardwareAccelerationMode.none, FfmpegEngine.EffectiveHardwareAccelerationMode);
		}
		finally {
			FfmpegEngine.HardwareAccelerationMode = before;
			FfmpegEngine.UseNativeBinding = native;
			FfmpegEngine.BeginHardwareAccelerationSession();
		}
	}

	static System.Diagnostics.ProcessStartInfo CreateLongRunningProcessStartInfo() {
		var startInfo = new System.Diagnostics.ProcessStartInfo {
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};
		if (OperatingSystem.IsWindows()) {
			startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
			startInfo.ArgumentList.Add("/d");
			startInfo.ArgumentList.Add("/c");
			startInfo.ArgumentList.Add("ping -n 6 127.0.0.1 >nul");
		}
		else {
			startInfo.FileName = "/bin/sh";
			startInfo.ArgumentList.Add("-c");
			startInfo.ArgumentList.Add("sleep 5");
		}
		return startInfo;
	}
}
