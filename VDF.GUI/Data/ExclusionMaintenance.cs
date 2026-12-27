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
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.GUI.Data {
	internal static class ExclusionMaintenance {
		const string Gate = ".vdf-exclusions.lock";
		const string Interrupt = ".vdf-exclusions.interrupt";
		const string Receipt = ".vdf-exclusions.state";

		static string Folder(string settings) {
			if (!File.Exists(settings)) return CoreUtils.StateFolder;
			using var doc = JsonDocument.Parse(File.ReadAllBytes(settings));
			string? custom = doc.RootElement.TryGetProperty("CustomDatabaseFolder", out var value) ? value.GetString() : null;
			return string.IsNullOrWhiteSpace(custom) ? CoreUtils.StateFolder : Path.GetFullPath(custom);
		}

		// A GUI instance owns a shared lease for its entire lifetime. A new launch
		// requests cancellation before waiting for any in-progress atomic replacement.
		internal static FileStream? EnterGui(string settings) {
			string folder;
			try { folder = Folder(settings); }
			catch (Exception) { return null; }
			if (!Directory.Exists(folder)) return null;
			string path = Path.Combine(folder, Gate);
			while (true) {
				try {
					return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
				}
				catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 33) {
					using (new FileStream(Path.Combine(folder, Interrupt), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) { }
					Thread.Sleep(150);
				}
				catch (Exception) { return null; }
			}
		}

		internal static void Schedule(string settings) {
			if (!File.Exists(settings) || SettingsFile.Instance.Blacklists.Count == 0 ||
				Environment.ProcessPath is not string exe) return;
			try {
				var start = new ProcessStartInfo(exe) {
					UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
				};
				if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
					start.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
				start.ArgumentList.Add("--compact-exclusions");
				start.ArgumentList.Add(Path.GetFullPath(settings));
				start.ArgumentList.Add(Environment.ProcessId.ToString());
				Process.Start(start)?.Dispose();
			}
			catch (Exception ex) { Trace.WriteLine(ex.Message); }
		}

		internal static int Run(string settings, int parentId = 0) {
			if (parentId > 0) {
				try {
					using var parent = Process.GetProcessById(parentId);
					if (parent.StartTime <= Process.GetCurrentProcess().StartTime) parent.WaitForExit();
				}
				catch (ArgumentException) { }
			}
			string? log = null;
			void Report(string message) {
				string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
				Console.WriteLine(line);
				if (log != null) {
					try { File.WriteAllText(log, line); }
					catch (IOException) { }
					catch (UnauthorizedAccessException) { }
				}
			}
			try {
				string folder = Folder(settings);
				if (!Directory.Exists(folder)) return 2;
				using var lease = new FileStream(Path.Combine(folder, Gate), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
				log = Path.Combine(folder, ".vdf-exclusions.log");
				string interrupt = Path.Combine(folder, Interrupt);
				File.Delete(interrupt);
				using var stop = new CancellationTokenSource();
				using var watcher = new Timer(_ => {
					if (File.Exists(interrupt)) {
						try { stop.Cancel(); } catch (ObjectDisposedException) { }
					}
				}, null, 100, 200);
				var token = stop.Token;
				if (OperatingSystem.IsWindows() && !Thread.CurrentThread.IsThreadPoolThread) Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
				using var doc = JsonDocument.Parse(File.ReadAllBytes(settings));
				if (!doc.RootElement.TryGetProperty("Blacklists", out var list)) return 0;
				var rules = list.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
				if (rules.Length == 0) return 0;
				if (rules.Any(rule => !Path.IsPathFullyQualified(rule) && rule.IndexOfAny(['*','?']) < 0))
					throw new InvalidDataException("Ambiguous relative exclusion.");
				bool frames = !doc.RootElement.TryGetProperty("ExcludeGeneratedFrames", out var flag) || flag.GetBoolean();
				string Fingerprint(string name) {
					string path = Path.Combine(folder, name);
					return !File.Exists(path) ? "\0" : "\0" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
				}
				var policy = new DiskResultIndex.DirectoryExtension(rules, "\0" + frames +
					Fingerprint("BlacklistedGroups.json") + Fingerprint("BlacklistedPairs.json"));
				string stamp = Path.Combine(folder, Receipt);
				var last = File.Exists(stamp) ? File.ReadAllLines(stamp) : [];
				string database = Path.Combine(folder, "ScannedFiles.db");
				string package = Path.Combine(folder, "backup.scanresults");
				string revision = policy.Key(rules.Length);
				string State(string path) {
					var info = new FileInfo(path);
					if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
						throw new IOException("Unexpected cache link.");
					if (!info.Exists) return "-";
					string state = $"{revision}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
					if (path != package) return state;
					using var snapshot = ResultDeltaLog.Open(path);
					return snapshot.Generation == 0 ? state : $"{state}:delta:{snapshot.Generation}";
				}
				long Bytes(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
				long Total() {
					long total = Bytes(database) + Bytes(package) + Bytes(package + ".browse.sqlite");
					if (!File.Exists(package)) return total;
					using var snapshot = ResultDeltaLog.Open(package);
					return total + snapshot.Paths.Sum(Bytes);
				}
				string dbBefore = State(database), packageBefore = State(package);
				if (File.Exists(Path.Combine(folder, "ScannedFiles_new.db")))
					throw new IOException("Unresolved database checkpoint.");
				void CheckCapacity(long needed) {
					if (needed == 0) return;
					var drive = new DriveInfo(Path.GetPathRoot(folder)!);
					if (drive.DriveType == DriveType.Fixed && drive.AvailableFreeSpace < needed + (512L << 20))
						throw new IOException("Insufficient space to stage a safe replacement.");
				}
				if (last.Length == 2 && last[0] == dbBefore && last[1] == packageBefore) return 0;
				long before = Total();
				Report("Cleaning excluded scan cache entries.");
				if (last.ElementAtOrDefault(0) != dbBefore) CheckCapacity(Bytes(database));
				int removed = last.ElementAtOrDefault(0) == dbBefore ? 0 :
					DatabaseUtils.CompactExcluded(folder, new ScanEngine.LiveExclusions(rules), token);
				token.ThrowIfCancellationRequested();
				Report($"Cache entries cleared: {removed}. Checking automatic backup.");
				string deferred = "";
				var (rows, previews) = last.ElementAtOrDefault(1) == packageBefore ? (0L, 0) :
					DiskResultIndex.CompactBackup(package, policy, token, deltaBytes =>
						CheckCapacity(deltaBytes > 0 ? deltaBytes : Bytes(package) + 3 * Bytes(package + ".browse.sqlite")),
						(count, bytes) => deferred = $" Deferred orphan previews={count}, bytes={bytes}; archive and index retained.");
				token.ThrowIfCancellationRequested();
				string packageAfter = State(package);
				// A concurrently appended generation has not been checked, even if
				// its base bytes and timestamp are unchanged. Never receipt it.
				if (rows == 0 && previews == 0 ? packageBefore != packageAfter : packageAfter.Contains(":delta:", StringComparison.Ordinal))
					throw new IOException("The automatic backup changed during cleanup.");
				File.WriteAllLines(stamp, [State(database), packageAfter]);
				Report($"Completed: database={removed}, results={rows}, thumbnails={previews}, reclaimedBytes={before - Total()}." + deferred);
				return 0;
			}
			catch (OperationCanceledException) { Report("Deferred until the next exit."); return 2; }
			catch (Exception ex) {
				Report($"Cleanup deferred: {ex.GetType().Name}: {ex.Message}");
				return 1;
			}
		}
	}
}
