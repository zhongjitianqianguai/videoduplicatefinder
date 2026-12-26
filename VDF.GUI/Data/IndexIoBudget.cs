// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace VDF.GUI.Data {
	// Keep this scope synchronous on one worker thread; never carry it across an await.
	internal sealed class IndexIoBudget : IDisposable {
		const int ThreadModeBackgroundBegin = 0x00010000;
		const int ThreadModeBackgroundEnd = 0x00020000;
		// SQLite index updates revisit cached pages. Process I/O counters count those
		// reads too, so give them a separate budget while retaining pressure backoff.
		long BytesPerSecond => (pressure?.BytesPerSecond ?? 12L * 1024 * 1024) * (updatingIndex ? 32 : 1);
		readonly bool updatingIndex;
		readonly IndexBuildPressure? pressure;
		readonly bool paceIo;
		// All archive scopes are synchronous. Nested thumbnail/index writers on
		// this thread must debit the same process counter as the outer operation.
		[ThreadStatic] static IndexIoBudget? activeBudget;
		readonly IndexIoBudget? parent;
		readonly CancellationTokenSource? combined;
		internal IndexIoBudget Meter => parent?.Meter ?? this;
		const long BurstBytes = 1L * 1024 * 1024;
		const double MaxWaitSegmentSeconds = 0.1;

		readonly CancellationToken token;
		readonly int ownerThreadId;
		readonly bool backgroundModeEntered;
		readonly ThreadPriority? previousPriority;
		ulong previousIoBytes;
		long previousTimestamp;
		double availableBytes = BurstBytes;
		bool hasSample;
		int disposed;

		internal static IndexIoBudget ForIndexUpdate(CancellationToken token, IndexBuildPressure pressure) =>
			new(token, pressure, true, updatingIndex: true);

		internal static IndexIoBudget ForResultRead(CancellationToken token) => new(token, null, false);

		internal IndexIoBudget(CancellationToken token, IndexBuildPressure? pressure = null) : this(token, pressure, true) { }

		IndexIoBudget(CancellationToken token, IndexBuildPressure? pressure, bool paceIo, bool updatingIndex = false) {
			this.updatingIndex = updatingIndex;
			token.ThrowIfCancellationRequested();
			this.token = token;
			this.pressure = pressure;
			this.paceIo = paceIo;
			ownerThreadId = Environment.CurrentManagedThreadId;
			if (paceIo) {
				parent = activeBudget;
				if (parent != null && token != parent.token) {
					combined = CancellationTokenSource.CreateLinkedTokenSource(token, parent.token);
					this.token = combined.Token;
				}
			}
			if (paceIo && parent == null && OperatingSystem.IsWindows()) {
				// Background mode also demotes memory pages. Keep the random-access
				// update cache resident while lowering CPU priority and pacing I/O.
				if (updatingIndex) {
					previousPriority = Thread.CurrentThread.Priority;
					if (previousPriority > ThreadPriority.BelowNormal)
						Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
				}
				else backgroundModeEntered = Native.SetThreadPriority(Native.GetCurrentThread(), ThreadModeBackgroundBegin);
				ResetSample();
			}
			if (paceIo) activeBudget = this;
		}

		internal void Checkpoint() {
			EnsureActiveThread();
			token.ThrowIfCancellationRequested();
			if (!paceIo || !OperatingSystem.IsWindows()) return;
			Meter.Charge(token);
		}

		void Charge(CancellationToken token) {
			pressure?.YieldToDiskUsers(token);

			if (!Native.TryGetProcessReadWriteBytes(out ulong currentBytes)) {
				hasSample = false;
				availableBytes = BurstBytes;
				return;
			}

			long now = Stopwatch.GetTimestamp();
			if (!hasSample) {
				previousIoBytes = currentBytes;
				previousTimestamp = now;
				hasSample = true;
				return;
			}

			double elapsedSeconds = Math.Max(0, Stopwatch.GetElapsedTime(previousTimestamp, now).TotalSeconds);
			availableBytes = Math.Min(BurstBytes, availableBytes + elapsedSeconds * BytesPerSecond);
			ulong transferred = currentBytes >= previousIoBytes ? currentBytes - previousIoBytes : 0;
			previousIoBytes = currentBytes;
			previousTimestamp = now;
			availableBytes -= transferred;
			if (availableBytes >= 0) return;

			WaitForCredit(-availableBytes, token);
			availableBytes = 0;
			ResetSample();
		}

		internal SqliteProgressScope AttachSqliteProgressHandler(SqliteConnection connection, int instructionInterval = 10000) {
			EnsureActiveThread();
			ArgumentNullException.ThrowIfNull(connection);
			if (instructionInterval < 1) throw new ArgumentOutOfRangeException(nameof(instructionInterval));
			return new SqliteProgressScope(this, connection, token, instructionInterval);
		}

		void ResetSample() {
			hasSample = Native.TryGetProcessReadWriteBytes(out previousIoBytes);
			previousTimestamp = Stopwatch.GetTimestamp();
		}

		void EnsureActiveThread() {
			if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(IndexIoBudget));
			if (Environment.CurrentManagedThreadId != ownerThreadId)
				throw new InvalidOperationException("Index I/O scopes must stay on their creating thread.");
		}

		public void Dispose() {
			if (Volatile.Read(ref disposed) != 0) return;
			if (Environment.CurrentManagedThreadId != ownerThreadId)
				throw new InvalidOperationException("Index I/O scopes must be disposed on their creating thread.");
			if (Interlocked.Exchange(ref disposed, 1) != 0) return;
			if (paceIo) activeBudget = parent;
			combined?.Dispose();
			if (previousPriority is { } priority) Thread.CurrentThread.Priority = priority;
			if (backgroundModeEntered && !Native.SetThreadPriority(Native.GetCurrentThread(), ThreadModeBackgroundEnd))
				throw new Win32Exception(Marshal.GetLastWin32Error());
		}

		void WaitForCredit(double deficitBytes, CancellationToken token) {
			while (deficitBytes > 0) {
				token.ThrowIfCancellationRequested();
				pressure?.YieldToDiskUsers(token);
				long rate = BytesPerSecond;
				double segmentSeconds = Math.Min(deficitBytes / rate, MaxWaitSegmentSeconds);
				int segmentMilliseconds = (int)Math.Clamp(Math.Ceiling(segmentSeconds * 1000), 1, 100);
				long start = Stopwatch.GetTimestamp();
				if (token.WaitHandle.WaitOne(segmentMilliseconds)) token.ThrowIfCancellationRequested();
				deficitBytes -= Stopwatch.GetElapsedTime(start).TotalSeconds * rate;
			}
			token.ThrowIfCancellationRequested();
		}

		internal sealed class SqliteProgressScope : IDisposable {
			readonly SqliteConnection connection;
			readonly SQLitePCL.sqlite3 database;
			readonly CancellationToken token;
			readonly int ownerThreadId;
			readonly SQLitePCL.delegate_progress callback;
			readonly CancellationTokenRegistration interruptRegistration;
			readonly bool hasProgressHandler;
			Exception? callbackFailure;
			int disposed;

			internal SqliteProgressScope(IndexIoBudget budget, SqliteConnection connection, CancellationToken token, int instructionInterval) {
				this.connection = connection;
				database = connection.Handle ?? throw new InvalidOperationException("The index connection must be open.");
				this.token = token;
				ownerThreadId = Environment.CurrentManagedThreadId;
				callback = _ => {
					try {
						budget.Checkpoint();
						return 0;
					}
					catch (Exception ex) {
						Interlocked.CompareExchange(ref callbackFailure, ex, null);
						return 1;
					}
				};

				interruptRegistration = token.Register(static state =>
					SQLitePCL.raw.sqlite3_interrupt((SQLitePCL.sqlite3)state!), database);
				try {
					hasProgressHandler = budget.paceIo;
					if (hasProgressHandler)
						SQLitePCL.raw.sqlite3_progress_handler(database, instructionInterval, callback, null);
				}
				catch {
					interruptRegistration.Dispose();
					throw;
				}
			}

			internal void Run(Action action) {
				EnsureActiveThread();
				ArgumentNullException.ThrowIfNull(action);
				try {
					action();
				}
				catch (SqliteException) {
					if (token.IsCancellationRequested) throw new OperationCanceledException(token);
					if (Volatile.Read(ref callbackFailure) is { } failure)
						ExceptionDispatchInfo.Capture(failure).Throw();
					throw;
				}
				if (Volatile.Read(ref callbackFailure) is { } callbackError)
					ExceptionDispatchInfo.Capture(callbackError).Throw();
				token.ThrowIfCancellationRequested();
			}

			void EnsureActiveThread() {
				if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(SqliteProgressScope));
				if (Environment.CurrentManagedThreadId != ownerThreadId)
					throw new InvalidOperationException("SQLite progress scopes must stay on their creating thread.");
			}

			public void Dispose() {
				if (Volatile.Read(ref disposed) != 0) return;
				if (Environment.CurrentManagedThreadId != ownerThreadId)
					throw new InvalidOperationException("SQLite progress scopes must be disposed on their creating thread.");
				if (Interlocked.Exchange(ref disposed, 1) != 0) return;
				interruptRegistration.Dispose();
				if (hasProgressHandler) SQLitePCL.raw.sqlite3_progress_handler(database, 0, null!, null);
				GC.KeepAlive(callback);
				GC.KeepAlive(connection);
			}
		}

		static class Native {
			[StructLayout(LayoutKind.Sequential)]
			struct IoCounters {
				internal ulong ReadOperationCount;
				internal ulong WriteOperationCount;
				internal ulong OtherOperationCount;
				internal ulong ReadTransferCount;
				internal ulong WriteTransferCount;
				internal ulong OtherTransferCount;
			}

			[DllImport("kernel32.dll")]
			internal static extern IntPtr GetCurrentThread();

			[DllImport("kernel32.dll")]
			internal static extern IntPtr GetCurrentProcess();

			[DllImport("kernel32.dll", SetLastError = true)]
			[return: MarshalAs(UnmanagedType.Bool)]
			internal static extern bool SetThreadPriority(IntPtr thread, int priority);

			[DllImport("kernel32.dll", SetLastError = true)]
			[return: MarshalAs(UnmanagedType.Bool)]
			static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

			internal static bool TryGetProcessReadWriteBytes(out ulong bytes) {
				try {
					if (!GetProcessIoCounters(GetCurrentProcess(), out var counters)) {
						bytes = 0;
						return false;
					}
					bytes = ulong.MaxValue - counters.ReadTransferCount < counters.WriteTransferCount
						? ulong.MaxValue
						: counters.ReadTransferCount + counters.WriteTransferCount;
					return true;
				}
				catch (DllNotFoundException) {
					bytes = 0;
					return false;
				}
				catch (EntryPointNotFoundException) {
					bytes = 0;
					return false;
				}
			}
		}
	}
}
