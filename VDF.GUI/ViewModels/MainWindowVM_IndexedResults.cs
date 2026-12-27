// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using ReactiveUI;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.Utils;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {
		IndexedResultsSession? indexedResults;
		CancellationTokenSource? indexedRestoreCancellation;
		bool publishingIndexedWindow;
		async Task<T> ReadIndexedOperationAsync<T>(IndexedResultsSession session,
			Func<IEnumerable<List<DuplicateItemVM>>, CancellationToken, T> read, bool onlyChecked = false) {
			bool busy = IsBusy;
			IsBusy = true;
			var token = session.Lifetime.Token;
			var query = CaptureIndexedQuery();
			var checks = new Dictionary<long, bool>(session.CheckedEdits);
			var edits = new Dictionary<long, DiskResultRowEdit>(session.EditedRows);
			int version = checkedStateVersion;
			session.PathScan?.Cancel();
			try {
				var result = await RunIndexedBulkAsync(session, () => read(
					SelectionGroups(session.Index, query, edits, checks, token, onlyChecked), token));
				if (session != indexedResults || version != checkedStateVersion || query != CaptureIndexedQuery())
					throw new InvalidOperationException("The result list or selection changed. Please retry.");
				return result;
			}
			finally {
				IsBusy = busy;
				StartIndexedPathsIfIdle(session);
			}
		}

		async Task<List<DuplicateItemVM>> ReadCheckedItemsAsync(bool forDeletion, bool uniquePaths = false) {
			if (indexedResults is not { } session)
				return forDeletion ? CheckedItemsToDelete : uniquePaths
					? Duplicates.Where(row => row.Checked).DistinctBy(row => row.ItemInfo.Path, PathComparer.ForCurrentPlatform).ToList()
					: Duplicates.Where(row => row.Checked).ToList();
			if (session.RefreshRequired) {
				await QueryIndexedResultsAsync(session, false, session.Lifetime.Token, session.RemovedRows);
				return [];
			}
			if (forDeletion && GetSelectedDuplicates() is { Count: > 1 } highlighted)
				return highlighted.Where(row => row.Checked && row.IsVisibleInFilter).ToList();
			try {
				return await ReadIndexedOperationAsync(session, (groups, _) =>
					CheckedOperationRows(groups, forDeletion, uniquePaths), onlyChecked: true);
			}
			catch (Exception ex) {
				await MessageBoxService.Show(ex.Message);
				return [];
			}
		}

		internal static List<DuplicateItemVM> CheckedOperationRows(IEnumerable<List<DuplicateItemVM>> groups, bool forDeletion, bool uniquePaths = false) {
			var rows = groups.SelectMany(group => group).Where(row => row.Checked && (!forDeletion || row.IsVisibleInFilter));
			if (!forDeletion && !uniquePaths) return rows.OrderBy(row => row.IndexedResultId).ToList();
			// Only one physical operation per path. The original order determines
			// the keeper group when the same file occurs in multiple groups.
			var first = new Dictionary<string, DuplicateItemVM>(PathComparer.ForCurrentPlatform);
			foreach (var row in rows)
				if (!first.TryGetValue(row.ItemInfo.Path, out var old) || old.IndexedResultId > row.IndexedResultId)
					first[row.ItemInfo.Path] = row;
			return first.Values.OrderBy(row => row.IndexedResultId).ToList();
		}

		async Task LoadIndexedCheckedThumbnailsAsync(IndexedResultsSession session) {
			try {
				await ReadIndexedOperationAsync(session, (groups, token) => {
					foreach (var batch in groups.SelectMany(g => g).Where(r => r.Checked).Chunk(256)) {
						token.ThrowIfCancellationRequested();
						Scanner.RetrieveThumbnailsForItems(batch.Select(row => row.ItemInfo), token).GetAwaiter().GetResult();
						Dispatcher.UIThread.Invoke(() => {
							if (session != indexedResults) return;
							foreach (var item in batch) RememberIndexedThumbnail(session, item);
						});
					}
					return true;
				}, onlyChecked: true);
			}
			catch (OperationCanceledException) { }
			catch (Exception ex) { await MessageBoxService.Show(ex.Message); }
		}

		async Task RemoveDeletedIndexedPathsAsync(IndexedResultsSession session, HashSet<string> deleted,
			HashSet<string> failed, bool excludeHardLinks) {
			session.PendingQuery?.Cancel();
			session.PathScan?.Cancel();
			var remove = await RunIndexedBulkAsync(session, () =>
				session.Index.DeletionIds(deleted, failed, excludeHardLinks, session.Lifetime.Token));
			remove.UnionWith(session.RemovedRows);
			if (_FilterGroupsWithCheckedItems) {
				_FilterGroupsWithCheckedItems = false;
				this.RaisePropertyChanged(nameof(FilterGroupsWithCheckedItems));
			}
			await QueryIndexedResultsAsync(session, false, session.Lifetime.Token, remove);
			if (!ReferenceEquals(session.RemovedRows, remove))
				throw new IOException("The list could not be refreshed after the file operation.");
		}

		async Task EnsurePrivateIndexAsync(IndexedResultsSession session) {
			if (session != indexedResults || session.RefreshRequired)
				throw new IOException("Refresh the results before editing.");
			if (session.PrivateIndex != null) return;
			string path = Path.Combine(TempDirectory!.Path, $"edit-{Guid.NewGuid():N}.sqlite");
			await RunIndexedBulkAsync(session, () => {
				session.Index.ForkForEditing(path);
				return true;
			});
			session.PrivateIndex = path;
		}

		async Task EditIndexedRowsAsync(IndexedResultsSession session,
			IReadOnlyDictionary<string, string>? moves = null, IEnumerable<(long, string)>? copies = null,
			Guid? replaceGroup = null, List<DuplicateItemVM>? replacement = null) {
			session.PendingQuery?.Cancel();
			session.PathScan?.Cancel();
			await CancelAutomaticAiUpscaleDetection();
			await EnsurePrivateIndexAsync(session);
			var missing = copies == null ? null : new HashSet<string>(session.MissingPaths, StringComparer.Ordinal);
			IEnumerable<(long, string)> TrackCopies() {
				foreach (var row in copies!) {
					missing!.Remove(row.Item2);
					yield return row;
				}
			}
			await RunIndexedBulkAsync(session, () => {
				session.Index.EditPrivateIndex(session.PrivateIndex!, moves, copies == null ? null : TrackCopies(), replaceGroup, replacement, session.Lifetime.Token, session.StructuralGroups);
				return true;
			});
			session.Source = session.Source with { IndexPath = session.PrivateIndex! };
			session.StructureChanged = true;
			session.RefreshRequired = true;
			if (replaceGroup.HasValue) {
				var invalid = Duplicates.Where(row => row.ItemInfo.GroupId == replaceGroup.Value)
					.Select(row => row.IndexedResultId).ToHashSet();
				foreach (long id in invalid) {
					session.CheckedEdits.Remove(id);
					session.EditedRows.Remove(id);
					session.Selected.Remove(id);
				}
				selectionUndoStack.RemoveAll(step => step.Prune(invalid));
			}
			if (!session.PathsComplete) {
				session.AfterPath = null;
				session.CheckedPaths = 0;
				session.MissingPaths.Clear();
				session.PathsStopped = false;
			}
			if (moves != null) session.MissingPaths.ExceptWith(moves.Values);
			if (missing != null) session.MissingPaths.IntersectWith(missing);
			await QueryIndexedResultsAsync(session, false, session.Lifetime.Token, session.RemovedRows);
			if (session.Index.DatabasePath != session.PrivateIndex || session.RefreshRequired)
				throw new IOException("Failed to refresh edited results. Retry the view before saving.");
		}

		sealed class IndexedResultsSession(DiskResultIndex index, string packagePath, ResultPackageRevision revision, WorkerRequest source) {
			public DiskResultIndex Index = index;
			public WorkerRequest Source = source;
			public string? PrivateIndex;
			public bool StructureChanged;
			public HashSet<Guid> StructuralGroups = [];
			public bool RefreshRequired;
			public HashSet<PathPair> AppliedPairs = [];
			public string AppliedGroupFingerprint = "";
			public readonly SemaphoreSlim Remote = new(1, 1);
			public readonly HashSet<string> MissingPaths = new(StringComparer.Ordinal);
			public string? AfterPath;
			public long CheckedPaths;
			public bool PathsComplete;
			public bool PathsStopped;
			public CancellationTokenSource? PendingQuery;
			public CancellationTokenSource? PathScan;
			public readonly string PackagePath = packagePath;
			public ResultPackageRevision Revision = revision;
			public readonly SemaphoreSlim Worker = new(1, 1);
			public readonly SortedDictionary<long, DiskResultPage> Window = new();
			public readonly Dictionary<long, Task<DiskResultPage?>> Prefetch = new();
			public readonly Dictionary<long, bool> CheckedEdits = new();
			public readonly Dictionary<long, DiskResultRowEdit> EditedRows = new();
			public readonly HashSet<long> Selected = new();
			public HashSet<long> RemovedRows = new();
			public readonly Dictionary<Guid, bool> GroupExpansion = new();
			public readonly CancellationTokenSource Lifetime = new();
			public CancellationTokenSource PageCancellation = new();
			public ScrollBar? ScrollBar;
			public bool RestoringScroll;
			public bool CollapseGroups;
			public bool LoadingQuery;
			public bool ShiftingWindow;
			public long PageCount;
		}

		CancellationToken resultWorkOwner;
		bool resultWorkActive;
		bool showingIndexedRestore;
		ResultPreviewRow[] previewRows = [];
		public bool ShowingIndexedRestore {
			get => showingIndexedRestore;
			private set => this.RaiseAndSetIfChanged(ref showingIndexedRestore, value);
		}
		public ResultPreviewRow[] PreviewRows {
			get => previewRows;
			private set => this.RaiseAndSetIfChanged(ref previewRows, value);
		}
		string resultWorkText = string.Empty;
		string lastResultProgress = string.Empty;
		public bool ResultWorkActive {
			get => resultWorkActive;
			private set => this.RaiseAndSetIfChanged(ref resultWorkActive, value);
		}
		public string ResultWorkText {
			get => resultWorkText;
			private set => this.RaiseAndSetIfChanged(ref resultWorkText, value);
		}
		public void CancelResultWork() {
			selectionCancellation?.Cancel();
			indexedRestoreCancellation?.Cancel();
			if (indexedResults is { } session) {
				session.PathsStopped = true;
				session.PathScan?.Cancel();
				session.PendingQuery?.Cancel();
			}
		}

		void BeginResultWork(CancellationToken owner, string text) {
			resultWorkOwner = owner;
			lastResultProgress = text;
			ResultWorkText = text;
			ResultWorkActive = true;
		}

		void FinishResultWork(CancellationToken owner) {
			if (resultWorkOwner == owner) ResultWorkActive = false;
		}

		void ReportResultWork(WorkerReply message, CancellationToken token, string runningText) {
			Dispatcher.UIThread.Post(() => {
				if (token.IsCancellationRequested || token != resultWorkOwner || !ResultWorkActive) return;
				if (message.Kind == "preview" && indexedRestoreCancellation != null && message.PreviewRows is { Length: > 0 } preview) {
					PreviewRows = preview;
					Logger.Instance.Info($"Showing archive preview: {preview.Length} rows; background indexing continues.");
				}
				else if (message.Kind == "paused") ResultWorkText = App.Lang["Busy.ResultWorkerPaused"];
				else if (message.Kind == "resumed") ResultWorkText = lastResultProgress;
				else if (message.Kind == "pathBatch") ResultWorkText = lastResultProgress = runningText;
				else if (message.Kind == "exclusions") {
					ResultWorkText = lastResultProgress = string.Format(App.Lang[$"Busy.UpdateExclusions{message.Total}"], message.Count);
				}
				else if (message.Kind == "progress") {
					ResultWorkText = string.Format(App.Lang["Busy.PreparingImportedResults"], message.Count);
					if (message.Total > 0) ResultWorkText += $" ({Math.Min(100, 100d * message.Count / message.Total):F0}%)";
					lastResultProgress = ResultWorkText;
				}
				if (indexedRestoreCancellation != null) IsBusyOverlayText = ResultWorkText;
			});
		}

		async Task RestoreIndexedResultsAsync(string path) {
			var timer = Stopwatch.StartNew();
			ShowingIndexedRestore = true;
			PreviewRows = [];
			preserveBackupUntilResultsPublished = true;
			abortPendingResultImport = false;
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.ImportScanResults"];
			var cancellation = new CancellationTokenSource();
			indexedRestoreCancellation = cancellation;
			var token = cancellation.Token;
			DiskResultIndex? index = null;
			ThumbPack? provider = null;
			var blacklists = SettingsFile.Instance.Blacklists.ToArray();
			bool excludeFrames = SettingsFile.Instance.ExcludeGeneratedFrames;
			string groupsFile = BlacklistedGroupsFile, pairsFile = BlacklistedPairsFile;
			BeginResultWork(token, IsBusyOverlayText);
			try {
				var (source, groupFingerprint, appliedPairs) = await Task.Run(() => {
					string groups = FingerprintPolicyFile(groupsFile);
					byte[]? pairs = File.Exists(pairsFile) ? File.ReadAllBytes(pairsFile) : null;
					using var pairInput = pairs is { Length: > 0 } ? new MemoryStream(pairs, writable: false) : null;
					string policy = string.Join('\0', blacklists) + "\0" + excludeFrames
						+ groups + (pairs == null ? "\0" : "\0" + Convert.ToHexString(SHA256.HashData(pairs)));
					return (new WorkerRequest {
						Mode = "build", PackagePath = path, IndexPath = path + ".browse.sqlite",
						PolicyKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(policy))),
						Blacklists = blacklists, GroupsFile = groupsFile, PairsFile = pairsFile,
						ExcludeFrames = excludeFrames, Revision = ResultPackageRevision.Read(path)
					}, groups, pairInput == null ? new HashSet<PathPair>() : PairBlacklistStore.ReadStrict(pairInput));
				}, token);
				await ResultWorkerClient.RunAsync(source, reply => ReportResultWork(reply, token, App.Lang["Busy.ImportScanResults"]), token);
				token.ThrowIfCancellationRequested();
				(index, provider, TempDir temp, ResultPackageRevision revision) = await Task.Run(() => {
					var originalRevision = source.Revision!.Value;
					var store = DiskResultIndex.OpenExistingForWorker(path, source.IndexPath, source.PolicyKey, readOnly: false);
					try {
						var extraction = TempExtractionManager.Register(new("VDF-"));
						var previews = OpenIndexedPreviews(path, extraction.Path, token);
						try {
							if (ResultPackageRevision.Read(path) != originalRevision)
								throw new IOException("The result package changed while opening it.");
							return (store, previews, extraction, originalRevision);
						}
						catch { previews.Dispose(); throw; }
					}
					catch {
						store.Dispose();
						throw;
					}
				}, token);
				token.ThrowIfCancellationRequested();
				source = source with { IndexPath = index.DatabasePath };
				var session = new IndexedResultsSession(index, path, revision, source) {
					AppliedPairs = appliedPairs, AppliedGroupFingerprint = groupFingerprint
				};
				indexedResults = session;
				GetDataGrid.AddHandler(InputElement.PointerWheelChangedEvent, IndexedWheel, RoutingStrategies.Bubble, handledEventsToo: true);
				GetDataGrid.SelectionChanged += IndexedSelectionChanged;
				var oldProvider = ThumbCacheHelpers.Provider;
				var oldDirectory = TempDirectory;
				TempDirectory = temp;
				ThumbCacheHelpers.Provider = provider;
				index = null;
				try {
					await QueryIndexedResultsAsync(session, delay: false, token);
					if (session.Window.Count == 0 && session.Index.Totals.Rows != 0) {
						token.ThrowIfCancellationRequested();
						throw new IOException("The initial result window could not be published.");
					}
				}
				catch {
					if (ReferenceEquals(indexedResults, session)) await EndIndexedResultsAsync();
					if (ReferenceEquals(ThumbCacheHelpers.Provider, provider)) {
						ThumbCacheHelpers.Provider = oldProvider;
						TempDirectory = oldDirectory;
					}
					throw;
				}
				provider = null;
				if (oldProvider != null)
					_ = Task.Run(() => { oldProvider.Dispose(); ThumbCacheHelpers.DeletePackFolder(oldProvider.Folder); });
				preserveBackupUntilResultsPublished = false;
				Logger.Instance.Info($"Indexed results ready: rows={session.Index.Totals.Rows:N0}, " +
					$"groups={session.Index.Totals.Groups:N0}, elapsed={timer.ElapsedMilliseconds:N0} ms.");
				if (revision.Generation != 0)
					Logger.Instance.TryInfo("当前自动备份包含增量。请保留同目录下的 .delta.head 与 .delta-*.zip，迁移或分享单文件请使用「导出扫描结果（含缩略图）」。");
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { }
			catch (Exception ex) {
				Logger.Instance.Info($"Indexed results could not be opened: {ex}");
				await MessageBoxService.Show(string.Format(App.Lang["Message.ImportScanResultsFailed"], ex.Message));
			}
			finally {
				ShowingIndexedRestore = false;
				PreviewRows = [];
				indexedRestoreCancellation = null;
				FinishResultWork(token);
				cancellation.Dispose();
				provider?.Dispose();
				index?.Dispose();
				IsBusy = false;
				if (indexedResults is { } current) StartIndexedPathsIfIdle(current);
			}
		}

		static string FingerprintPolicyFile(string path) {
			if (!File.Exists(path)) return "\0";
			using var stream = File.OpenRead(path);
			return "\0" + Convert.ToHexString(SHA256.HashData(stream));
		}

		static ThumbPack OpenIndexedPreviews(string path, string folder, CancellationToken token,
			Action<ZipArchive>? readManualImport = null, ResultDeltaLog? manualSnapshot = null) {
			using var budget = IndexIoBudget.ForResultRead(token);
			using var indexedSnapshot = manualSnapshot == null ? ResultDeltaLog.Open(path) : null;
			var snapshot = manualSnapshot ?? indexedSnapshot!;
			ThumbPack Replay(ThumbPack pack) {
				try {
					if (manualSnapshot == null || snapshot.Generation != 0)
						pack.ApplyDeltaEntries(snapshot.Paths, token);
					return pack;
				}
				catch { pack.Dispose(); throw; }
			}
			var package = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			bool retained = false;
			IndexedThumbnailDirectory? directory = null;
			try {
				using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
				// Read the rows and the previews from the same open archive even if
				// another program replaces its path during a manual import.
				readManualImport?.Invoke(zip);
				ThumbPack OpenPack() {
					var pack = ThumbPack.Open(folder, directory);
					directory = null;
					return pack;
				}
				void Extract(ZipArchiveEntry entry) {
					using var from = entry.Open();
					using var to = File.Create(Path.Combine(folder, entry.Name));
					var buffer = new byte[64 * 1024];
					int bytes;
					while ((bytes = from.Read(buffer)) > 0) {
						token.ThrowIfCancellationRequested();
						to.Write(buffer, 0, bytes);
						budget.Checkpoint();
					}
				}
				if (zip.GetEntry("thumbs.idx") is { } idx) {
					if (IndexedThumbnailDirectory.ShouldUse(idx.Length)) {
						// Only startup recovery has a worker-prepared persistent index.
						// User-selected archives must never acquire sidecars beside the ZIP.
						string cache = readManualImport == null ? path + ".browse-thumbs.sqlite"
							: Path.Combine(folder, "import-thumbs.sqlite");
						directory = IndexedThumbnailDirectory.Open(Path.Combine(folder, idx.Name), cache,
							Path.Combine(folder, "preview-changes.sqlite"), idx.Crc32, idx.Length, budget, token, () => {
								if (readManualImport == null)
									throw new InvalidDataException("The prepared thumbnail directory no longer matches the archive.");
								Extract(idx);
							});
					}
					else Extract(idx);
				}
				if (zip.GetEntry("thumbs.pack") is { } pack) {
					if (ZipStoredEntryLocator.TryFindStoredEntry(package, "thumbs.pack", out var entry) &&
						entry.Length == pack.Length && entry.Crc32 == pack.Crc32) {
						var provider = OpenPack();
						provider.UseStoredPack(package, entry.DataOffset, entry.Length);
						retained = true;
						return Replay(provider);
					}
					Extract(pack);
				}
				return Replay(OpenPack());
			}
			finally { directory?.Dispose(); if (!retained) package.Dispose(); }
		}

		void StartIndexedPathsIfIdle(IndexedResultsSession session) {
			if (!ReferenceEquals(session, indexedResults) || IsBusy || session.Lifetime.IsCancellationRequested ||
				session.PathScan != null || session.PendingQuery != null || session.PathsComplete || session.PathsStopped) return;
			_ = CheckIndexedPathsAsync(session);
		}

		async Task CheckIndexedPathsAsync(IndexedResultsSession session) {
			using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
			session.PathScan = cancellation;
			var token = cancellation.Token;
			string format = App.Lang["Busy.CheckingIndexedPaths"];
			string runningText = string.Format(format, session.CheckedPaths);
			BeginResultWork(token, runningText);
			try {
				await session.Remote.WaitAsync(token);
				try {
					long timestamp = Stopwatch.GetTimestamp();
					long nextLog = session.CheckedPaths + 8192;
					await ResultWorkerClient.RunAsync(session.Source with {
						Mode = "paths", Revision = session.Revision, AfterPath = session.AfterPath
					}, reply => {
						if (reply.Kind == "pathBatch") {
							if (reply.AfterPath == null) throw new InvalidDataException("Missing path-check cursor.");
							if (reply.Paths != null) session.MissingPaths.UnionWith(reply.Paths);
							session.CheckedPaths += reply.Count;
							session.AfterPath = reply.AfterPath;
							if (session.CheckedPaths >= nextLog) {
								Logger.Instance.Info($"Indexed path check: {session.CheckedPaths:N0} paths checked.");
								nextLog = session.CheckedPaths + 8192;
							}
							if (Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds < 250) return;
							timestamp = Stopwatch.GetTimestamp();
							runningText = string.Format(format, session.CheckedPaths);
						}
						ReportResultWork(reply, token, runningText);
					}, token);
					token.ThrowIfCancellationRequested();
					session.PathsComplete = true;
				}
				finally { session.Remote.Release(); }
				Logger.Instance.Info($"Indexed result path check completed: checked={session.CheckedPaths:N0}, missing={session.MissingPaths.Count:N0}.");
			}
			catch (Exception) when (token.IsCancellationRequested) { }
			catch (Exception ex) {
				session.PathsStopped = true;
				Logger.Instance.Info($"Indexed result path check failed: {ex.Message}");
			}
			finally {
				session.PathScan = null;
				FinishResultWork(token);
			}
			if (session.PathsComplete && session.MissingPaths.Count > 0 && ReferenceEquals(session, indexedResults))
				await QueryIndexedResultsAsync(session, delay: false, CancellationToken.None);
			else if (token.IsCancellationRequested)
				StartIndexedPathsIfIdle(session);
		}

		bool RefreshIndexedQuery() {
			if (indexedResults is not { } session) return false;
			_ = QueryIndexedResultsAsync(session, delay: true, CancellationToken.None);
			return true;
		}

		DiskResultQuery CaptureIndexedQuery() {
			string sort = SortOrder.Name;
			var key = sort switch {
				_ when sort.StartsWith("Group Total Size", StringComparison.Ordinal) => DiskResultSort.GroupBytes,
				_ when sort.StartsWith("Group Size", StringComparison.Ordinal) => DiskResultSort.GroupSize,
				_ when sort.StartsWith("Group Has Selected", StringComparison.Ordinal) => DiskResultSort.CheckedGroups,
				_ when sort.StartsWith("Size", StringComparison.Ordinal) => DiskResultSort.Size,
				_ when sort.StartsWith("Duration", StringComparison.Ordinal) => DiskResultSort.Duration,
				_ when sort.StartsWith("Similarity", StringComparison.Ordinal) => DiskResultSort.Similarity,
				_ when sort.StartsWith("Date Created", StringComparison.Ordinal) => DiskResultSort.Created,
				_ when sort.StartsWith("Resolution", StringComparison.Ordinal) => DiskResultSort.Resolution,
				_ => DiskResultSort.Original
			};
			return new DiskResultQuery(IsFilterEnabled ? FilterByPath : "", IsFilterEnabled ? FileType.Value : FileTypeFilter.All,
				IsFilterEnabled ? FilterSimilarityFrom : null, IsFilterEnabled ? FilterSimilarityTo : null,
				IsFilterEnabled && FilterGroupsWithCheckedItems, key, sort.EndsWith("Descending", StringComparison.Ordinal));
		}

		async Task QueryIndexedResultsAsync(IndexedResultsSession session, bool delay, CancellationToken restoreToken, HashSet<long>? remove = null) {
			session.PendingQuery?.Cancel();
			session.PathScan?.Cancel();
			using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token, restoreToken);
			session.PendingQuery = cancellation;
			var token = cancellation.Token;
			var query = CaptureIndexedQuery();
			var checkedEdits = new Dictionary<long, bool>(session.CheckedEdits);
			string runningText = App.Lang["Busy.QueryingIndexedResults"];
			BeginResultWork(token, runningText);
			DiskResultIndex? candidate = null;
			string? rankPath = null;
			try {
				if (delay) await Task.Delay(180, token);
				await session.Remote.WaitAsync(token);
				try {
					var revision = session.Revision;
					var removedRows = remove ?? session.RemovedRows;
					bool prune = removedRows.Count != 0 || (session.PathsComplete && session.MissingPaths.Count != 0);
					if (prune || !session.Index.IsDirectQuery(query)) {
						rankPath = Path.Combine(TempDirectory!.Path, $"rank-{Guid.NewGuid():N}.sqlite");
						var missing = prune && session.PathsComplete ? await Task.Run(session.MissingPaths.ToArray, token) : null;
						await ResultWorkerClient.RunAsync(session.Source with {
							Mode = "query", Revision = revision, Query = query, Checks = checkedEdits,
							MissingPaths = missing, RankPath = rankPath, RemovedRows = removedRows.Count == 0 ? null : removedRows.ToArray()
						}, reply => ReportResultWork(reply, token, runningText), token);
					}

					// Stage the first page separately so a late cancellation leaves the published rank and cursor usable.
					bool initial = session.Window.Count == 0;
					long startPage = initial || remove == null ? 0 : session.Window.Keys.First();
					var (page, removed) = await Task.Run(() => {
						token.ThrowIfCancellationRequested();
						var target = initial ? session.Index : (candidate = DiskResultIndex.OpenExistingForWorker(
							session.PackagePath, session.Source.IndexPath, session.Source.PolicyKey, readOnly: false));
						using var budget = IndexIoBudget.ForResultRead(token);
						using var sql = budget.AttachSqliteProgressHandler(target.Connection);
						DiskResultPage page = null!;
						HashSet<long> removed = [];
						sql.Run(() => {
							if (rankPath != null) {
								target.UseQueryOrder(query, rankPath, token);
								rankPath = null; // The connection now owns the attached file.
							}
							else target.PrepareQuery(query, checkedEdits, token);
							page = target.ReadPage(Math.Min(startPage, Math.Max(0, target.PageCount - 1)), token);
							// An undo step can reference rows already toggled back to
							// baseline, which no longer appear in the live edit map.
							if (prune) removed = target.ReadPrunedIds(token);
						});
						if (!initial && ResultPackageRevision.Read(session.PackagePath) != revision)
							throw new IOException("The result package changed while preparing the result window.");
						return (page, removed);
					}, token);
					var prepared = await PrepareIndexedWindowAsync(session, page.Rows, token);
					await session.Worker.WaitAsync(token);
					try {
						token.ThrowIfCancellationRequested();
						if (!ReferenceEquals(indexedResults, session) || session.Revision != revision) return;
						session.LoadingQuery = true;
						session.PageCancellation.Cancel();
						session.PageCancellation.Dispose();
						session.PageCancellation = new();
						session.Prefetch.Clear();
						session.ShiftingWindow = false;
						session.RestoringScroll = false;
						if (candidate != null) {
							var previous = session.Index;
							session.Index = candidate;
							candidate = previous;
						}
						session.RefreshRequired = false;
						if (remove != null) session.RemovedRows = remove;
					if (removed.Count != 0)
						selectionUndoStack.RemoveAll(step => step.Prune(removed));
						foreach (long id in removed) {
							session.EditedRows.Remove(id);
							session.CheckedEdits.Remove(id);
							session.Selected.Remove(id);
						}
						foreach (var row in page.Rows) {
							row.Checked = row.IndexedOriginalChecked;
							ApplyIndexedEdits(row, session);
						}
						session.Window.Clear();
						session.Window.Add(page.Page, page);
						session.PageCount = session.Index.PageCount;
						PublishPreparedIndexedWindow(session, prepared, keepAnchor: false, session.PageCancellation.Token);
						PrefetchIndexedEdges(session);
					}
					finally {
						session.LoadingQuery = false;
						session.Worker.Release();
					}
				}
				finally {
					try {
						if (candidate != null || rankPath != null)
							await Task.Run(() => {
								candidate?.Dispose();
								if (rankPath != null)
									foreach (string suffix in new[] { "", "-journal", "-shm", "-wal" })
										File.Delete(rankPath + suffix);
							});
					}
					catch (Exception ex) { Logger.Instance.Info($"Could not release the result query files: {ex.Message}"); }
					session.Remote.Release();
				}
			}
			catch (Exception) when (token.IsCancellationRequested) { }
			catch (Exception ex) when (session.Window.Count != 0) {
				Logger.Instance.Info($"Indexed filter or sort failed: {ex.Message}");
				if (remove != null) await MessageBoxService.Show(ex.Message);
			}
			finally {
				if (ReferenceEquals(session.PendingQuery, cancellation)) session.PendingQuery = null;
				FinishResultWork(token);
				StartIndexedPathsIfIdle(session);
			}
		}

		static async Task<T> RunIndexedAsync<T>(IndexedResultsSession session, CancellationToken token, Func<T> action, bool writingArchive = false) {
			await session.Worker.WaitAsync(token);
			try {
				return await Task.Run(() => {
					using var pressure = writingArchive ? new IndexBuildPressure(session.PackagePath) : null;
					using var budget = pressure != null ? IndexIoBudget.ForIndexUpdate(token, pressure) : IndexIoBudget.ForResultRead(token);
					using var sql = budget.AttachSqliteProgressHandler(session.Index.Connection);
					T result = default!;
					sql.Run(() => result = action());
					return result;
				}, token);
			}
			finally { session.Worker.Release(); }
		}

		internal static void PruneSelectionHistory(List<List<SelectionChange>> undo, IReadOnlySet<long> removed) {
			if (removed.Count == 0) return;
			foreach (var step in undo) step.RemoveAll(change => removed.Contains(change.Id));
			undo.RemoveAll(step => step.Count == 0);
		}

		void PrefetchIndexedEdges(IndexedResultsSession session) {
			var first = session.Window.Keys.First() - 1;
			var last = session.Window.Keys.Last() + 1;
			foreach (var page in session.Prefetch.Keys.Where(page => page != first && page != last).ToArray())
				session.Prefetch.Remove(page);
			foreach (var page in new[] { first, last }) {
				if (page >= 0 && page < session.PageCount && !session.Prefetch.ContainsKey(page))
					session.Prefetch.Add(page, ReadPrefetchedPageAsync(session, page, session.PageCancellation.Token));
			}
		}

		static async Task<DiskResultPage?> ReadPrefetchedPageAsync(IndexedResultsSession session, long page, CancellationToken token) {
			try { return await RunIndexedAsync(session, token, () => session.Index.ReadPage(page, token)); }
			catch (Exception ex) {
				if (!token.IsCancellationRequested)
					Logger.Instance.Info($"Indexed page {page} could not be read: {ex.Message}");
				return null;
			}
		}

		void IndexedWheel(object? sender, PointerWheelEventArgs e) {
			if (e.Delta.Y != 0 && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
				ConsiderIndexedPrefetch(e.Delta.Y < 0);
		}

		void IndexedScrollbarChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
			if (e.Property == ScrollBar.ValueProperty && e.OldValue is double before && e.NewValue is double after && after != before)
				ConsiderIndexedPrefetch(after > before);
		}

		void ConsiderIndexedPrefetch(bool forward) {
			if (indexedResults is not { } session || publishingIndexedWindow || IsBusy ||
				session.LoadingQuery || session.ShiftingWindow || session.RestoringScroll ||
				session.Window.Count == 0 || session.ScrollBar is not { } bar) return;
			double distance = forward ? bar.Maximum - bar.Value : bar.Value - bar.Minimum;
			if (distance > GetDataGrid.Bounds.Height) return;
			long first = session.Window.Keys.First(), last = session.Window.Keys.Last();
			if (forward && last + 1 < session.PageCount)
				_ = ShiftIndexedWindowAsync(session, last + 1, forward: true);
			else if (!forward && first > 0)
				_ = ShiftIndexedWindowAsync(session, first - 1, forward: false);
		}

		async Task ShiftIndexedWindowAsync(IndexedResultsSession session, long page, bool forward) {
			session.ShiftingWindow = true;
			var timer = Stopwatch.StartNew();
			var token = session.PageCancellation.Token;
			try {
				var loaded = await (session.Prefetch.TryGetValue(page, out var next)
					? next : ReadPrefetchedPageAsync(session, page, token));
				if (loaded == null || token.IsCancellationRequested || !ReferenceEquals(session, indexedResults)) return;
				session.Window.Add(page, loaded);
				if (session.Window.Count > 3)
					session.Window.Remove(forward ? session.Window.Keys.First() : session.Window.Keys.Last());
				await PublishIndexedWindowAsync(session, keepAnchor: true, token);
				Logger.Instance.Info($"Indexed result window: pages={session.Window.Keys.First() + 1:N0}–" +
					$"{session.Window.Keys.Last() + 1:N0}, rows={Duplicates.Count:N0}, elapsed={timer.ElapsedMilliseconds:N0} ms.");
				PrefetchIndexedEdges(session);
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { }
			catch (Exception ex) { Logger.Instance.Info($"Indexed viewport could not be updated: {ex.Message}"); }
			finally { if (!token.IsCancellationRequested) session.ShiftingWindow = false; }
		}

		async Task<bool> ShowIndexedNavigationPageAsync(IndexedResultsSession session, long page) {
			if (session.ShiftingWindow) return false;
			session.ShiftingWindow = true;
			var token = session.PageCancellation.Token;
			try {
				var loaded = await (session.Prefetch.TryGetValue(page, out var next)
					? next : ReadPrefetchedPageAsync(session, page, token));
				if (loaded == null || token.IsCancellationRequested || !ReferenceEquals(session, indexedResults)) return false;
				session.Window.Clear();
				session.Window.Add(page, loaded);
				await PublishIndexedWindowAsync(session, keepAnchor: false, token);
				PrefetchIndexedEdges(session);
				return true;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
			finally { if (!token.IsCancellationRequested) session.ShiftingWindow = false; }
		}

		async Task PublishIndexedWindowAsync(IndexedResultsSession session, bool keepAnchor, CancellationToken token) {
			var rows = session.Window.Values.SelectMany(page => page.Rows).ToList();
			var prepared = await PrepareIndexedWindowAsync(session, rows, token);
			token.ThrowIfCancellationRequested();
			if (ReferenceEquals(session, indexedResults)) PublishPreparedIndexedWindow(session, prepared, keepAnchor, token);
		}

		Task<PreparedDuplicatesView> PrepareIndexedWindowAsync(IndexedResultsSession session, List<DuplicateItemVM> rows,
			CancellationToken token) {
			var liveRows = new HashSet<DuplicateItemVM>(Duplicates, ReferenceEqualityComparer.Instance);
			var config = new ViewConfiguration(false, "", FileTypeFilter.All, 0, 100, false, "None", null);
			foreach (var row in rows) {
				if (!liveRows.Contains(row))
					ApplyIndexedEdits(row, session);
			}
			return Task.Run(() => BuildPreparedDuplicatesView(rows, config,
				duplicatesCollectionVersion, checkedStateVersion, liveRows, indexedVisibility: true), token);
		}

		void PublishPreparedIndexedWindow(IndexedResultsSession session, PreparedDuplicatesView prepared, bool keepAnchor,
			CancellationToken token) {
			var rows = prepared.Source;
			var grid = GetDataGrid;
			var anchor = keepAnchor ? CaptureIndexedAnchor(grid) : default;
			foreach (var header in grid.GetVisualDescendants().OfType<DataGridRowGroupHeader>()) {
				if (header.DataContext is not DataGridCollectionViewGroup group || IndexedGroupId(group) is not Guid id) continue;
				bool expanded = header.Classes.Contains(":expanded");
				if (expanded == !session.CollapseGroups) session.GroupExpansion.Remove(id);
				else session.GroupExpansion[id] = expanded;
			}
			var undo = selectionUndoStack.ToArray();
			publishingIndexedWindow = true;
			try {
				ReplaceDuplicatesCollection(prepared.Source, prepared.Members);
				InstallPreparedView(prepared);
				ApplyIndexedTotals(session);
				BindPreparedView(prepared, grid);
				session.Selected.IntersectWith(rows.Where(row => row.IndexedResultVisible).Select(row => row.IndexedResultId));
				foreach (var group in view?.Groups?.OfType<DataGridCollectionViewGroup>() ?? []) {
					Guid? id = IndexedGroupId(group);
					bool expand = id.HasValue && session.GroupExpansion.TryGetValue(id.Value, out bool preference)
						? preference : !session.CollapseGroups;
					if (!expand)
						grid.CollapseRowGroup(group, true);
				}
				foreach (var row in rows.Where(row => row.IndexedResultVisible && session.Selected.Contains(row.IndexedResultId)))
					grid.SelectedItems?.Add(row);
				selectionUndoStack.Clear();
				selectionUndoStack.AddRange(undo);
			}
			finally { publishingIndexedWindow = false; }
			session.RestoringScroll = true;
			Dispatcher.UIThread.Post(() => {
				if (!ReferenceEquals(session, indexedResults) || token.IsCancellationRequested) return;
				var bar = grid.GetVisualDescendants().OfType<ScrollBar>().FirstOrDefault(b => b.Orientation == Orientation.Vertical);
				if (!ReferenceEquals(bar, session.ScrollBar)) {
					if (session.ScrollBar != null) session.ScrollBar.PropertyChanged -= IndexedScrollbarChanged;
					session.ScrollBar = bar;
					if (bar != null) bar.PropertyChanged += IndexedScrollbarChanged;
				}
				if (anchor.Item != null && prepared.Members.Contains(anchor.Item))
					grid.ScrollIntoView(anchor.Item, null);
				else if (anchor.GroupId is Guid id && view?.Groups?.OfType<DataGridCollectionViewGroup>()
					.FirstOrDefault(group => IndexedGroupId(group) == id) is { } group)
					grid.ScrollIntoView(group, null);
				Dispatcher.UIThread.Post(() => {
					if (!ReferenceEquals(session, indexedResults) || token.IsCancellationRequested) return;
					if (anchor.Item != null || anchor.GroupId != null) RestoreIndexedAnchor(grid, anchor);
					session.RestoringScroll = false;
				}, DispatcherPriority.Loaded);
			}, DispatcherPriority.Loaded);
		}

		static Guid? IndexedGroupId(DataGridCollectionViewGroup group) =>
			group.Items.OfType<DuplicateItemVM>().FirstOrDefault()?.ItemInfo.GroupId;

		static (DuplicateItemVM? Item, Guid? GroupId, double Y) CaptureIndexedAnchor(DataGrid grid) {
			return grid.GetVisualDescendants().OfType<Control>()
				.Where(row => row is DataGridRow or DataGridRowGroupHeader && row.Bounds.Height > 0)
				.Select(row => (Row: row, Y: row.TranslatePoint(default, grid)?.Y ?? double.MinValue))
				.Where(pair => pair.Y + pair.Row.Bounds.Height > 25 && pair.Y < grid.Bounds.Height)
				.OrderBy(pair => pair.Y)
				.Select(pair => (pair.Row.DataContext as DuplicateItemVM,
					pair.Row.DataContext is DataGridCollectionViewGroup group ? IndexedGroupId(group) : null, pair.Y))
				.FirstOrDefault();
		}

		static void RestoreIndexedAnchor(DataGrid grid, (DuplicateItemVM? Item, Guid? GroupId, double Y) anchor) {
			var row = grid.GetVisualDescendants().OfType<Control>().FirstOrDefault(r =>
				r is DataGridRow && anchor.Item != null && ReferenceEquals(r.DataContext, anchor.Item) ||
				r is DataGridRowGroupHeader && anchor.GroupId is Guid id &&
				r.DataContext is DataGridCollectionViewGroup group && IndexedGroupId(group) == id);
			var bar = grid.GetVisualDescendants().OfType<ScrollBar>().FirstOrDefault(b => b.Orientation == Orientation.Vertical);
			if (bar != null && row?.TranslatePoint(default, grid)?.Y is double y && Math.Abs(y - anchor.Y) > 1)
				bar.SetCurrentValue(ScrollBar.ValueProperty, Math.Clamp(bar.Value + y - anchor.Y, bar.Minimum, bar.Maximum));
		}

		void IndexedSelectionChanged(object? sender, SelectionChangedEventArgs e) {
			if (indexedResults is not { } session || publishingIndexedWindow) return;
			foreach (var item in e.RemovedItems.OfType<DuplicateItemVM>())
				session.Selected.Remove(item.IndexedResultId);
			foreach (var item in e.AddedItems.OfType<DuplicateItemVM>())
				if (item.IndexedResultId > 0) session.Selected.Add(item.IndexedResultId);
		}

		void ApplyIndexedTotals(IndexedResultsSession session) {
			var totals = session.Index.Totals;
			TotalDuplicates = checked((int)totals.Rows);
			TotalDuplicateGroups = checked((int)totals.Groups);
			TotalDuplicatesSize = totals.TotalBytes.BytesToString();
			PotentialSavings = totals.SavingsBytes.BytesToString();
			int selected = checked((int)totals.CheckedRows);
			long selectedBytes = totals.CheckedBytes;
			foreach (var edit in session.CheckedEdits) {
				int delta = edit.Value ? 1 : -1;
				selected += delta;
				if (session.EditedRows.TryGetValue(edit.Key, out var row))
					selectedBytes += delta * row.Bytes;
			}
			DuplicatesCheckedCounter = selected;
			DuplicatesCheckedSizeInternal = selectedBytes;
		}

		void RememberIndexedRowEdit(DuplicateItemVM row, string? property) {
			if (indexedResults is not { } session || publishingIndexedWindow || row.IndexedResultId <= 0) return;
			bool checkedChanged = property == nameof(DuplicateItemVM.Checked);
			if (!checkedChanged && !(property == nameof(DuplicateItemVM.AiUpscaleDisplay) &&
				(row.ItemInfo.AiUpscaleDetectionCompleted || row.ItemInfo.AiUpscalePreferredOriginal))) return;
			long id = row.IndexedResultId;
			session.EditedRows.TryGetValue(id, out var edit);
			edit = edit with { Bytes = CheckedSizeOf(row) };
			if (!checkedChanged) {
				var info = row.ItemInfo;
				session.EditedRows[id] = edit with { Ai = new DiskResultAiEdit(info.AiUpscaleProbability,
					info.AiUpscaleSourcePath, info.AiUpscaleReason, info.AiUpscaleDetectionCompleted, info.AiUpscalePreferredOriginal) };
				return;
			}
			if (row.Checked == row.IndexedOriginalChecked)
				session.CheckedEdits.Remove(id);
			else
				session.CheckedEdits[id] = row.Checked;
			if (row.Checked != row.IndexedOriginalChecked || edit.Thumbnail != null || edit.Ai != null)
				session.EditedRows[id] = edit;
			else
				session.EditedRows.Remove(id);
			if ((IsFilterEnabled && FilterGroupsWithCheckedItems) || CaptureIndexedQuery().Sort == DiskResultSort.CheckedGroups)
				RefreshIndexedQuery();
		}

		void RememberIndexedThumbnail(IndexedResultsSession session, DuplicateItemVM row) {
			if (row.IndexedResultId <= 0 || IsThumbnailMissing(row)) return;
			session.EditedRows.TryGetValue(row.IndexedResultId, out var edit);
			edit = edit with {
				Bytes = CheckedSizeOf(row), Thumbnail = new DiskResultThumbnailEdit(row.ThumbnailKey, row.ItemInfo.ThumbnailWidth)
			};
			session.EditedRows[row.IndexedResultId] = edit;
			var current = Duplicates.FirstOrDefault(item => item.IndexedResultId == row.IndexedResultId);
			if (current != null && !ReferenceEquals(current, row)) {
				edit.Apply(current);
				current.RefreshThumbnail();
			}
		}

		static async Task<T> RunIndexedBulkAsync<T>(IndexedResultsSession session, Func<T> action, bool writingArchive = false) {
			await session.Remote.WaitAsync(session.Lifetime.Token);
			try { return await RunIndexedAsync(session, CancellationToken.None, action, writingArchive); }
			finally { session.Remote.Release(); }
		}

		async Task EndIndexedResultsAsync() {
			if (indexedResults is not { } session) return;
			indexedResults = null;
			GetDataGrid.RemoveHandler(InputElement.PointerWheelChangedEvent, IndexedWheel);
			if (session.ScrollBar != null) session.ScrollBar.PropertyChanged -= IndexedScrollbarChanged;
			GetDataGrid.SelectionChanged -= IndexedSelectionChanged;
			session.Lifetime.Cancel();
			session.PageCancellation.Cancel();
			await session.Remote.WaitAsync();
			await session.Worker.WaitAsync();
			try { await Task.Run(session.Index.Dispose); }
			finally {
				session.PageCancellation.Dispose();
				session.Lifetime.Dispose();
				session.Worker.Release();
				session.Remote.Release();
			}
		}

		async Task<bool> SaveIndexedResultsOnExitAsync(IndexedResultsSession session) {
			if ((session.StructureChanged || session.EditedRows.Count != 0 || session.Index.HasPrunedRows) && SettingsFile.Instance.AskToSaveResultsOnExit) {
				var result = await MessageBoxService.Show(App.Lang["Message.SaveResultsPrompt"],
					MessageBoxButtons.Yes | MessageBoxButtons.No | MessageBoxButtons.Cancel);
				if (result == null || result == MessageBoxButtons.Cancel) return false;
				if (result == MessageBoxButtons.Yes) {
					int selectionVersion = checkedStateVersion;
					if (!await ExportIndexedResultsAsync(session, BackupScanResultsFile, includeThumbnails: true, pretty: false) ||
						selectionVersion != checkedStateVersion) return false;
				}
			}
			else if ((session.StructureChanged || session.Index.HasPrunedRows) && SettingsFile.Instance.BackupAfterListChanged &&
				!await ExportIndexedResultsAsync(session, BackupScanResultsFile, includeThumbnails: true, pretty: false)) {
				return false;
			}
			await EndIndexedResultsAsync();
			return true;
		}

		async Task<bool> ExportIndexedResultsAsync(IndexedResultsSession session, string path, bool includeThumbnails, bool pretty) {
			await scanResultsExportGate.WaitAsync();
			string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			var provider = ThumbCacheHelpers.Provider;
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Busy.SavingScanResults"];
			bool refresh = session.PendingQuery is { IsCancellationRequested: false };
			session.PendingQuery?.Cancel();
			session.PathScan?.Cancel();
			try {
				await CancelAutomaticAiUpscaleDetection();
				var rowEdits = new Dictionary<long, DiskResultRowEdit>(session.EditedRows);
				var checkedEdits = new Dictionary<long, bool>(session.CheckedEdits);
				var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
				bool savingReview = string.Equals(Path.GetFullPath(path), Path.GetFullPath(session.PackagePath), comparison);
				if (savingReview && !includeThumbnails)
					throw new IOException("Choose a separate file for the JSON export to keep the current result archive.");
				if (session.RefreshRequired) throw new IOException("Refresh the edited view before saving.");
				long boundary = provider?.CaptureDeltaBoundary() ?? 0;
				bool savedPruning = false;
				bool rebased = await RunIndexedBulkAsync(session, () => {
					savedPruning = session.Index.HasPrunedRows;
					using var map = savingReview && session.Index.UsesPackageReferences
						? DiskResultSaveMap.CreateTemporary(Path.GetDirectoryName(Path.GetFullPath(staged))!) : null;
					using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024)) {
						if (includeThumbnails) {
							using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
							using (var rows = new BufferedStream(zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open(), 128 * 1024))
								WriteIndexedRows(rows, session.Index, rowEdits, checkedEdits, pretty, map);
							if (provider != null) {
								provider.FlushIndex();
								using (var pack = zip.CreateEntry("thumbs.pack", CompressionLevel.NoCompression).Open())
									provider.CopyTo(pack);
								using var destination = zip.CreateEntry("thumbs.idx", CompressionLevel.Fastest).Open();
								using var source = File.OpenRead(Path.Combine(provider.Folder, "thumbs.idx"));
								source.CopyTo(destination);
							}
							using var original = ZipFile.OpenRead(session.PackagePath);
							foreach (var attachment in original.Entries) {
								if (attachment.FullName is "scan.json" or "thumbs.idx" or "thumbs.pack") continue;
								using var from = attachment.Open();
								using var to = zip.CreateEntry(attachment.FullName, CompressionLevel.Fastest).Open();
								from.CopyTo(to);
							}
						}
						else WriteIndexedRows(stream, session.Index, rowEdits, checkedEdits, pretty);
						stream.Flush(flushToDisk: true);
					}
					map?.Complete();
					if (savingReview) {
						bool cacheUpdated = false;
						session.Revision = session.Revision.CommitReview(staged, path, () => {
							try {
								session.Index.RebaseSavedPackage(path, rowEdits, checkedEdits, map);
								cacheUpdated = true;
							}
							catch (Exception ex) { Logger.Instance.Info($"Saved package cache will be rebuilt: {ex.Message}"); }
						});
						return cacheUpdated;
					}
					else ResultPackageRevision.ReplaceExport(staged, path);
					return false;
				}, writingArchive: true);
				if (rebased) {
					provider?.MarkDeltaBoundary(boundary);
					if (session.Source.IndexPath != session.PrivateIndex) session.PrivateIndex = null;
					session.StructureChanged = false;
					session.StructuralGroups.Clear();
					if (savedPruning) {
						if (session.PathsComplete) session.MissingPaths.Clear();
						session.RemovedRows.Clear();
					}
					foreach (var page in session.Window.Values)
						foreach (var row in page.Rows)
							if (checkedEdits.TryGetValue(row.IndexedResultId, out bool value))
								row.IndexedOriginalChecked = value;
					if (checkedEdits.Count != 0)
						foreach (var step in selectionUndoStack) step.Rebase(checkedEdits);
					foreach (var (id, value) in checkedEdits) {
						// A disappeared edit means the user returned to the pre-save value.
						bool desired = session.CheckedEdits.TryGetValue(id, out bool current) ? current : !value;
						if (desired == value)
							session.CheckedEdits.Remove(id);
						else {
							session.CheckedEdits[id] = desired;
							session.EditedRows.TryAdd(id, new DiskResultRowEdit(rowEdits[id].Bytes));
						}
					}
					foreach (var (id, edit) in rowEdits)
						if (!session.CheckedEdits.ContainsKey(id) && session.EditedRows.TryGetValue(id, out var current) && current == edit)
							session.EditedRows.Remove(id);
					refresh = true;
				}
				return true;
			}
			catch (Exception ex) {
				Logger.Instance.Info($"Could not export indexed results: {ex}");
				await MessageBoxService.Show(string.Format(App.Lang["Message.ExportScanResultsFailed"], ex.Message));
				return false;
			}
			finally {
				try { File.Delete(staged); } catch (IOException) { }
				IsBusy = false;
				scanResultsExportGate.Release();
				if (refresh && ReferenceEquals(indexedResults, session)) RefreshIndexedQuery();
				else StartIndexedPathsIfIdle(session);
			}
		}

		internal static void WriteIndexedRows(Stream stream, DiskResultIndex index,
			IReadOnlyDictionary<long, DiskResultRowEdit> edits, IReadOnlyDictionary<long, bool> checkedEdits, bool pretty,
			DiskResultSaveMap? map = null) {
			if (map != null) {
				var header = Encoding.UTF8.GetBytes($"{{\"version\":{ScanResultsEnvelope.CurrentVersion},\"items\":[");
				stream.Write(header);
				long offset = header.Length;
				var buffer = new System.Buffers.ArrayBufferWriter<byte>();
				using var rowWriter = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = pretty });
				bool first = true;
				foreach (var (id, item) in index.ReadAll(CancellationToken.None)) {
					if (!first) { stream.WriteByte((byte)','); offset++; }
					if (pretty) { stream.WriteByte((byte)'\n'); offset++; }
					first = false;
					item.IndexedResultId = id;
					ApplyIndexedEdits(item, edits, checkedEdits);
					buffer.Clear();
					rowWriter.Reset(buffer);
					JsonSerializer.Serialize(rowWriter, item, GuiJsonFieldsContext.Default.DuplicateItemVM);
					rowWriter.Flush();
					map.Append(id, offset, buffer.WrittenCount, System.IO.Hashing.Crc32.HashToUInt32(buffer.WrittenSpan));
					stream.Write(buffer.WrittenSpan);
					offset = checked(offset + buffer.WrittenCount);
				}
				stream.Write("]}"u8);
				return;
			}
			using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = pretty });
			writer.WriteStartObject();
			writer.WriteNumber("version", ScanResultsEnvelope.CurrentVersion);
			writer.WriteStartArray("items");
			foreach (var (id, item) in index.ReadAll(CancellationToken.None)) {
				item.IndexedResultId = id;
				ApplyIndexedEdits(item, edits, checkedEdits);
				JsonSerializer.Serialize(writer, item, GuiJsonFieldsContext.Default.DuplicateItemVM);
				if (writer.BytesPending >= 1024 * 1024) writer.Flush();
			}
			writer.WriteEndArray();
			writer.WriteEndObject();
			writer.Flush();
		}

		static void ApplyIndexedEdits(DuplicateItemVM row, IndexedResultsSession session) {
			ApplyIndexedEdits(row, session.EditedRows, session.CheckedEdits);
		}

		static void ApplyIndexedEdits(DuplicateItemVM row, IReadOnlyDictionary<long, DiskResultRowEdit> edits,
			IReadOnlyDictionary<long, bool> checkedEdits) {
			if (edits.TryGetValue(row.IndexedResultId, out var edited)) {
				edited.Apply(row);
			}
			if (checkedEdits.TryGetValue(row.IndexedResultId, out bool value))
				row.Checked = value;
		}
	}
}
