// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or (at your
//     option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia.Threading;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {
		InMemoryResultSnapshot? inMemoryBackup;
		CancellationTokenSource? incrementalDeepReviewCancellation;
		Task? incrementalDeepReviewTask;
		Process? incrementalDeepReviewProcess;
		static string DeepReviewCliPath => Path.Combine(CoreUtils.CurrentFolder,
			OperatingSystem.IsWindows() ? "vdf-cli.exe" : "vdf-cli");
		internal static bool StopIfRefinementComponentMissing(ScanEngine scanner, string cliPath) {
			if (!scanner.HasIncrementalVideoWork || File.Exists(cliPath)) return false;
			scanner.Stop();
			return true;
		}
		bool _IsDeepReviewInProgress;
		public bool IsDeepReviewInProgress {
			get => _IsDeepReviewInProgress;
			private set => this.RaiseAndSetIfChanged(ref _IsDeepReviewInProgress, value);
		}

		void BeginIncrementalDeepReview(
			IReadOnlyList<DuplicateItem> rawCandidates,
			HashSet<string> affectedPaths) {
			if (incrementalDeepReviewTask is { IsCompleted: false }) return;
			incrementalDeepReviewCancellation?.Dispose();
			incrementalDeepReviewCancellation = new CancellationTokenSource();
			incrementalDeepReviewTask = RunIncrementalDeepReviewAsync(
				rawCandidates, affectedPaths, incrementalDeepReviewCancellation.Token);
		}

		async Task RunIncrementalDeepReviewAsync(
			IReadOnlyList<DuplicateItem> rawCandidates,
			HashSet<string> affectedPaths,
			CancellationToken cancellationToken) {
			string? jobDirectory = null;
			IsDeepReviewInProgress = true;
			IsScanning = true;
			IsBusy = true;
			IsBusyOverlayText = "正在自动精修增量候选...";
			ScanProgressText = $"自动精修：准备 {rawCandidates.Count:N0} 个候选条目";
			try {
				DeepReviewDisplayIndex reviewIndex = DeepReviewDisplayIndex.Empty;
				bool hasVideoPairs = rawCandidates
					.GroupBy(item => item.GroupId)
					.Any(group => group.Count(item => !item.IsImage) >= 2);
				Logger.Instance.Info($"Incremental review: video rows={rawCandidates.Count(item => !item.IsImage):N0}, " +
					$"image rows={rawCandidates.Count(item => item.IsImage):N0}, running video review={hasVideoPairs}.");
				if (hasVideoPairs) {
					string cliPath = DeepReviewCliPath;
					if (!File.Exists(cliPath))
						throw new FileNotFoundException(
							$"自动精修组件 {Path.GetFileName(cliPath)} 不存在；请将同版本 CLI 放在 GUI 目录，增量任务已保留。", cliPath);
					string refinementRoot = Path.Combine(CoreUtils.GetDefaultStateFolder(), "refinement");
					string jobsRoot = Path.Combine(refinementRoot, "jobs");
					Directory.CreateDirectory(jobsRoot);
					jobDirectory = Path.Combine(jobsRoot,
						$"incremental-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
					Directory.CreateDirectory(jobDirectory);
					string candidatePackage = Path.Combine(jobDirectory, "candidate.scanresults");
					string reviewOutput = Path.Combine(jobDirectory, "review");
					string decisionStore = Path.Combine(refinementRoot, "decisions.jsonl");
					string featureCache = Path.Combine(refinementRoot, "features");
					await WriteCandidatePackageAsync(candidatePackage, rawCandidates, cancellationToken);
					if (File.Exists(BlacklistedPairsFile))
						File.Copy(BlacklistedPairsFile,
							Path.Combine(jobDirectory, "BlacklistedPairs.json"), overwrite: true);

					int workers = Math.Clamp(rawCandidates.Select(item => Path.GetPathRoot(item.Path))
						.Where(root => !string.IsNullOrEmpty(root))
						.Distinct(StringComparer.OrdinalIgnoreCase).Count(), 1, 4);
					await RunDeepReviewCliAsync(cliPath, candidatePackage, reviewOutput,
						decisionStore, featureCache, workers, cancellationToken);

					string reviewedPackage = Path.Combine(reviewOutput, "CurrentResults-deep-reviewed.zip");
					if (!File.Exists(reviewedPackage))
						throw new InvalidDataException("自动精修没有生成已审核结果包；增量任务已保留。");
					reviewIndex = ReadReviewIndex(reviewedPackage);
					await MergeDeepReviewBlacklistAsync(
						Path.Combine(reviewOutput, "BlacklistedPairs.json"), cancellationToken);
				}

				var refinedCandidates = await Task.Run(() => EquivalentPairFilter.Recluster(
					rawCandidates, reviewIndex.EquivalentPairs, includeImagePairs: true, cancellationToken), cancellationToken);
				int newRows;
				while (true) {
					cancellationToken.ThrowIfCancellationRequested();
					var exclusions = Scanner.LiveBlacklist;
					try {
						newRows = await MergeRefinedCandidatesAsync(
							exclusions == null ? refinedCandidates : refinedCandidates.Where(item => !exclusions.MatchesFile(item.Path)).ToList(),
							affectedPaths, reviewIndex, cancellationToken);
						break;
					}
					catch (ExclusionsChangedException) {
						// Only restage the merge. Decoding and deep review are already complete.
					}
				}
				Logger.Instance.Info(
					$"Automatic incremental refinement committed: raw rows={rawCandidates.Count:N0}, " +
					$"equivalent rows={refinedCandidates.Count:N0}, added rows={newRows:N0}.");
				if (jobDirectory != null)
					TryDeleteCompletedJob(jobDirectory);
				if (SettingsFile.Instance.NotifyOnScanComplete)
					VDF.GUI.Utils.DesktopNotificationHelper.Notify(
						App.Lang["Notification.ScanComplete.Title"],
						string.Format(App.Lang["Notification.ScanComplete.Message"], TotalDuplicateGroups));
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				Logger.Instance.Info("Automatic incremental refinement stopped; durable scan/review checkpoints were retained.");
			}
			catch (Exception ex) {
				Logger.Instance.Info($"Automatic incremental refinement failed; resume state retained: {ex}");
				await MessageBoxService.Show($"自动精修未完成，任务已保留，下次点击“增量扫描”会继续。\n\n{ex.Message}");
			}
			finally {
				incrementalDeepReviewProcess?.Dispose();
				incrementalDeepReviewProcess = null;
				IsDeepReviewInProgress = false;
				IsScanning = false;
				IsBusy = false;
				if (indexedResults is { } current) StartIndexedPathsIfIdle(current);
				ScanProgressText = string.Empty;
				ThumbnailRetrievalProgressText = string.Empty;
				ShowThumbnailRetrievalProgressBar = false;
			}
		}

		async Task WriteCandidatePackageAsync(
			string path,
			IReadOnlyList<DuplicateItem> candidates,
			CancellationToken cancellationToken) {
			await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
				FileShare.None, 128 * 1024, useAsync: true);
			using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
			ZipArchiveEntry entry = archive.CreateEntry("scan.json", CompressionLevel.NoCompression);
			await using Stream stream = entry.Open();
			var envelope = new ScanResultsEnvelope {
				Version = ScanResultsEnvelope.CurrentVersion,
				Items = candidates.Select(item => new DuplicateItemVM(item)).ToList()
			};
			await JsonSerializer.SerializeAsync(
				stream, envelope, GuiJsonFieldsContext.Default.ScanResultsEnvelope, cancellationToken);
		}

		async Task RunDeepReviewCliAsync(
			string cliPath,
			string candidatePackage,
			string reviewOutput,
			string decisionStore,
			string featureCache,
			int workers,
			CancellationToken cancellationToken) {
			var startInfo = new ProcessStartInfo {
				FileName = cliPath,
				UseShellExecute = false,
				CreateNoWindow = true,
				WindowStyle = ProcessWindowStyle.Hidden,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = CoreUtils.CurrentFolder,
			};
			foreach (string argument in new[] {
				"deep-review", "--input", candidatePackage,
				"--output-dir", reviewOutput,
				"--workers", workers.ToString(System.Globalization.CultureInfo.InvariantCulture),
				"--decision-store", decisionStore,
				"--feature-cache-dir", featureCache,
			}) startInfo.ArgumentList.Add(argument);

			using var process = new Process { StartInfo = startInfo };
			incrementalDeepReviewProcess = process;
			process.Start();
			Task stdout = PumpReviewOutputAsync(process.StandardOutput, isError: false, cancellationToken);
			Task stderr = PumpReviewOutputAsync(process.StandardError, isError: true, cancellationToken);
			try {
				await process.WaitForExitAsync(cancellationToken);
			}
			catch (OperationCanceledException) {
				try {
					if (!process.HasExited) process.Kill(entireProcessTree: true);
				}
				catch { }
				try { await process.WaitForExitAsync(); } catch { }
				throw;
			}
			await Task.WhenAll(stdout, stderr);
			if (process.ExitCode != 0)
				throw new InvalidOperationException($"自动精修进程退出码：{process.ExitCode}。");
		}

		async Task PumpReviewOutputAsync(
			StreamReader reader,
			bool isError,
			CancellationToken cancellationToken) {
			while (await reader.ReadLineAsync(cancellationToken) is string line) {
				if (line.Length == 0) continue;
				Logger.Instance.Info($"Deep review: {line}");
				if (isError)
					Dispatcher.UIThread.Post(() => ScanProgressText = line);
			}
		}

		static DeepReviewDisplayIndex ReadReviewIndex(string reviewedPackage) {
			using ZipArchive archive = ZipFile.OpenRead(reviewedPackage);
			ZipArchiveEntry entry = archive.GetEntry("review/pairs.jsonl") ??
				throw new InvalidDataException("已审核结果包缺少 review/pairs.jsonl。");
			using Stream stream = entry.Open();
			return DeepReviewDisplayIndex.ReadJsonLines(stream);
		}

		async Task MergeDeepReviewBlacklistAsync(string reviewedBlacklist, CancellationToken cancellationToken) {
			if (!File.Exists(reviewedBlacklist)) return;
			HashSet<PathPair> reviewed = PairBlacklistStore.Load(
				reviewedBlacklist, message => Logger.Instance.Info(message));
			if (reviewed.Count == 0) return;
			PairBlacklist.UnionWith(reviewed);
			await PairBlacklistStore.SaveAsync(BlacklistedPairsFile, PairBlacklist, cancellationToken);
			Scanner.PairBlacklist = PairBlacklist;
		}

		sealed class ExclusionsChangedException : Exception { }

		async Task<int> MergeRefinedCandidatesAsync(
			IReadOnlyList<DuplicateItem> refinedCandidates,
			HashSet<string> affectedPaths,
			DeepReviewDisplayIndex reviewIndex,
			CancellationToken cancellationToken) {
			if (indexedResults is { } session) {
				var (added, published) = await MergeIndexedIncrementalAsync(session, refinedCandidates, affectedPaths, reviewIndex, cancellationToken);
				if (published) {
					await EndIndexedResultsAsync();
					Duplicates.Clear();
					await RestoreIndexedResultsAsync(BackupScanResultsFile);
					if (indexedResults == null || (indexedResults.Window.Count == 0 && indexedResults.Index.Totals.Rows != 0))
						throw new IOException("结果包已写入，重新打开失败；增量断点已保留。");
				}
				deepReviewIndex = reviewIndex;
				Scanner.CompleteIncrementalScan();
				return added;
			}
			var exclusions = Scanner.LiveBlacklist;
			var baseline = Duplicates.ToArray();
			int collectionVersion = duplicatesCollectionVersion;
			int selectionVersion = checkedStateVersion;
			var blacklist = new HashSet<PathPair>(PairBlacklist);
			ScanProgressText = "正在后台合并增量结果...";
			var (rows, existing, newRows, affectedGroups) = await Task.Run(() => {
				var existingRows = new Dictionary<DuplicateItem, DuplicateItemVM>(
					baseline.Length, ReferenceEqualityComparer.Instance);
				foreach (var row in baseline)
					existingRows[row.ItemInfo] = row;
				var merged = IncrementalResultMerger.Merge(baseline.Select(row => row.ItemInfo)
					.Where(item => exclusions?.MatchesFile(item.Path) != true).ToArray(),
					refinedCandidates, affectedPaths, cancellationToken);
				Logger.Instance.Info($"Refined incremental merge: candidates={refinedCandidates.Count:N0}, " +
					$"baseline={baseline.Length:N0}, added={merged.AddedRows:N0}, removed={merged.RemovedRows:N0}, " +
					$"new groups={merged.NewGroups:N0}, separated bridges={merged.BridgedCandidateGroups:N0}, " +
					$"existing-group rows={merged.RowsInExistingGroups:N0}, independent overlap rows={merged.RowsInSplitGroups:N0}, " +
					$"max matched baseline groups={merged.MaxMatchedBaselineGroups:N0}.");

				var mergedRows = new List<DuplicateItemVM>(merged.Items.Count);
				foreach (var item in merged.Items)
					mergedRows.Add(existingRows.TryGetValue(item, out var row) ? row : new DuplicateItemVM(item));
				// Apply current review decisions to retained groups as well as new rows.
				mergedRows = ReclusterImportedItems(mergedRows, blacklist);
				var existingSet = new HashSet<DuplicateItemVM>(existingRows.Values, ReferenceEqualityComparer.Instance);
				var addedRows = mergedRows.Where(row => !existingSet.Contains(row)).ToList();
				return (mergedRows, existingSet, addedRows, IndexAffectedVideoGroups(mergedRows, addedRows, affectedPaths));
			}, cancellationToken);

			Logger.Instance.Info($"Refined incremental rows prepared: total={rows.Count:N0}, new={newRows.Count:N0}.");
			if (SettingsFile.Instance.GeneratePreviewThumbnails && newRows.Count > 0)
				await PrepareIncrementalThumbnailsAsync(baseline, newRows, affectedPaths, cancellationToken);

			Logger.Instance.Info($"Incremental AI upscale detection: {affectedGroups.Count:N0} affected video group(s).");
			for (int i = 0; i < affectedGroups.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested();
				if (i % 64 == 0) {
					ScanProgressText = $"AI 放大检测：{i + 1:N0}/{affectedGroups.Count:N0}";
					await Dispatcher.Yield(DispatcherPriority.Background);
				}
				await DetectAiUpscaleInGroupSilently(affectedGroups[i], cancellationToken);
			}
			ApplyJobReviewSummaries(rows, reviewIndex);

			ScanProgressText = "正在后台整理增量结果列表...";
			while (true) {
				cancellationToken.ThrowIfCancellationRequested();
				if (exclusions != Scanner.LiveBlacklist) throw new ExclusionsChangedException();
				if (collectionVersion != duplicatesCollectionVersion || selectionVersion != checkedStateVersion)
					throw new InvalidOperationException("合并期间结果列表或勾选状态发生变化。");
				var configuration = CaptureViewConfiguration();
				var prepared = await Task.Run(() => BuildPreparedDuplicatesView(
					rows, configuration, collectionVersion, selectionVersion, existing), cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				if (!PreparedViewIsCurrent(prepared)) continue;
				string path = BackupScanResultsFile;
				Logger.Instance.Info($"Saving refined incremental result: rows={prepared.ItemCount:N0}, groups={prepared.GroupCount:N0}.");
				if (inMemoryBackup is { } previous && previous.Matches(path, Utils.ThumbCacheHelpers.Provider)) {
					await scanResultsExportGate.WaitAsync(cancellationToken);
					try {
						if (previous != inMemoryBackup) continue;
						inMemoryBackup = await Task.Run(() => previous.Append(rows, publish => Dispatcher.UIThread.Invoke(() => {
							cancellationToken.ThrowIfCancellationRequested();
							if (exclusions != Scanner.LiveBlacklist) throw new ExclusionsChangedException();
							if (!PreparedViewIsCurrent(prepared) || !previous.Matches(BackupScanResultsFile, Utils.ThumbCacheHelpers.Provider))
								throw new IOException("The result view changed during incremental publication.");
							var grid = GetDataGrid;
							publish();
							TryApplyPreparedDuplicatesView(prepared, grid, replaceDuplicates: true);
						}), cancellationToken), cancellationToken);
						deepReviewIndex = reviewIndex;
						Scanner.CompleteIncrementalScan();
						return newRows.Count;
					}
					finally { scanResultsExportGate.Release(); }
				}
				bool saved = await ExportScanResults(path, incrementalItems: rows, commitIncremental: stagedPath => {
					// Keep the old file, live list, and resume marker together until
					// the staged backup is complete and the UI snapshot is current.
					if (exclusions != Scanner.LiveBlacklist || cancellationToken.IsCancellationRequested || !PreparedViewIsCurrent(prepared)) return false;
					var grid = GetDataGrid;
					ResultPackageRevision.ReplaceExport(stagedPath, path);
					TryApplyPreparedDuplicatesView(prepared, grid, replaceDuplicates: true);
					deepReviewIndex = reviewIndex;
					Scanner.CompleteIncrementalScan();
					Logger.Instance.Info($"Refined incremental results published: rows={prepared.ItemCount:N0}, groups={prepared.GroupCount:N0}.");
					return true;
				});
				if (saved) return newRows.Count;
				if (exclusions != Scanner.LiveBlacklist) throw new ExclusionsChangedException();
				cancellationToken.ThrowIfCancellationRequested();
				throw new IOException("精修列表备份未提交；增量任务状态已保留。");
			}
		}

		internal static List<List<DuplicateItemVM>> IndexAffectedVideoGroups(
			IReadOnlyList<DuplicateItemVM> rows, IReadOnlyList<DuplicateItemVM> newRows, HashSet<string> affectedPaths) {
			var added = new HashSet<DuplicateItemVM>(newRows, ReferenceEqualityComparer.Instance);
			var affectedGroups = rows.Where(row => affectedPaths.Contains(row.ItemInfo.Path) || added.Contains(row))
				.Select(row => row.ItemInfo.GroupId).Distinct().ToList();
			var affectedIds = affectedGroups.ToHashSet();
			var videos = rows.Where(row => !row.ItemInfo.IsImage && affectedIds.Contains(row.ItemInfo.GroupId))
				.ToLookup(row => row.ItemInfo.GroupId);
			return affectedGroups.Where(videos.Contains).Select(id => videos[id].ToList()).ToList();
		}

		async Task PrepareIncrementalThumbnailsAsync(IReadOnlyList<DuplicateItemVM> baseline,
			IReadOnlyList<DuplicateItemVM> newRows, HashSet<string> affectedPaths, CancellationToken cancellationToken) {
			ScanProgressText = "正在准备新增结果的缩略图...";
			int requiredWidth = SettingsFile.Instance.ThumbnailMaxWidth;
			var pending = await Task.Run(() => {
				var cached = new Dictionary<string, DuplicateItemVM>(PathComparer.ForCurrentPlatform);
				foreach (var row in baseline)
					if (!affectedPaths.Contains(row.ItemInfo.Path) && !cached.ContainsKey(row.ItemInfo.Path) && !IsThumbnailMissing(row))
						cached.Add(row.ItemInfo.Path, row);
				var missing = new Dictionary<string, List<DuplicateItemVM>>(PathComparer.ForCurrentPlatform);
				foreach (var row in newRows) {
					if (!IsThumbnailMissing(row)) continue;
					if (cached.TryGetValue(row.ItemInfo.Path, out var source) &&
						source.ItemInfo.ThumbnailWidth >= requiredWidth) {
						CopyIncrementalThumbnail(source, row);
						continue;
					}
					if (!missing.TryGetValue(row.ItemInfo.Path, out var copies))
						missing.Add(row.ItemInfo.Path, copies = new List<DuplicateItemVM>());
					copies.Add(row);
				}
				return missing;
			}, cancellationToken);
			if (pending.Count == 0) return;
			ShowThumbnailRetrievalProgressBar = true;
			ThumbnailRetrievalProgressText = $"正在生成 {pending.Count:N0} 个源文件的缩略图";
			Logger.Instance.Info($"Incremental thumbnails: {pending.Count:N0} distinct uncached source(s).");
			await Scanner.RetrieveIncrementalThumbnails(pending.Values.Select(copies => copies[0].ItemInfo), cancellationToken);
			await Task.Run(() => {
				foreach (var copies in pending.Values) {
					cancellationToken.ThrowIfCancellationRequested();
					var source = copies[0];
					if (IsThumbnailMissing(source)) continue;
					for (int i = 1; i < copies.Count; i++)
						CopyIncrementalThumbnail(source, copies[i]);
				}
			}, cancellationToken);
			ShowThumbnailRetrievalProgressBar = false;
			ThumbnailRetrievalProgressText = string.Empty;
		}

		static void CopyIncrementalThumbnail(DuplicateItemVM source, DuplicateItemVM target) {
			target.ThumbnailKey = source.ThumbnailKey;
			target.IncrementalThumbnailSuffix = source.IncrementalThumbnailSuffix;
			target.ItemInfo.ThumbnailWidth = source.ItemInfo.ThumbnailWidth;
			target.ItemInfo.ThumbnailTimestamps = source.ItemInfo.ThumbnailTimestamps;
		}

		static void ApplyJobReviewSummaries(
			IReadOnlyList<DuplicateItemVM> rows,
			DeepReviewDisplayIndex index) {
			if (index.RecordCount == 0) return;
			foreach (var group in rows.GroupBy(row => row.ItemInfo.GroupId)) {
				var paths = group.Select(row => row.ItemInfo.Path)
					.ToHashSet(PathComparer.ForCurrentPlatform);
				foreach (DuplicateItemVM row in group) {
					DeepReviewItemDisplaySummary? summary = index.Summarize(row.ItemInfo.Path, paths);
					if (summary == null) continue;
					row.ItemInfo.DeepReviewKind = summary.Kind;
					row.ItemInfo.DeepReviewConfidence = summary.Confidence;
					row.ItemInfo.DeepReviewPairCount = summary.Pairs.Count;
					row.ItemInfo.DeepReviewDetails = string.Join(Environment.NewLine,
						summary.Pairs.Select(pair => $"{Path.GetFileName(pair.OtherPath(row.ItemInfo.Path))}: {pair.Reason}"));
					row.RefreshDeepReviewStatus();
				}
			}
		}

		async Task CancelIncrementalDeepReviewAsync() {
			CancellationTokenSource? cancellation = incrementalDeepReviewCancellation;
			Task? task = incrementalDeepReviewTask;
			if (cancellation == null || task == null || task.IsCompleted) return;
			cancellation.Cancel();
			try {
				if (incrementalDeepReviewProcess is { HasExited: false })
					incrementalDeepReviewProcess.Kill(entireProcessTree: true);
			}
			catch { }
			try { await task; } catch (OperationCanceledException) { }
		}

		static void TryDeleteCompletedJob(string jobDirectory) {
			try {
				string jobsRoot = Path.GetFullPath(Path.Combine(
					CoreUtils.GetDefaultStateFolder(), "refinement", "jobs"));
				string job = Path.GetFullPath(jobDirectory);
				if (job.StartsWith(jobsRoot + Path.DirectorySeparatorChar,
					StringComparison.OrdinalIgnoreCase) && Directory.Exists(job))
					Directory.Delete(job, recursive: true);
			}
			catch (Exception ex) {
				Logger.Instance.Info($"Failed to remove completed refinement job: {ex.Message}");
			}
		}
	}
}
