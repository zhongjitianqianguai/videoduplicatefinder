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

global using System;
global using System.Collections.Concurrent;
global using System.Collections.Generic;
global using System.IO;
global using System.Threading;
global using System.Threading.Tasks;
global using Size = System.Drawing.Size;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core {
	public sealed partial class ScanEngine {
		// Publish a new cache with each change. Workers never enumerate the UI collection
		// or mutate the startup blacklist while a scan is in flight.
		internal sealed class LiveExclusions(string[] rules) {
			readonly ConcurrentDictionary<string, bool> folders = new(PathComparer.ForCurrentPlatform);
			public bool Matches(string folder) => folders.GetOrAdd(folder, static (path, patterns) =>
				patterns.Any(pattern => IsBlackListed(path, pattern)), rules);
			public bool MatchesFile(string path) => Matches(Path.GetDirectoryName(path) ?? string.Empty);
		}

		internal volatile LiveExclusions? LiveBlacklist;
		bool NewlyExcluded(string folder) => LiveBlacklist?.Matches(folder) == true;

		internal void PruneExcludedResults(bool highlight = true) {
			var exclusions = LiveBlacklist;
			if (exclusions == null || Duplicates.RemoveWhere(item => exclusions.MatchesFile(item.Path)) == 0)
				return;
			var singletons = Duplicates.GroupBy(item => item.GroupId)
				.Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();
			Duplicates.RemoveWhere(item => singletons.Contains(item.GroupId));
			if (highlight) HighlightBestMatches();
		}

		public HashSet<DuplicateItem> Duplicates { get; set; } = new HashSet<DuplicateItem>();
		public Settings Settings { get; set; } = new Settings();
		/// <summary>Unordered media pairs explicitly excluded from duplicate matching.</summary>
		public HashSet<PathPair> PairBlacklist { get; set; } = new();
		public event EventHandler<ScanProgressChangedEventArgs>? Progress;
		public event EventHandler? BuildingHashesDone;
		public event EventHandler? ScanDone;
		public event EventHandler? ScanAborted;
		public event EventHandler? ThumbnailsRetrieved;
		public event Action<int, int>? ThumbnailProgress;
		public event EventHandler? FilesEnumerated;
		public event EventHandler? DatabaseCleaned;
		/// <summary>The error which stopped the most recent scan, or null for a user-requested abort.</summary>
		public Exception? LastScanError { get; private set; }

		/// <summary>Encoded placeholder image (PNG/JPEG bytes) shown when thumbnail extraction fails.</summary>
		public byte[]? NoThumbnailImage;

		PauseTokenSource pauseTokenSource = new();
		CancellationTokenSource cancelationTokenSource = new();
		readonly List<float> positionList = new();

		bool isScanning;
		bool incrementalScanActive;
		readonly HashSet<string> lastIncrementalPaths = new(
			CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		readonly HashSet<string> lastRemovedPaths = new(
			CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		readonly HashSet<string> deferredRemovedPaths = new(PathComparer.ForCurrentPlatform);
		readonly List<FileEntry> restoredEntries = new();
		readonly List<string> deferredChangedPaths = new();
		readonly HashSet<string> unchangedInvalidMedia = new(PathComparer.ForCurrentPlatform);
		bool hasProbeRetry;
		internal readonly record struct FileIdentity(long FileSize, DateTime FileCreationTimeUtc, DateTime DateModified);

		internal static FileIdentity GetFileIdentity(FileEntry entry) => new(
			entry.FileSize,
			entry.FileCreationTimeUtc ?? entry.DateCreated,
			entry.DateModified);

		internal static bool HasSameFileIdentity(FileIdentity identity, FileEntry enumeratedEntry) =>
			enumeratedEntry.FileCreationTimeUtc.HasValue &&
			identity.FileSize == enumeratedEntry.FileSize &&
			identity.FileCreationTimeUtc == enumeratedEntry.FileCreationTimeUtc.Value &&
			identity.DateModified == enumeratedEntry.DateModified;

		internal static bool TryPreserveExistingFileEntry(FileEntry existingEntry, FileEntry enumeratedEntry) {
			if (!enumeratedEntry.FileCreationTimeUtc.HasValue)
				return false;
			return TryPreserveExistingFileEntry(existingEntry, GetFileIdentity(enumeratedEntry));
		}

		static bool TryPreserveExistingFileEntry(FileEntry existingEntry, FileIdentity current) {
			if (GetFileIdentity(existingEntry) != current) return false;

			// Legacy rows have no independent filesystem stamp. Promote them only after
			// size, modification time, and the legacy creation-date fallback all match.
			// A mismatched legacy EXIF date remains ambiguous and is rehashed once.
			if (!existingEntry.FileCreationTimeUtc.HasValue) {
				existingEntry.FileCreationTimeUtc = current.FileCreationTimeUtc;
				DatabaseUtils.MarkDirty();
			}
			return true;
		}

		/// <summary>
		/// Paths which were added to the database or whose file identity changed during
		/// the most recent incremental scan. The set is retained after completion so
		/// consumers can merge the scan results into their curated result list.
		/// </summary>
		public IReadOnlySet<string> LastIncrementalPaths => lastIncrementalPaths;

		/// <summary>
		/// Paths that were present in the database but were missing from a successfully
		/// enumerated include root during the most recent incremental scan. Only paths
		/// which no longer exist on disk are reported, so ignored files are not mistaken
		/// for deletions. The set remains available while <see cref="ScanDone"/> handlers
		/// merge the scan result.
		/// </summary>
		public IReadOnlySet<string> LastRemovedPaths => lastRemovedPaths;
		/// <summary>Whether a prior incremental scan still needs to be resumed and committed.</summary>
		public bool HasPendingIncrementalScan =>
			IncrementalScanStateStore.Exists(Settings.CustomDatabaseFolder);
		internal bool HasIncrementalVideoWork => incrementalScanActive && (hasProbeRetry || lastIncrementalPaths.Any(path =>
			FileUtils.IsVideoExtension(Path.GetExtension(path)) &&
			DatabaseUtils.Database.TryGetValue(new FileEntry { Path = path }, out var entry) &&
			!InvalidEntry(entry, out _, out _)));
		int scanProgressMaxValue;
		readonly Stopwatch SearchTimer = new();
		public Stopwatch ElapsedTimer = new();
		int processedFiles;
		DateTime startTime = DateTime.Now;
		DateTime lastProgressUpdate = DateTime.MinValue;
		static readonly TimeSpan progressUpdateIntervall = TimeSpan.FromMilliseconds(300);
		const int maxExcludedLogsPerReason = 5;
		readonly ConcurrentDictionary<string, int> excludedReasonCounts = new();
		readonly ConcurrentDictionary<string, int> excludedReasonLoggedCounts = new();
		// Files whose stored pHash for the comparison position is null. Dedupes the
		// per-pair log spam from #754: one bad file otherwise produces a line per
		// candidate it's compared against (thousands of lines from a handful of files).
		readonly ConcurrentDictionary<string, byte> missingPHashFiles = new(
			CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		long lastCheckpointTime = Stopwatch.GetTimestamp();
		readonly object checkpointLock = new();
		HashSet<string>? enumeratedForGather;

		string T(string key, params object[] args) =>
			LanguageService.Instance.Get(Settings.LanguageCode, key, args);

		void InitProgress(int count) {
			startTime = DateTime.UtcNow;
			scanProgressMaxValue = count;
			processedFiles = 0;
			lastProgressUpdate = DateTime.MinValue;
			Volatile.Write(ref lastCheckpointTime, Stopwatch.GetTimestamp());
		}
		void ResetExcludedLogging() {
			excludedReasonCounts.Clear();
			excludedReasonLoggedCounts.Clear();
		}
		void LogExcludedFile(FileEntry entry, string reason) {
			if (!Settings.LogExcludedFiles)
				return;
			var totalCount = excludedReasonCounts.AddOrUpdate(reason, 1, (_, count) => count + 1);
			var loggedCount = excludedReasonLoggedCounts.GetOrAdd(reason, 0);
			if (loggedCount >= maxExcludedLogsPerReason)
				return;
			loggedCount = excludedReasonLoggedCounts.AddOrUpdate(reason, 1, (_, count) => count + 1);
			if (loggedCount <= maxExcludedLogsPerReason)
				Logger.Instance.Info(T("Log.ExcludedFile", entry.Path, reason, totalCount));
		}
		void LogExcludedSummary() {
			if (!Settings.LogExcludedFiles || excludedReasonCounts.IsEmpty)
				return;
			Logger.Instance.Info(T("Log.ExcludedFilesSummary"));
			foreach (var reason in excludedReasonCounts.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) {
				var loggedCount = excludedReasonLoggedCounts.TryGetValue(reason.Key, out var value) ? value : 0;
				var suppressedCount = Math.Max(0, reason.Value - loggedCount);
				var suppressionText = suppressedCount > 0 ? T("Log.ExcludedFilesSuppressed", suppressedCount) : string.Empty;
				Logger.Instance.Info(T("Log.ExcludedFilesSummaryItem", reason.Key, reason.Value, suppressionText));
			}
		}
		void ReportPhase(string key) {
			Progress?.Invoke(this, new ScanProgressChangedEventArgs {
				CurrentFile = string.Empty, CurrentStage = T(key), MaxPosition = 1, Elapsed = ElapsedTimer.Elapsed
			});
		}

		readonly object progressLock = new();

		void IncrementProgress(string path, string stage = "", bool checkpoint = true) {
			PublishProgress(path, stage, advance: true);
			if (checkpoint) TryDatabaseCheckpoint();
		}

		void ReportStage(string path, string stage, int stageCurrent = 0, int stageMax = 0) =>
			PublishProgress(path, stage, advance: false, stageCurrent, stageMax);

		bool PublishProgress(string path, string stage, bool advance, int stageCurrent = 0, int stageMax = 0) {
			lock (progressLock) {
				if (advance) processedFiles++;
				var now = DateTime.UtcNow;
				if ((!advance || processedFiles != scanProgressMaxValue) &&
					lastProgressUpdate + progressUpdateIntervall > now) return false;
				lastProgressUpdate = now;
				if (path.Length != 0 && LiveBlacklist?.MatchesFile(path) == true) {
					path = string.Empty;
					stage = T("Scan.Stage.Skipped");
					stageCurrent = stageMax = 0;
				}
				var remaining = processedFiles <= 0 || processedFiles >= scanProgressMaxValue
					? TimeSpan.Zero
					: TimeSpan.FromTicks((now - startTime).Ticks / processedFiles * (scanProgressMaxValue - processedFiles));
				Progress?.Invoke(this, new ScanProgressChangedEventArgs {
					CurrentPosition = processedFiles, CurrentFile = path, Elapsed = ElapsedTimer.Elapsed,
					Remaining = remaining, MaxPosition = scanProgressMaxValue, CurrentStage = stage,
					StageCurrent = stageCurrent, StageMax = stageMax
				});
				return true;
			}
		}

		void TryDatabaseCheckpoint() {
			if (Settings.DatabaseCheckpointIntervalMinutes <= 0) return;
			var interval = TimeSpan.FromMinutes(Settings.DatabaseCheckpointIntervalMinutes);
			if (Stopwatch.GetElapsedTime(Volatile.Read(ref lastCheckpointTime)) < interval) return;
			lock (checkpointLock) {
				if (Stopwatch.GetElapsedTime(lastCheckpointTime) < interval) return;
				bool saved = DatabaseUtils.SaveScanChanges();
				Volatile.Write(ref lastCheckpointTime, Stopwatch.GetTimestamp());
				if (saved) Logger.Instance.TryInfo(T("Log.DatabaseCheckpoint", DatabaseUtils.Database.Count));
			}
		}

		public static bool FFmpegExists => !string.IsNullOrEmpty(FfmpegEngine.FFmpegPath);
		public static bool FFprobeExists => !string.IsNullOrEmpty(FFProbeEngine.FFprobePath);
		public static bool NativeFFmpegExists => FFTools.FFmpegNative.FFmpegHelper.DoFFmpegLibraryFilesExist;

		/// <param name="searchAndCompare">
		/// When true (GUI/Web default) the search chains straight into <see cref="StartCompare"/>.
		/// Callers that drive the two phases separately — the CLI runs hashing and comparison as
		/// distinct awaitable steps — must pass false, otherwise compare runs twice and the two
		/// concurrent <see cref="DatabaseUtils.SaveDatabase"/> calls race over the temp database
		/// file (#803).
		/// </param>
		public async void StartSearch(bool searchAndCompare = true) {
			try {
				PrepareSearch();
				// A full scan explicitly supersedes any interrupted incremental job.
				try {
					IncrementalScanStateStore.Delete(Settings.CustomDatabaseFolder);
				}
				catch (Exception ex) {
					Logger.Instance.Info($"Failed to discard pending incremental scan state: {ex.Message}");
				}
				SearchTimer.Start();
				ElapsedTimer.Start();
				Logger.Instance.InsertSeparator('-');
				ReportPhase("Log.BuildingFileList");
				Logger.Instance.Info(T("Log.BuildingFileList"));
				await BuildFileList(cancelationTokenSource.Token);
				Logger.Instance.Info(T("Log.FinishedBuildingFileList", SearchTimer.StopGetElapsedAndRestart()));
				FilesEnumerated?.Invoke(this, new EventArgs());
				Logger.Instance.Info(T("Log.GatheringMediaInfo"));
				if (!cancelationTokenSource.IsCancellationRequested)
					await GatherInfos();
				Logger.Instance.Info(T("Log.FinishedGatheringHashes", SearchTimer.StopGetElapsedAndRestart()));
				// Save before signaling completion: consumers (e.g. the CLI) may treat the
				// event as "done" and exit the process, which previously killed this thread
				// mid-write and left a torn ScannedFiles_new.db behind.
				ReportPhase("Scan.Stage.Saving");
				await Task.Run(DatabaseUtils.SaveScanChanges);
				if (!searchAndCompare) isScanning = false;
				BuildingHashesDone?.Invoke(this, new EventArgs());
				if (cancelationTokenSource.IsCancellationRequested)
					AbortScan();
				else if (searchAndCompare)
					await StartCompareAsync(continueScan: true);
			}
			catch (OperationCanceledException) {
				AbortScan();
			}
			catch (Exception ex) {
				FailScan(ex);
			}
		}

		/// <summary>
		/// Enumerates and hashes new or changed files, then compares only pairs where at
		/// least one endpoint is new or changed. Existing consumers can merge the fresh
		/// pairs into a curated result list without rebuilding or discarding that list.
		/// </summary>
		public async void StartIncrementalSearch(bool searchAndCompare = true) {
			try {
				PrepareSearch();
				incrementalScanActive = true;
				IncrementalScanState pendingState = IncrementalScanStateStore.Load(
					Settings.CustomDatabaseFolder, message => Logger.Instance.Info(message));
				lastIncrementalPaths.UnionWith(pendingState.ChangedPaths);
				lastRemovedPaths.UnionWith(pendingState.RemovedPaths);
				if (pendingState.HasPendingWork)
					Logger.Instance.Info(
						$"Resuming interrupted incremental scan: {lastIncrementalPaths.Count:N0} changed path(s), " +
						$"{lastRemovedPaths.Count:N0} removed path(s).");
				else
					// Persist the intent before walking any directory. If power is lost while
					// enumerating a large network library, the next click still knows that the
					// interrupted incremental job must be rebuilt and resumed.
					IncrementalScanStateStore.Save(
						Settings.CustomDatabaseFolder, [], [], needsEnumeration: true);
				SearchTimer.Start();
				ElapsedTimer.Start();
				Logger.Instance.InsertSeparator('-');
				ReportPhase("Log.BuildingFileList");
				Logger.Instance.Info(T("Log.BuildingFileList"));
				await BuildFileList(cancelationTokenSource.Token, incremental: true);
				foreach (string path in deferredRemovedPaths)
					if (lastIncrementalPaths.Remove(path))
						deferredChangedPaths.Add(path);
				IncrementalScanStateStore.Save(
					Settings.CustomDatabaseFolder, lastIncrementalPaths.Concat(deferredChangedPaths),
					lastRemovedPaths.Concat(deferredRemovedPaths),
					needsEnumeration: cancelationTokenSource.IsCancellationRequested);
				// The journal now owns the restored paths, even if this scan is interrupted.
				foreach (var restored in restoredEntries)
					restored.Flags.Set(EntryFlags.MissingAtLastScan, false);
				if (restoredEntries.Count > 0) DatabaseUtils.MarkDirty();
				restoredEntries.Clear();
				Logger.Instance.Info(T("Log.FinishedBuildingFileList", SearchTimer.StopGetElapsedAndRestart()));
				FilesEnumerated?.Invoke(this, new EventArgs());
				Logger.Instance.Info(T("Log.GatheringMediaInfo"));
				if (!cancelationTokenSource.IsCancellationRequested)
					await GatherInfos();
				enumeratedForGather = null;
				Logger.Instance.Info(T("Log.FinishedGatheringHashes", SearchTimer.StopGetElapsedAndRestart()));
				ReportPhase("Scan.Stage.Saving");
				await Task.Run(DatabaseUtils.SaveScanChanges);
				if (!searchAndCompare) isScanning = false;
				BuildingHashesDone?.Invoke(this, new EventArgs());
				if (cancelationTokenSource.IsCancellationRequested)
					AbortScan();
				else if (searchAndCompare)
					await StartCompareAsync(continueScan: true);
			}
			catch (OperationCanceledException) {
				AbortScan();
			}
			catch (Exception ex) {
				FailScan(ex);
			}
		}

		public async void StartCompare() => await StartCompareAsync(continueScan: false);

		async Task StartCompareAsync(bool continueScan) {
			bool wasIncremental = incrementalScanActive;
			try {
				PrepareCompare(continueScan);
				var cancellationToken = cancelationTokenSource.Token;
				var pause = pauseTokenSource;
				if (!pause.IsPaused) ElapsedTimer.Start();
				ReportPhase("Scan.Stage.Validating");
				Logger.Instance.Info("Checking cached file paths before comparison...");
				await Task.Run(() => ValidateComparisonFiles(pause, cancellationToken), cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				if (!pause.IsPaused) {
					SearchTimer.Start();
					ElapsedTimer.Start();
				}
				ReportPhase("Log.ScanForDuplicates");
				Logger.Instance.Info(T("Log.ScanForDuplicates"));
				if (!cancelationTokenSource.IsCancellationRequested)
					await Task.Run(ScanForDuplicates, cancelationTokenSource.Token);
				if (cancelationTokenSource.IsCancellationRequested) {
					AbortScan();
					return;
				}
				if (!cancelationTokenSource.IsCancellationRequested && Settings.EnablePartialClipDetection) {
					ReportPhase("Scan.Stage.Partial");
					await Task.Run(ScanForPartialDuplicates, cancelationTokenSource.Token);
				}
				if (cancelationTokenSource.IsCancellationRequested) {
					AbortScan();
					return;
				}
				ReportPhase("Log.HighlightingBestResults");
				if (pause.IsPaused) await Task.Run(() => pause.WaitWhilePaused(cancellationToken), cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				if (!wasIncremental || Settings.EnablePartialClipDetection)
					ApplyPairBlacklistToGroups();
				SearchTimer.Stop();
				ElapsedTimer.Stop();
				Logger.Instance.Info(T("Log.FinishedScanForDuplicates", SearchTimer.Elapsed));
				LogGroupStatistics();
				Logger.Instance.Info(T("Log.HighlightingBestResults"));
				HighlightBestMatches();
				// Save before signaling completion — see the matching comment in StartSearch.
				ReportPhase("Scan.Stage.Saving");
				await Task.Run(DatabaseUtils.SaveScanChanges);
				if (pause.IsPaused) await Task.Run(() => pause.WaitWhilePaused(cancellationToken), cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				isScanning = false;
				PruneExcludedResults();
				ScanDone?.Invoke(this, new EventArgs());
				Logger.Instance.Info(T("Log.ScanDone"));
			}
			catch (OperationCanceledException) {
				AbortScan();
			}
			catch (Exception ex) {
				FailScan(ex);
			}
			finally {
				if (wasIncremental)
					incrementalScanActive = false;
			}
		}

		void AbortScan() {
			enumeratedForGather = null;
			DatabaseUtils.InvalidateLoadedDatabaseState();
			SearchTimer.Stop();
			ElapsedTimer.Stop();
			LastScanError = null;
			isScanning = false;
			incrementalScanActive = false;
			ScanAborted?.Invoke(this, new EventArgs());
			Logger.Instance.TryInfo(T("Log.ScanAborted"));
		}

		void FailScan(Exception error) {
			enumeratedForGather = null;
			SearchTimer.Stop();
			ElapsedTimer.Stop();
			if (!cancelationTokenSource.IsCancellationRequested)
				cancelationTokenSource.Cancel();
			if (error is TimeoutException) {
				// Keep gathered work and the pending incremental marker so a transient
				// audio stall can resume without permanently excluding the source file.
				try { DatabaseUtils.SaveDatabase(); }
				catch (Exception persistenceError) {
					error = new AggregateException("The scan timed out and its checkpoint could not be saved.", error, persistenceError);
				}
			}
			DatabaseUtils.InvalidateLoadedDatabaseState();
			LastScanError = error;
			isScanning = false;
			incrementalScanActive = false;
			Logger.Instance.TryInfo($"Scan stopped because of an error: {error}");
			ScanAborted?.Invoke(this, new EventArgs());
		}

		/// <summary>
		/// Retires committed paths from the durable resume marker after the caller
		/// has persisted the completed incremental result list.
		/// </summary>
		public void CompleteIncrementalScan() {
			if (isScanning)
				throw new InvalidOperationException("Cannot complete incremental scan while scanning is active.");
			IncrementalScanStateStore.Save(Settings.CustomDatabaseFolder, deferredChangedPaths, deferredRemovedPaths);
			lastIncrementalPaths.Clear();
			lastRemovedPaths.Clear();
			Logger.Instance.Info(deferredRemovedPaths.Count == 0 && deferredChangedPaths.Count == 0
				? "Incremental scan result committed; resume state cleared."
				: $"Incremental scan result committed; {deferredChangedPaths.Count:N0} deferred change(s) and {deferredRemovedPaths.Count:N0} deferred removal(s) retained for a later scan.");
			deferredRemovedPaths.Clear();
			deferredChangedPaths.Clear();
		}

		void PrepareSearch() {
			enumeratedForGather = null;
			LastScanError = null;
			ResetExcludedLogging();
			//Using VDF.GUI we know fftools exist at this point but VDF.Core might be used in other projects as well
			if (!Settings.UseNativeFfmpegBinding && !FFmpegExists)
				throw new FFNotFoundException("Cannot find FFmpeg");
			if (!FFprobeExists)
				throw new FFNotFoundException("Cannot find FFprobe");
			if (Settings.UseNativeFfmpegBinding && !FFTools.FFmpegNative.FFmpegHelper.DoFFmpegLibraryFilesExist)
				throw new FFNotFoundException($"Cannot find FFmpeg libraries. {FFTools.FFmpegNative.FFmpegHelper.DescribeExpectedLibraries()}");

			CancelAllTasks();

			FfmpegEngine.HardwareAccelerationMode = Settings.HardwareAccelerationMode;
			FfmpegEngine.BeginHardwareAccelerationSession();
			FfmpegEngine.CustomFFArguments = Settings.CustomFFArguments;
			FfmpegEngine.UseNativeBinding = Settings.UseNativeFfmpegBinding;
			DatabaseUtils.CustomDatabaseFolder = Settings.CustomDatabaseFolder;
			DatabaseUtils.InvalidateDatabaseFolder();
			incrementalScanActive = false;
			unchangedInvalidMedia.Clear();
			hasProbeRetry = false;
			lastIncrementalPaths.Clear();
			lastRemovedPaths.Clear();
			deferredRemovedPaths.Clear();
			restoredEntries.Clear();
			deferredChangedPaths.Clear();
			Duplicates.Clear();
			positionList.Clear();
			ElapsedTimer.Reset();
			SearchTimer.Reset();

			BuildPositionList();
			NormalizeScanPaths();

			isScanning = true;
		}

		void BuildPositionList() {
			positionList.Clear();
			float positionCounter = 0f;
			for (int i = 0; i < Settings.ThumbnailCount; i++) {
				positionCounter += 1.0F / (Settings.ThumbnailCount + 1);
				positionList.Add(positionCounter);
			}
		}

		/// <summary>
		/// FileEntry.Folder is always an absolute path without a trailing separator, but the
		/// include/blacklist entries arrive as typed (CLI flags, Web text fields, JSON settings).
		/// A relative path or trailing slash made the StartsWith inclusion check silently skip
		/// every database entry — scans found 0 duplicates with no hint why (issue #790).
		/// </summary>
		internal void NormalizeScanPaths() {
			static HashSet<string> Normalize(HashSet<string> paths, bool preservePatterns = false) {
				var result = new HashSet<string>(PathComparer.ForCurrentPlatform);
				foreach (var path in paths) {
					if (preservePatterns && path.IndexOfAny(['*', '?']) >= 0) {
						result.Add(path);
						continue;
					}
					string normalized = path;
					try {
						normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
					}
					catch { /* keep the original string if it cannot be resolved */ }
					result.Add(normalized);
				}
				return result;
			}
			Settings.IncludeList = Normalize(Settings.IncludeList);
			Settings.BlackList = Normalize(Settings.BlackList, preservePatterns: true);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		double GetGrayBytesIndex(FileEntry entry, float position) =>
			entry.GetGrayBytesIndex(position, Settings.MaxSamplingDurationSeconds);

		void PrepareCompare(bool continueScan) {
			LastScanError = null;
			if (positionList.Count == 0) {
				// Fresh process running compare-only (CLI 'compare' on an existing database):
				// the list is built during PrepareSearch, which never ran here (issue #790).
				BuildPositionList();
			}
			else if (Settings.ThumbnailCount != positionList.Count) {
				throw new Exception("Number of thumbnails can't be changed between quick rescans! Rescan has been aborted.");
			}
			NormalizeScanPaths();
			if (!continueScan) CancelAllTasks();

			Duplicates.Clear();
			SearchTimer.Reset();
			if (!ElapsedTimer.IsRunning)
				ElapsedTimer.Reset();

			isScanning = true;
		}

		void ValidateComparisonFiles(PauseTokenSource pause, CancellationToken cancellationToken) {
			if (!DatabaseUtils.LoadDatabase(Settings.CustomDatabaseFolder, onlyIfNeeded: true))
				throw new IOException("The selected scan database could not be loaded.");
			string validating = T("Scan.Stage.Validating");
			ValidateCachedEntries(DatabaseUtils.Database, pause, cancellationToken, validating);
		}

		internal void ValidateCachedEntries(IReadOnlyCollection<FileEntry> entries, PauseTokenSource pause,
			CancellationToken cancellationToken, string validating) {
			InitProgress(entries.Count);
			var timer = Stopwatch.StartNew();
			var folders = new Dictionary<string, List<FileEntry>>(StringComparer.Ordinal);
			string? lastFolder = null;
			bool blocked = false;
			int direct = 0, listed = 0, enumerations = 0, skipped = 0;
			// Only the startup rules are fixed. Always consult LiveBlacklist, including
			// after a potentially slow directory read.
			bool IsBlocked(string folder) {
				if (folder != lastFolder) {
					lastFolder = folder;
					blocked = Settings.BlackList.Any(f => IsBlackListed(folder, f));
				}
				return blocked;
			}

			Func<string, bool> folderBlocked = IsBlocked;
			void Defer(string path) {
				if (lastIncrementalPaths.Remove(path)) deferredChangedPaths.Add(path);
			}
			void Finish(FileEntry entry, string? reason) {
				entry.invalid = reason != null;
				if (reason != null)
					LogExcludedFile(entry, reason);
				// Validation walks cache records, including exclusions. It does not decode media.
				IncrementProgress(string.Empty, validating, checkpoint: false);
			}

			foreach (var entry in entries) {
				cancellationToken.ThrowIfCancellationRequested();
				pause.WaitWhilePaused(cancellationToken);
				if (InvalidBeforeExistence(entry, out bool inScope, out var reason, folderBlocked)) {
					skipped++;
					if (incrementalScanActive && !inScope && !lastRemovedPaths.Contains(entry.Path)) Defer(entry.Path);
					Finish(entry, reason);
					continue;
				}
				if (Settings.IncludeNonExistingFiles) {
					InvalidAfterExistence(entry, out reason);
					Finish(entry, reason);
					continue;
				}
				string folder = entry.Folder ?? string.Empty;
				if (!folders.TryGetValue(folder, out var group))
					folders[folder] = group = [];
				group.Add(entry);
			}

			// Workers read pending sets without mutating them. Only the owning
			// thread defers changes, after all workers have stopped.
			var changed = incrementalScanActive ? lastIncrementalPaths : null;
			var deferred = new ConcurrentQueue<string>();
			var options = new ParallelOptions {
				MaxDegreeOfParallelism = DirectoryParallelism,
				CancellationToken = cancellationToken
			};
			try {
				Parallel.ForEach(folders, options, pair => {
					var (folder, group) = pair;
					cancellationToken.ThrowIfCancellationRequested();
					pause.WaitWhilePaused(cancellationToken);
					HashSet<string>? present = null;
					if (OperatingSystem.IsWindows() && group.Count >= 4 && !NewlyExcluded(folder)) {
						Interlocked.Increment(ref enumerations);
						present = FileAvailability.ReadComparisonDirectory(folder, group, pause, cancellationToken);
					}
					int probes = 0, hits = 0;
					foreach (var entry in group) {
						cancellationToken.ThrowIfCancellationRequested();
						pause.WaitWhilePaused(cancellationToken);
						bool missing = false;
						string? reason;
						if (NewlyExcluded(folder)) reason = "path is in the excluded directories list";
						else {
							bool found = present != null && present.Contains(entry.Path) && changed?.Contains(entry.Path) != true;
							if (found) hits++;
							else {
								probes++;
								found = File.Exists(entry.Path);
							}
							if (!found) {
								missing = true;
								reason = "file does not exist";
							}
							else InvalidAfterExistence(entry, out reason);
						}
						if (missing && changed?.Contains(entry.Path) == true && !lastRemovedPaths.Contains(entry.Path))
							deferred.Enqueue(entry.Path);
						Finish(entry, reason);
					}
					Interlocked.Add(ref direct, probes);
					Interlocked.Add(ref listed, hits);
				});
			}
			finally {
				foreach (var path in deferred) Defer(path);
			}
			Logger.Instance.TryInfo($"缓存路径校验完成：目录读取 {enumerations:N0} 次，目录确认 {listed:N0} 个，逐项核验 {direct:N0} 个，预先过滤 {skipped:N0} 个，耗时 {timer.Elapsed}。");
		}

		void CancelAllTasks() {
			if (!cancelationTokenSource.IsCancellationRequested)
				cancelationTokenSource.Cancel();
			cancelationTokenSource = new CancellationTokenSource();
			pauseTokenSource = new PauseTokenSource();
			isScanning = false;
		}

		int DirectoryParallelism => Settings.MaxDegreeOfParallelism < 0 ? Math.Min(Environment.ProcessorCount, 6)
			: Math.Clamp(Settings.MaxDegreeOfParallelism, 1, 6);

		Task BuildFileList(CancellationToken cancellationToken, bool incremental = false) => Task.Run(() => {
			if (!DatabaseUtils.LoadDatabase(Settings.CustomDatabaseFolder, onlyIfNeeded: true))
				throw new IOException("The scan database could not be loaded.");
			if (DatabaseUtils.DbVersion < 2)
				Settings.UsePHashing = false;
			int oldFileCount = DatabaseUtils.Database.Count;
			HashSet<string>? enumeratedPaths = incremental ? new(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) : null;
			List<string>? successfullyEnumeratedRoots = incremental ? new() : null;
			var exclusions = Settings.BlackList.ToList();
			var lookup = new FileEntry();
			var timer = Stopwatch.StartNew();
			int observed = 0, reused = 0;

			foreach (string path in Settings.IncludeList) {
				if (cancellationToken.IsCancellationRequested)
					return;
				if (NewlyExcluded(path)) continue;
				if (!Directory.Exists(path)) {
					// A disconnected network drive or removed folder would otherwise be
					// skipped without a trace, making the scan look broken (0 files found).
					Logger.Instance.Info($"WARNING: Search directory not found or inaccessible, skipping: '{path}'. If this is a network drive, make sure it is connected (or use the \\\\server\\share UNC path instead of a drive letter).");
					continue;
				}

				foreach (FileInfo file in FileUtils.EnumerateFilesRecursive(path, Settings.IgnoreReadOnlyFolders, Settings.IgnoreReparsePoints,
					Settings.IncludeSubDirectories, Settings.IncludeImages, exclusions, cancellationToken,
					Settings.ExcludeGeneratedFrames, NewlyExcluded, DirectoryParallelism, pauseTokenSource)) {
					if (cancellationToken.IsCancellationRequested)
						return;
					pauseTokenSource.WaitWhilePaused(cancellationToken);
					if (LiveBlacklist?.MatchesFile(file.FullName) == true) continue;
					// This lookup key never enters the database. A fresh FileEntry
					// is needed only if the path or any identity field changed.
					lookup._Path = file.FullName;
					DatabaseUtils.Database.TryGetValue(lookup, out var dbEntry);
					FileEntry fEntry;
					try {
						fEntry = dbEntry != null && TryPreserveExistingFileEntry(dbEntry,
							new FileIdentity(file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc)) ? dbEntry : new(file);
					}
					catch (Exception e) {
						//https://github.com/0x90d/videoduplicatefinder/issues/237
						Logger.Instance.Info($"Skipped file '{file}' because of {e}");
						continue;
					}
					// First observation compares against the original row in the database.
					// Overlapping roots cannot undo a previously observed change. Reuse
					// the cached path for unchanged files instead of pinning two strings.
					bool isNewOrChanged = !ReferenceEquals(dbEntry, fEntry);
					observed++;
					if (!isNewOrChanged) reused++;
					if (dbEntry == null) {
						DatabaseUtils.Database.Add(fEntry);
						DatabaseUtils.MarkDirty();
					}
					else if (isNewOrChanged) {
						// -> Modified or different file
						DatabaseUtils.Database.Remove(dbEntry);
						DatabaseUtils.Database.Add(fEntry);
						DatabaseUtils.MarkDirty();
						unchangedInvalidMedia.Remove(fEntry.Path);
					}
					else if (incremental && !Settings.AlwaysRetryFailedSampling && dbEntry.mediaInfo == null && dbEntry.Flags.Has(EntryFlags.InvalidMediaContent))
						unchangedInvalidMedia.Add(dbEntry.Path);
					else if (incremental && !hasProbeRetry && !dbEntry.IsImage &&
						(dbEntry.mediaInfo == null || NeedsVideoRetry(dbEntry)) &&
						(Settings.AlwaysRetryFailedSampling || !dbEntry.Flags.Has(EntryFlags.ThumbnailError) ||
							dbEntry.Flags.Any(EntryFlags.MetadataError | EntryFlags.ProbeComparisonPending)) &&
						!InvalidEntry(dbEntry, out _, out _))
						hasProbeRetry = true;
					enumeratedPaths?.Add(fEntry.Path);
					if (incremental) {
						if (!isNewOrChanged && dbEntry!.Flags.Has(EntryFlags.MissingAtLastScan)) {
							restoredEntries.Add(dbEntry);
							isNewOrChanged = true;
						}
						if (isNewOrChanged || lastRemovedPaths.Contains(file.FullName))
							lastIncrementalPaths.Add(file.FullName);
					}
				}
				if (incremental)
					successfullyEnumeratedRoots!.Add(path);
			}
			Logger.Instance.TryInfo($"文件枚举完成：检查 {observed:N0} 项，复用 {reused:N0} 项，耗时 {timer.Elapsed}。");

			if (incremental && !cancellationToken.IsCancellationRequested) {
				try {
					timer.Restart();
					enumeratedForGather = enumeratedPaths;
					// New and replaced rows are all in enumeratedPaths. Only old rows
					// can be misses, so no copy of the pre-scan database is necessary.
					var (checkedPaths, skippedPaths) = ReconcileRemovedPaths(DatabaseUtils.Database
						.Where(entry => !NewlyExcluded(entry.Folder)).Select(entry => entry.Path), enumeratedPaths!,
						successfullyEnumeratedRoots!, lastRemovedPaths, deferredRemovedPaths,
						Settings.IncludeSubDirectories, null, cancellationToken, DirectoryParallelism, pauseTokenSource);
					foreach (string path in lastRemovedPaths) {
						if (DatabaseUtils.Database.TryGetValue(new FileEntry { Path = path }, out var removed) &&
							!removed.Flags.Has(EntryFlags.MissingAtLastScan)) {
							removed.Flags.Set(EntryFlags.MissingAtLastScan);
							DatabaseUtils.MarkDirty();
						}
					}
					Logger.Instance.Info($"Incremental removal check: {checkedPaths:N0} existence checks, " +
						$"{skippedPaths:N0} out-of-scope checks skipped. Elapsed={timer.Elapsed}.");
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
					return;
				}
				if (lastRemovedPaths.Count > 0)
					Logger.Instance.Info($"Incremental scan: {lastRemovedPaths.Count:N0} database file(s) are no longer present on disk.");
			}

			Logger.Instance.Info($"Files in database: {DatabaseUtils.Database.Count:N0} ({DatabaseUtils.Database.Count - oldFileCount:N0} files added)");
			if (incremental)
				Logger.Instance.Info($"Incremental scan: {lastIncrementalPaths.Count:N0} new or changed file(s) will be compared against the existing database.");
		});

		internal static (int CheckedPaths, int SkippedPaths) ReconcileRemovedPaths(
			IEnumerable<string> baselinePaths, IReadOnlySet<string> enumeratedPaths,
			IReadOnlyList<string> scannedRoots, HashSet<string> pendingRemovals,
			HashSet<string> deferredRemovals, bool recursive, Func<string, bool?>? fileExists,
			CancellationToken cancellationToken, int parallelism = 1, PauseTokenSource? pause = null) {
			int checkedPaths = 0;
			int skippedPaths = 0;
			// Verify only in-scope misses. Keep unknown removals in the checkpoint.
			var pending = new HashSet<string>(pendingRemovals.Comparer);
			var deferred = new HashSet<string>(deferredRemovals.Comparer);
			var probes = new HashSet<string>(pendingRemovals.Comparer);
			string? previousFolder = null;
			bool previousInScope = false;
			foreach (string path in pendingRemovals)
				if (!enumeratedPaths.Contains(path) && !QueueCheck(path)) deferred.Add(path);
			foreach (string path in baselinePaths) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!enumeratedPaths.Contains(path) && !pendingRemovals.Contains(path) &&
					!deferredRemovals.Contains(path)) QueueCheck(path);
			}
			int confirmed = 0;
			var results = fileExists == null ? FileAvailability.ProbeRemovals(probes, parallelism, pause ?? new(), cancellationToken, out confirmed) : null;
			if (fileExists == null && confirmed != 0)
				Logger.Instance.TryInfo($"移除核查：目录确认仍存在 {confirmed:N0} 项，逐项复核 {probes.Count - confirmed:N0} 项。");
			foreach (string path in probes) {
				cancellationToken.ThrowIfCancellationRequested();
				var exists = fileExists == null ? results![path] : fileExists(path);
				if (exists == false) pending.Add(path);
				else if (exists == null) deferred.Add(path);
			}
			pendingRemovals.Clear();
			pendingRemovals.UnionWith(pending);
			deferredRemovals.UnionWith(deferred);
			return (checkedPaths, skippedPaths);

			bool QueueCheck(string path) {
				cancellationToken.ThrowIfCancellationRequested();
				// The scan roots are immutable for this reconciliation pass. Consecutive
				// siblings can share the scope check, never the actual existence check.
				if (string.IsNullOrEmpty(previousFolder) || !Path.GetDirectoryName(path.AsSpan()).SequenceEqual(previousFolder)) {
					previousFolder = Path.GetDirectoryName(path);
					previousInScope = previousFolder != null && scannedRoots.Any(root => IsInRoot(previousFolder, root, recursive));
				}
				if (previousInScope) {
					checkedPaths++;
					probes.Add(path);
					return true;
				}
				skippedPaths++;
				return false;
			}

		}

		static bool IsInRoot(string folder, string root, bool recursive) {
			if (PathComparer.ForCurrentPlatform.Equals(folder, root)) return true;
			var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
				? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			if (!recursive || root.Length == 0 || !folder.StartsWith(root, comparison)) return false;
			return Path.EndsInDirectorySeparator(root) || folder[root.Length] == Path.DirectorySeparatorChar ||
				folder[root.Length] == Path.AltDirectorySeparatorChar;
		}

		// Check if entry should be excluded from the scan for any reason
		// Returns true if the entry is invalid (should be excluded)
		bool InvalidEntry(FileEntry entry, out bool reportProgress, out string? reason) =>
			InvalidEntry(entry, out reportProgress, out reason, out _);

		bool CanReuseEnumeration(FileEntry entry) {
			if (enumeratedForGather?.Contains(entry.Path) != true || lastIncrementalPaths.Contains(entry.Path))
				return false;
			// These rows will be skipped without touching a decoder. Use the
			// identity-checked enumeration only for this first existence check.
			// Comparison performs its own fresh validation even for skipped rows.
			if (unchangedInvalidMedia.Contains(entry.Path) || SkipFailedSampling(entry)) return true;
			if (entry.mediaInfo == null || entry.FrameCount == 0 ||
				entry.Flags.Any(EntryFlags.MetadataError | EntryFlags.ProbeComparisonPending | EntryFlags.ThumbnailError))
				return false;
			if (entry.IsImage) return true;
			if (Settings.EnablePartialClipDetection && entry.AudioFingerprint == null &&
				!entry.Flags.Any(EntryFlags.NoAudioTrack | EntryFlags.AudioFingerprintError | EntryFlags.SilentAudioTrack))
				return false;
			foreach (float position in positionList)
				if (!entry.grayBytes.TryGetValue(GetGrayBytesIndex(entry, position), out var frame) || frame is not { Length: > 0 })
					return false;
			return true;
		}

		bool SkipFailedSampling(FileEntry entry) =>
			entry.Flags.Has(EntryFlags.ThumbnailError) && !Settings.AlwaysRetryFailedSampling &&
			(entry.IsImage || !NeedsVideoRetry(entry));

		bool InvalidEntry(FileEntry entry, out bool reportProgress, out string? reason, out bool missing,
			Func<string, bool>? blocked = null) {
			missing = false;
			if (InvalidBeforeExistence(entry, out reportProgress, out reason, blocked)) return true;
			if (!Settings.IncludeNonExistingFiles && !CanReuseEnumeration(entry) && !File.Exists(entry.Path)) {
				missing = true;
				reason = "file does not exist";
				return true;
			}
			return InvalidAfterExistence(entry, out reason);
		}

		bool InvalidBeforeExistence(FileEntry entry, out bool reportProgress, out string? reason,
			Func<string, bool>? blocked = null) {
			reportProgress = true;
			reason = null;

			if (Settings.IncludeImages == false && entry.IsImage) {
				reason = "image files are disabled";
				return true;
			}
			if (NewlyExcluded(entry.Folder) || (blocked?.Invoke(entry.Folder) ?? Settings.BlackList.Any(f => IsBlackListed(entry.Folder, f)))) {
				reason = "path is in the excluded directories list";
				return true;
			}
			if (Settings.ExcludeGeneratedFrames && GeneratedFramesFilter.IsGeneratedFramesVideo(entry.Path)) {
				reason = "generated frame-extraction video is excluded";
				return true;
			}

			if (!Settings.ScanAgainstEntireDatabase) {
				/* Skip non-included file before checking if it exists
				 * This greatly improves performance if the file is on
				 * a disconnected network/mobile drive
				 */
				if (Settings.IncludeSubDirectories == false) {
					if (!Settings.IncludeList.Contains(entry.Folder)) {
						reportProgress = false;
						reason = "path is not in the included directories list";
						return true;
					}
				}
				else if (!Settings.IncludeList.Any(root => IsInRoot(entry.Folder, root, recursive: true))) {
					reportProgress = false;
					reason = "path is not in the included directories list";
					return true;
				}
			}

			if (entry.Flags.Has(EntryFlags.ManuallyExcluded)) {
				reason = "file has been manually excluded";
				return true;
			}
			if (entry.Flags.Has(EntryFlags.TooDark) && !NeedsDurationProbe(entry)) {
				// Older partial-cache scans could mark the whole video dark based on
				// just one newly sampled black frame. Existing usable requested frames
				// are enough to invalidate that stale marker without decoding again.
				lock (DatabaseUtils.SyncRoot) {
					bool hasUsableFrame = !entry.IsImage && entry.mediaInfo != null && positionList.Any(position =>
						entry.grayBytes.TryGetValue(GetGrayBytesIndex(entry, position), out var frame) &&
						frame != null && GrayBytesUtils.VerifyGrayScaleValues(frame));
					if (hasUsableFrame) {
						entry.Flags.Set(EntryFlags.TooDark, false);
						DatabaseUtils.MarkDirty();
					}
					else {
						reason = "file is marked as too dark";
						return true;
					}
				}
			}
			return false;
		}

		bool InvalidAfterExistence(FileEntry entry, out string? reason) {
			reason = null;
			if (!FileUtils.IsPathFFmpegSafe(entry.Path)) {
				if (!entry.Flags.Has(EntryFlags.MetadataError)) {
					entry.Flags.Set(EntryFlags.MetadataError);
					DatabaseUtils.MarkDirty();
				}
				reason = "path contains characters not encodable to UTF-8 (e.g. lone surrogate from a mangled emoji) — FFmpeg cannot open it";
				return true;
			}

			if (Settings.FilterByFileSize && (entry.FileSize.BytesToMegaBytes() > Settings.MaximumFileSize ||
				entry.FileSize.BytesToMegaBytes() < Settings.MinimumFileSize)) {
				reason = "file size is outside the configured range";
				return true;
			}
			if (Settings.FilterByFilePathContains) {
				bool contains = false;
				foreach (var f in Settings.FilePathContainsTexts) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(f, entry.Path)) {
						contains = true;
						break;
					}
				}
				if (!contains) {
					reason = "file path does not match the required patterns";
					return true;
				}
			}

			if (Settings.IgnoreReparsePoints) {
				// The flag is stamped at FileEntry creation; entries from databases written
				// before it existed get a one-time stat here and carry the result forward.
				if (!entry.Flags.Has(EntryFlags.ReparsePointChecked)) {
					try {
						FileAttributes attributes = File.GetAttributes(entry.Path);
						entry.Flags.Set(EntryFlags.ReparsePoint, (attributes & FileAttributes.ReparsePoint) != 0);
						entry.Flags.Set(EntryFlags.ReparsePointChecked);
						DatabaseUtils.MarkDirty();
					}
					catch { } // missing/inaccessible file — the existence check above already covers it
				}
				if (entry.Flags.Has(EntryFlags.ReparsePoint)) {
					reason = "file is a reparse point";
					return true;
				}
			}
			if (Settings.FilterByFilePathNotContains) {
				bool contains = false;
				foreach (var f in Settings.FilePathNotContainsTexts) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(f, entry.Path)) {
						contains = true;
						break;
					}
				}
				if (contains) {
					reason = "file path matches an excluded pattern";
					return true;
				}
			}

			return false;
		}
		bool InvalidEntryForDuplicateCheck(FileEntry entry) =>
			entry.invalid || entry.mediaInfo == null || entry.Flags.Has(EntryFlags.ThumbnailError) ||
			(!entry.IsImage && entry.FrameCount < Settings.ThumbnailCount && entry.mediaInfo.Duration.TotalSeconds is not (> 0 and < 1));

		public static Task<bool> LoadDatabase() => Task.Run(DatabaseUtils.LoadDatabase);
		public static Task<bool> LoadDatabase(string? customDatabaseFolder) =>
			Task.Run(() => DatabaseUtils.LoadDatabase(customDatabaseFolder, onlyIfNeeded: false));
		public static Task<bool> EnsureDatabaseLoaded(string? customDatabaseFolder) =>
			Task.Run(() => DatabaseUtils.LoadDatabase(customDatabaseFolder, onlyIfNeeded: true));
		public static void SaveDatabase() => DatabaseUtils.SaveDatabase();
		public static void RemoveFromDatabase(FileEntry dbEntry) {
			lock (DatabaseUtils.SyncRoot)
				if (DatabaseUtils.Database.Remove(dbEntry)) DatabaseUtils.MarkDirty();
		}
		public static void UpdateFilePathInDatabase(string newPath, FileEntry dbEntry) => DatabaseUtils.UpdateFilePath(newPath, dbEntry);
#pragma warning disable CS8601 // Possible null reference assignment
		public static bool GetFromDatabase(string path, out FileEntry? dbEntry) {
			if (!File.Exists(path)) {
				dbEntry = null;
				return false;
			}
			return DatabaseUtils.Database.TryGetValue(new FileEntry(path), out dbEntry);
		}
#pragma warning restore CS8601 // Possible null reference assignment
		public static void BlackListFileEntry(string filePath) => DatabaseUtils.BlacklistFileEntry(filePath);

		// Returns true if folderPath is covered by blacklistEntry.
		// Supports wildcard patterns (*, ?) in blacklistEntry — see https://github.com/0x90d/videoduplicatefinder/issues/582
		// Kept internal so restored GUI results use exactly the same path rules as a scan.
		internal static bool IsBlackListed(string folderPath, string blacklistEntry) {
			if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(blacklistEntry))
				return false;

			bool hasWildcard = blacklistEntry.IndexOfAny(['*', '?']) >= 0;
			if (!hasWildcard) {
				string normalizedFolder = NormalizePath(folderPath);
				string normalizedBlacklist = NormalizePath(blacklistEntry);
				if (normalizedFolder.Length == 0 || normalizedBlacklist.Length == 0)
					return false;
				// A relative-path check gives exact-or-descendant semantics without
				// allowing a sibling such as "豁免2" to match "豁免".
				string relativePath = Path.GetRelativePath(normalizedBlacklist, normalizedFolder);
				if (relativePath == ".")
					return true;
				if (Path.IsPathRooted(relativePath) || relativePath == "..")
					return false;
				return !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
					!relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
			}
			// Wildcard pattern without path separators: match against each individual segment of folderPath
			bool hasSeparator = blacklistEntry.Contains(Path.DirectorySeparatorChar) ||
			                    blacklistEntry.Contains(Path.AltDirectorySeparatorChar);
			if (!hasSeparator) {
				string[] segments = folderPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
					StringSplitOptions.RemoveEmptyEntries);
				return segments.Any(s => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
					blacklistEntry, s, ignoreCase: CoreUtils.IsWindows));
			}
			// Wildcard pattern with path separators: match against the full path
			string normalizedPattern = NormalizePath(blacklistEntry);
			return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
				normalizedPattern, NormalizePath(folderPath), ignoreCase: CoreUtils.IsWindows);

			static string NormalizePath(string path) {
				try {
					return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
				}
				catch {
					return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				}
			}
		}

		static bool NeedsDurationProbe(FileEntry entry) =>
			!entry.IsImage && entry.mediaInfo?.Duration == TimeSpan.Zero && !entry.Flags.Has(EntryFlags.ZeroDurationVerified);

		bool NeedsVideoRetry(FileEntry entry) =>
			NeedsDurationProbe(entry) || entry.Flags.Any(EntryFlags.MetadataError | EntryFlags.ProbeComparisonPending) ||
			Settings.AlwaysRetryFailedSampling && entry.Flags.Has(EntryFlags.ThumbnailError);

		async Task GatherInfos() {
			var unavailableProbes = new ConcurrentBag<string>();
			var recoveredProbes = new ConcurrentBag<FileEntry>();
			var folderRules = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
			Func<string, bool> blocked = folder => folderRules.GetOrAdd(folder,
				static (name, rules) => rules.Any(rule => IsBlackListed(name, rule)), Settings.BlackList);
			int skippedFailures = 0;
			int batches = 0, sampled = 0, fallbacks = 0;
			void ReportShortBatches() => Logger.Instance.TryInfo(
				$"短视频单次解码：成功 {Volatile.Read(ref batches):N0} 个，采样 {Volatile.Read(ref sampled):N0} 帧，回退 {Volatile.Read(ref fallbacks):N0} 个。");
			Action<int> trackBatch = count => {
				if (count == 0) Interlocked.Increment(ref fallbacks);
				else {
					Interlocked.Add(ref sampled, count);
					if (Interlocked.Increment(ref batches) % 100 == 0) ReportShortBatches();
				}
			};
			try {
				InitProgress(DatabaseUtils.Database.Count);
				string skipped = T("Scan.Stage.Skipped");
				int parallelism = Settings.MaxDegreeOfParallelism;
				bool singleDecoder = ResolveGatherParallelism(-1, Settings.HardwareAccelerationMode) == 1;
				// Overlap probe, image and cache work with video sampling. The shared hardware
				// permit lives in FfmpegEngine so previews and visual verification obey it too.
				if (singleDecoder && parallelism == -1)
					parallelism = Math.Min(Environment.ProcessorCount, 4);
				if (singleDecoder)
					Logger.Instance.Info(
						"CUDA scan safety: hardware decoding is limited to one file at a time.");
				var probes = new ConcurrentDictionary<string, SemaphoreSlim>(PathComparer.ForCurrentPlatform);
				SemaphoreSlim EnterProbe(string path, CancellationToken token) {
					var gate = probes.GetOrAdd(Path.GetPathRoot(path) ?? "", static _ => new SemaphoreSlim(2, 2));
					gate.Wait(token);
					return gate;
				}
				await Parallel.ForEachAsync(DatabaseUtils.Database, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = parallelism }, (entry, token) => {
					pauseTokenSource.WaitWhilePaused(token);
					var before = (entry.Flags, entry.mediaInfo, entry.FrameCount, entry.HashCount, entry.AudioFingerprint, entry.DateCreated);
					void TrackChanges() {
						var after = (entry.Flags, entry.mediaInfo, entry.FrameCount, entry.HashCount, entry.AudioFingerprint, entry.DateCreated);
						if (before == after) return;
						DatabaseUtils.MarkDirty();
						before = after;
					}
					void FinishEntry(string path, string stage = "") {
						// A due checkpoint must include this row even if it was the
						// only change since the previous successful flush.
						TrackChanges();
						IncrementProgress(path, stage);
					}
					try {
						entry.invalid = InvalidEntry(entry, out bool reportProgress, out string? invalidReason, out bool missing, blocked);
						if (missing && incrementalScanActive && lastIncrementalPaths.Contains(entry.Path) && !lastRemovedPaths.Contains(entry.Path))
							unavailableProbes.Add(entry.Path);
						if (entry.invalid && invalidReason != null)
							LogExcludedFile(entry, invalidReason);

						bool wasInvalid = entry.invalid;
						bool skipEntry = false;
						string? skipReason = null;
						skipEntry |= entry.invalid;
						if (!skipEntry && unchangedInvalidMedia.Contains(entry.Path)) {
							skipEntry = true;
							skipReason = "unchanged file previously failed media format validation";
						}
						bool recovering = !entry.IsImage && NeedsVideoRetry(entry);
						if (!skipEntry && SkipFailedSampling(entry)) {
							skipEntry = true;
							Interlocked.Increment(ref skippedFailures);
							skipReason = "previous thumbnail sampling failed and retry is disabled";
						}

						// InvalidEntry already applied the recursive or exact include rules.
						if (skipEntry || NewlyExcluded(entry.Folder)) {
							entry.invalid = true;
							if (!wasInvalid && skipReason != null)
								LogExcludedFile(entry, skipReason);
							if (reportProgress)
								FinishEntry(string.Empty, skipped);
							return ValueTask.CompletedTask;
						}
						// Older releases left MetadataError set after a later successful probe.
						if (recovering && entry.mediaInfo != null && !NeedsDurationProbe(entry)) {
							lock (DatabaseUtils.SyncRoot) entry.Flags.Set(EntryFlags.ProbeComparisonPending);
							recoveredProbes.Add(entry);
						}
						if (!recovering && Settings.IncludeNonExistingFiles && entry.FrameCount > 0 && (entry.IsImage || entry.mediaInfo != null)) {
							bool hasAllInformation = entry.IsImage;
							if (!hasAllInformation) {
								hasAllInformation = true;
								for (int i = 0; i < positionList.Count; i++) {
									if (entry.grayBytes.ContainsKey(GetGrayBytesIndex(entry, positionList[i])))
										continue;
									hasAllInformation = false;
									break;
								}
							}
							if (hasAllInformation) {
								// Thumbnails are cached but audio fingerprint might still be needed
								if (Settings.EnablePartialClipDetection && !NewlyExcluded(entry.Folder) &&
									!entry.IsImage &&
									!entry.Flags.Has(EntryFlags.NoAudioTrack) &&
									!entry.Flags.Has(EntryFlags.AudioFingerprintError) &&
									!entry.Flags.Has(EntryFlags.SilentAudioTrack) &&
									entry.AudioFingerprint == null) {
									string cachedAudioPath = entry.Path;
									string audioStageLabel = T("Scan.Stage.AudioFingerprint");
									ReportStage(cachedAudioPath, audioStageLabel);
									ExtractAudioFingerprint(entry, token,
										onProgress: p => ReportStage(cachedAudioPath, audioStageLabel, (int)(p * 100), 100));
								}
								FinishEntry(entry.Path);
								return ValueTask.CompletedTask;
							}
						}

						if (!entry.IsImage && (entry.mediaInfo == null || NeedsDurationProbe(entry))) {
							ReportStage(entry.Path, T("Scan.Stage.Probing"));
							MediaInfo? info;
							MediaProbeFailure failure;
							var probe = EnterProbe(entry.Path, token);
							try {
								info = FFProbeEngine.GetMediaInfo(entry.Path, Settings.ExtendedFFToolsLogging, out failure, token);
							}
							finally { probe.Release(); }
							token.ThrowIfCancellationRequested();
							bool invalidContent = info == null && failure == MediaProbeFailure.InvalidContent && StillHasProbeIdentity(entry);
							// A newly replaced file also needs usable frames before it can replace
							// the previous review rows. Probing alone does not make it comparable.
							recovering = info != null && info.Duration > TimeSpan.Zero && (recovering || incrementalScanActive);
							lock (DatabaseUtils.SyncRoot) {
								// The old zero-second sample only describes the first frame.
								if (NeedsDurationProbe(entry)) entry.Flags.Set(EntryFlags.TooDark, false);
								entry.Flags.Set(EntryFlags.ZeroDurationVerified, info?.Duration == TimeSpan.Zero);
								entry.Flags.Set(EntryFlags.MetadataError, info == null);
								entry.Flags.Set(EntryFlags.InvalidMediaContent, invalidContent);
								entry.Flags.Set(EntryFlags.ProbeComparisonPending, recovering);
								entry.mediaInfo = info;
							}
							if (recovering) recoveredProbes.Add(entry);
							if (info == null) {
								entry.invalid = true;
								if (incrementalScanActive && !invalidContent && lastIncrementalPaths.Contains(entry.Path) && !lastRemovedPaths.Contains(entry.Path))
									unavailableProbes.Add(entry.Path);
								FinishEntry(entry.Path);
								return ValueTask.CompletedTask;
							}
						}
						if (NewlyExcluded(entry.Folder)) {
							FinishEntry(string.Empty, skipped);
							return ValueTask.CompletedTask;
						}
						if (entry.IsImage && entry.FrameCount == 0) {
							var probe = EnterProbe(entry.Path, token);
							try {
								if (!GetGrayBytesFromImage(
									entry, Settings.UseExifCreationDate, Settings.ExtendedFFToolsLogging, token))
									entry.invalid = true;
							}
							finally { probe.Release(); }
						}
						else if (!entry.IsImage) {
							string entryPath = entry.Path;
							int totalSamples = positionList.Count;
							string samplingLabel = T("Scan.Stage.SamplingFrames");
							if (recovering) {
								lock (DatabaseUtils.SyncRoot) {
									foreach (float sample in positionList) {
										double position = GetGrayBytesIndex(entry, sample);
										if (entry.grayBytes.TryGetValue(position, out var bytes) && bytes is not { Length: > 0 }) {
											entry.grayBytes.Remove(position);
											entry.PHashes.Remove(position);
											DatabaseUtils.MarkDirty();
										}
									}
								}
							}
							if (!FfmpegEngine.GetGrayBytesFromVideo(entry, positionList, Settings.MaxSamplingDurationSeconds,
									Settings.ExtendedFFToolsLogging,
									onSampleComplete: done => {
										ReportStage(entryPath, samplingLabel, done, totalSamples);
										// A long file can publish usable frames well before it completes.
										TryDatabaseCheckpoint();
									},
									cancellationToken: token, onShortBatch: trackBatch))
								entry.invalid = true;
							else if (recovering || entry.FrameCount > totalSamples && before.FrameCount != entry.FrameCount) {
								lock (DatabaseUtils.SyncRoot) {
									if (recovering) entry.Flags.Set(EntryFlags.ThumbnailError, false);
									if (entry.FrameCount > totalSamples) entry.TrimSamplingCapacity();
								}
							}
						}

						// Audio fingerprint — videos only, only when enabled,
						// skipped if already cached or flagged as having no audio track.
						if (Settings.EnablePartialClipDetection && !NewlyExcluded(entry.Folder) &&
							!entry.IsImage &&
							!entry.Flags.Has(EntryFlags.NoAudioTrack) &&
							!entry.Flags.Has(EntryFlags.AudioFingerprintError) &&
							!entry.Flags.Has(EntryFlags.SilentAudioTrack) &&
							entry.AudioFingerprint == null) {
							string audioPath = entry.Path;
							string audioLabel = T("Scan.Stage.AudioFingerprint");
							ReportStage(audioPath, audioLabel);
							ExtractAudioFingerprint(entry, token,
								onProgress: p => ReportStage(audioPath, audioLabel, (int)(p * 100), 100));
						}

						FinishEntry(entry.Path);
						return ValueTask.CompletedTask;
					}
					catch (OperationCanceledException) {
						throw;
					}
					catch (DatabaseSaveException) {
						// A checkpoint failure is a persistence failure, not a bad media file.
						// Let the scan-level handler stop safely without blacklisting this entry.
						throw;
					}
					catch (TimeoutException) {
						// Surface a retryable scan failure; neither audio nor thumbnail
						// failure flags may be stamped on a temporarily unavailable file.
						throw;
					}
					catch (Exception ex) {
						// One bad file must not tear down a multi-hour scan. Flag the entry
						// so it's skipped on subsequent runs (unless AlwaysRetryFailedSampling)
						// and log enough detail to identify the culprit.
						Logger.Instance.Info($"Unhandled error processing '{entry.Path}': {ex}");
						entry.invalid = true;
						entry.Flags.Set(EntryFlags.ThumbnailError);
						FinishEntry(entry.Path);
						return ValueTask.CompletedTask;
					}
					finally { TrackChanges(); }
				});
			}
			catch (OperationCanceledException) { }
			finally {
				foreach (string path in unavailableProbes) {
					lastIncrementalPaths.Remove(path);
					deferredChangedPaths.Add(path);
				}
				var completed = new List<FileEntry>();
				foreach (var entry in recoveredProbes) {
					if (entry.Flags.Has(EntryFlags.TooDark)) {
						completed.Add(entry);
						continue;
					}
					if (InvalidEntryForDuplicateCheck(entry) || !positionList.All(position =>
						entry.grayBytes.TryGetValue(GetGrayBytesIndex(entry, position), out var bytes) && bytes is { Length: > 0 })) {
						if (incrementalScanActive) {
							lastIncrementalPaths.Remove(entry.Path);
							deferredChangedPaths.Add(entry.Path);
						}
						continue;
					}
					if (incrementalScanActive) lastIncrementalPaths.Add(entry.Path);
					completed.Add(entry);
				}
				if (incrementalScanActive && !recoveredProbes.IsEmpty)
					IncrementalScanStateStore.Save(Settings.CustomDatabaseFolder, lastIncrementalPaths.Concat(deferredChangedPaths),
						lastRemovedPaths.Concat(deferredRemovedPaths), needsEnumeration: cancelationTokenSource.IsCancellationRequested);
				lock (DatabaseUtils.SyncRoot) {
					foreach (var entry in completed)
						entry.Flags.Set(EntryFlags.MetadataError | EntryFlags.InvalidMediaContent | EntryFlags.ProbeComparisonPending, false);
					if (completed.Count != 0) DatabaseUtils.MarkDirty();
				}
				if (batches + fallbacks > 0) ReportShortBatches();
				if (skippedFailures > 0) Logger.Instance.TryInfo($"按现有重试设置跳过历史采样失败记录 {skippedFailures:N0} 项。");
				LogExcludedSummary();
			}
		}

		static bool StillHasProbeIdentity(FileEntry entry) {
			try {
				return HasSameFileIdentity(GetFileIdentity(entry), new FileEntry(entry.Path));
			}
			catch (Exception ex) when (FileAvailability.IsUnavailableException(ex)) {
				return false;
			}
		}

		internal static int ResolveGatherParallelism(
			int configuredParallelism,
			FFHardwareAccelerationMode hardwareAccelerationMode) =>
			hardwareAccelerationMode is FFHardwareAccelerationMode.cuda or FFHardwareAccelerationMode.auto
				? 1
				: configuredParallelism;

	
	internal static void ExtractAudioFingerprint(FileEntry entry, CancellationToken ct = default, Action<double>? onProgress = null) {
		uint[]? fp = FFTools.ChromaprintEngine.ExtractFingerprint(entry.Path, false, ct, onProgress);
		ct.ThrowIfCancellationRequested();
		lock (DatabaseUtils.SyncRoot) {
			ct.ThrowIfCancellationRequested();
			if (fp == null) {
				// null = extraction failed (error or no audio stream)
				entry.Flags.Set(EntryFlags.AudioFingerprintError);
				entry.AudioFingerprint = Array.Empty<uint>();
			}
			else if (fp.Length == 0) {
				// FFmpeg ran but produced no samples (file has no usable audio)
				entry.Flags.Set(EntryFlags.NoAudioTrack);
				entry.AudioFingerprint = Array.Empty<uint>();
			}
			else if (IsSilentFingerprint(fp)) {
				// Silent tracks produce all-zero fingerprints, which Hamming-match any
				// other silent track at 100% and cause false-positive partial-clip groups.
				entry.Flags.Set(EntryFlags.SilentAudioTrack);
				entry.AudioFingerprint = Array.Empty<uint>();
			}
			else {
				entry.AudioFingerprint = fp;
			}
		}
	}

	/// <summary>
	/// Returns true when every block in the fingerprint is zero. For silent or
	/// near-silent audio the chroma bins collapse to equal values, and the 32
	/// comparison pairs in <see cref="Chromaprint.Pipeline.FingerprintCalculator"/>
	/// all resolve to the non-greater branch, producing uniformly zero blocks.
	/// </summary>
	internal static bool IsSilentFingerprint(uint[] fp) {
		if (fp.Length == 0) return false;
		for (int i = 0; i < fp.Length; i++)
			if (fp[i] != 0u) return false;
		return true;
	}

	static byte[]?[] CreateFlippedGrayBytes(FileEntry entry) {
			byte[]?[] source = entry.compareGray!;
			var flipped = new byte[]?[source.Length];
			for (int j = 0; j < source.Length; j++)
				// FlipGrayScale derives the side length from the array, so it handles both
				// current 32x32 data and 16x16 data from legacy (DbVersion < 2) databases.
				flipped[j] = GrayBytesUtils.FlipGrayScale(source[j]!);
			return flipped;
		}

		/// <summary>Returns true if the last <paramref name="depth"/> path segments of both folder paths are equal (case-insensitive).</summary>
	static bool SameFolderAtDepth(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int depth) {
		for (int i = 0; i < depth; i++) {
			while (a.Length > 0 && (a[^1] == Path.DirectorySeparatorChar || a[^1] == Path.AltDirectorySeparatorChar))
				a = a[..^1];
			while (b.Length > 0 && (b[^1] == Path.DirectorySeparatorChar || b[^1] == Path.AltDirectorySeparatorChar))
				b = b[..^1];

			int sepA = a.LastIndexOf(Path.DirectorySeparatorChar);
			if (Path.DirectorySeparatorChar != Path.AltDirectorySeparatorChar) {
				int alt = a.LastIndexOf(Path.AltDirectorySeparatorChar);
				if (alt > sepA) sepA = alt;
			}
			int sepB = b.LastIndexOf(Path.DirectorySeparatorChar);
			if (Path.DirectorySeparatorChar != Path.AltDirectorySeparatorChar) {
				int alt = b.LastIndexOf(Path.AltDirectorySeparatorChar);
				if (alt > sepB) sepB = alt;
			}

			var segA = sepA >= 0 ? a[(sepA + 1)..] : a;
			var segB = sepB >= 0 ? b[(sepB + 1)..] : b;

			if (!segA.Equals(segB, StringComparison.OrdinalIgnoreCase))
				return false;

			a = sepA >= 0 ? a[..sepA] : ReadOnlySpan<char>.Empty;
			b = sepB >= 0 ? b[..sepB] : ReadOnlySpan<char>.Empty;
		}
		return true;
	}

	void LogMissingPHash(string path) {
			if (missingPHashFiles.TryAdd(path, 0))
				Logger.Instance.Info($"Missing pHash data for '{path}' — file will be skipped in pHash comparisons. Re-scan to repopulate.");
		}

	/// <summary>
		/// Builds the transient compare snapshot for <paramref name="entry"/>: gray-byte
		/// arrays aligned with <see cref="positionList"/> order and, when pHashing is
		/// enabled, the first-position pHash (computed once and cached back into
		/// <see cref="FileEntry.PHashes"/> if it was missing). Returns false when the
		/// stored data is incomplete for the current scan settings — those entries are
		/// excluded from the comparison instead of failing on every pair.
		/// </summary>
		bool TryBuildCompareSnapshot(FileEntry entry, bool usePHashing) {
			if (entry.IsImage) {
				if (!entry.grayBytes.TryGetValue(0, out byte[]? imageGray) || imageGray == null)
					return false;
				entry.compareGray = new[] { imageGray };
				return true;
			}

			var gray = new byte[]?[positionList.Count];
			var pHashes = new ulong?[positionList.Count];
			for (int j = 0; j < positionList.Count; j++) {
				double idx = GetGrayBytesIndex(entry, positionList[j]);
				if (!entry.grayBytes.TryGetValue(idx, out byte[]? data) || data is not { Length: > 0 })
					return false;
				gray[j] = data;
				if (data.Length == GrayBytesUtils.Side * GrayBytesUtils.Side) {
					if (!entry.PHashes.TryGetValue(idx, out ulong? hash)) {
						hash = pHash.PerceptualHash.ComputePHashFromGray32x32(data);
						lock (DatabaseUtils.SyncRoot) {
							entry.PHashes[idx] = hash;
							DatabaseUtils.MarkDirty();
						}
					}
					pHashes[j] = hash;
				}
			}
			entry.compareGray = gray;
			entry.comparePHashes = pHashes;

			if (usePHashing) {
				ulong? phash = pHashes[0];
				if (phash == null)
					LogMissingPHash(entry.Path);
			}
			return true;
		}

		bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong?[]? overridePHashes, FileEntry compItem, out float difference, bool boundImage = false) {
			byte[]?[] grayBytes = overrideGray ?? entry.compareGray!;
			float differenceLimit = 1.0f - Settings.Percent / 100f;
			bool ignoreBlackPixels = Settings.IgnoreBlackPixels;
			bool ignoreWhitePixels = Settings.IgnoreWhitePixels;
			difference = 1f;

			if (entry.IsImage) {
				difference = ignoreBlackPixels || ignoreWhitePixels ?
								GrayBytesUtils.PercentageDifferenceWithoutSpecificPixels(grayBytes[0]!, compItem.compareGray![0]!, ignoreBlackPixels, ignoreWhitePixels) :
								boundImage ? GrayBytesUtils.BoundedImageDifference(grayBytes[0]!, compItem.compareGray![0]!, differenceLimit) :
								GrayBytesUtils.PercentageDifference(grayBytes[0]!, compItem.compareGray![0]!);
				return difference <= differenceLimit;
			}

			if (Settings.UsePHashing) {
				float differenceLimitpHash = Settings.Percent / 100f;

				// Entries with unrecoverable pHash data were logged once during
				// snapshot building; they simply never match in pHash mode.
				ulong? phash = overrideGray != null ? overridePHashes?[0] : entry.comparePHashes?[0];
				ulong? phash_comp = compItem.comparePHashes?[0];
				if (phash == null || phash_comp == null) {
					difference = 1f;
					return false;
				}
				bool isDup = pHash.PHashCompare.IsDuplicateByPercent(phash.Value, phash_comp.Value, out float similarity, differenceLimitpHash, strict: true);
				difference = 1f - similarity;
				return isDup;

			}

			byte[]?[] compGray = compItem.compareGray!;
			differenceLimit *= grayBytes.Length;
			float diffSum = 0;
			for (int j = 0; j < grayBytes.Length; j++) {
				diffSum += ignoreBlackPixels || ignoreWhitePixels ?
							GrayBytesUtils.PercentageDifferenceWithoutSpecificPixels(
								grayBytes[j]!, compGray[j]!, ignoreBlackPixels, ignoreWhitePixels) :
							GrayBytesUtils.PercentageDifference(grayBytes[j]!, compGray[j]!);
				if (diffSum > differenceLimit) // already exceeding maximum tolerated diff -> exit early
					return false;
			}
			difference = diffSum / grayBytes.Length;
			if (float.IsNaN(difference))
				return false;

			// Average luminance alone is not enough: unrelated low-contrast frames can
			// have nearly identical brightness and exceed a 95% threshold. Confirm that
			// either their low-frequency structure or their edge layout also agrees.
			ulong?[]? pHashes = overrideGray != null ? overridePHashes : entry.comparePHashes;
			return VisualStructureUtils.PassesConfirmation(
				grayBytes, pHashes, compGray, compItem.comparePHashes,
				out _, out _, requireGradientScore: false);
		}

		// Both lists follow the database order. An unchanged row can jump straight
		// to later changed entries, including within a duration bucket.
		internal sealed class ComparisonCandidates {
			public readonly List<FileEntry> All = new();
			List<FileEntry>? changed;
			public bool HasChanges => changed != null;

			public void Add(FileEntry entry, bool isChanged) {
				All.Add(entry);
				if (isChanged)
					(changed ??= new()).Add(entry);
			}

			public ReadOnlySpan<FileEntry> After(int index, bool changedOnly) {
				var entries = CollectionsMarshal.AsSpan(changedOnly ? changed : All);
				int lo = 0, hi = entries.Length;
				while (lo < hi) {
					int mid = lo + (hi - lo) / 2;
					if (entries[mid].compareIndex <= index) lo = mid + 1;
					else hi = mid;
				}
				return entries[lo..];
			}
		}

		internal static ReadOnlySpan<int> DurationBucketRange(int[] sortedKeys, double seconds, double tolerance) {
			int min = (int)Math.Floor(Math.Max(0d, seconds - tolerance));
			int max = (int)Math.Min(int.MaxValue, Math.Floor(seconds + tolerance));
			int start = Array.BinarySearch(sortedKeys, min);
			int end = Array.BinarySearch(sortedKeys, max);
			return sortedKeys.AsSpan()[(start < 0 ? ~start : start)..(end < 0 ? ~end : end + 1)];
		}

		// File metadata can block on an offline share. Only the grouping decision
		// is made under the merge lock. Materialize each accepted path once later.
		sealed class PendingDuplicate(FileEntry entry, float difference, Guid groupId, DuplicateFlags flags) {
			public readonly FileEntry Entry = entry;
			public Guid GroupId = groupId;
			public DuplicateItem Materialize(bool useExif) => new(Entry, difference, GroupId, flags, useExif);
		}

		internal void ScanForDuplicates() {
			if (incrementalScanActive && lastIncrementalPaths.Count == 0) {
				Duplicates.Clear();
				Logger.Instance.Info("Incremental scan: no new or changed files; duplicate comparison skipped.");
				return;
			}
			missingPHashFiles.Clear();
			var scanList = new List<FileEntry>();
			var token = cancelationTokenSource.Token;
			try {
				Logger.Instance.Info("Prepare list of items to compare...");
				int visited = 0, droppedSnapshots = 0;
				foreach (var entry in DatabaseUtils.Database) {
					if ((visited++ & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
					if (NewlyExcluded(entry.Folder) || InvalidEntryForDuplicateCheck(entry)) continue;
					if (!TryBuildCompareSnapshot(entry, Settings.UsePHashing)) {
						droppedSnapshots++;
						continue;
					}
					entry.compareIndex = scanList.Count;
					scanList.Add(entry);
				}
				if (droppedSnapshots > 0)
					Logger.Instance.Info($"Excluded {droppedSnapshots} file(s) with incomplete cached scan data (missing gray bytes for the current thumbnail positions). Rescan to repopulate.");

				if (incrementalScanActive) {
					int changedVideos = scanList.Count(entry => !entry.IsImage && lastIncrementalPaths.Contains(entry.Path));
					Logger.Instance.Info($"Incremental comparison: {changedVideos:N0} changed or recovered videos ready, " +
						$"{deferredChangedPaths.Count:N0} paths deferred.");
				}
				Logger.Instance.Info($"Scanning for duplicates in {scanList.Count:N0} files");
				InitProgress(scanList.Count);
				CompareSnapshots(scanList, token);
			}
			finally {
				// A canceled or failed scan must not pin transient arrays in the database.
				foreach (var entry in scanList) {
					entry.compareGray = null;
					entry.comparePHashes = null;
				}
			}
		}

		void CompareSnapshots(List<FileEntry> scanList, CancellationToken token) {
			var duplicateDict = new Dictionary<string, PendingDuplicate>();
			var groupRepresentatives = new Dictionary<Guid, FileEntry>();
			var groupMembers = new Dictionary<Guid, List<PendingDuplicate>>();
			int mergesBlocked = 0;
			const int bucketActivationThreshold = 5000;
			const int largeBucketThreshold = 400;
			var images = new ComparisonCandidates();
			var videos = new ComparisonCandidates();
			var changed = incrementalScanActive ? new bool[scanList.Count] : null;
			// Duration tolerance is independent of the candidate pair. Precompute it once
			// per row instead of re-evaluating the settings for every dense video pair.
			// The comparison phase treats settings as a snapshot, just like the existing
			// candidate buckets and thumbnail snapshots built above.
			var durationSeconds = new double[scanList.Count];
			var durationTolerances = new double[scanList.Count];
			// A blacklist match requires both endpoints. Mark possible endpoints
			// with a bounded hash table. Collisions only add exact checks. The
			// implicit retain-both rule needs just one marked path.
			const byte explicitPair = 1, retentionVariant = 2;
			var exclusions = new byte[scanList.Count];
			var pairsAtStart = PairBlacklist;
			int originalCount = pairsAtStart.Count;
			bool indexPairs = originalCount > 0 && originalCount <= 131072 &&
				pairsAtStart.Comparer == EqualityComparer<PathPair>.Default;
			int slots = indexPairs ? (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(originalCount * 32, 256, 1 << 20)) : 0;
			var endpoints = indexPairs ? new System.Collections.BitArray(slots) : null;
			int Slot(string path) => PathComparer.ForCurrentPlatform.GetHashCode(path) & (slots - 1);
			if (endpoints != null) {
				int visitedPairs = 0;
				foreach (var pair in pairsAtStart) {
					if ((visitedPairs++ & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
					endpoints[Slot(pair.First)] = endpoints[Slot(pair.Second)] = true;
				}
			}
			foreach (var entry in scanList) {
				if ((entry.compareIndex & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
				if (originalCount > 0 && (endpoints == null || endpoints[Slot(entry.Path)]))
					exclusions[entry.compareIndex] |= explicitPair;
				if (RetentionVariantPairFilter.IsMarkedVariantPath(entry.Path))
					exclusions[entry.compareIndex] |= retentionVariant;
				bool isChanged = changed != null && lastIncrementalPaths.Contains(entry.Path);
				if (changed != null) changed[entry.compareIndex] = isChanged;
				durationSeconds[entry.compareIndex] = entry.IsImage ? 0d : entry.mediaInfo!.Duration.TotalSeconds;
				durationTolerances[entry.compareIndex] = entry.IsImage
					? 0d
					: Settings.GetDurationToleranceSeconds(durationSeconds[entry.compareIndex]);
				(entry.IsImage ? images : videos).Add(entry, isChanged);
			}

			var videoBuckets = new Dictionary<int, ComparisonCandidates>();
			if (videos.All.Count >= bucketActivationThreshold) {
				foreach (var entry in videos.All) {
					if ((entry.compareIndex & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
					int key = (int)Math.Floor(entry.mediaInfo!.Duration.TotalSeconds);
					if (!videoBuckets.TryGetValue(key, out var bucket))
						videoBuckets.Add(key, bucket = new());
					bucket.Add(entry, changed?[entry.compareIndex] == true);
				}
			}
			int[] keys = videoBuckets.Keys.Order().ToArray();
			int[] changedKeys = changed == null ? [] : keys.Where(k => videoBuckets[k].HasChanges).ToArray();
			var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Settings.MaxDegreeOfParallelism };

			void MergeDuplicate(FileEntry entry, FileEntry compItem, float difference, DuplicateFlags flags) {
				lock (duplicateDict) {
					bool foundBase = duplicateDict.TryGetValue(entry.Path, out PendingDuplicate? existingBase);
					bool foundComp = duplicateDict.TryGetValue(compItem.Path, out PendingDuplicate? existingComp);

					if (foundBase && foundComp) {
						//this happens with 4+ identical items:
						//first, 2+ duplicate groups are found independently, they are merged in this branch
						if (existingBase!.GroupId != existingComp!.GroupId) {
							// Before merging two groups, verify that the representative
							// of each group is similar to the other group's representative.
							// This prevents daisy-chain merging where a single bridging
							// pair pulls two unrelated groups together.
							if (groupRepresentatives.TryGetValue(existingBase.GroupId, out var repBase) &&
								groupRepresentatives.TryGetValue(existingComp.GroupId, out var repComp) &&
								!MatchesForGrouping(repBase, repComp)) {
								mergesBlocked++;
								return; // Representatives aren't similar — don't merge.
							}
							Guid groupID = existingComp!.GroupId;
							List<PendingDuplicate> baseMembers = groupMembers[existingBase.GroupId];
							foreach (PendingDuplicate dup in groupMembers[groupID]) {
								dup.GroupId = existingBase.GroupId;
								baseMembers.Add(dup);
							}
							groupMembers.Remove(groupID);
							// Keep the representative of the absorbing group; remove the merged one.
							groupRepresentatives.Remove(groupID);
						}
					}
					else if (foundBase) {
						// New item joining an existing group — verify it matches the representative.
						if (groupRepresentatives.TryGetValue(existingBase!.GroupId, out var rep) &&
							!MatchesForGrouping(rep, compItem)) {
							mergesBlocked++;
							return;
						}
						var newItem = new PendingDuplicate(compItem, difference, existingBase!.GroupId, flags);
						if (duplicateDict.TryAdd(compItem.Path, newItem))
							groupMembers[existingBase.GroupId].Add(newItem);
					}
					else if (foundComp) {
						// New item joining an existing group — verify it matches the representative.
						if (groupRepresentatives.TryGetValue(existingComp!.GroupId, out var rep) &&
							!MatchesForGrouping(rep, entry)) {
							mergesBlocked++;
							return;
						}
						var newItem = new PendingDuplicate(entry, difference, existingComp!.GroupId, flags);
						if (duplicateDict.TryAdd(entry.Path, newItem))
							groupMembers[existingComp.GroupId].Add(newItem);
					}
					else {
						var groupId = Guid.NewGuid();
						var compDup = new PendingDuplicate(compItem, difference, groupId, flags);
						var entryDup = new PendingDuplicate(entry, difference, groupId, DuplicateFlags.None);
						duplicateDict.TryAdd(compItem.Path, compDup);
						duplicateDict.TryAdd(entry.Path, entryDup);
						groupMembers[groupId] = new List<PendingDuplicate> { compDup, entryDup };
						groupRepresentatives[groupId] = entry;
					}
				}
			}


			void CompareEntry(FileEntry entry, ComparisonCandidates? linear, int row) {
				pauseTokenSource.WaitWhilePaused(token);
				bool changedOnly = changed != null && !changed[entry.compareIndex];
				byte entryMask = exclusions[entry.compareIndex];
				bool image = entry.IsImage;
				double seconds = durationSeconds[entry.compareIndex];
				double tolerance = image ? 0 : durationTolerances[entry.compareIndex];
				byte[]?[]? flippedGray = null;
				ulong?[]? flippedHashes = null;
				int visited = 0;

				if (linear != null) {
					CompareRange(changedOnly ? linear.After(entry.compareIndex, true) :
						CollectionsMarshal.AsSpan(linear.All)[(row + 1)..]);
				}
				else {
					// Traverse only populated seconds, in the same ascending order as
					// the original range. The other endpoint may have a tighter bound.
					foreach (int key in DurationBucketRange(changedOnly ? changedKeys : keys, seconds, tolerance)) {
						if ((visited++ & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
						if (NewlyExcluded(entry.Folder)) break;
						CompareRange(videoBuckets[key].After(entry.compareIndex, changedOnly));
					}
				}
				pauseTokenSource.WaitWhilePaused(token);
				IncrementProgress(entry.Path);

				void CompareRange(ReadOnlySpan<FileEntry> candidates) {
					foreach (var other in candidates) {
						if ((visited++ & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
						if (NewlyExcluded(entry.Folder)) break;
						if (NewlyExcluded(other.Folder)) continue;

						if (!image) {
							double otherSeconds = durationSeconds[other.compareIndex];
							double allowed = Math.Min(tolerance, durationTolerances[other.compareIndex]);
							if (Math.Abs(seconds - otherSeconds) > allowed) continue;
						}
						if (Settings.FolderMatchMode == FolderMatchMode.SameFolderOnly &&
							!SameFolderAtDepth(entry.Folder, other.Folder, Settings.SameFolderDepth)) continue;
						if (Settings.FolderMatchMode == FolderMatchMode.DifferentFolderOnly &&
							SameFolderAtDepth(entry.Folder, other.Folder, Settings.SameFolderDepth)) continue;
						byte otherMask = exclusions[other.compareIndex];
						bool checkEarly = ((entryMask | otherMask) & retentionVariant) != 0 ||
							(entryMask & otherMask & explicitPair) != 0 ||
							!ReferenceEquals(PairBlacklist, pairsAtStart) || PairBlacklist.Count != originalCount;
						if (checkEarly && IsPairBlacklisted(entry.Path, other.Path)) continue;

						bool duplicate = CheckIfDuplicate(entry, null, null, other, out float difference, boundImage: true);
						DuplicateFlags flags = DuplicateFlags.None;
						if (Settings.CompareHorizontallyFlipped) {
							if (flippedGray == null) {
								flippedGray = CreateFlippedGrayBytes(entry);
								if (!image) flippedHashes = VisualStructureUtils.ComputePHashes(flippedGray);
							}
							if (CheckIfDuplicate(entry, flippedGray, flippedHashes, other, out float flippedDifference, boundImage: true) &&
								(!duplicate || flippedDifference < difference)) {
								flags = DuplicateFlags.Flipped;
								duplicate = true;
								difference = flippedDifference;
							}
						}
						// Recheck hits skipped by the index in case pairs changed
						// without changing the total count during comparison.
						if (!duplicate || (!checkEarly && IsPairBlacklisted(entry.Path, other.Path))) continue;
						if (Settings.ExcludeHardLinks && entry.FileSize == other.FileSize &&
							(image || entry.mediaInfo!.Duration == other.mediaInfo!.Duration) &&
							HardLinkUtils.AreSameFile(entry.Path, other.Path)) continue;
						MergeDuplicate(entry, other, difference, flags);
					}
				}
			}

			void CompareLinear(ComparisonCandidates entries) {
				if (entries.All.Count >= largeBucketThreshold)
					Parallel.For(0, entries.All.Count, options, i => CompareEntry(entries.All[i], entries, i));
				else
					for (int i = 0; i < entries.All.Count; i++)
						CompareEntry(entries.All[i], entries, i);
			}

			CompareLinear(images);
			if (videoBuckets.Count == 0)
				CompareLinear(videos);
			else {
				Parallel.ForEach(videoBuckets.Values.Where(b => b.All.Count < largeBucketThreshold), options, bucket => {
					foreach (var entry in bucket.All)
						CompareEntry(entry, null, 0);
				});
				foreach (var bucket in videoBuckets.Values.Where(b => b.All.Count >= largeBucketThreshold))
					Parallel.For(0, bucket.All.Count, options, i => CompareEntry(bucket.All[i], null, 0));
			}

			pauseTokenSource.WaitWhilePaused(token);
			if (mergesBlocked > 0)
				Logger.Instance.Info($"Group merge validation: blocked {mergesBlocked} merge(s) where group representatives were not similar");
			if (missingPHashFiles.Count > 0)
				Logger.Instance.Info($"pHash comparison: {missingPHashFiles.Count} file(s) had missing pHash data and were skipped in pHash comparisons. Delete the database (or rescan with 'Always retry failed sampling') to recompute.");

			// Parallel reads, stable publication order for majority-pruning ties.
			var pending = duplicateDict.Values.ToArray();
			var rows = new DuplicateItem[pending.Length];
			options.MaxDegreeOfParallelism = Settings.MaxDegreeOfParallelism < 0
				? Math.Min(4, Environment.ProcessorCount) : Math.Min(4, Settings.MaxDegreeOfParallelism);
			Parallel.For(0, rows.Length, options, i => {
				pauseTokenSource.WaitWhilePaused(token);
				rows[i] = pending[i].Materialize(Settings.UseExifCreationDate);
			});
			pauseTokenSource.WaitWhilePaused(token);
			Duplicates = new HashSet<DuplicateItem>(rows);
			PruneExcludedResults(highlight: false);
			// Old members may be mutually excluded but each match a new video.
			// Validate the compatible subgroups so those exclusions cannot vote down a real match.
			if (incrementalScanActive) ApplyPairBlacklistToGroups();
			SplitDaisyChainGroups(duplicateDict, token);
		}

		bool MatchesForGrouping(FileEntry first, FileEntry second) {
			if (CheckIfDuplicate(first, null, null, second, out _)) return true;
			if (!Settings.CompareHorizontallyFlipped) return false;
			var flipped = CreateFlippedGrayBytes(first);
			return CheckIfDuplicate(first, flipped, first.IsImage ? null : VisualStructureUtils.ComputePHashes(flipped), second, out _);
		}


		/// <summary>
		/// Phase 2 comparison: find pairs where a shorter video is a partial clip of a longer one,
		/// using audio fingerprint sliding-window matching.  Results are added to Duplicates.
		/// The comparison loop runs in parallel; grouping is applied sequentially afterward.
		/// </summary>
		void ScanForPartialDuplicates() {
			if (incrementalScanActive && lastIncrementalPaths.Count == 0)
				return;
			var token = cancelationTokenSource.Token;
			pauseTokenSource.WaitWhilePaused(token);
			Logger.Instance.Info("Partial clip detection: building fingerprint index...");

			// Build a quick lookup for paths already covered by visual duplicate groups.
			var alreadyGrouped = new HashSet<string>(
				Duplicates.Select(d => d.Path),
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

			// Collect eligible videos: not an image, has a usable fingerprint, not already grouped.
			// Exclude silent/all-zero fingerprints: they Hamming-match any other silent track
			// at 100% and produce meaningless partial-clip groups. Older scan databases written
			// before this check may still contain all-zero fingerprints, so filter at read time.
			var videos = DatabaseUtils.Database
				.Where(e => !e.invalid && !e.IsImage && !NewlyExcluded(e.Folder) &&
						!e.Flags.Has(EntryFlags.SilentAudioTrack) &&
						e.AudioFingerprint != null && e.AudioFingerprint.Length >= 2 &&
						!IsSilentFingerprint(e.AudioFingerprint) &&
						!alreadyGrouped.Contains(e.Path))
				.OrderByDescending(e => e.mediaInfo?.Duration ?? TimeSpan.Zero)
				.ToList();

			if (videos.Count < 2) {
				Logger.Instance.Info("Partial clip detection: fewer than 2 eligible videos, skipping.");
				return;
			}

			Logger.Instance.Info($"Partial clip detection: comparing {videos.Count} video(s) (fingerprint blocks: min={videos.Min(e => e.AudioFingerprint!.Length)}, max={videos.Max(e => e.AudioFingerprint!.Length)})...");

			float simThreshold = (float)Settings.PartialClipSimilarityThreshold;

			var durations = videos.Select(v => (v.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds).ToArray();
			int[] all = Enumerable.Range(0, videos.Count).ToArray();
			bool[]? changed = incrementalScanActive ? videos.Select(v => lastIncrementalPaths.Contains(v.Path)).ToArray() : null;
			int[] changedIndices = changed == null ? [] : all.Where(i => changed[i]).ToArray();

			// Only the first (longest) matching source can claim each clip. Keep
			// the lowest source index independently of worker completion order.
			var matches = new ConcurrentDictionary<int, (int sourceIdx, int clipIdx, float sim, int offsetSec)>();
			long pairsChecked = 0, matchesFound = 0;

			Parallel.For(0, videos.Count - 1,
				new ParallelOptions {
					CancellationToken = token,
					MaxDegreeOfParallelism = Settings.MaxDegreeOfParallelism
				},
				i => {
					pauseTokenSource.WaitWhilePaused(token);
					FileEntry source = videos[i];
					double sourceSec = durations[i];
					if (sourceSec < 1.0) return;
					var indices = changed != null && !changed[i] ? changedIndices : all;
					int visited = 0;
					foreach (int j in PartialClipRange(indices, durations, sourceSec, Settings.PartialClipMinRatio)) {
						if ((visited++ & 63) == 0) pauseTokenSource.WaitWhilePaused(token);
						if (NewlyExcluded(source.Folder)) break;
						FileEntry clip = videos[j];
						if (NewlyExcluded(clip.Folder) || IsPairBlacklisted(source.Path, clip.Path)) continue;

						// Fingerprint block sanity (each block ≈ 1 second)
						uint[] fpSource = source.AudioFingerprint!;
						uint[] fpClip = clip.AudioFingerprint!;
						if (fpClip.Length >= fpSource.Length) continue;

						Interlocked.Increment(ref pairsChecked);
						var (sim, offsetSec) = SlidingWindowCompare(fpClip, fpSource, simThreshold, pauseTokenSource, token);

						if (sim >= simThreshold) {
							Interlocked.Increment(ref matchesFound);
							matches.AddOrUpdate(j, static (_, match) => match,
								static (_, old, match) => old.sourceIdx < match.sourceIdx ? old : match,
								(sourceIdx: i, clipIdx: j, sim, offsetSec));
						}
					}
				});

			// --- Sequential phase: build groups from matches (preserving longest-source-first order) ---
			// A clip is kept with its first (longest) matching source. Sources whose only
			// candidate clips are already claimed are skipped entirely - adding them would
			// produce singleton groups in the result list.
			pauseTokenSource.WaitWhilePaused(token);
			var assignments = AssignPartialClipGroups(matches.Values);

			// Optional visual gate: drop pairs that match audio but differ visually at the
			// matched offset (e.g. videos sharing a backing track but otherwise unrelated).
			// Uses pHash when Settings.UsePHashing is on, else 32x32 grayscale percentage diff.
			if (Settings.PartialClipRequireVisualMatch && assignments.Count > 0) {
				int beforeCount = assignments.Count;
				int dropped = 0;
				var verified = new ConcurrentBag<(int, int, float, int, Guid)>();
				Parallel.ForEach(assignments, new ParallelOptions {
					CancellationToken = token,
					MaxDegreeOfParallelism = ResolveGatherParallelism(
						Settings.MaxDegreeOfParallelism == -1 ? Math.Min(4, Environment.ProcessorCount) : Settings.MaxDegreeOfParallelism,
						Settings.HardwareAccelerationMode)
				}, a => {
					pauseTokenSource.WaitWhilePaused(token);
					if (NewlyExcluded(videos[a.sourceIdx].Folder) || NewlyExcluded(videos[a.clipIdx].Folder)) return;
					bool pass = VerifyPartialClipVisually(videos[a.sourceIdx], videos[a.clipIdx], a.offsetSec, out float visualSim);
					if (pass) {
						verified.Add(a);
					}
					else {
						Interlocked.Increment(ref dropped);
						if (Settings.ExtendedFFToolsLogging)
							Logger.Instance.Info($"[Partial] Visual gate dropped {System.IO.Path.GetFileName(videos[a.clipIdx].Path)} in {System.IO.Path.GetFileName(videos[a.sourceIdx].Path)}: visualSim={visualSim:P1} (threshold {Settings.PartialClipVisualThreshold:P0})");
					}
				});
				assignments = verified.OrderBy(a => a.Item1).ThenBy(a => a.Item2).ToList();
				Logger.Instance.Info($"Partial clip detection: visual gate kept {assignments.Count}/{beforeCount} assignment(s), dropped {dropped}");
			}

			var addedSources = new HashSet<int>();

			foreach (var (si, ci, sim, offsetSec, groupId) in assignments) {
				pauseTokenSource.WaitWhilePaused(token);
				FileEntry source = videos[si];
				FileEntry clip = videos[ci];
				if (NewlyExcluded(source.Folder) || NewlyExcluded(clip.Folder)) continue;

				if (Settings.ExtendedFFToolsLogging)
					Logger.Instance.Info($"[Partial] {System.IO.Path.GetFileName(clip.Path)} in {System.IO.Path.GetFileName(source.Path)}: sim={sim:P1} @ {offsetSec}s (threshold {Settings.PartialClipSimilarityThreshold:P0}, fp {clip.AudioFingerprint!.Length}/{source.AudioFingerprint!.Length} blocks)");

				if (addedSources.Add(si))
					Duplicates.Add(new DuplicateItem(source, 0f, groupId, DuplicateFlags.None));

				Duplicates.Add(new DuplicateItem(clip, 1f - sim, groupId, DuplicateFlags.PartialClip) {
					PartialClipOffset = TimeSpan.FromSeconds(offsetSec)
				});
			}

			Logger.Instance.Info($"Partial clip detection: checked {pairsChecked} pair(s), found {matchesFound} candidate match(es), formed {assignments.Count} clip-source assignment(s).");
		}

		/// <summary>
		/// On-demand visual check for a partial-clip candidate. Decodes 1-3 frames from the
		/// clip and the source at the matched audio offset and compares them. Returns true
		/// when the average similarity meets <see cref="Settings.PartialClipVisualThreshold"/>,
		/// or when no frames could be sampled (in which case audio alone decides). Uses pHash
		/// when <see cref="Settings.UsePHashing"/> is enabled, otherwise grayscale percent diff.
		/// </summary>
		bool VerifyPartialClipVisually(FileEntry source, FileEntry clip, int offsetSec, out float visualSim) {
			visualSim = 0f;
			double sourceSec = (source.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
			double clipSec = (clip.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
			if (sourceSec <= 0 || clipSec <= 0) return true;

			// Sample times in clip-local seconds. Avoid the very edges so intros/outros
			// (often black or text-only) don't dominate the result.
			var clipTimes = new List<double>(3);
			if (clipSec >= 9.0) {
				clipTimes.Add(clipSec * 0.25);
				clipTimes.Add(clipSec * 0.50);
				clipTimes.Add(clipSec * 0.75);
			}
			else if (clipSec >= 3.0) {
				clipTimes.Add(clipSec * 0.33);
				clipTimes.Add(clipSec * 0.66);
			}
			else {
				clipTimes.Add(clipSec * 0.5);
			}

			bool useP = Settings.UsePHashing;
			double threshold = Settings.PartialClipVisualThreshold;
			int comparisons = 0;
			float simSum = 0f;

			// Collect the usable sample times first so each file is decoded in a single
			// batched session instead of one decoder open per frame.
			var srcSampleTimes = new List<double>(clipTimes.Count);
			var clipSampleTimes = new List<double>(clipTimes.Count);
			foreach (double t in clipTimes) {
				double srcAt = offsetSec + t;
				if (srcAt >= sourceSec - 0.1 || t >= clipSec - 0.1) continue;
				srcSampleTimes.Add(srcAt);
				clipSampleTimes.Add(t);
			}
			if (srcSampleTimes.Count == 0) return true;

			byte[]?[] srcFrames = FfmpegEngine.GetGrayFrames(source.Path, srcSampleTimes, Settings.ExtendedFFToolsLogging, cancelationTokenSource.Token);
			pauseTokenSource.WaitWhilePaused(cancelationTokenSource.Token);
			byte[]?[] clipFrames = FfmpegEngine.GetGrayFrames(clip.Path, clipSampleTimes, Settings.ExtendedFFToolsLogging, cancelationTokenSource.Token);

			for (int i = 0; i < srcSampleTimes.Count; i++) {
				byte[]? srcFrame = srcFrames[i];
				byte[]? clipFrame = clipFrames[i];
				if (srcFrame == null || clipFrame == null) continue;

				float pairSim;
				if (useP) {
					ulong hSrc = pHash.PerceptualHash.ComputePHashFromGray32x32(srcFrame);
					ulong hClip = pHash.PerceptualHash.ComputePHashFromGray32x32(clipFrame);
					pHash.PHashCompare.IsDuplicateByPercent(hSrc, hClip, out pairSim, threshold, strict: true);
				}
				else {
					float diff = GrayBytesUtils.PercentageDifference(srcFrame, clipFrame);
					pairSim = 1f - diff;
				}
				simSum += pairSim;
				comparisons++;
			}

			if (comparisons == 0) return true;
			visualSim = simSum / comparisons;
			return visualSim >= threshold;
		}

		// The selected indices (all or changed-only) are in descending duration
		// order. Divide as in the original checks to preserve threshold rounding.
		internal static ReadOnlySpan<int> PartialClipRange(int[] indices, double[] seconds, double source, double minRatio) {
			int lo = 0, hi = indices.Length;
			while (lo < hi) {
				int mid = lo + (hi - lo) / 2;
				if (seconds[indices[mid]] / source >= 0.95) lo = mid + 1;
				else hi = mid;
			}
			int first = lo;
			hi = indices.Length;
			while (lo < hi) {
				int mid = lo + (hi - lo) / 2;
				double clip = seconds[indices[mid]];
				if (clip < 1.0 || clip / source < minRatio) hi = mid;
				else lo = mid + 1;
			}
			return indices.AsSpan(first, lo - first);
		}

		/// <summary>
		/// Resolves overlapping partial-clip matches into deterministic group assignments.
		/// Matches are processed in (sourceIdx ASC, clipIdx ASC) order - since callers sort
		/// videos by duration descending, this means each clip is bound to the longest
		/// source that contains it. Subsequent matches for an already-assigned clip are
		/// dropped, and their would-be source is omitted unless it has unclaimed clips of
		/// its own. This prevents singleton groups in the output.
		/// </summary>
		internal static List<(int sourceIdx, int clipIdx, float sim, int offsetSec, Guid groupId)>
			AssignPartialClipGroups(IEnumerable<(int sourceIdx, int clipIdx, float sim, int offsetSec)> matches) {
			var sourceGroupId = new Dictionary<int, Guid>();
			var assignedClips = new HashSet<int>();
			var assignments = new List<(int, int, float, int, Guid)>();

			foreach (var (si, ci, sim, offsetSec) in matches.OrderBy(m => m.sourceIdx).ThenBy(m => m.clipIdx)) {
				if (!assignedClips.Add(ci)) continue;

				if (!sourceGroupId.TryGetValue(si, out Guid groupId)) {
					groupId = Guid.NewGuid();
					sourceGroupId[si] = groupId;
				}
				assignments.Add((si, ci, sim, offsetSec, groupId));
			}
			return assignments;
		}

		/// <summary>
		/// Slides <paramref name="shorter"/> over <paramref name="longer"/> and returns the
		/// best average Hamming similarity (0–1) and the offset (in seconds / blocks) at which
		/// it occurs.  Uses SIMD-accelerated XOR where available and skips offsets early when
		/// the accumulated Hamming distance already exceeds what could beat the current best.
		/// </summary>
		/// <param name="minSim">Minimum similarity the caller cares about (e.g. the user threshold).
		/// Offsets that cannot reach this value are skipped via early exit.</param>
		internal static (float similarity, int offsetBlocks) SlidingWindowCompare(
			uint[] shorter, uint[] longer, float minSim = 0f, PauseTokenSource? pause = null, CancellationToken token = default) {
			int lenS = shorter.Length;
			int lenL = longer.Length;
			int maxOffset = lenL - lenS;
			int totalBitsCapacity = lenS * 32;

			float bestSim = 0f;
			int bestOffset = 0;

			for (int offset = 0; offset <= maxOffset; offset++) {
				if ((offset & 63) == 0) {
					token.ThrowIfCancellationRequested();
					pause?.WaitWhilePaused(token);
				}
				// The maximum number of differing bits we can tolerate and still
				// beat the current best (or the caller's minimum threshold).
				int maxAllowedBits = (int)((1f - Math.Max(bestSim, minSim)) * totalBitsCapacity);

				int totalBits = 0;
				// Keep checks outside the SIMD loop. Very long clips still yield
				// within a single offset, even for nearly identical fingerprints.
				const int chunk = 32768;
				for (int start = 0; start < lenS; start += chunk) {
					if (start != 0) {
						token.ThrowIfCancellationRequested();
						pause?.WaitWhilePaused(token);
					}
					totalBits += HammingDistance(shorter, longer, start, offset,
						Math.Min(chunk, lenS - start), maxAllowedBits - totalBits);
					if (totalBits > maxAllowedBits) break;
				}

				if (totalBits > maxAllowedBits)
					continue; // early exit triggered inside HammingDistance

				float sim = 1f - (float)totalBits / totalBitsCapacity;
				if (sim > bestSim) {
					bestSim = sim;
					bestOffset = offset;
					if (bestSim == 1f) break;
				}
			}

			return (bestSim, bestOffset);
		}

		/// <summary>
		/// Computes the Hamming distance (total differing bits) between
		/// <paramref name="a"/>[0..len) and <paramref name="b"/>[offset..offset+len).
		/// Uses 256-bit or 128-bit SIMD for the XOR when hardware support is available.
		/// Returns early (with a value &gt; <paramref name="maxAllowedBits"/>) when the
		/// running total exceeds the budget, avoiding unnecessary work on non-matching offsets.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static int HammingDistance(uint[] a, uint[] b, int start, int offset, int len, int maxAllowedBits) {
			int totalBits = 0;
			int k = 0;

			// --- Vector256 path (8 × uint per iteration) ---
			if (Vector256.IsHardwareAccelerated && len >= 8) {
				ref uint aRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(a), start);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), start + offset);

				for (; k + 8 <= len; k += 8) {
					var va = Vector256.LoadUnsafe(ref aRef, (nuint)k);
					var vb = Vector256.LoadUnsafe(ref bRef, (nuint)k);
					// Popcount over 64-bit lanes: half the PopCount calls of per-uint
					// counting. (Vector256.PopCount still has no hardware path here.)
					var xored = (va ^ vb).AsUInt64();

					totalBits += BitOperations.PopCount(xored.GetElement(0))
							   + BitOperations.PopCount(xored.GetElement(1))
							   + BitOperations.PopCount(xored.GetElement(2))
							   + BitOperations.PopCount(xored.GetElement(3));

					if (totalBits > maxAllowedBits) return totalBits;
				}
			}
			// --- Vector128 path (4 × uint per iteration, e.g. ARM NEON) ---
			else if (Vector128.IsHardwareAccelerated && len >= 4) {
				ref uint aRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(a), start);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), start + offset);

				for (; k + 4 <= len; k += 4) {
					var va = Vector128.LoadUnsafe(ref aRef, (nuint)k);
					var vb = Vector128.LoadUnsafe(ref bRef, (nuint)k);
					var xored = (va ^ vb).AsUInt64();

					totalBits += BitOperations.PopCount(xored.GetElement(0))
							   + BitOperations.PopCount(xored.GetElement(1));

					if (totalBits > maxAllowedBits) return totalBits;
				}
			}

			// --- Scalar remainder ---
			for (; k < len; k++) {
				totalBits += BitOperations.PopCount(a[start + k] ^ b[start + offset + k]);
			}

			return totalBits;
		}

		internal sealed class SimilarityGraph : IDisposable {
			readonly ulong[]? bits;
			readonly FileStream? mappedFile;
			readonly System.IO.MemoryMappedFiles.MemoryMappedFile? memoryMap;
			readonly System.IO.MemoryMappedFiles.MemoryMappedViewAccessor? mapped;
			readonly int[] degrees;
			internal bool UsesDisk => mapped != null;

			internal SimilarityGraph(int count, long memoryLimit = 64L * 1024 * 1024) {
				degrees = new int[count];
				long words = ((long)count * (count - 1) / 2 + 63) / 64;
				if (words <= memoryLimit / sizeof(ulong) && words <= Array.MaxLength) {
					bits = new ulong[words];
					return;
				}
				// A temporary file backs the same exact graph for exceptional groups.
				// Mapping the whole file avoids reserving this many bytes of GC heap.
				FileStream? file = null;
				System.IO.MemoryMappedFiles.MemoryMappedFile? mapping = null;
				System.IO.MemoryMappedFiles.MemoryMappedViewAccessor? view = null;
				try {
					file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
						FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
					file.SetLength(checked(words * sizeof(ulong)));
					mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
						file, null, words * sizeof(ulong), System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite,
						HandleInheritability.None, leaveOpen: true);
					view = mapping.CreateViewAccessor();
					mappedFile = file;
					memoryMap = mapping;
					mapped = view;
				}
				catch {
					view?.Dispose();
					mapping?.Dispose();
					file?.Dispose();
					throw;
				}
			}

			public void Dispose() {
				mapped?.Dispose();
				memoryMap?.Dispose();
				mappedFile?.Dispose();
			}

			static long Edge(int a, int b) {
				if (a < b) (a, b) = (b, a);
				return (long)a * (a - 1) / 2 + b;
			}

			public void Connect(int a, int b) {
				long index = Edge(a, b);
				ulong mask = 1UL << (int)(index & 63);
				if (bits != null) bits[index >> 6] |= mask;
				else {
					// Reverse both endpoints for sequential writes in the i<j loop.
					index = Edge(degrees.Length - a - 1, degrees.Length - b - 1);
					long offset = (index >> 6) * sizeof(ulong);
					mapped!.Write(offset, mapped.ReadUInt64(offset) | (1UL << (int)(index & 63)));
				}
				degrees[a]++;
				degrees[b]++;
			}

			public bool Connected(int a, int b) {
				if (a == b) return true;
				long index = bits != null ? Edge(a, b) : Edge(degrees.Length - a - 1, degrees.Length - b - 1);
				ulong word = bits != null ? bits[index >> 6] : mapped!.ReadUInt64((index >> 6) * sizeof(ulong));
				return (word & (1UL << (int)(index & 63))) != 0;
			}

			// The first pass starts with the degrees counted while building the graph.
			// For each disjoint pruned component, count its internal edges once.
			// Keep list order stable so ties remove the same first member as before.
			public List<int> Prune(List<int> active, bool component, PauseTokenSource pause, CancellationToken token) {
				if (component) {
					foreach (int index in active) degrees[index] = 0;
					for (int i = 0; i < active.Count; i++) {
						pause.WaitWhilePaused(token);
						for (int j = 0; j < i; j++) {
							if (!Connected(active[i], active[j])) continue;
							degrees[active[i]]++;
							degrees[active[j]]++;
						}
					}
				}
				var removed = new List<int>();
				while (active.Count >= 2) {
					pause.WaitWhilePaused(token);
					int worst = 0;
					for (int i = 1; i < active.Count; i++)
						if (degrees[active[i]] < degrees[active[worst]]) worst = i;
					int index = active[worst];
					if (degrees[index] >= active.Count / 2) break;
					removed.Add(index);
					active.RemoveAt(worst);
					foreach (int other in active)
						if (Connected(index, other)) degrees[other]--;
				}
				return removed;
			}
		}

		/// <summary>
		/// Post-processes duplicate groups to break apart "daisy chains" where transitive
		/// merging created groups containing items that aren't actually similar to each other.
		/// For each group with 3+ members, builds a pairwise similarity graph, then
		/// iteratively prunes members that are similar to fewer than half the group.
		/// Pruned items are re-clustered into their own groups if they still have matches.
		/// </summary>
		void SplitDaisyChainGroups(Dictionary<string, PendingDuplicate> matches, CancellationToken token) {
			// Group duplicates by GroupId; only process groups with 3+ members.
			var groups = Duplicates
				.GroupBy(d => d.GroupId)
				.Where(g => g.Count() >= 3)
				.ToList();

			if (groups.Count == 0) return;

			int groupsSplit = 0;
			int itemsRemoved = 0;

			foreach (var group in groups) {
				pauseTokenSource.WaitWhilePaused(token);
				var members = group.ToList();
				int n = members.Count;

				// The merge table links only accepted paths to validated snapshots.
				// No lookup over every non-duplicate database record is necessary.
				var entries = new FileEntry[n];
				for (int i = 0; i < n; i++)
					entries[i] = matches[members[i].Path].Entry;

				using var graph = new SimilarityGraph(n);
				for (int i = 0; i < n; i++) {
					pauseTokenSource.WaitWhilePaused(token);
					for (int j = i + 1; j < n; j++) {
						if ((j & 255) == 0) pauseTokenSource.WaitWhilePaused(token);
						if (!IsPairBlacklisted(entries[i].Path, entries[j].Path) &&
							MatchesForGrouping(entries[i], entries[j]))
							graph.Connect(i, j);
					}
				}

				var active = new List<int>(Enumerable.Range(0, n));
				var pruned = graph.Prune(active, false, pauseTokenSource, token);
				if (pruned.Count == 0) continue;

				groupsSplit++;

				// Assign a new GroupId to the surviving core group (if 2+ members remain).
				if (active.Count >= 2) {
					var coreGroupId = Guid.NewGuid();
					foreach (int idx in active)
						members[idx].GroupId = coreGroupId;
				}
				else {
					// Core collapsed to a single item — remove it too.
					foreach (int idx in active) {
						Duplicates.Remove(members[idx]);
						itemsRemoved++;
					}
					active.Clear();
				}

				// Re-cluster pruned items among themselves: form groups from connected
				// components using the same similarity matrix.
				var visited = new HashSet<int>();
				foreach (int seed in pruned) {
					if (visited.Contains(seed)) continue;
					var component = new List<int>();
					var queue = new Queue<int>();
					queue.Enqueue(seed);
					visited.Add(seed);
					while (queue.Count > 0) {
						pauseTokenSource.WaitWhilePaused(token);
						int cur = queue.Dequeue();
						component.Add(cur);
						foreach (int other in pruned) {
							if (!visited.Contains(other) && graph.Connected(cur, other)) {
								visited.Add(other);
								queue.Enqueue(other);
							}
						}
					}

					if (component.Count >= 2) {
						// Recursively validate this sub-group too: apply the same
						// majority-pruning before accepting it.
						var subActive = component;
						foreach (int removed in graph.Prune(subActive, true, pauseTokenSource, token)) {
							Duplicates.Remove(members[removed]);
							itemsRemoved++;
						}

						if (subActive.Count >= 2) {
							var subGroupId = Guid.NewGuid();
							foreach (int idx in subActive)
								members[idx].GroupId = subGroupId;
						}
						else {
							foreach (int idx in subActive) {
								Duplicates.Remove(members[idx]);
								itemsRemoved++;
							}
						}
					}
					else {
						// Single pruned item with no matches among other pruned items.
						Duplicates.Remove(members[component[0]]);
						itemsRemoved++;
					}
				}
			}

			if (groupsSplit > 0)
				Logger.Instance.Info($"Daisy-chain validation: split {groupsSplit} group(s), removed {itemsRemoved} singleton item(s)");
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		bool IsPairBlacklisted(string firstPath, string secondPath) =>
			RetentionVariantPairFilter.ShouldKeepBoth(firstPath, secondPath) ||
			PairBlacklist.Count > 0 && PairBlacklist.Contains(new PathPair(firstPath, secondPath));

		void ApplyPairBlacklistToGroups() {
			if (Duplicates.Count == 0) return;
			if (PairBlacklist.Count == 0 &&
				!Duplicates.Any(item => RetentionVariantPairFilter.IsMarkedVariantPath(item.Path))) return;
			var rebuilt = new HashSet<DuplicateItem>();
			int splitGroups = 0;
			foreach (var group in Duplicates.GroupBy(item => item.GroupId)) {
				var members = group.ToList();
				var compatible = PairBlacklistFilter.EnumerateCompatibleGroups(
					members.Select(item => item.Path).ToList(), PairBlacklist, cancelationTokenSource.Token);
				bool unchanged = false;
				foreach (var subgroup in compatible) {
					if (subgroup.Count == members.Count) {
						rebuilt.UnionWith(members);
						unchanged = true;
						break;
					}
					if (subgroup.Count < 2) continue;
					var subgroupId = Guid.NewGuid();
					foreach (int index in subgroup)
						rebuilt.Add(members[index].CloneForGroup(subgroupId));
				}
				if (!unchanged) splitGroups++;
			}
			Duplicates = rebuilt;
			if (splitGroups > 0)
				Logger.Instance.Info($"Pair exclusions: split {splitGroups} group(s) into conflict-free compatible subgroups");
		}

		void LogGroupStatistics() {
			var groupSizes = Duplicates
				.GroupBy(d => d.GroupId)
				.Select(g => g.Count())
				.ToList();
			if (groupSizes.Count == 0) return;
			int totalItems = groupSizes.Sum();
			int maxSize = groupSizes.Max();
			double avgSize = groupSizes.Average();
			int groupsOver5 = groupSizes.Count(s => s > 5);
			int groupsOver10 = groupSizes.Count(s => s > 10);
			Logger.Instance.Info($"Group statistics: {groupSizes.Count} groups, {totalItems} items, " +
				$"avg size {avgSize:F1}, max size {maxSize}, " +
				$"groups with >5 items: {groupsOver5}, >10 items: {groupsOver10}");
		}

		public async Task CleanupDatabase() {
			await Task.Run(() => {
				DatabaseUtils.CleanupDatabase();
			});
			DatabaseCleaned?.Invoke(this, new EventArgs());
		}
		public static void ClearDatabase() => DatabaseUtils.ClearDatabase();
		public static bool ExportDataBaseToJson(string jsonFile, JsonSerializerOptions options) => DatabaseUtils.ExportDatabaseToJson(jsonFile, options);
		public static bool ImportDataBaseFromJson(string jsonFile, JsonSerializerOptions options) => DatabaseUtils.ImportDatabaseFromJson(jsonFile, options);

		/// <summary>
		/// Extracts a single JPEG thumbnail from a video or image file on demand.
		/// Intended for web endpoints that need higher resolution than the default 100px scan thumbnails.
		/// </summary>
		/// <param name="filePath">Absolute path to the media file.</param>
		/// <param name="position">Seek position (ignored for images).</param>
		/// <param name="maxWidth">Target width in pixels. 0 = original resolution.</param>
		/// <returns>JPEG bytes, or null on failure.</returns>
		public static byte[]? ExtractThumbnailJpeg(string filePath, TimeSpan position, int maxWidth = 0, int jpegQuality = 0) =>
			ExtractThumbnailJpeg(filePath, position, maxWidth, jpegQuality, CancellationToken.None);

		internal static byte[]? ExtractThumbnailJpeg(string filePath, TimeSpan position, int maxWidth, int jpegQuality, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

			bool isImage = IsImageExtension(Path.GetExtension(filePath));
			return FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = filePath,
				Position = isImage ? TimeSpan.Zero : position,
				GrayScale = 0,
				Fullsize = (byte)(maxWidth == 0 ? 1 : 0),
				MaxWidth = maxWidth,
				JpegQuality = jpegQuality,
				SoftwareDecodeOnly = isImage,
			}, false, token);
		}

		internal static bool IsImageExtension(string ext) =>
			FileUtils.ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Whether an item should be (re)processed for thumbnails. Items with no thumbnails
		/// load on first pass; items whose sole image is the NoThumbnailImage placeholder
		/// represent a prior extraction failure and must remain eligible for explicit retry,
		/// otherwise a "Load thumbnails for group" click silently no-ops on the very items
		/// the user is trying to recover (issue #748).
		/// </summary>
		internal static bool ShouldRetryThumbnails(DuplicateItem item, byte[]? placeholder, int requiredWidth = 0) {
			if (item.HasPackedThumbnail != null && !item.HasPackedThumbnail()) return true;
			if (item.ImageList == null || item.ImageList.Count == 0) {
				if (item.HasPackedThumbnail == null) return true;
			}
			else if (placeholder != null && item.ImageList.Count == 1 && ReferenceEquals(item.ImageList[0], placeholder)) return true;
			// Explicit reloads also refresh thumbnails extracted at a smaller width than
			// the current setting (issue #777). Width 0 = unknown (older backups) — those
			// stay as-is rather than forcing a re-extract of everything.
			if (requiredWidth > 0 && item.ThumbnailWidth > 0 && item.ThumbnailWidth < requiredWidth) return true;
			return false;
		}

		/// <summary>
		/// The frame sample positions are populated during scan setup. When results are restored
		/// from a saved backup without running a scan, the list is empty, so video thumbnail
		/// re-extraction would sample zero frames and yield placeholders only (issue #775).
		/// Rebuild it on demand from the configured thumbnail count.
		/// </summary>
		internal void EnsureThumbnailPositions() {
			if (positionList.Count > 0) return;
			float positionCounter = 0f;
			for (int i = 0; i < Settings.ThumbnailCount; i++) {
				positionCounter += 1.0F / (Settings.ThumbnailCount + 1);
				positionList.Add(positionCounter);
			}
		}

		readonly SemaphoreSlim thumbnailPass = new(1, 1);
		readonly object thumbnailGate = new();
		CancellationTokenSource thumbnailSession = new();

		// Cancel and drain both automatic and explicit jobs before a GUI provider switch.
		// Canceled jobs never publish completion or trigger a backup for a newer scan.
		internal async Task CancelThumbnailWorkAsync() {
			CancellationTokenSource prior;
			lock (thumbnailGate) {
				prior = thumbnailSession;
				thumbnailSession = new();
			}
			prior.Cancel();
			await thumbnailPass.WaitAsync();
			thumbnailPass.Release();
			prior.Dispose();
		}

		public Task RetrieveThumbnailsForItems(IEnumerable<DuplicateItem> items) =>
			RetrieveThumbnailsForItems(items, CancellationToken.None);

		internal Task RetrieveThumbnailsForItems(IEnumerable<DuplicateItem> items, CancellationToken cancellationToken) =>
			RunThumbnailPassAsync(items, automatic: false, cancellationToken);

		internal Task RetrieveIncrementalThumbnails(IEnumerable<DuplicateItem> items, CancellationToken cancellationToken) =>
			RunThumbnailPassAsync(items, automatic: false, cancellationToken, incremental: true);

		public async void RetrieveThumbnails() {
			try { await RunThumbnailPassAsync(Duplicates, automatic: true, cancelationTokenSource.Token); }
			catch (OperationCanceledException) { }
			catch (Exception ex) { Logger.Instance.Info($"Thumbnail loading failed: {ex.Message}"); }
		}

		async Task RunThumbnailPassAsync(IEnumerable<DuplicateItem> items, bool automatic, CancellationToken cancellationToken, bool incremental = false) {
			cancellationToken.ThrowIfCancellationRequested();
			var snapshot = items.ToArray();
			EnsureThumbnailPositions();
			var positions = positionList.ToArray();
			int width = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;
			bool checkPath = Settings.IncludeNonExistingFiles;
			bool extendedLogging = Settings.ExtendedFFToolsLogging;
			int parallelism = Settings.MaxDegreeOfParallelism == -1 ? Math.Min(4, Environment.ProcessorCount) : Settings.MaxDegreeOfParallelism;
			CancellationTokenSource linked;
			lock (thumbnailGate)
				linked = CancellationTokenSource.CreateLinkedTokenSource(thumbnailSession.Token, cancellationToken);
			using (linked) {
				var token = linked.Token;
				try {
					await thumbnailPass.WaitAsync(token);
					try {
						var timer = Stopwatch.StartNew();
						int loaded = 0, placeholders = 0, skippedMissing = 0, done = 0, shortBatches = 0;
						long lastProgress = 0;
						// Batch duplicate paths together. Release each file's JPEGs as soon as
						// its consumers finish instead of holding the whole pass in a dictionary.
						var groups = await Task.Run(() => snapshot.Where(item => {
							token.ThrowIfCancellationRequested();
							return ShouldRetryThumbnails(item, NoThumbnailImage, automatic ? 0 : width);
						}).GroupBy(item => item.Path, PathComparer.ForCurrentPlatform).ToArray(), token);
						int total = groups.Sum(g => g.Count());
						Logger.Instance.Info($"Thumbnail loading: starting for {total} item(s), {groups.Length} distinct paths.");
						await Parallel.ForEachAsync(groups, new ParallelOptions {
							CancellationToken = token, MaxDegreeOfParallelism = parallelism
						}, (group, workerToken) => {
							foreach (var copies in group.GroupBy(item => (item.IsImage, item.Duration))) {
								workerToken.ThrowIfCancellationRequested();
								var entry = copies.First();
								var images = new List<byte[]>();
								var stamps = new List<TimeSpan>();
								bool missing = checkPath && !File.Exists(entry.Path);
								if (missing)
									Interlocked.Add(ref skippedMissing, copies.Count());
								else if (entry.IsImage) {
									var image = ExtractThumbnailJpeg(entry.Path, TimeSpan.Zero, width, 0, workerToken);
									if (image is not { Length: > 0 }) {
										Logger.Instance.Info($"Failed loading image from file: '{entry.Path}'.");
										continue;
									}
									images.Add(image);
								}
								else {
									var times = Array.ConvertAll(positions, p => TimeSpan.FromSeconds(
										MediaInfo.SampleSeconds(entry.Duration.TotalSeconds, p, entry.Fps)));
									byte[][]? batch = null;
									if (incremental && entry.Duration.TotalSeconds is > 0 and < 1) {
										batch = FfmpegEngine.TryShortPreviewBatch(entry.Path, times, width, workerToken);
										if (batch != null) Interlocked.Increment(ref shortBatches);
									}
									if (batch == null && entry.CanBatchPreview)
										batch = FfmpegEngine.TryVideoBatch(entry.Path, times, false, width, workerToken);
									for (int j = 0; j < times.Length; j++) {
										workerToken.ThrowIfCancellationRequested();
										var image = batch?[j] ?? FfmpegEngine.ExtractThumbnailJpeg(entry.Path, times[j], width,
											extendedLogging, cancellationToken: workerToken);
										if (image is not { Length: > 0 }) {
											Logger.Instance.Info($"Failed extracting thumbnail at {times[j]} for '{entry.Path}', skipping that position.");
											continue;
										}
										images.Add(image);
										stamps.Add(times[j]);
									}
								}
								int actualWidth = images.Count == 0 ? 0 : width;
								if (actualWidth != 0) Interlocked.Add(ref loaded, copies.Count());
								else if (NoThumbnailImage != null) {
									images.Add(NoThumbnailImage);
									stamps.Add(TimeSpan.Zero);
									Interlocked.Add(ref placeholders, copies.Count());
								}
								foreach (var copy in copies) {
									workerToken.ThrowIfCancellationRequested();
									copy.ThumbnailWidth = actualWidth;
									copy.SetThumbnails(new(images), new(stamps), workerToken);
								}
							}
							int current = Interlocked.Add(ref done, group.Count());
							long now = timer.ElapsedMilliseconds, previous = Volatile.Read(ref lastProgress);
							if (automatic && (current == total || now - previous >= 300) &&
								Interlocked.CompareExchange(ref lastProgress, now, previous) == previous)
								ThumbnailProgress?.Invoke(current, total);
							return ValueTask.CompletedTask;
						});
						token.ThrowIfCancellationRequested();
						if (shortBatches != 0) Logger.Instance.TryInfo($"Incremental previews: {shortBatches} short video(s) decoded once.");
						Logger.Instance.Info($"Thumbnail loading complete: {loaded} loaded, {placeholders} placeholder, {skippedMissing} skipped (missing on disk) in {timer.Elapsed.TotalSeconds:F1}s.");
						if (automatic) ThumbnailsRetrieved?.Invoke(this, EventArgs.Empty);
					}
					finally { thumbnailPass.Release(); }
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested) { }
			}
		}
		static bool GetGrayBytesFromImage(
			FileEntry imageFile,
			bool useExifIfAvailable,
			bool extendedLogging,
			CancellationToken cancellationToken = default) {
			try {
				cancellationToken.ThrowIfCancellationRequested();
				// Decode through FFmpeg — the same pipeline videos use — so image and video
				// gray bytes share identical grayscale conversion and scaling.
				byte[]? grayBytes;
				int width, height;
				if (!FfmpegEngine.TryGetImageInfoAndGrayBytes(
					imageFile.Path, out grayBytes, out width, out height,
					extendedLogging, cancellationToken)) {
					// CLI fallback: dimensions via ffprobe, gray bytes via an FFmpeg process.
					MediaInfo? info = FFProbeEngine.GetMediaInfo(
						imageFile.Path, extendedLogging, cancellationToken);
					var stream = info?.Streams?.FirstOrDefault(s => s.Width > 0 && s.Height > 0);
					width = stream?.Width ?? 0;
					height = stream?.Height ?? 0;
					grayBytes = FfmpegEngine.GetThumbnail(new FfmpegSettings {
						File = imageFile.Path,
						Position = TimeSpan.Zero,
						GrayScale = 1,
						SoftwareDecodeOnly = true,
					}, extendedLogging, cancellationToken);
				}

				if (grayBytes == null) {
					imageFile.Flags.Set(EntryFlags.ThumbnailError);
					return false;
				}

				imageFile.mediaInfo = new MediaInfo {
					Streams = new[] {
							new MediaInfo.StreamInfo {Height = height, Width = width}
						}
				};

				// Extract EXIF capture date if enabled
				if (useExifIfAvailable) {
					if (ExifReader.TryGetDateTaken(imageFile.Path, out DateTime exifDate)) {
						imageFile.DateCreated = exifDate;
					}
					else {
						// HEIC/HEIF carry the date in the container instead; read it via FFprobe.
						string ext = Path.GetExtension(imageFile.Path);
						if (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
							ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)) {
							var creationTime = FFProbeEngine.GetCreationTime(
								imageFile.Path, cancellationToken);
							if (creationTime.HasValue)
								imageFile.DateCreated = creationTime.Value;
						}
					}
				}

				if (!GrayBytesUtils.VerifyGrayScaleValues(grayBytes)) {
					imageFile.Flags.Set(EntryFlags.TooDark);
					Logger.Instance.Info($"ERROR: Graybytes too dark of: {imageFile.Path}");
					return false;
				}

				lock (DatabaseUtils.SyncRoot)
					imageFile.grayBytes.Add(0, grayBytes);
				return true;
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception ex) {
				Logger.Instance.Info(
					$"Exception, file: {imageFile.Path}, reason: {ex.Message}, stacktrace {ex.StackTrace}");
				imageFile.Flags.Set(EntryFlags.ThumbnailError);
				return false;
			}
		}

		internal void HighlightBestMatches() {
			// One pass per group: find the best value per metric and mark every item
			// that ties it. Equivalent to the previous sort-and-walk-ties logic, but
			// without re-filtering the whole duplicate set per item and re-sorting per
			// metric, which was quadratic in the number of results.
			foreach (var group in Duplicates.GroupBy(d => d.GroupId)) {
				List<DuplicateItem> items = group.ToList();
				// Groups are homogeneous: images are only ever compared with images.
				bool isImage = items[0].IsImage;

				if (!isImage) {
					TimeSpan bestDuration = items.Max(d => d.Duration);
					foreach (DuplicateItem d in items)
						if (d.Duration == bestDuration) d.IsBestDuration = true;
				}

				long bestSize = items.Min(d => d.SizeLong);
				foreach (DuplicateItem d in items)
					if (d.SizeLong == bestSize) d.IsBestSize = true;

				if (!isImage) {
					float bestFps = items.Max(d => d.Fps);
					foreach (DuplicateItem d in items)
						if (d.Fps == bestFps) d.IsBestFps = true;

					decimal bestBitRate = items.Max(d => d.BitRateKbs);
					foreach (DuplicateItem d in items)
						if (d.BitRateKbs == bestBitRate) d.IsBestBitRateKbs = true;

					int bestAudioSampleRate = items.Max(d => d.AudioSampleRate);
					foreach (DuplicateItem d in items)
						if (d.AudioSampleRate == bestAudioSampleRate) d.IsBestAudioSampleRate = true;

					decimal bestAudioBitRate = items.Max(d => d.AudioBitRateKbs);
					foreach (DuplicateItem d in items)
						if (d.AudioBitRateKbs == bestAudioBitRate) d.IsBestAudioBitRateKbs = true;

					int bestHdrRank = items.Max(d => d.HdrFormatRank);
					foreach (DuplicateItem d in items)
						if (d.HdrFormatRank == bestHdrRank) d.IsBestHdrFormat = true;
				}

				int bestFrameSize = items.Max(d => d.FrameSizeInt);
				foreach (DuplicateItem d in items)
					if (d.FrameSizeInt == bestFrameSize) d.IsBestFrameSize = true;
			}
		}

		public void Pause() {
			if (!isScanning || pauseTokenSource.IsPaused) return;
			Logger.Instance.Info("Scan paused by user");
			ElapsedTimer.Stop();
			SearchTimer.Stop();
			pauseTokenSource.IsPaused = true;

		}

		public void Resume() {
			if (!isScanning || pauseTokenSource.IsPaused != true) return;
			Logger.Instance.Info("Scan resumed by user");
			ElapsedTimer.Start();
			SearchTimer.Start();
			pauseTokenSource.IsPaused = false;
		}

		public void Stop() {
			if (pauseTokenSource.IsPaused)
				Resume();
			Logger.Instance.Info("Scan stopped by user");
			if (isScanning)
				cancelationTokenSource.Cancel();
		}
	}
}
