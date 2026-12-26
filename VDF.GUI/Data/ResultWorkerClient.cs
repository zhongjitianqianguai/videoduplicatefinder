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
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using VDF.Core.Utils;

namespace VDF.GUI.Data {
	internal static class ResultWorkerClient {
		const uint JobObjectLimitKillOnJobClose = 0x00002000;
		const int JobObjectExtendedLimitInformationClass = 9;

		public static async Task RunAsync(WorkerRequest request, Action<WorkerReply>? progress, CancellationToken token) {
			ArgumentNullException.ThrowIfNull(request);
			token.ThrowIfCancellationRequested();

			using var worker = await Task.Run(() => StartWorker(token), CancellationToken.None).ConfigureAwait(false);
			var processId = worker.Process.Id;
			var stderrDrain = DrainStreamAsync(worker.Process.StandardError);
			var completed = false;
			using var cancellationRegistration = token.Register(static state => ((WorkerSession)state!).Terminate(), worker);

			try {
				token.ThrowIfCancellationRequested();
				LogSafely($"Result worker spawned (pid={processId}, mode={request.Mode}).");
				var ready = await worker.Process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
				if (ready is null || WorkerProtocol.DeserializeReply(ready).Kind != "ready")
					throw new InvalidDataException("Result worker did not acknowledge startup.");
				LogSafely($"Result worker started (pid={processId}).");
				var requestLine = WorkerProtocol.SerializeRequest(request with { ExitOnInputClose = true });
				await worker.Process.StandardInput.WriteLineAsync(requestLine).ConfigureAwait(false);
				await worker.Process.StandardInput.FlushAsync().ConfigureAwait(false);

				await ReadUntilDoneAsync(worker.Process.StandardOutput, progress, token).ConfigureAwait(false);
				token.ThrowIfCancellationRequested();

				worker.CloseInput();
				await worker.Process.WaitForExitAsync().ConfigureAwait(false);
				token.ThrowIfCancellationRequested();

				var exitCode = worker.Process.ExitCode;
				if (exitCode != 0)
					throw new InvalidOperationException($"Result worker exited with code {exitCode}.");

				completed = true;
			} catch (Exception) when (token.IsCancellationRequested) {
				throw new OperationCanceledException(token);
			} finally {
				if (!completed)
					worker.Terminate();
				worker.CloseInput();

				var stdoutDrain = DrainStreamAsync(worker.Process.StandardOutput);
				try {
					await worker.Process.WaitForExitAsync().ConfigureAwait(false);
				} catch (Exception ex) {
					LogSafely($"Result worker wait failed (pid={processId}): {ex.Message}");
				}
				worker.CloseJob();
				if (request.Mode == "build")
					await Task.Run(() => IndexedThumbnailDirectory.CleanStoppedPreviewBuild(request.PackagePath)).ConfigureAwait(false);

				try {
					await stdoutDrain.ConfigureAwait(false);
				} catch (Exception ex) {
					LogSafely($"Result worker stdout drain failed (pid={processId}): {ex.Message}");
				}

				try {
					await stderrDrain.ConfigureAwait(false);
				} catch (Exception ex) {
					LogSafely($"Result worker stderr drain failed (pid={processId}): {ex.Message}");
				}

				var finalExitCode = TryGetExitCode(worker.Process);
				LogSafely($"Result worker ended (pid={processId}, exitCode={finalExitCode?.ToString() ?? "unknown"}).");
			}
		}

		static async Task ReadUntilDoneAsync(StreamReader output, Action<WorkerReply>? progress, CancellationToken token) {
			while (true) {
				token.ThrowIfCancellationRequested();
				var line = await output.ReadLineAsync().ConfigureAwait(false);
				token.ThrowIfCancellationRequested();
				if (line is null)
					throw new EndOfStreamException("Result worker closed stdout before sending a done reply.");

				var reply = WorkerProtocol.DeserializeReply(line);
				switch (reply.Kind) {
					case "exclusions":
					case "preview":
					case "progress":
					case "paused":
					case "resumed":
					case "pathBatch":
					case "missing":
					case "done":
					case "error":
						progress?.Invoke(reply);
						break;
					case "cancelled":
						throw new OperationCanceledException("Result worker was cancelled.", token);
					default:
						throw new InvalidDataException($"Unknown result worker reply kind '{reply.Kind}'.");
				}

				if (reply.Kind == "done")
					return;
				if (reply.Kind == "error")
					throw new InvalidOperationException(string.IsNullOrWhiteSpace(reply.Error)
						? "Result worker reported an error."
						: reply.Error);
			}
		}

		static async Task DrainStreamAsync(StreamReader reader) {
			var buffer = new char[4096];
			while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) != 0) { }
		}

		static int? TryGetExitCode(Process process) {
			try {
				return process.HasExited ? process.ExitCode : null;
			} catch (InvalidOperationException) {
				return null;
			}
		}

		static void LogSafely(string message) {
			try {
				Logger.Instance.Info(message);
			} catch {
				// Logging must not prevent the worker from being stopped or its result from being returned.
			}
		}

		static WorkerSession StartWorker(CancellationToken token) {
			token.ThrowIfCancellationRequested();
			var startInfo = CreateStartInfo();
			SafeJobObjectHandle? job = null;
			Process? process = null;

			try {
				if (OperatingSystem.IsWindows()) {
					job = CreateJobObject(IntPtr.Zero, null);
					if (job.IsInvalid)
						throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the result worker job object.");

					var limits = new JobObjectExtendedLimitInformation {
						BasicLimitInformation = new JobObjectBasicLimitInformation {
							LimitFlags = JobObjectLimitKillOnJobClose
						}
					};
					if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref limits, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
						throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enable kill-on-close for the result worker job.");
				}

				process = new Process { StartInfo = startInfo };
				if (!process.Start())
					throw new InvalidOperationException("Could not start the result worker.");

				if (job is not null && !AssignProcessToJobObject(job, process.Handle)) {
					var assignError = Marshal.GetLastWin32Error();
					throw new Win32Exception(assignError, "Could not assign the result worker to its kill-on-close job.");
				}

				var session = new WorkerSession(process, job);
				process = null;
				job = null;
				return session;
			} catch {
				if (process is not null) {
					// Assignment may have failed. An empty job cannot terminate this process.
					TerminateStartedProcess(process, null);
					try {
						process.WaitForExit();
					} catch (InvalidOperationException) { } catch (Win32Exception) { }
					process.Dispose();
				}
				job?.Dispose();
				throw;
			}
		}

		static ProcessStartInfo CreateStartInfo() {
			var processPath = Environment.ProcessPath;
			if (string.IsNullOrWhiteSpace(processPath))
				throw new InvalidOperationException("Could not determine the current GUI executable path.");

			var startInfo = new ProcessStartInfo {
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = Environment.CurrentDirectory,
				StandardInputEncoding = new UTF8Encoding(false),
				StandardOutputEncoding = new UTF8Encoding(false),
				StandardErrorEncoding = new UTF8Encoding(false)
			};

			if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)) {
				var assemblyPath = Environment.GetCommandLineArgs()[0];
				if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
					throw new InvalidOperationException("Could not locate VDF.GUI.dll for the dotnet-hosted result worker.");

				startInfo.FileName = processPath;
				startInfo.ArgumentList.Add(assemblyPath);
			} else
				startInfo.FileName = processPath;

			startInfo.ArgumentList.Add("--result-worker");
			return startInfo;
		}

		static void TerminateStartedProcess(Process process, SafeJobObjectHandle? job) {
			var jobTerminationRequested = false;
			if (job is not null && !job.IsInvalid) {
				try {
					jobTerminationRequested = TerminateJobObject(job, 1);
				} catch { }

				if (!jobTerminationRequested)
					try {
						job.Dispose();
					} catch { }
			}

			if (jobTerminationRequested)
				return;

			try {
				if (!process.HasExited)
					process.Kill(entireProcessTree: job is null);
			} catch (InvalidOperationException) { } catch (Win32Exception) { }
		}

		sealed class WorkerSession(Process process, SafeJobObjectHandle? job) : IDisposable {
			public Process Process { get; } = process;
			readonly SafeJobObjectHandle? job = job;

			public void CloseInput() {
				try {
					Process.StandardInput.Close();
				} catch (ObjectDisposedException) { } catch (InvalidOperationException) { } catch (IOException) { }
			}

			public void Terminate() => TerminateStartedProcess(Process, job);

			public void CloseJob() => job?.Dispose();

			public void Dispose() {
				Process.Dispose();
				job?.Dispose();
			}
		}

		[StructLayout(LayoutKind.Sequential)]
		struct JobObjectBasicLimitInformation {
			public long PerProcessUserTimeLimit;
			public long PerJobUserTimeLimit;
			public uint LimitFlags;
			public UIntPtr MinimumWorkingSetSize;
			public UIntPtr MaximumWorkingSetSize;
			public uint ActiveProcessLimit;
			public UIntPtr Affinity;
			public uint PriorityClass;
			public uint SchedulingClass;
		}

		[StructLayout(LayoutKind.Sequential)]
		struct IoCounters {
			public ulong ReadOperationCount;
			public ulong WriteOperationCount;
			public ulong OtherOperationCount;
			public ulong ReadTransferCount;
			public ulong WriteTransferCount;
			public ulong OtherTransferCount;
		}

		[StructLayout(LayoutKind.Sequential)]
		struct JobObjectExtendedLimitInformation {
			public JobObjectBasicLimitInformation BasicLimitInformation;
			public IoCounters IoInfo;
			public UIntPtr ProcessMemoryLimit;
			public UIntPtr JobMemoryLimit;
			public UIntPtr PeakProcessMemoryUsed;
			public UIntPtr PeakJobMemoryUsed;
		}

		sealed class SafeJobObjectHandle : SafeHandleZeroOrMinusOneIsInvalid {
			public SafeJobObjectHandle() : base(true) { }

			protected override bool ReleaseHandle() => CloseHandle(handle);
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		static extern SafeJobObjectHandle CreateJobObject(IntPtr jobAttributes, string? name);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool SetInformationJobObject(SafeJobObjectHandle job, int informationClass, ref JobObjectExtendedLimitInformation information, uint informationLength);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool AssignProcessToJobObject(SafeJobObjectHandle job, IntPtr process);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool TerminateJobObject(SafeJobObjectHandle job, uint exitCode);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool CloseHandle(IntPtr handle);
	}
}
