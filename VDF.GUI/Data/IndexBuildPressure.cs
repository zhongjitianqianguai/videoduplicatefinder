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

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace VDF.GUI.Data {
	internal sealed class IndexBuildPressure : IDisposable {
		const int MiB = 1024 * 1024;
		const int SampleMilliseconds = 1000;
		internal static Action<bool>? WorkerPauseChanged { get; set; }
		internal Action<bool>? PauseChanged { get; init; }
		internal long BytesPerSecond { get; private set; } = 3L * MiB;
		readonly string? localDrive;
		IntPtr query;
		IntPtr idle;
		IntPtr queue;
		long sampled;
		int shellTimeouts;

		internal IndexBuildPressure(string path) {
			if (!OperatingSystem.IsWindows()) return;
			string? drive = Path.GetPathRoot(path);
			if (drive?.Length != 3 || GetDriveTypeW(drive) != 3) return;
			localDrive = drive;
			string counter = @"\LogicalDisk(" + drive[..2] + @")\";
			if (PdhOpenQueryW(IntPtr.Zero, 0, out query) != 0 ||
				PdhAddEnglishCounterW(query, counter + "% Idle Time", 0, out idle) != 0 ||
				PdhAddEnglishCounterW(query, counter + "Current Disk Queue Length", 0, out queue) != 0 ||
				PdhCollectQueryData(query) != 0) CloseCounters();
			sampled = Stopwatch.GetTimestamp();
		}

		internal static long RateForDisk(double idlePercent, double pending) {
			if (idlePercent < 25 || pending > 3) return MiB;
			if (idlePercent < 65 || pending > 1) return 3L * MiB;
			return 8L * MiB;
		}

		// Called synchronously only from the work thread, including SQLite's progress callback.
		internal void YieldToDiskUsers(CancellationToken token) {
			if (!OperatingSystem.IsWindows() || Stopwatch.GetElapsedTime(sampled).TotalMilliseconds < SampleMilliseconds) return;
			bool paused = false;
			try {
				while (true) {
					token.ThrowIfCancellationRequested();
					if (query != IntPtr.Zero && PdhCollectQueryData(query) == 0 &&
						TryRead(idle, out double percent) && TryRead(queue, out double pending))
						BytesPerSecond = RateForDisk(percent, pending);
					else BytesPerSecond = 3L * MiB;

					bool pause = ShouldPause(ProbeShell(), CriticalResources());
					sampled = Stopwatch.GetTimestamp();
					if (!pause) return;

					if (!paused) {
						paused = true;
						WorkerPauseChanged?.Invoke(true);
						PauseChanged?.Invoke(true);
					}
					if (token.WaitHandle.WaitOne(SampleMilliseconds)) token.ThrowIfCancellationRequested();
				}
			}
			finally {
				if (paused) {
					WorkerPauseChanged?.Invoke(false);
					PauseChanged?.Invoke(false);
				}
			}
		}

		internal bool ShouldPause(bool? shellResponding, bool criticalResources) {
			shellTimeouts = shellResponding == false ? Math.Min(shellTimeouts + 1, 2) : 0;
			return criticalResources || shellTimeouts >= 2;
		}

		internal static bool? ProbeShell() {
			IntPtr window = GetShellWindow();
			if (window == IntPtr.Zero) return null;
			// WM_NULL checks the shell's actual message pump. A lost window or a UIPI
			// denial is an unavailable measurement, not evidence of a frozen desktop.
			long start = Stopwatch.GetTimestamp();
			if (SendMessageTimeoutW(window, 0, 0, 0, 0x2 | 0x20, 350, out _) != IntPtr.Zero) return true;
			int error = Marshal.GetLastPInvokeError();
			return error == 1460 || (error == 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 340) ? false : null;
		}

		// Bound the transaction's SQLite cache by current free physical and commit memory.
		internal static long UpdateCacheKiB() {
			var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
			if (!OperatingSystem.IsWindows() || !GlobalMemoryStatusEx(ref memory)) return 65536;
			return (long)Math.Clamp(Math.Min(memory.AvailablePhysical, memory.AvailablePageFile) / (8 * 1024),
				8192UL, 2UL * 1024 * 1024);
		}

		bool CriticalResources() {
			var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
			if (GlobalMemoryStatusEx(ref memory) &&
				(memory.AvailablePhysical < Math.Min(512UL * MiB, memory.TotalPhysical / 32) ||
				 memory.AvailablePageFile < Math.Min(512UL * MiB, memory.TotalPageFile / 32))) return true;
			return localDrive != null && GetDiskFreeSpaceExW(localDrive, out ulong available, out ulong total, out _) &&
				available < Math.Min(512UL * MiB, total / 100);
		}

		[StructLayout(LayoutKind.Sequential)]
		struct MemoryStatus {
			internal uint Length, Load;
			internal ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
			internal ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
		static extern uint GetDriveTypeW(string root);
		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
		static extern bool GetDiskFreeSpaceExW(string root, out ulong available, out ulong total, out ulong free);
		[DllImport("kernel32.dll")]
		static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
		[DllImport("user32.dll")]
		static extern IntPtr GetShellWindow();
		[DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
		static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, nuint wParam, nint lParam,
			uint flags, uint timeout, out nuint result);
		static bool TryRead(IntPtr counter, out double value) {
			const uint pdhFormatDouble = 0x200;
			var result = PdhGetFormattedCounterValue(counter, pdhFormatDouble, IntPtr.Zero, out var data);
			value = data.Value;
			return result == 0 && data.Status <= 1 && double.IsFinite(value);
		}

		public void Dispose() => CloseCounters();

		void CloseCounters() {
			if (query != IntPtr.Zero) {
				PdhCloseQuery(query);
				query = IntPtr.Zero;
			}
		}

		[StructLayout(LayoutKind.Sequential)]
		struct CounterValue {
			internal uint Status;
			internal double Value;
		}

		[DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
		static extern uint PdhOpenQueryW(IntPtr source, nuint userData, out IntPtr query);
		[DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
		static extern uint PdhAddEnglishCounterW(IntPtr query, string path, nuint userData, out IntPtr counter);
		[DllImport("pdh.dll")]
		static extern uint PdhCollectQueryData(IntPtr query);
		[DllImport("pdh.dll")]
		static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
		[DllImport("pdh.dll")]
		static extern uint PdhCloseQuery(IntPtr query);
	}
}
