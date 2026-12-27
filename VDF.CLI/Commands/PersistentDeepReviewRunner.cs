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

using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	/// <summary>
	/// Durable full-pair review runner. Source media is read once per file and all
	/// extracted evidence is saved locally before pair decisions are calculated.
	/// </summary>
	internal sealed class PersistentDeepReviewRunner : IDeepReviewRunner {
		internal const int AlgorithmVersion = 2;
		internal const string CompletedStatus = "completed";
		internal const string MissingStatus = "missing";
		internal const string UnavailableStatus = "unavailable";
		internal const string ErrorStatus = "error";
		internal const string DecodeFailureReason = "FFmpeg could not decode all 21 review frames.";
		const string ManifestFileName = "run.manifest.json";
		const string FilesCheckpointName = "files.jsonl";
		const string PairsCheckpointName = "pairs.jsonl";
		const string ReviewCsvName = "pair-review.csv";
		const string BlacklistFileName = "BlacklistedPairs.json";
		const string SourceBlacklistSnapshotName = "source-BlacklistedPairs.json";
		const string ReviewedPackageName = "CurrentResults-deep-reviewed.zip";
		static readonly double[] SampleFractions = Enumerable.Range(1, VideoReviewFeatureCache.FrameCount)
			.Select(index => index / (double)(VideoReviewFeatureCache.FrameCount + 1)).ToArray();
		static readonly UTF8Encoding Utf8NoBom = new(false);

		public async Task<int> RunAsync(DeepReviewPlan plan, CancellationToken cancellationToken) {
			Directory.CreateDirectory(plan.OutputDirectory.FullName);
			string featuresDirectory = plan.FeatureCacheDirectory?.FullName ??
				Path.Combine(plan.OutputDirectory.FullName, "features");
			var cache = new VideoReviewFeatureCache(featuresDirectory);
			LongTermReviewDecisionStore? decisionStore = plan.DecisionStore == null
				? null : new LongTermReviewDecisionStore(plan.DecisionStore.FullName);
			string filesCheckpoint = Path.Combine(plan.OutputDirectory.FullName, FilesCheckpointName);
			string pairsCheckpoint = Path.Combine(plan.OutputDirectory.FullName, PairsCheckpointName);
			string manifestPath = Path.Combine(plan.OutputDirectory.FullName, ManifestFileName);
			string inputHash = await ComputePackageSha256Async(plan, cancellationToken);
			string sourceBlacklistPath = Path.Combine(
				plan.Input.DirectoryName ?? string.Empty, BlacklistFileName);
			string sourceBlacklistHash = File.Exists(sourceBlacklistPath)
				? await ComputeSha256Async(sourceBlacklistPath, cancellationToken)
				: "MISSING";
			string aiCheckpointPath = Path.Combine(plan.Input.DirectoryName ?? string.Empty,
				Path.GetFileNameWithoutExtension(plan.Input.Name) + ".ai-review.jsonl");
			var aiCheckpointRecords = await JsonlCheckpointStore.LoadLastWinsAsync(
				aiCheckpointPath, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry,
				entry => new PathPair(entry.PathA, entry.PathB), comparer: null,
				compact: false, cancellationToken);
			var aiResults = aiCheckpointRecords.ToDictionary(pair => pair.Key, pair => pair.Value.Result);
			bool manifestExists = File.Exists(manifestPath);
			var manifest = LoadManifest(manifestPath);
			if (manifestExists && manifest == null) {
				Console.Error.WriteLine("Existing run.manifest.json is unreadable; no evidence was changed.");
				return 1;
			}
			if (manifest != null && (manifest.AlgorithmVersion != AlgorithmVersion ||
				!manifest.InputPackageSha256.Equals(inputHash, StringComparison.OrdinalIgnoreCase) ||
				manifest.SourceBlacklistSha256.Length > 0 &&
				!manifest.SourceBlacklistSha256.Equals(sourceBlacklistHash, StringComparison.OrdinalIgnoreCase))) {
				Console.Error.WriteLine(
					"Existing deep-review output belongs to a different package, source blacklist, or algorithm.");
				Console.Error.WriteLine("Choose a new --output-dir; no existing evidence was changed.");
				return 1;
			}

			manifest ??= new DeepReviewManifest {
				AlgorithmVersion = AlgorithmVersion,
				InputPackage = plan.Input.FullName,
				InputPackageSha256 = inputHash,
				SourceBlacklistSha256 = sourceBlacklistHash,
				TotalFiles = plan.Candidates.SelectMany(candidate => new[] {
					candidate.First.Path, candidate.Second.Path
				}).Distinct(PathComparer.ForCurrentPlatform).Count(),
				TotalPairs = plan.Candidates.Count,
				CreatedAtUtc = DateTimeOffset.UtcNow,
				UpdatedAtUtc = DateTimeOffset.UtcNow
			};
			manifest.SchemaVersion = 2;
			manifest.SourceBlacklistSha256 = sourceBlacklistHash;
			string sourceBlacklistSnapshotPath = Path.Combine(
				plan.OutputDirectory.FullName, SourceBlacklistSnapshotName);
			HashSet<PathPair> sourceExclusions;
			try {
				sourceExclusions = await PrepareSourceBlacklistSnapshotAsync(
					sourceBlacklistPath, sourceBlacklistSnapshotPath, sourceBlacklistHash, cancellationToken);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) {
				Console.Error.WriteLine($"Source BlacklistedPairs.json could not be snapshotted and validated: {ex.Message}");
				return 1;
			}
			manifest.SourceBlacklistPairs = sourceExclusions.Count;
			await WriteManifestAsync(manifestPath, manifest, cancellationToken);
			var priorFileRecords = await JsonlCheckpointStore.LoadLastWinsAsync(
				filesCheckpoint, CheckpointJsonContext.Default.DeepReviewFileRecord,
				record => record.Path, PathComparer.ForCurrentPlatform,
				compact: true, cancellationToken);
			var priorPairRecords = await JsonlCheckpointStore.LoadLastWinsAsync(
				pairsCheckpoint, CheckpointJsonContext.Default.DeepReviewPairRecord,
				record => new PathPair(record.PathA, record.PathB), comparer: null,
				compact: true, cancellationToken);
			LongTermReviewDecisionLoadResult history;
			try {
				history = decisionStore == null
					? new()
					: await LongTermReviewDecisionStore.LoadCurrentWithStatsAsync(decisionStore.DecisionPath, cancellationToken);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
				Console.Error.WriteLine($"Long-term decision store could not be read: {ex.Message}");
				return 1;
			}

			var itemsByPath = plan.Candidates.SelectMany(candidate => new[] { candidate.First, candidate.Second })
				.GroupBy(item => item.Path, PathComparer.ForCurrentPlatform)
				.ToDictionary(group => group.Key, group => group.First(), PathComparer.ForCurrentPlatform);
			var candidatesByPath = plan.Candidates.SelectMany(candidate => new[] {
				(Path: candidate.First.Path, candidate.GroupId),
				(Path: candidate.Second.Path, candidate.GroupId)
			}).GroupBy(value => value.Path, PathComparer.ForCurrentPlatform)
				.ToDictionary(group => group.Key, group => group.First().GroupId, PathComparer.ForCurrentPlatform);
			var currentIdentities = new ConcurrentDictionary<string, VideoReviewFileIdentity>(PathComparer.ForCurrentPlatform);
			var unavailableFiles = new ConcurrentDictionary<string, string>(PathComparer.ForCurrentPlatform);
			var failedFiles = new ConcurrentDictionary<string, string>(PathComparer.ForCurrentPlatform);
			var driveGate = new DriveConcurrencyGate();
			int completedFeatureFiles = 0;

			await using (var fileStream = new FileStream(filesCheckpoint, FileMode.Append, FileAccess.Write,
				FileShare.Read, 64 * 1024, FileOptions.Asynchronous))
			await using (var fileWriter = new StreamWriter(fileStream, Utf8NoBom) { AutoFlush = true }) {
				using var writerGate = new SemaphoreSlim(1, 1);
				var paths = InterleavePathsByStorage(itemsByPath.Keys);
				int processedFiles = 0;
				await Parallel.ForEachAsync(paths, new ParallelOptions {
					CancellationToken = cancellationToken,
					MaxDegreeOfParallelism = Math.Max(plan.Workers, Math.Min(8, plan.Workers * 2))
				}, async (path, token) => {
					DeepReviewFileRecord record;
					bool persistRecord;
					VideoReviewFileIdentity? identity = null;
					try {
						var file = new FileInfo(path);
						await using (var identityLease = await driveGate.AcquireAsync([path], token))
							identity = VideoReviewFileIdentity.FromFile(file, AlgorithmVersion);
						currentIdentities[path] = identity;
						VideoReviewFeatureCacheEntry? entry = cache.Load(identity);
						if (entry != null && priorFileRecords.TryGetValue(path, out var priorRecord) &&
							IsCurrent(priorRecord, identity)) {
							record = priorRecord;
							// A shared cache can be selected when resuming an older job. Keep
							// the job checkpoint's paths pointed at the cache actually used by
							// this run so the exported evidence remains directly viewable.
							string cacheFile = cache.GetCacheFilePath(identity);
							string contactSheetFile = cache.GetContactSheetFilePath(identity);
							persistRecord = !String.Equals(record.CacheFile, cacheFile,
								StringComparison.OrdinalIgnoreCase) ||
								!String.Equals(record.ContactSheetFile, contactSheetFile,
								StringComparison.OrdinalIgnoreCase);
							if (persistRecord) {
								record.CacheFile = cacheFile;
								record.ContactSheetFile = contactSheetFile;
							}
						}
						else if (entry == null && priorFileRecords.TryGetValue(path, out var priorUnavailable) &&
							CanReuseUnavailable(priorUnavailable, identity)) {
							unavailableFiles[path] = priorUnavailable.FailureReason;
							if (priorUnavailable.Status == UnavailableStatus) {
								record = priorUnavailable;
								persistRecord = false;
							}
							else {
								record = CreateUnavailableFileRecord(candidatesByPath[path], itemsByPath[path],
									path, identity, priorUnavailable.FailureReason, UnavailableStatus);
								persistRecord = true;
							}
						}
						else {
							if (entry == null) {
								await using var lease = await driveGate.AcquireAsync([path], token);
								entry = await ExtractFeaturesAsync(itemsByPath[path], identity, token);
								cache.Save(entry);
							}
							record = CreateFileRecord(
								candidatesByPath[path], itemsByPath[path], identity, entry, cache, CompletedStatus, string.Empty);
							persistRecord = true;
						}
						if (record.Status == CompletedStatus)
							Interlocked.Increment(ref completedFeatureFiles);
					}
					catch (Exception ex) when (IsHandledFileFailure(ex)) {
						string status = ClassifyFileFailure(ex);
						if (status == ErrorStatus) {
							failedFiles[path] = ex.Message;
							record = CreateFailedFileRecord(
								candidatesByPath[path], itemsByPath[path], path, ex.Message);
						}
						else {
							unavailableFiles[path] = ex.Message;
							record = CreateUnavailableFileRecord(candidatesByPath[path], itemsByPath[path],
								path, identity, ex.Message, status);
						}
						persistRecord = true;
					}
					if (persistRecord) {
						await writerGate.WaitAsync(token);
						try {
							await WriteJsonValueAsync(fileWriter, record, CheckpointJsonContext.Default.DeepReviewFileRecord, token);
						}
						finally {
							writerGate.Release();
						}
					}
					int done = Interlocked.Increment(ref processedFiles);
					if (done == paths.Count || done % 100 == 0)
						Console.Error.WriteLine($"Persisted {done:N0}/{paths.Count:N0} video feature set(s)...");
				});
			}

			var pairRecords = new ConcurrentDictionary<PathPair, DeepReviewPairRecord>();
			var migrations = new List<DeepReviewPairRecord>();
			var longTermPairRecords = history.Records;
			foreach (DeepReviewPairCandidate candidate in plan.Candidates) {
				if (priorPairRecords.TryGetValue(candidate.Pair, out var localRecord) &&
					IsCurrent(localRecord, currentIdentities, unavailableFiles, failedFiles) &&
					CanReusePairDecision(localRecord)) {
					var updated = UseCurrentGroup(candidate, localRecord);
					pairRecords[candidate.Pair] = updated;
					if (decisionStore != null && (!longTermPairRecords.TryGetValue(candidate.Pair, out var existing) ||
						!SameDecision(updated, existing)))
						migrations.Add(updated);
				}
				else if (longTermPairRecords.TryGetValue(candidate.Pair, out var longTermRecord) &&
					IsCurrent(longTermRecord, currentIdentities, unavailableFiles, failedFiles) &&
					CanReusePairDecision(longTermRecord)) {
					pairRecords[candidate.Pair] = UseCurrentGroup(candidate, longTermRecord);
				}
			}

			const int batchSize = 64;
			int replacements = 0, written = 0;
			async Task PersistDecisions(IReadOnlyList<DeepReviewPairRecord> batch, CancellationToken token) {
				await LongTermReviewDecisionStore.AppendAsync(decisionStore!.DecisionPath, batch, token);
				written += batch.Count;
				foreach (var value in batch)
					if (longTermPairRecords.ContainsKey(new PathPair(value.PathA, value.PathB))) replacements++;
			}

			await using (var pairStream = new FileStream(pairsCheckpoint, FileMode.Append, FileAccess.Write,
				FileShare.Read, 64 * 1024, FileOptions.Asynchronous))
			await using (var pairWriter = new StreamWriter(pairStream, Utf8NoBom) { AutoFlush = true }) {
				using var writerGate = new SemaphoreSlim(1, 1);
				var pending = plan.Candidates.Where(candidate => !pairRecords.ContainsKey(candidate.Pair)).ToList();
				int completed = plan.Candidates.Count - pending.Count;
				if (completed > 0)
					Console.Error.WriteLine($"Resumed {completed:N0} current pair decision(s).");
				var batch = new List<DeepReviewPairRecord>(batchSize);
				async Task CommitBatch(CancellationToken token) {
					if (batch.Count == 0) return;
					// The local checkpoint remains line-flushed for restart. Acknowledge
					// the batch only after the cross-run store has flushed to disk.
					if (decisionStore != null) await PersistDecisions(batch, token);
					int prior = completed;
					completed += batch.Count;
					batch.Clear();
					if (completed == plan.Candidates.Count || completed / 1000 != prior / 1000)
						Console.Error.WriteLine($"Reviewed {completed:N0}/{plan.Candidates.Count:N0} pair(s)...");
				}
				await Parallel.ForEachAsync(pending, new ParallelOptions {
						CancellationToken = cancellationToken,
						MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
					}, async (candidate, token) => {
						aiResults.TryGetValue(candidate.Pair, out AiUpscaleDetectionResult? aiResult);
						DeepReviewPairRecord record = ReviewPair(
							candidate, cache, currentIdentities, unavailableFiles, failedFiles, aiResult);
						pairRecords[candidate.Pair] = record;
						await writerGate.WaitAsync(token);
						try {
							await WriteJsonValueAsync(pairWriter, record, CheckpointJsonContext.Default.DeepReviewPairRecord, token);
							batch.Add(record);
							if (batch.Count == batchSize) await CommitBatch(token);
						}
						finally {
							writerGate.Release();
						}
					});
				await CommitBatch(cancellationToken);
			}

			// Append-only checkpoints are ideal while work is in progress, but the final
			// reviewed package must be consumable by ordinary JSONL tools without applying
			// our last-wins recovery rule. Atomically retain exactly one current value per
			// file and pair before embedding the evidence in the ZIP. Rewriting the pair
			// checkpoint from the current inventory also materializes decisions reused
			// from the global store in this job's package.
			await JsonlCheckpointStore.LoadLastWinsAsync(
				filesCheckpoint, CheckpointJsonContext.Default.DeepReviewFileRecord,
				record => record.Path, PathComparer.ForCurrentPlatform,
				compact: true, cancellationToken);
			var orderedRecords = plan.Candidates.Select(candidate => pairRecords[candidate.Pair]).ToList();
			await RewritePairCheckpointAsync(pairsCheckpoint, orderedRecords, cancellationToken);

			if (decisionStore != null) {
				foreach (var batch in migrations.Chunk(batchSize))
					await PersistDecisions(batch, cancellationToken);
				if (NeedsDecisionCompaction(history, written, replacements))
					await decisionStore.CompactDecisionsAsync(cancellationToken);
				var requiredQueueEntries = plan.Candidates
					.Where(candidate => !pairRecords[candidate.Pair].AppliedAsExclusion &&
						!sourceExclusions.Contains(candidate.Pair))
					.OrderBy(candidate => GetManualQueuePriority(pairRecords[candidate.Pair]))
					.ThenBy(candidate => candidate.Pair.First, StringComparer.OrdinalIgnoreCase)
					.ThenBy(candidate => candidate.Pair.Second, StringComparer.OrdinalIgnoreCase)
					.Select(candidate => CreateManualQueueEntry(
						candidate, pairRecords[candidate.Pair], cache, currentIdentities))
					.ToList();
				var queueResult = await decisionStore.EnsureManualReviewQueueEntriesAsync(
					requiredQueueEntries, cancellationToken);
				Console.Error.WriteLine($"Manual review queue: added or refreshed={queueResult.AddedEntries}, " +
					$"removed={queueResult.RemovedEntries}, total={queueResult.FinalEntryCount}.");
			}

			var newExclusions = orderedRecords.Where(record => record.AppliedAsExclusion)
				.Select(record => new PathPair(record.PathA, record.PathB)).ToHashSet();
			var exclusions = new HashSet<PathPair>(sourceExclusions);
			exclusions.UnionWith(newExclusions);
			string blacklistPath = Path.Combine(plan.OutputDirectory.FullName, BlacklistFileName);
			await PairBlacklistStore.SaveAsync(blacklistPath, exclusions, cancellationToken);
			string csvPath = Path.Combine(plan.OutputDirectory.FullName, ReviewCsvName);
			await WriteCsvAsync(csvPath, orderedRecords, cancellationToken);
			int completedPairCount = orderedRecords.Count(record => record.Status == CompletedStatus);
			int unavailablePairCount = orderedRecords.Count(record => record.Status == UnavailableStatus);
			int failedPairCount = orderedRecords.Count(record => record.Status == ErrorStatus);
			bool reviewComplete = IsTerminalReview(
				manifest.TotalFiles, completedFeatureFiles, unavailableFiles.Count, failedFiles.Count,
				manifest.TotalPairs, completedPairCount, unavailablePairCount, failedPairCount);
			manifest.CompletedFiles = completedFeatureFiles;
			manifest.UnavailableFiles = unavailableFiles.Count;
			manifest.FailedFiles = failedFiles.Count;
			manifest.CompletedPairs = completedPairCount;
			manifest.UnavailablePairs = unavailablePairCount;
			manifest.FailedPairs = failedPairCount;
			manifest.FilteredPairs = newExclusions.Count;
			manifest.Status = reviewComplete
				? unavailableFiles.IsEmpty && unavailablePairCount == 0 ? "completed" : "completed_with_unavailable"
				: "incomplete";
			await WriteManifestAsync(manifestPath, manifest, cancellationToken);

			string finalInputHash = await ComputePackageSha256Async(plan, cancellationToken);
			string finalSourceBlacklistHash = File.Exists(sourceBlacklistPath)
				? await ComputeSha256Async(sourceBlacklistPath, cancellationToken)
				: "MISSING";
			if (!finalInputHash.Equals(inputHash, StringComparison.OrdinalIgnoreCase) ||
				!finalSourceBlacklistHash.Equals(sourceBlacklistHash, StringComparison.OrdinalIgnoreCase)) {
				manifest.Status = "source_changed";
				await WriteManifestAsync(manifestPath, manifest, cancellationToken);
				Console.Error.WriteLine("The v16 package or source pair blacklist changed during review; " +
					"no reviewed package was published.");
				return 1;
			}

			string reviewedPackagePath = Path.Combine(plan.OutputDirectory.FullName, ReviewedPackageName);
			string reviewedPackageTempPath = Path.Combine(plan.OutputDirectory.FullName,
				$".{ReviewedPackageName}.{Guid.NewGuid():N}.tmp");
			var additionalFiles = new Dictionary<string, string> {
						["review/run.manifest.json"] = manifestPath,
						["review/files.jsonl"] = filesCheckpoint,
						["review/pairs.jsonl"] = pairsCheckpoint,
						["review/pair-review.csv"] = csvPath,
						["review/BlacklistedPairs.json"] = blacklistPath,
						["review/source-BlacklistedPairs.json"] = sourceBlacklistSnapshotPath
					};
			if (File.Exists(aiCheckpointPath))
				additionalFiles["review/ai-review-v16.jsonl"] = aiCheckpointPath;
			string aiReportPath = Path.Combine(plan.Input.DirectoryName ?? string.Empty,
				Path.GetFileNameWithoutExtension(plan.Input.Name) + ".ai-review.csv");
			if (File.Exists(aiReportPath))
				additionalFiles["review/ai-review-v16.csv"] = aiReportPath;
			try {
				PackageRows.CheckDestination(plan.Input, reviewedPackagePath);
				using var package = new PackageRows(plan.Input, cancellationToken);
				package.Index();
				var retained = ResolveFalsePositivePairsCommand.Recluster(package, exclusions, new(), cancellationToken);
				await ScanResultsPackageReader.WriteUpdatedItemsAsync(
					plan.Input, new FileInfo(reviewedPackageTempPath), package.Version, retained,
					cancellationToken, additionalFiles, expectedGeneration: package.Generation);
				string postBuildInputHash = await ComputePackageSha256Async(plan, cancellationToken);
				if (!postBuildInputHash.Equals(inputHash, StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException("The source package changed while the reviewed ZIP was being built.");
				await ValidateZipAsync(reviewedPackageTempPath,
					package.HasThumbnails, cancellationToken);
				File.Move(reviewedPackageTempPath, reviewedPackagePath, overwrite: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {
				manifest.Status = "package_failed";
				await WriteManifestAsync(manifestPath, manifest, cancellationToken);
				Console.Error.WriteLine($"Reviewed package was not published: {ex.Message}");
				return 1;
			}
			finally {
				try { if (File.Exists(reviewedPackageTempPath)) File.Delete(reviewedPackageTempPath); } catch { }
			}

			Console.Error.WriteLine($"Deep review {manifest.Status}: {orderedRecords.Count:N0} pair(s), " +
				$"{newExclusions.Count:N0} new high-confidence unrelated edge(s), " +
				$"{exclusions.Count:N0} total persisted edge(s), {unavailableFiles.Count:N0} unavailable file(s), " +
				$"{unavailablePairCount:N0} unavailable pair(s), {failedFiles.Count + failedPairCount:N0} failure(s).");
			Console.Error.WriteLine($"Persistent evidence: {plan.OutputDirectory.FullName}");
			Console.Error.WriteLine($"Reviewed package: {reviewedPackagePath}");
			return reviewComplete ? 0 : 2;
		}

		static bool SameDecision(DeepReviewPairRecord a, DeepReviewPairRecord b) =>
			a.CompletedAtUtc == b.CompletedAtUtc &&
			JsonSerializer.Serialize(a, CheckpointJsonContext.Default.DeepReviewPairRecord) ==
			JsonSerializer.Serialize(b, CheckpointJsonContext.Default.DeepReviewPairRecord);

		internal static bool NeedsDecisionCompaction(LongTermReviewDecisionLoadResult history, int written, int replacements) {
			// Preserve malformed lines for explicit maintenance. Avoid rereading and
			// sorting the global history when the log has little reclaimable space.
			if (history.SkippedCorruptLines != 0) return false;
			long redundant = history.ValidRecordLines - history.Records.Count + (long)replacements;
			return redundant > 0 && (redundant >= 4096 || redundant * 10 >= (long)history.ValidRecordLines + written);
		}

		internal static bool CanReusePairDecision(DeepReviewPairRecord record) =>
			record.Status != CompletedStatus || record.Review != null;

		internal static DeepReviewPairRecord UseCurrentGroup(
			DeepReviewPairCandidate candidate, DeepReviewPairRecord record) {
			// The decision belongs to the unordered path pair, while GroupId belongs to
			// the current scan package. A pair can move between compatible groups after
			// an incremental scan, so always emit the current package's group id.
			record.GroupId = candidate.GroupId;
			if (record.Review is { } review) {
				DeepReviewExclusionDecision exclusion = DeepReviewExclusionPolicy.Evaluate(
					candidate.First, candidate.Second, review);
				record.VisualExclusionCriteriaMet = exclusion.VisualCriteriaMet;
				record.FullTimelineCoverageTrusted = exclusion.FullTimelineCoverageTrusted;
				record.HasPartialClipEvidence = exclusion.HasPartialClipEvidence;
				record.DurationRatio = exclusion.DurationRatio;
				record.EffectiveRelation = exclusion.EffectiveRelation;
				record.EffectiveDisposition = exclusion.EffectiveDisposition;
				record.ExclusionDecisionCode = exclusion.Code;
				record.ExclusionDecisionReason = exclusion.Reason;
				record.AppliedAsExclusion = exclusion.ApplyAsExclusion;
			}
			else {
				// Records without raw visual evidence cannot preserve a prior exclusion
				// or claim a relationship decision.
				record.VisualExclusionCriteriaMet = false;
				record.FullTimelineCoverageTrusted = false;
				record.HasPartialClipEvidence = false;
				record.DurationRatio = 0d;
				record.EffectiveRelation = ContentRelation.Unknown;
				record.EffectiveDisposition = PairDisposition.ManualReview;
				record.ExclusionDecisionCode = "review-evidence-missing";
				record.ExclusionDecisionReason =
					"Not applied: persisted visual review evidence is missing; the pair remains undetermined for manual review.";
				record.AppliedAsExclusion = false;
			}
			return record;
		}

		static async Task RewritePairCheckpointAsync(
			string path, IEnumerable<DeepReviewPairRecord> records,
			CancellationToken cancellationToken) {
			string tempPath = path + $".{Guid.NewGuid():N}.tmp";
			try {
				await using (var stream = new FileStream(tempPath, FileMode.CreateNew,
					FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous)) {
					foreach (DeepReviewPairRecord record in records) {
						cancellationToken.ThrowIfCancellationRequested();
						await JsonSerializer.SerializeAsync(stream, record,
							CheckpointJsonContext.Default.DeepReviewPairRecord, cancellationToken);
						await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
					}
					await stream.FlushAsync(cancellationToken);
				}
				File.Move(tempPath, path, overwrite: true);
			}
			finally {
				if (File.Exists(tempPath)) File.Delete(tempPath);
			}
		}

		static LongTermReviewQueueEntry CreateManualQueueEntry(
			DeepReviewPairCandidate candidate,
			DeepReviewPairRecord record,
			VideoReviewFeatureCache cache,
			IReadOnlyDictionary<string, VideoReviewFileIdentity> identities) {
			identities.TryGetValue(candidate.First.Path, out var firstIdentity);
			identities.TryGetValue(candidate.Second.Path, out var secondIdentity);
			return new LongTermReviewQueueEntry {
				PathA = candidate.First.Path,
				PathB = candidate.Second.Path,
				ContactSheetPathA = GetContactSheetPath(cache, candidate.First.Path, firstIdentity),
				ContactSheetPathB = GetContactSheetPath(cache, candidate.Second.Path, secondIdentity),
				FileSizeA = firstIdentity?.FileSize ?? record.FileSizeA,
				LastWriteTimeUtcTicksA = firstIdentity?.LastWriteTimeUtcTicks ?? record.LastWriteTimeUtcTicksA,
				FileSizeB = secondIdentity?.FileSize ?? record.FileSizeB,
				LastWriteTimeUtcTicksB = secondIdentity?.LastWriteTimeUtcTicks ?? record.LastWriteTimeUtcTicksB,
				AlgorithmVersion = record.AlgorithmVersion,
				Priority = GetManualQueuePriority(record),
				PriorityLabel = GetManualQueuePriorityLabel(record),
				Status = "pending",
				EffectiveRelation = record.EffectiveRelation.ToString(),
				EffectiveDisposition = record.EffectiveDisposition.ToString(),
				Confidence = record.Review?.Confidence ?? 0d,
				Reason = record.ExclusionDecisionReason.Length > 0
					? record.ExclusionDecisionReason : record.FailureReason,
				CreatedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static string GetContactSheetPath(
			VideoReviewFeatureCache cache, string path, VideoReviewFileIdentity? identity) {
			// The cache key is path based. A deterministic zero-identity fallback keeps
			// a missing/unavailable endpoint actionable in the queue even though its JPG
			// may not exist yet.
			identity ??= VideoReviewFileIdentity.Create(
				path, 0, DateTime.MinValue.Ticks, AlgorithmVersion);
			return cache.GetContactSheetFilePath(identity);
		}

		internal static int GetManualQueuePriority(DeepReviewPairRecord record) {
			if (record.Status != CompletedStatus ||
				record.EffectiveDisposition == PairDisposition.ManualReview)
				return 0;
			if (record.EffectiveDisposition == PairDisposition.Equivalent &&
				(record.Review?.Confidence ?? 0d) < 0.85d)
				return 1;
			return 2;
		}

		static string GetManualQueuePriorityLabel(DeepReviewPairRecord record) =>
			GetManualQueuePriority(record) switch {
				0 => "manual-review",
				1 => "low-confidence-equivalent",
				_ => "retained-pair"
			};

		internal static DeepReviewPairRecord ReviewPair(
			DeepReviewPairCandidate candidate,
			VideoReviewFeatureCache cache,
			IReadOnlyDictionary<string, VideoReviewFileIdentity> identities,
			IReadOnlyDictionary<string, string> unavailable,
			IReadOnlyDictionary<string, string> failures,
			AiUpscaleDetectionResult? aiResult) {
			string? failureReason = null;
			if (failures.TryGetValue(candidate.First.Path, out string? firstFailure))
				failureReason = firstFailure;
			else if (failures.TryGetValue(candidate.Second.Path, out string? secondFailure))
				failureReason = secondFailure;
			if (failureReason != null)
				return CreateErrorPairRecord(candidate, identities, failureReason,
					"evidence-error",
					"Not applied: a source file or persisted evidence failed after file identity was established.");

			string? unavailableReason = null;
			if (unavailable.TryGetValue(candidate.First.Path, out string? firstUnavailable))
				unavailableReason = firstUnavailable;
			else if (unavailable.TryGetValue(candidate.Second.Path, out string? secondUnavailable))
				unavailableReason = secondUnavailable;
			if (unavailableReason != null)
				return CreateUnavailablePairRecord(candidate, identities, aiResult, unavailableReason);
			if (!identities.TryGetValue(candidate.First.Path, out var firstIdentity) ||
				!identities.TryGetValue(candidate.Second.Path, out var secondIdentity)) {
				return CreateErrorPairRecord(candidate, identities,
					"Persisted frame features are unavailable.", "evidence-error",
					"Not applied: a source file failed before persisted frame evidence could be created.");
			}

			// Do not retain every video's decoded frames in memory. A full v16 run has
			// tens of thousands of files, so keeping all 21-frame entries alive would
			// require many gigabytes. The durable cache lives on the local SSD; loading
			// only the two endpoints for the current pair avoids another source-media
			// read while keeping memory bounded by pair-review parallelism.
			VideoReviewFeatureCacheEntry? firstEntry = cache.Load(firstIdentity, ensureContactSheet: false);
			VideoReviewFeatureCacheEntry? secondEntry = cache.Load(secondIdentity, ensureContactSheet: false);
			if (firstEntry == null || secondEntry == null) {
				return new DeepReviewPairRecord {
					AlgorithmVersion = AlgorithmVersion,
					GroupId = candidate.GroupId,
					PathA = candidate.First.Path,
					PathB = candidate.Second.Path,
					FileSizeA = firstIdentity.FileSize,
					LastWriteTimeUtcTicksA = firstIdentity.LastWriteTimeUtcTicks,
					FileSizeB = secondIdentity.FileSize,
					LastWriteTimeUtcTicksB = secondIdentity.LastWriteTimeUtcTicks,
					Status = ErrorStatus,
					EffectiveRelation = ContentRelation.Unknown,
					EffectiveDisposition = PairDisposition.ManualReview,
					ExclusionDecisionCode = "cache-validation-error",
					ExclusionDecisionReason = "Not applied: persisted frame evidence failed integrity validation.",
					FailureReason = "Persisted frame feature cache could not be validated.",
					CompletedAtUtc = DateTimeOffset.UtcNow
				};
			}

			var firstFeatures = ToPairFeatures(candidate.First, firstEntry);
			var secondFeatures = ToPairFeatures(candidate.Second, secondEntry);
			VideoPairReviewResult review = VideoPairReviewer.Review(firstFeatures, secondFeatures);
			DeepReviewExclusionDecision exclusion = DeepReviewExclusionPolicy.Evaluate(
				candidate.First, candidate.Second, review);
			string keeper = aiResult is { IsConclusive: true, Probability: >= 80 }
				? aiResult.LowerResolutionPath
				: RecommendKeeper(candidate.First, candidate.Second, review);
			return new DeepReviewPairRecord {
				AlgorithmVersion = AlgorithmVersion,
				GroupId = candidate.GroupId,
				PathA = candidate.First.Path,
				PathB = candidate.Second.Path,
				FileSizeA = firstIdentity.FileSize,
				LastWriteTimeUtcTicksA = firstIdentity.LastWriteTimeUtcTicks,
				FileSizeB = secondIdentity.FileSize,
				LastWriteTimeUtcTicksB = secondIdentity.LastWriteTimeUtcTicks,
				Status = CompletedStatus,
				Review = review,
				AiUpscaleProbability = aiResult?.Probability ?? Math.Max(
					candidate.First.AiUpscaleProbability, candidate.Second.AiUpscaleProbability),
				AiDerivedPath = aiResult?.HigherResolutionPath ?? string.Empty,
				AiOriginalPath = aiResult?.LowerResolutionPath ?? string.Empty,
				RecommendedKeeperPath = keeper,
				VisualExclusionCriteriaMet = exclusion.VisualCriteriaMet,
				FullTimelineCoverageTrusted = exclusion.FullTimelineCoverageTrusted,
				HasPartialClipEvidence = exclusion.HasPartialClipEvidence,
				DurationRatio = exclusion.DurationRatio,
				EffectiveRelation = exclusion.EffectiveRelation,
				EffectiveDisposition = exclusion.EffectiveDisposition,
				ExclusionDecisionCode = exclusion.Code,
				ExclusionDecisionReason = exclusion.Reason,
				AppliedAsExclusion = exclusion.ApplyAsExclusion,
				CompletedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static DeepReviewPairRecord CreateUnavailablePairRecord(
			DeepReviewPairCandidate candidate,
			IReadOnlyDictionary<string, VideoReviewFileIdentity> identities,
			AiUpscaleDetectionResult? aiResult,
			string reason) {
			identities.TryGetValue(candidate.First.Path, out var firstIdentity);
			identities.TryGetValue(candidate.Second.Path, out var secondIdentity);
			return new DeepReviewPairRecord {
				AlgorithmVersion = AlgorithmVersion,
				GroupId = candidate.GroupId,
				PathA = candidate.First.Path,
				PathB = candidate.Second.Path,
				FileSizeA = firstIdentity?.FileSize ?? 0,
				LastWriteTimeUtcTicksA = firstIdentity?.LastWriteTimeUtcTicks ?? 0,
				FileSizeB = secondIdentity?.FileSize ?? 0,
				LastWriteTimeUtcTicksB = secondIdentity?.LastWriteTimeUtcTicks ?? 0,
				Status = UnavailableStatus,
				AiUpscaleProbability = aiResult?.Probability ?? Math.Max(
					candidate.First.AiUpscaleProbability, candidate.Second.AiUpscaleProbability),
				AiDerivedPath = aiResult?.HigherResolutionPath ?? string.Empty,
				AiOriginalPath = aiResult?.LowerResolutionPath ?? string.Empty,
				EffectiveRelation = ContentRelation.Unknown,
				EffectiveDisposition = PairDisposition.ManualReview,
				ExclusionDecisionCode = "evidence-unavailable",
				ExclusionDecisionReason = "Not applied: one or both source files are missing or could not provide complete persisted frame evidence; keep the candidate for manual review.",
				AppliedAsExclusion = false,
				FailureReason = reason,
				CompletedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static DeepReviewPairRecord CreateErrorPairRecord(
			DeepReviewPairCandidate candidate,
			IReadOnlyDictionary<string, VideoReviewFileIdentity> identities,
			string failureReason,
			string decisionCode,
			string decisionReason) {
			identities.TryGetValue(candidate.First.Path, out var firstIdentity);
			identities.TryGetValue(candidate.Second.Path, out var secondIdentity);
			return new DeepReviewPairRecord {
				AlgorithmVersion = AlgorithmVersion,
				GroupId = candidate.GroupId,
				PathA = candidate.First.Path,
				PathB = candidate.Second.Path,
				FileSizeA = firstIdentity?.FileSize ?? 0,
				LastWriteTimeUtcTicksA = firstIdentity?.LastWriteTimeUtcTicks ?? 0,
				FileSizeB = secondIdentity?.FileSize ?? 0,
				LastWriteTimeUtcTicksB = secondIdentity?.LastWriteTimeUtcTicks ?? 0,
				Status = ErrorStatus,
				EffectiveRelation = ContentRelation.Unknown,
				EffectiveDisposition = PairDisposition.ManualReview,
				ExclusionDecisionCode = decisionCode,
				ExclusionDecisionReason = decisionReason,
				AppliedAsExclusion = false,
				FailureReason = failureReason,
				CompletedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static TimeSpan ReviewPosition(DuplicateItem item, double fraction) =>
			item.Duration.TotalSeconds is > 0 and < 1
				? TimeSpan.FromSeconds(MediaInfo.SampleSeconds(item.Duration.TotalSeconds, fraction, item.Fps))
				: TimeSpan.FromTicks((long)(item.Duration.Ticks * fraction));

		static VideoPairFeatures ToPairFeatures(DuplicateItem item, VideoReviewFeatureCacheEntry entry) {
			var frames = entry.GrayFrames.Select((bytes, index) => new VideoPairFrameFeature(
				ReviewPosition(item, SampleFractions[index]).TotalSeconds,
				VideoReviewFeatureCache.FrameWidth, VideoReviewFeatureCache.FrameHeight,
				bytes, IsFlat(bytes)));
			// Multiple contact-sheet slots can point to one actual frame. They
			// cannot count as independent evidence for an automatic exclusion.
			if (item.Duration.TotalSeconds is > 0 and < 1)
				frames = frames.DistinctBy(frame => frame.TimeSeconds);
			AiUpscaleDetector.TryGetDimensions(item, out int width, out int height);
			return new VideoPairFeatures(item.Path, item.Duration.TotalSeconds, width, height, frames.ToList());
		}

		static async Task<VideoReviewFeatureCacheEntry> ExtractFeaturesAsync(
			DuplicateItem item, VideoReviewFileIdentity identity, CancellationToken cancellationToken) {
			var positions = SampleFractions.Select(fraction => ReviewPosition(item, fraction)).ToList();
			List<byte[]>? bgraFrames = await FfmpegEngine.ExtractBgraFramesAsync(
				item.Path, positions, VideoReviewFeatureCache.FrameWidth,
				VideoReviewFeatureCache.FrameHeight, cancellationToken);
			if (bgraFrames?.Count != VideoReviewFeatureCache.FrameCount)
				throw new DeepReviewDecodeUnavailableException(DecodeFailureReason);
			List<byte[]> frames = bgraFrames.Select(ConvertBgraToGray).ToList();
			byte[]? contactSheet = CreateContactSheet(bgraFrames);
			if (contactSheet == null)
				throw new InvalidDataException("Contact-sheet JPEG encoding failed.");
			return new VideoReviewFeatureCacheEntry(identity, frames, contactSheet);
		}

		static byte[] ConvertBgraToGray(byte[] bgra) {
			var gray = new byte[VideoReviewFeatureCache.FrameByteLength];
			for (int pixel = 0, source = 0; pixel < gray.Length; pixel++, source += 4)
				gray[pixel] = (byte)((29 * bgra[source] + 150 * bgra[source + 1] +
					77 * bgra[source + 2] + 128) >> 8);
			return gray;
		}

		static byte[]? CreateContactSheet(IReadOnlyList<byte[]> frames) {
			const int columns = 3;
			const int rows = 7;
			int frameWidth = VideoReviewFeatureCache.FrameWidth;
			int frameHeight = VideoReviewFeatureCache.FrameHeight;
			int sheetWidth = columns * frameWidth;
			int sheetHeight = rows * frameHeight;
			var sheet = new byte[sheetWidth * sheetHeight * 4];
			for (int index = 0; index < frames.Count; index++) {
				byte[] frame = frames[index];
				int targetX = index % columns * frameWidth;
				int targetY = index / columns * frameHeight;
				for (int row = 0; row < frameHeight; row++)
					Buffer.BlockCopy(frame, row * frameWidth * 4, sheet,
						((targetY + row) * sheetWidth + targetX) * 4, frameWidth * 4);
			}
			return FfmpegEngine.EncodeJpegFromBgra(sheet, sheetWidth, sheetHeight, quality: 82);
		}

		static DeepReviewFileRecord CreateFileRecord(
			Guid groupId, DuplicateItem item, VideoReviewFileIdentity identity,
			VideoReviewFeatureCacheEntry entry, VideoReviewFeatureCache cache,
			string status, string failureReason) {
			AiUpscaleDetector.TryGetDimensions(item, out int width, out int height);
			return new DeepReviewFileRecord {
				AlgorithmVersion = AlgorithmVersion,
				Path = item.Path,
				FileSize = identity.FileSize,
				LastWriteTimeUtcTicks = identity.LastWriteTimeUtcTicks,
				GroupId = groupId,
				DurationSeconds = item.Duration.TotalSeconds,
				Width = width,
				Height = height,
				SampleTimesSeconds = SampleFractions.Select(value => ReviewPosition(item, value).TotalSeconds).ToArray(),
				CacheFile = cache.GetCacheFilePath(identity),
				ContactSheetFile = cache.GetContactSheetFilePath(identity),
				Status = status,
				FailureReason = failureReason,
				CompletedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static DeepReviewFileRecord CreateFailedFileRecord(
			Guid groupId, DuplicateItem item, string path, string failureReason) {
			AiUpscaleDetector.TryGetDimensions(item, out int width, out int height);
			return new DeepReviewFileRecord {
				AlgorithmVersion = AlgorithmVersion,
				Path = path,
				GroupId = groupId,
				DurationSeconds = item.Duration.TotalSeconds,
				Width = width,
				Height = height,
				Status = ErrorStatus,
				FailureReason = failureReason,
				CompletedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static DeepReviewFileRecord CreateUnavailableFileRecord(
			Guid groupId, DuplicateItem item, string path, VideoReviewFileIdentity? identity,
			string failureReason, string status) {
			AiUpscaleDetector.TryGetDimensions(item, out int width, out int height);
			return new DeepReviewFileRecord {
				AlgorithmVersion = AlgorithmVersion,
				Path = path,
				FileSize = identity?.FileSize ?? 0,
				LastWriteTimeUtcTicks = identity?.LastWriteTimeUtcTicks ?? 0,
				GroupId = groupId,
				DurationSeconds = item.Duration.TotalSeconds,
				Width = width,
				Height = height,
				Status = status,
				FailureReason = failureReason,
				CompletedAtUtc = DateTimeOffset.UtcNow
			};
		}

		static string RecommendKeeper(
			DuplicateItem first, DuplicateItem second, VideoPairReviewResult review) {
			if (review.Disposition != PairDisposition.Equivalent) return string.Empty;
			if (first.IsLikelyAiUpscale != second.IsLikelyAiUpscale)
				return first.IsLikelyAiUpscale ? second.Path : first.Path;
			long firstPixels = PixelCount(first);
			long secondPixels = PixelCount(second);
			if (firstPixels != secondPixels) return firstPixels > secondPixels ? first.Path : second.Path;
			if (first.BitRateKbs != second.BitRateKbs) return first.BitRateKbs > second.BitRateKbs ? first.Path : second.Path;
			if (first.Duration != second.Duration) return first.Duration > second.Duration ? first.Path : second.Path;
			if (first.SizeLong != second.SizeLong) return first.SizeLong < second.SizeLong ? first.Path : second.Path;
			return string.Empty;
		}

		static long PixelCount(DuplicateItem item) =>
			AiUpscaleDetector.TryGetDimensions(item, out int width, out int height) ? (long)width * height : 0;

		static bool IsFlat(byte[] bytes) {
			double mean = bytes.Average(value => (double)value);
			double variance = bytes.Sum(value => (value - mean) * (value - mean)) / bytes.Length;
			return variance < 2.25;
		}

		static bool IsCurrent(
			DeepReviewFileRecord record,
			VideoReviewFileIdentity identity) =>
			record.AlgorithmVersion == AlgorithmVersion &&
			record.Status == CompletedStatus &&
			record.FileSize == identity.FileSize &&
			record.LastWriteTimeUtcTicks == identity.LastWriteTimeUtcTicks;

		internal static bool IsCurrent(
			DeepReviewPairRecord record,
			IReadOnlyDictionary<string, VideoReviewFileIdentity> identities,
			IReadOnlyDictionary<string, string> unavailable,
			IReadOnlyDictionary<string, string> failures) =>
			record.Status == CompletedStatus &&
			record.AlgorithmVersion == AlgorithmVersion &&
			!unavailable.ContainsKey(record.PathA) && !unavailable.ContainsKey(record.PathB) &&
			!failures.ContainsKey(record.PathA) && !failures.ContainsKey(record.PathB) &&
			identities.TryGetValue(record.PathA, out var first) &&
			identities.TryGetValue(record.PathB, out var second) &&
			record.FileSizeA == first.FileSize && record.LastWriteTimeUtcTicksA == first.LastWriteTimeUtcTicks &&
			record.FileSizeB == second.FileSize && record.LastWriteTimeUtcTicksB == second.LastWriteTimeUtcTicks;

		internal static bool CanReuseUnavailable(
			DeepReviewFileRecord record,
			VideoReviewFileIdentity identity) {
			if (record.AlgorithmVersion != AlgorithmVersion) return false;
			if (record.Status == UnavailableStatus)
				return record.FileSize == identity.FileSize &&
					record.LastWriteTimeUtcTicks == identity.LastWriteTimeUtcTicks;
			if (record.Status != ErrorStatus || record.FailureReason != DecodeFailureReason ||
				record.FileSize != 0 || record.LastWriteTimeUtcTicks != 0)
				return false;
			var sourceWriteTime = new DateTimeOffset(
				new DateTime(identity.LastWriteTimeUtcTicks, DateTimeKind.Utc));
			return sourceWriteTime <= record.CompletedAtUtc;
		}

		static bool IsHandledFileFailure(Exception exception) =>
			exception is IOException or UnauthorizedAccessException or InvalidDataException;

		internal static string ClassifyFileFailure(Exception exception) => exception switch {
			FileNotFoundException or DirectoryNotFoundException => MissingStatus,
			DeepReviewDecodeUnavailableException => UnavailableStatus,
			_ => ErrorStatus
		};

		internal static bool IsTerminalReview(
			int totalFiles, int completedFiles, int unavailableFiles, int failedFiles,
			int totalPairs, int completedPairs, int unavailablePairs, int failedPairs) =>
			failedFiles == 0 && failedPairs == 0 &&
			completedFiles + unavailableFiles == totalFiles &&
			completedPairs + unavailablePairs == totalPairs;

		static List<string> InterleavePathsByStorage(IEnumerable<string> paths) {
			var queues = paths.GroupBy(path => Path.GetPathRoot(path) ?? path, StringComparer.OrdinalIgnoreCase)
				.OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
				.Select(group => new Queue<string>(group)).ToList();
			var result = new List<string>(queues.Sum(queue => queue.Count));
			while (queues.Count > 0) {
				for (int index = queues.Count - 1; index >= 0; index--) {
					result.Add(queues[index].Dequeue());
					if (queues[index].Count == 0) queues.RemoveAt(index);
				}
			}
			return result;
		}

		static DeepReviewManifest? LoadManifest(string path) {
			if (!File.Exists(path)) return null;
			try {
				return JsonSerializer.Deserialize(File.ReadAllBytes(path), CliJsonContext.Default.DeepReviewManifest);
			}
			catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) {
				return null;
			}
		}

		static async Task WriteJsonValueAsync<T>(
			StreamWriter writer, T value,
			System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
			CancellationToken cancellationToken) {
			string json = JsonSerializer.Serialize(value, typeInfo);
			await writer.WriteLineAsync(json.AsMemory(), cancellationToken);
		}

		static async Task WriteManifestAsync(
			string path, DeepReviewManifest manifest, CancellationToken cancellationToken) {
			manifest.UpdatedAtUtc = DateTimeOffset.UtcNow;
			string tempPath = path + $".{Guid.NewGuid():N}.tmp";
			await File.WriteAllBytesAsync(tempPath,
				JsonSerializer.SerializeToUtf8Bytes(manifest, CliJsonContext.Default.DeepReviewManifest), cancellationToken);
			File.Move(tempPath, path, overwrite: true);
		}

		static async Task ValidateZipAsync(
			string zipPath, bool requireThumbnails, CancellationToken cancellationToken) {
			using var archive = ZipFile.OpenRead(zipPath);
			var names = new HashSet<string>(StringComparer.Ordinal);
			foreach (ZipArchiveEntry entry in archive.Entries) {
				if (!names.Add(entry.FullName))
					throw new InvalidDataException($"Duplicate ZIP entry: {entry.FullName}");
				await using Stream source = entry.Open();
				await source.CopyToAsync(Stream.Null, cancellationToken);
			}
			var requiredEntries = new List<string> {
				"scan.json", "review/run.manifest.json",
				"review/files.jsonl", "review/pairs.jsonl", "review/pair-review.csv",
				"review/BlacklistedPairs.json", "review/source-BlacklistedPairs.json"
			};
			if (requireThumbnails) {
				requiredEntries.Add("thumbs.idx");
				requiredEntries.Add("thumbs.pack");
			}
			foreach (string required in requiredEntries) {
				if (!names.Contains(required))
					throw new InvalidDataException($"Required ZIP entry is missing: {required}");
			}
		}

		internal static async Task<string> ComputePackageSha256Async(DeepReviewPlan plan, CancellationToken token) {
			string path = plan.Input.FullName;
			using var snapshot = ResultDeltaLog.Open(path);
			if (plan.InputGeneration is { } expected && expected != snapshot.Generation)
				throw new IOException("The review input changed after the inventory was built.");
			string source = await ComputeSha256Async(path, token);
			if (snapshot.Generation == 0) return source;
			using var chain = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			chain.AppendData(Convert.FromHexString(source));
			foreach (string segment in snapshot.Paths)
				chain.AppendData(Convert.FromHexString(await ComputeSha256Async(segment, token)));
			snapshot.Verify(token);
			using var current = ResultDeltaLog.Open(path);
			if (current.Generation != snapshot.Generation)
				throw new IOException("The result delta chain changed during review.");
			return Convert.ToHexString(chain.GetHashAndReset());
		}

		static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken) {
			await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
				1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
			byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
			return Convert.ToHexString(hash);
		}

		static async Task<HashSet<PathPair>> PrepareSourceBlacklistSnapshotAsync(
			string sourcePath, string snapshotPath, string expectedHash,
			CancellationToken cancellationToken) {
			if (!File.Exists(snapshotPath)) {
				if (expectedHash == "MISSING") {
					await PairBlacklistStore.SaveAsync(snapshotPath, [], cancellationToken);
				}
				else {
					string tempPath = snapshotPath + $".{Guid.NewGuid():N}.tmp";
					try {
						await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
							FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
						await using (var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
							FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough)) {
							await source.CopyToAsync(destination, cancellationToken);
							await destination.FlushAsync(cancellationToken);
							destination.Flush(flushToDisk: true);
						}
						File.Move(tempPath, snapshotPath);
					}
					finally {
						if (File.Exists(tempPath)) File.Delete(tempPath);
					}
				}
			}

			if (expectedHash != "MISSING") {
				string snapshotHash = await ComputeSha256Async(snapshotPath, cancellationToken);
				if (!snapshotHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException(
						"The persisted source blacklist snapshot does not match the current v16 source.");
			}
			return PairBlacklistStore.LoadStrict(snapshotPath);
		}

		static async Task WriteCsvAsync(
			string path, IEnumerable<DeepReviewPairRecord> records, CancellationToken cancellationToken) {
			await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write,
				FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
			await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
			await writer.WriteLineAsync("状态,视觉关系,视觉处置,最终关系,最终处置,置信度_pct,有效帧A,有效帧B,锚点数,覆盖率_pct,时间线一致性_pct,pHash_pct,梯度_pct,MAD_pct,时长比例_pct,局部片段证据,完整时间覆盖可信,视觉排除门槛,文件A,文件B,建议保留,是否排除,决策代码,决策原因,视觉原因");
			foreach (DeepReviewPairRecord record in records) {
				cancellationToken.ThrowIfCancellationRequested();
				VideoPairReviewResult? review = record.Review;
				string[] fields = [
					record.Status,
					review?.Relation.ToString() ?? string.Empty,
					review?.Disposition.ToString() ?? string.Empty,
					record.EffectiveRelation.ToString(),
					record.EffectiveDisposition.ToString(),
					review == null ? string.Empty : (review.Confidence * 100).ToString("F2", CultureInfo.InvariantCulture),
					review?.FirstValidFrameCount.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					review?.SecondValidFrameCount.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					review?.AnchorCount.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					review == null ? string.Empty : (review.OverlapCoverage * 100).ToString("F2", CultureInfo.InvariantCulture),
					review == null ? string.Empty : (review.TimelineConsistency * 100).ToString("F2", CultureInfo.InvariantCulture),
					review == null ? string.Empty : (review.MeanPHashSimilarity * 100).ToString("F2", CultureInfo.InvariantCulture),
					review == null ? string.Empty : (review.MeanGradientCorrelation * 100).ToString("F2", CultureInfo.InvariantCulture),
					review == null ? string.Empty : (review.MeanAbsoluteDifference * 100).ToString("F2", CultureInfo.InvariantCulture),
					(record.DurationRatio * 100).ToString("F2", CultureInfo.InvariantCulture),
					record.HasPartialClipEvidence ? "是" : "否",
					record.FullTimelineCoverageTrusted ? "是" : "否",
					record.VisualExclusionCriteriaMet ? "是" : "否",
					record.PathA, record.PathB, record.RecommendedKeeperPath,
					record.AppliedAsExclusion ? "是" : "否",
					record.ExclusionDecisionCode,
					record.ExclusionDecisionReason,
					review?.Reason ?? record.FailureReason
				];
				await writer.WriteLineAsync(string.Join(',', fields.Select(EscapeCsv)));
			}
		}

		static string EscapeCsv(string value) => value.IndexOfAny([',', '"', '\r', '\n']) >= 0
			? $"\"{value.Replace("\"", "\"\"")}\"" : value;
	}

	internal sealed class DeepReviewDecodeUnavailableException(string message) : IOException(message);
}
