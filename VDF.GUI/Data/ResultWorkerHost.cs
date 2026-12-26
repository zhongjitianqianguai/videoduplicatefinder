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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VDF.Core.Utils;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal static class ResultWorkerHost {
		internal static int Run() {
			var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 4096, leaveOpen: true);
			var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 4096, leaveOpen: true) {
				AutoFlush = true
			};
			Console.SetOut(Console.Error);

			try {
				writer.WriteLine(WorkerProtocol.SerializeReply(new WorkerReply("ready", 0, 0)));
				string? line = input.ReadLine();
				if (line == null) return 2;
				WorkerRequest request = WorkerProtocol.DeserializeRequest(line);
				using var cancellation = new CancellationTokenSource();
				int completed = 0;
				var progress = new WorkerProgressWriter(writer);
				_ = Task.Run(() => ListenForControlAsync(input, cancellation, request.ExitOnInputClose, () => Volatile.Read(ref completed) != 0));

				Action<bool>? previousPauseHandler = IndexBuildPressure.WorkerPauseChanged;
				IndexBuildPressure.WorkerPauseChanged = progress.ReportPause;
				try {
					WorkerResult result = Execute(request, cancellation.Token, progress);
					Volatile.Write(ref completed, 1);
					progress.Write(new WorkerReply("done", result.Count, result.Total));
					return 0;
				}
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
					Volatile.Write(ref completed, 1);
					progress.Write(new WorkerReply("cancelled", progress.Count, progress.Total));
					return 2;
				}
				catch (Exception ex) {
					Volatile.Write(ref completed, 1);
					progress.Write(new WorkerReply("error", progress.Count, progress.Total, ex.Message));
					return 1;
				}
				finally {
					IndexBuildPressure.WorkerPauseChanged = previousPauseHandler;
				}
			}
			catch (Exception ex) {
				try { writer.WriteLine(WorkerProtocol.SerializeReply(new WorkerReply("error", 0, 0, ex.Message))); }
				catch { }
				return 1;
			}
		}

		static async Task ListenForControlAsync(StreamReader input, CancellationTokenSource cancellation, bool exitOnInputClose, Func<bool> completed) {
			while (true) {
				string? line;
				try { line = await input.ReadLineAsync().ConfigureAwait(false); }
				catch { line = null; }

				if (line == null) {
					if (exitOnInputClose && !completed()) Environment.Exit(2);
					return;
				}
				if (!completed() && string.Equals(line.Trim(), "cancel", StringComparison.OrdinalIgnoreCase)) {
					cancellation.Cancel();
					return;
				}
			}
		}

		static WorkerResult Execute(WorkerRequest request, CancellationToken token, WorkerProgressWriter progress) {
			ArgumentNullException.ThrowIfNull(request);
			ArgumentException.ThrowIfNullOrWhiteSpace(request.PackagePath);
			ArgumentException.ThrowIfNullOrWhiteSpace(request.IndexPath);
			ArgumentException.ThrowIfNullOrWhiteSpace(request.PolicyKey);
			token.ThrowIfCancellationRequested();
			ResultPackageRevision revision = CaptureRevision(request);

			return request.Mode switch {
				"build" => Build(request, revision, token, progress),
				"query" => Query(request, revision, token),
				"paths" => Paths(request, revision, token, progress),
				_ => throw new ArgumentException("Worker Mode must be 'build', 'query', or 'paths'.", nameof(request))
			};
		}

		static WorkerResult Build(WorkerRequest request, ResultPackageRevision revision, CancellationToken token,
			WorkerProgressWriter progress) {
			ArgumentException.ThrowIfNullOrWhiteSpace(request.GroupsFile);
			ArgumentException.ThrowIfNullOrWhiteSpace(request.PairsFile);
			string[] blacklists = request.Blacklists ?? Array.Empty<string>();
			byte[]? groups = ReadPolicyBytes(request.GroupsFile), pairs = ReadPolicyBytes(request.PairsFile);
			static string Fingerprint(byte[]? bytes) => bytes == null ? "\0" :
				"\0" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
			string suffix = "\0" + request.ExcludeFrames + Fingerprint(groups) + Fingerprint(pairs);
			string policy = string.Join('\0', blacklists) + suffix;
			if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(policy))) != request.PolicyKey)
				throw new IOException("The scan-result import policy changed before the worker started.");
			using var groupInput = groups is { Length: > 0 } ? new MemoryStream(groups, writable: false) : null;
			using var groupDoc = groupInput != null ? System.Text.Json.JsonDocument.Parse(groupInput) : null;
			var groupBlacklist = groupDoc == null ? new List<HashSet<string>>() : BlacklistStore.Parse(groupDoc.RootElement);
			using var pairInput = pairs is { Length: > 0 } ? new MemoryStream(pairs) : null;
			var pairBlacklist = pairInput == null ? new HashSet<PathPair>() : PairBlacklistStore.ReadStrict(pairInput);
			long rowsRead = 0;
			long rowsPrepared = 0;
			bool sentPreview = false;
			void SendPreview(long readCount) {
				if (sentPreview) return;
				sentPreview = true;
				var preview = ResultPreviewReader.Read(request.PackagePath, token);
				if (preview.Length != 0)
					progress.Write(new WorkerReply("preview", readCount, 0, PreviewRows: preview));
			}
			// A second viewer may be waiting on the active builder's cache lease.
			if (!File.Exists(request.IndexPath)) SendPreview(0);

			using var index = DiskResultIndex.OpenOrBuild(
				request.PackagePath,
				request.IndexPath,
				request.PolicyKey,
				(rows, hasVariants) => {
					rowsPrepared += rows.Count;
					progress.ReportPrepared(rowsPrepared, rowsRead);
					return MainWindowVM.PrepareImportedResultItems(
						rows,
						DeepReviewDisplayIndex.Empty,
						blacklists,
						groupBlacklist,
						pairBlacklist,
						request.ExcludeFrames,
						log: false,
						forceRecluster: hasVariants).Items;
				},
				token,
				count => {
					SendPreview(count);
					rowsRead = count;
					progress.ReportRead(count);
				},
				projectedGroups: true,
				// Legacy exact-set group exclusions can become valid again when a member disappears.
				extension: groupBlacklist.Count == 0 && blacklists.Length > 0
					? new DiskResultIndex.DirectoryExtension(blacklists, suffix,
						(stage, count) => progress.Write(new WorkerReply("exclusions", count, stage))) : null);

			IndexedThumbnailDirectory.PrepareForWorker(request.PackagePath, token);
			VerifyRevision(request.PackagePath, revision);
			return new WorkerResult(index.Totals.Rows, index.Totals.Groups);
		}

		static WorkerResult Query(WorkerRequest request, ResultPackageRevision revision, CancellationToken token) {
			DiskResultQuery query = request.Query ?? throw new ArgumentException("Query mode requires Query.", nameof(request));
			using var index = DiskResultIndex.OpenExistingForWorker(request.PackagePath, request.IndexPath, request.PolicyKey);
			using var budget = IndexIoBudget.ForResultRead(token);
			using var sqlBudget = budget.AttachSqliteProgressHandler(index.Connection);
			sqlBudget.Run(() => {
				if (request.MissingPaths is { Length: > 0 } || request.RemovedRows is { Length: > 0 }) {
					index.AddPrunedPaths(request.MissingPaths ?? []);
					index.ApplyPrunedPaths(token, request.RemovedRows);
				}
				index.ExportQueryOrder(query, request.Checks ?? new Dictionary<long, bool>(), request.RankPath, token);
			});
			VerifyRevision(request.PackagePath, revision);
			return new WorkerResult(index.Totals.Rows, index.Totals.Groups);
		}

		static WorkerResult Paths(WorkerRequest request, ResultPackageRevision revision, CancellationToken token,
			WorkerProgressWriter progress) {
			using var index = DiskResultIndex.OpenExistingForWorker(request.PackagePath, request.IndexPath, request.PolicyKey);
			string? after = request.AfterPath;
			var directoryEntries = new ReviewDirectoryEntries();
			long pathsChecked = 0;
			long missingCount = 0;

			while (true) {
				token.ThrowIfCancellationRequested();
				token.ThrowIfCancellationRequested();
				string[] paths = index.ReadPathBatch(after, token);
				if (paths.Length == 0) break;
				after = paths[^1];
				var present = directoryEntries.FindPresent(paths, token);

				ImportResultFilter.MissingPathResult result;
				try {
					result = ImportResultFilter.FindMissingPathsByRoot(
						paths,
						root => { token.ThrowIfCancellationRequested(); return Directory.Exists(root); },
						path => { token.ThrowIfCancellationRequested(); return present.Contains(path) || FileAvailability.Probe(path) != false; });
				}
				catch (Exception) when (token.IsCancellationRequested) {
					throw new OperationCanceledException(token);
				}
				token.ThrowIfCancellationRequested();
				pathsChecked += result.PathsChecked;
				missingCount += result.MissingPaths.Count;
				progress.ReportPathBatch(result.PathsChecked, Array.FindAll(paths, result.MissingPaths.Contains), after, pathsChecked, missingCount);
			}

			VerifyRevision(request.PackagePath, revision);
			return new WorkerResult(pathsChecked, missingCount);
		}

		// Looking up every file individually costs one metadata round trip per path on SMB.
		// Cache only positive sightings; any potential removal still uses the strict probe.
		internal sealed class ReviewDirectoryEntries {
			const int MaxEntries = 8192;
			string? previousDirectory;
			readonly HashSet<string> entries = new(PathComparer.ForCurrentPlatform);

			internal HashSet<string> FindPresent(string[] paths, CancellationToken token) {
				var present = new HashSet<string>(PathComparer.ForCurrentPlatform);
				foreach (var group in paths.GroupBy(Path.GetDirectoryName, PathComparer.ForCurrentPlatform)) {
					token.ThrowIfCancellationRequested();
					if (string.IsNullOrEmpty(group.Key)) continue;
					if (!PathComparer.ForCurrentPlatform.Equals(previousDirectory, group.Key)) {
						if (!group.Skip(3).Any()) continue;
						previousDirectory = group.Key;
						entries.Clear();
						try {
							foreach (string path in Directory.EnumerateFileSystemEntries(group.Key)) {
								if ((entries.Count & 63) == 0) token.ThrowIfCancellationRequested();
								entries.Add(path);
								if (entries.Count >= MaxEntries) break;
							}
						}
						catch (Exception ex) when (FileAvailability.IsUnavailableException(ex)) { }
					}
					foreach (string path in group)
						if (entries.Contains(path)) present.Add(path);
				}
				return present;
			}
		}

		static byte[]? ReadPolicyBytes(string path) {
			try { return File.ReadAllBytes(path); }
			catch (FileNotFoundException) { return null; }
			catch (DirectoryNotFoundException) { return null; }
		}

		static ResultPackageRevision CaptureRevision(WorkerRequest request) {
			ResultPackageRevision current = ResultPackageRevision.Read(request.PackagePath);
			if (request.Revision is { } expected && expected != current)
				throw new IOException("The result package changed before the worker started.");
			return request.Revision ?? current;
		}

		static void VerifyRevision(string packagePath, ResultPackageRevision expected) {
			if (ResultPackageRevision.Read(packagePath) != expected)
				throw new IOException("The result package changed while the worker was running.");
		}

		readonly record struct WorkerResult(long Count, long Total);

		sealed class WorkerProgressWriter(StreamWriter writer) {
			const long ProgressStride = 250_000;
			static readonly TimeSpan MinimumProgressInterval = TimeSpan.FromMilliseconds(250);
			readonly object gate = new();
			long nextReadProgress = 1;
			long nextPreparedProgress = ProgressStride;
			long lastProgressTimestamp;
			bool hasProgress;
			long currentCount;
			long currentTotal;

			internal long Count => Volatile.Read(ref currentCount);
			internal long Total => Volatile.Read(ref currentTotal);

			internal void ReportRead(long count) {
				Volatile.Write(ref currentCount, count);
				Volatile.Write(ref currentTotal, 0);
				if (count < nextReadProgress || !CanReportProgress(nextReadProgress == 1)) return;
				nextReadProgress = count + ProgressStride;
				Write(new WorkerReply("progress", count, 0));
			}

			internal void ReportPrepared(long count, long total) {
				Volatile.Write(ref currentCount, count);
				Volatile.Write(ref currentTotal, total);
				if (count < nextPreparedProgress || !CanReportProgress()) return;
				nextPreparedProgress = count + ProgressStride;
				Write(new WorkerReply("progress", count, total));
			}

			internal void ReportPause(bool paused) => Write(new WorkerReply(paused ? "paused" : "resumed", Count, Total));

			internal void ReportPathBatch(int batchChecked, string[] missing, string afterPath,
				long pathsChecked, long missingCount) {
				Volatile.Write(ref currentCount, pathsChecked);
				Volatile.Write(ref currentTotal, missingCount);
				Write(new WorkerReply("pathBatch", batchChecked, 0, Paths: missing, AfterPath: afterPath));
			}

			bool CanReportProgress(bool force = false) {
				lock (gate) {
					long now = System.Diagnostics.Stopwatch.GetTimestamp();
					if (!force && hasProgress && System.Diagnostics.Stopwatch.GetElapsedTime(lastProgressTimestamp, now) < MinimumProgressInterval)
						return false;
					hasProgress = true;
					lastProgressTimestamp = now;
					return true;
				}
			}

			internal void Write(WorkerReply reply) {
				lock (gate) {
					try { writer.WriteLine(WorkerProtocol.SerializeReply(reply)); }
					catch { Environment.Exit(1); }
				}
			}
		}
	}
}
