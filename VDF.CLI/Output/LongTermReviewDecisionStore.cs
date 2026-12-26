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

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using VDF.Core.Utils;

namespace VDF.CLI.Output {
	/// <summary>
	/// The durable, cross-run decision store. It is intentionally append-friendly:
	/// every pair is keyed by the unordered <see cref="PathPair"/> and the last
	/// valid record wins when the file is loaded or compacted.
	/// </summary>
	internal sealed class LongTermReviewDecisionStore : IAsyncDisposable {
		static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
		static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
		readonly string decisionPath;
		readonly string queuePath;

		internal LongTermReviewDecisionStore(string decisionPath) {
			ArgumentException.ThrowIfNullOrWhiteSpace(decisionPath);
			this.decisionPath = Path.GetFullPath(decisionPath);
			queuePath = Path.Combine(
				Path.GetDirectoryName(this.decisionPath) ?? Directory.GetCurrentDirectory(),
				"manual-review-queue.jsonl");
		}

		internal string DecisionPath => decisionPath;
		internal string ManualQueuePath => queuePath;

		/// <summary>Loads decisions for the runner; candidate identity validation stays in the runner.</summary>
		internal Task<Dictionary<PathPair, DeepReviewPairRecord>> LoadDecisionsAsync(
			CancellationToken cancellationToken = default) =>
			LoadCurrentAsync(decisionPath, cancellationToken);

		internal Task<Dictionary<PathPair, DeepReviewPairRecord>> LoadAsync(
			CancellationToken cancellationToken = default) => LoadDecisionsAsync(cancellationToken);

		/// <summary>Appends one runner decision to the global store.</summary>
		internal Task AppendDecisionAsync(
			DeepReviewPairRecord record, CancellationToken cancellationToken = default) =>
			AppendAsync(decisionPath, record, cancellationToken);

		internal Task AppendAsync(
			DeepReviewPairRecord record, CancellationToken cancellationToken = default) =>
			AppendDecisionAsync(record, cancellationToken);

		/// <summary>
		/// Appends one manual-review row. The runner may call this from parallel pair
		/// workers; the per-file gate keeps each JSONL line intact.
		/// </summary>
		internal Task AppendManualQueueAsync(
			LongTermReviewQueueEntry entry, CancellationToken cancellationToken = default) =>
			AppendQueueAsync(queuePath, entry, cancellationToken);

		/// <summary>
		/// Flushes the current global files into canonical last-wins form. Appends are
		/// already flushed before returning, so this method is intentionally a close-
		/// compatible boundary for the runner's writer lifecycle.
		/// </summary>
		internal async Task CompactAsync(CancellationToken cancellationToken = default) {
			await CompactAsync(decisionPath, cancellationToken).ConfigureAwait(false);
			await CompactQueueAsync(queuePath, cancellationToken).ConfigureAwait(false);
		}

		internal Task CompactDecisionsAsync(CancellationToken cancellationToken = default) =>
			CompactAsync(decisionPath, cancellationToken, preserveCorruptLines: true);

		/// <summary>
		/// Adds queue entries that are missing for current pairs. Existing rows, including
		/// manually updated statuses, remain authoritative. The queue is indexed once while
		/// holding its per-file gate, then atomically rewritten in canonical order.
		/// </summary>
		internal async Task<LongTermReviewQueueWriteResult> EnsureManualReviewQueueEntriesAsync(
			IEnumerable<LongTermReviewQueueEntry> entries,
			CancellationToken cancellationToken = default,
			Func<string, QueueSourceAvailability>? sourceProbe = null) {
			ArgumentNullException.ThrowIfNull(entries);
			var requested = new Dictionary<PathPair, LongTermReviewQueueEntry>();
			foreach (LongTermReviewQueueEntry entry in entries) {
				ValidateQueueEntry(entry);
				requested[new PathPair(entry.PathA, entry.PathB)] = entry;
			}

			SemaphoreSlim gate = GetGate(queuePath);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				ManualReviewQueueLoadResult current = await LoadQueueAsync(queuePath, cancellationToken)
					.ConfigureAwait(false);
				var sourceAvailability = new QueueSourceAvailabilityCache(sourceProbe);
				var removedKeys = current.Records
					.Where(pair => HasConfirmedMissingSource(pair.Value, sourceAvailability))
					.Select(pair => pair.Key)
					.ToHashSet();
				foreach (PathPair pair in removedKeys) current.Records.Remove(pair);

				int addedOrRefreshed = 0;
				foreach (var pair in requested) {
					if (HasConfirmedMissingSource(pair.Value, sourceAvailability)) continue;
					if (current.Records.TryGetValue(pair.Key, out LongTermReviewQueueEntry? existing) &&
						HasSameQueueIdentity(existing, pair.Value)) continue;
					current.Records[pair.Key] = pair.Value;
					addedOrRefreshed++;
				}
				bool shouldWrite = removedKeys.Count > 0 || addedOrRefreshed > 0 || current.NeedsCompaction;
				string? backupPath = null;
				if (current.SkippedCorruptLines > 0)
					throw new InvalidDataException(
						$"Cannot rewrite the manual-review queue because it contains {current.SkippedCorruptLines} corrupt line(s).");
				if (removedKeys.Count > 0) {
					cancellationToken.ThrowIfCancellationRequested();
					backupPath = BackupManualReviewQueue(queuePath);
				}
				if (shouldWrite)
					await WriteLongTermQueueCompactAsync(queuePath, current.Records.Values, cancellationToken)
						.ConfigureAwait(false);
				return new LongTermReviewQueueWriteResult(
					addedOrRefreshed, current.SkippedCorruptLines, current.Records.Count) {
					RemovedEntries = removedKeys.Count,
					BackupPath = backupPath
				};
			}
			finally {
				gate.Release();
			}
		}

		/// <summary>
		/// Previews or removes queue rows whose source paths are confirmed missing.
		/// Optional paths restrict the operation to one unordered pair.
		/// </summary>
		internal static async Task<LongTermReviewQueueWriteResult> PruneMissingManualReviewQueueAsync(
			string queuePath, bool apply, string? pathA = null, string? pathB = null,
			CancellationToken cancellationToken = default,
			Func<string, QueueSourceAvailability>? sourceProbe = null) {
			ArgumentException.ThrowIfNullOrWhiteSpace(queuePath);
			if ((pathA == null) != (pathB == null))
				throw new ArgumentException("--path-a and --path-b must be supplied together.");

			PathPair? selectedPair = null;
			if (pathA != null) {
				if (!Path.IsPathFullyQualified(pathA!) || !Path.IsPathFullyQualified(pathB!))
					throw new ArgumentException("The selected pair paths must be absolute.");
				selectedPair = new PathPair(Path.GetFullPath(pathA!), Path.GetFullPath(pathB!));
				if (PathComparer.ForCurrentPlatform.Equals(selectedPair.Value.First, selectedPair.Value.Second))
					throw new ArgumentException("The selected pair must contain two distinct paths.");
			}

			string fullQueuePath = Path.GetFullPath(queuePath);
			SemaphoreSlim gate = GetGate(fullQueuePath);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				ManualReviewQueueLoadResult current = await LoadQueueAsync(fullQueuePath, cancellationToken)
					.ConfigureAwait(false);
				var sourceAvailability = new QueueSourceAvailabilityCache(sourceProbe);
				var removedKeys = current.Records
					.Where(pair => selectedPair == null || pair.Key == selectedPair.Value)
					.Where(pair => HasConfirmedMissingSource(pair.Value, sourceAvailability))
					.Select(pair => pair.Key)
					.ToHashSet();

				if (!apply || removedKeys.Count == 0)
					return new LongTermReviewQueueWriteResult(
						0, current.SkippedCorruptLines, current.Records.Count - removedKeys.Count) {
						RemovedEntries = removedKeys.Count
					};

				if (current.SkippedCorruptLines > 0)
					throw new InvalidDataException(
						$"Cannot prune the manual-review queue because it contains {current.SkippedCorruptLines} corrupt line(s).");
				cancellationToken.ThrowIfCancellationRequested();
				string backupPath = BackupManualReviewQueue(fullQueuePath);
				foreach (PathPair pair in removedKeys) current.Records.Remove(pair);
				await WriteLongTermQueueCompactAsync(fullQueuePath, current.Records.Values, cancellationToken)
					.ConfigureAwait(false);
				return new LongTermReviewQueueWriteResult(
					0, current.SkippedCorruptLines, current.Records.Count) {
					RemovedEntries = removedKeys.Count,
					BackupPath = backupPath
				};
			}
			finally {
				gate.Release();
			}
		}

		static bool HasConfirmedMissingSource(
			LongTermReviewQueueEntry entry, QueueSourceAvailabilityCache sourceAvailability) =>
			sourceAvailability.Get(entry.PathA) == QueueSourceAvailability.ConfirmedMissing ||
				sourceAvailability.Get(entry.PathB) == QueueSourceAvailability.ConfirmedMissing;

		static string BackupManualReviewQueue(string queuePath) {
			string fullPath = Path.GetFullPath(queuePath);
			string backupPath = $"{fullPath}.backup-{DateTime.UtcNow:yyyyMMdd'T'HHmmssfffffff'Z'}-{Guid.NewGuid():N}";
			File.Copy(fullPath, backupPath, overwrite: false);
			return backupPath;
		}

		static bool HasSameQueueIdentity(
			LongTermReviewQueueEntry existing, LongTermReviewQueueEntry requested) {
			if (existing.AlgorithmVersion != requested.AlgorithmVersion) return false;
			var comparer = PathComparer.ForCurrentPlatform;
			bool sameOrder = comparer.Equals(existing.PathA, requested.PathA) &&
				comparer.Equals(existing.PathB, requested.PathB);
			if (sameOrder)
				return existing.FileSizeA == requested.FileSizeA &&
					existing.LastWriteTimeUtcTicksA == requested.LastWriteTimeUtcTicksA &&
					existing.FileSizeB == requested.FileSizeB &&
					existing.LastWriteTimeUtcTicksB == requested.LastWriteTimeUtcTicksB;

			bool reversed = comparer.Equals(existing.PathA, requested.PathB) &&
				comparer.Equals(existing.PathB, requested.PathA);
			return reversed &&
				existing.FileSizeA == requested.FileSizeB &&
				existing.LastWriteTimeUtcTicksA == requested.LastWriteTimeUtcTicksB &&
				existing.FileSizeB == requested.FileSizeA &&
				existing.LastWriteTimeUtcTicksB == requested.LastWriteTimeUtcTicksA;
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;

		/// <summary>Compatibility boundary for callers that explicitly close a writer.</summary>
		internal Task CloseDecisionWriterAsync() => Task.CompletedTask;

		/// <summary>Loads the last valid decision for every unordered path pair.</summary>
		internal static Dictionary<PathPair, DeepReviewPairRecord> LoadCurrent(string path) =>
			LoadCurrentWithStats(path).Records;

		/// <summary>
		/// Loads current decisions and parse statistics. File identity checks do not
		/// belong here: the scan runner supplies the current candidate identities and
		/// decides which loaded records are reusable.
		/// </summary>
		internal static LongTermReviewDecisionLoadResult LoadCurrentWithStats(
			string path, Action<string>? warning = null) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			if (!File.Exists(path)) return new();

			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
				64 * 1024, FileOptions.SequentialScan);
			return ReadPairRecords(stream, warning);
		}

		internal static async Task<Dictionary<PathPair, DeepReviewPairRecord>> LoadCurrentAsync(
			string path, CancellationToken cancellationToken = default) =>
			(await LoadCurrentWithStatsAsync(path, cancellationToken).ConfigureAwait(false)).Records;

		internal static async Task<LongTermReviewDecisionLoadResult> LoadCurrentWithStatsAsync(
			string path, CancellationToken cancellationToken = default) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			if (!File.Exists(path)) return new();

			await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
				64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
			return await ReadPairRecordsAsync(stream, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>Appends one complete decision without rewriting the store.</summary>
		internal static Task AppendAsync(
			string path, DeepReviewPairRecord record, CancellationToken cancellationToken = default) =>
			AppendAsync(path, [record], cancellationToken);

		/// <summary>
		/// Appends a batch under one per-store gate. A later append for the same pair
		/// supersedes the earlier value after the next load/compact operation.
		/// </summary>
		internal static async Task AppendAsync(
			string path, IEnumerable<DeepReviewPairRecord> records,
			CancellationToken cancellationToken = default) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			ArgumentNullException.ThrowIfNull(records);
			var materialized = records.ToList();
			foreach (DeepReviewPairRecord record in materialized)
				ValidatePairRecord(record);
			if (materialized.Count == 0) return;

			SemaphoreSlim gate = GetGate(path);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				string fullPath = Path.GetFullPath(path);
				string? directory = Path.GetDirectoryName(fullPath);
				if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
				await using var stream = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
					FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
				using var writer = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true);
				if (NeedsLineBreak(stream)) await writer.WriteAsync('\n').ConfigureAwait(false);
				foreach (DeepReviewPairRecord record in materialized) {
					cancellationToken.ThrowIfCancellationRequested();
					string json = JsonSerializer.Serialize(record, CheckpointJsonContext.Default.DeepReviewPairRecord);
					await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
				}
				await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
				stream.Flush(flushToDisk: true);
			}
			finally {
				gate.Release();
			}
		}

		// Position the stream at EOF. Isolate torn records and terminate a valid
		// last record lacking a newline before appending any new JSON value.
		static bool NeedsLineBreak(FileStream stream) {
			if (stream.Length == 0) return false;
			stream.Seek(-1, SeekOrigin.End);
			return stream.ReadByte() != '\n';
		}

		static async Task AppendQueueAsync(
			string path, LongTermReviewQueueEntry entry, CancellationToken cancellationToken) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			ValidateQueueEntry(entry);
			SemaphoreSlim gate = GetGate(path);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				string fullPath = Path.GetFullPath(path);
				string? directory = Path.GetDirectoryName(fullPath);
				if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
				await using var stream = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
					FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
				using var writer = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true);
				if (NeedsLineBreak(stream)) await writer.WriteAsync('\n').ConfigureAwait(false);
				string json = JsonSerializer.Serialize(entry, CheckpointJsonContext.Default.LongTermReviewQueueEntry);
				await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
				await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
				stream.Flush(flushToDisk: true);
			}
			finally {
				gate.Release();
			}
		}

		/// <summary>
		/// Rewrites one canonical last-wins record per pair using an atomic replacement.
		/// Torn or malformed lines are omitted and reported in the returned statistics.
		/// </summary>
		internal static async Task<LongTermReviewDecisionLoadResult> CompactAsync(
			string path, CancellationToken cancellationToken = default, bool preserveCorruptLines = false) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			SemaphoreSlim gate = GetGate(path);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				var loaded = await LoadCurrentWithStatsAsync(path, cancellationToken).ConfigureAwait(false);
				if (File.Exists(path) && (!preserveCorruptLines || loaded.SkippedCorruptLines == 0))
					await WriteCompactAsync(path, loaded.Records.Values, cancellationToken).ConfigureAwait(false);
				return loaded;
			}
			finally {
				gate.Release();
			}
		}

		/// <summary>
		/// Imports either a raw pairs.jsonl file or the review/pairs.jsonl member of a
		/// reviewed ZIP. Imported records win over existing records for equal pairs.
		/// The existing store is replaced only after the merged compact file is fully
		/// written and flushed.
		/// </summary>
		internal static async Task<LongTermReviewImportResult> ImportAsync(
			string inputPath, string storePath, CancellationToken cancellationToken = default) {
			ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
			ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
			if (!File.Exists(inputPath))
				throw new FileNotFoundException("Review decision input was not found.", inputPath);

			SemaphoreSlim gate = GetGate(storePath);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				var existing = await LoadCurrentWithStatsAsync(storePath, cancellationToken).ConfigureAwait(false);
				LongTermReviewDecisionLoadResult incoming = await ReadImportAsync(inputPath, cancellationToken)
					.ConfigureAwait(false);
				foreach (var pair in incoming.Records)
					existing.Records[pair.Key] = pair.Value;

				// A wholly malformed input must not turn a valid store into an empty file.
				if (incoming.ValidRecordLines > 0)
					await WriteCompactAsync(storePath, existing.Records.Values, cancellationToken)
						.ConfigureAwait(false);

				return new LongTermReviewImportResult(
					incoming.ValidRecordLines,
					incoming.Records.Count,
					incoming.SkippedCorruptLines,
					incoming.EmptyLines,
					existing.Records.Count,
					existing.SkippedCorruptLines,
					incoming.ValidRecordLines > 0);
			}
			finally {
				gate.Release();
			}
		}

		/// <summary>Loads queue rows using the same unordered path-pair last-wins rule.</summary>
		internal static Dictionary<PathPair, LongTermReviewQueueEntry> LoadManualReviewQueue(string path) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			if (!File.Exists(path)) return [];
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
				64 * 1024, FileOptions.SequentialScan);
			return ReadQueueRecords(stream).Records;
		}

		/// <summary>
		/// Replaces a queue atomically. Entries are deduplicated by unordered path
		/// pair, with the last supplied entry winning.
		/// </summary>
		internal static async Task<LongTermReviewQueueWriteResult> WriteManualReviewQueueAsync(
			string queuePath, IEnumerable<LongTermReviewQueueEntry> entries,
			CancellationToken cancellationToken = default) {
			ArgumentException.ThrowIfNullOrWhiteSpace(queuePath);
			ArgumentNullException.ThrowIfNull(entries);
			var current = new Dictionary<PathPair, LongTermReviewQueueEntry>();
			foreach (LongTermReviewQueueEntry entry in entries) {
				ValidateQueueEntry(entry);
				current[new PathPair(entry.PathA, entry.PathB)] = entry;
			}
			SemaphoreSlim gate = GetGate(queuePath);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				await WriteLongTermQueueCompactAsync(queuePath, current.Values, cancellationToken)
					.ConfigureAwait(false);
				return new LongTermReviewQueueWriteResult(current.Count, 0, current.Count);
			}
			finally {
				gate.Release();
			}
		}

		/// <summary>Merges new queue rows and atomically compacts the queue.</summary>
		internal static async Task<LongTermReviewQueueWriteResult> UpdateManualReviewQueueAsync(
			string queuePath, IEnumerable<LongTermReviewQueueEntry> entries,
			CancellationToken cancellationToken = default) {
			ArgumentException.ThrowIfNullOrWhiteSpace(queuePath);
			ArgumentNullException.ThrowIfNull(entries);
			var additions = entries.ToList();
			foreach (LongTermReviewQueueEntry entry in additions)
				ValidateQueueEntry(entry);

			SemaphoreSlim gate = GetGate(queuePath);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				ManualReviewQueueLoadResult existing = await LoadQueueAsync(queuePath, cancellationToken)
					.ConfigureAwait(false);
				foreach (LongTermReviewQueueEntry entry in additions)
					existing.Records[new PathPair(entry.PathA, entry.PathB)] = entry;
				if (additions.Count > 0 || File.Exists(queuePath))
					await WriteLongTermQueueCompactAsync(queuePath, existing.Records.Values, cancellationToken)
						.ConfigureAwait(false);
				return new LongTermReviewQueueWriteResult(
					additions.Count, existing.SkippedCorruptLines, existing.Records.Count);
			}
			finally {
				gate.Release();
			}
		}

		static SemaphoreSlim GetGate(string path) =>
			Gates.GetOrAdd(Path.GetFullPath(path), static _ => new SemaphoreSlim(1, 1));

		static void ValidatePairRecord(DeepReviewPairRecord record) {
			ArgumentNullException.ThrowIfNull(record);
			if (string.IsNullOrWhiteSpace(record.PathA) || string.IsNullOrWhiteSpace(record.PathB) ||
				PathComparer.ForCurrentPlatform.Equals(record.PathA, record.PathB))
				throw new ArgumentException("A review decision must contain two distinct non-empty paths.", nameof(record));
		}

		static void ValidateQueueEntry(LongTermReviewQueueEntry entry) {
			ArgumentNullException.ThrowIfNull(entry);
			if (string.IsNullOrWhiteSpace(entry.PathA) || string.IsNullOrWhiteSpace(entry.PathB) ||
				PathComparer.ForCurrentPlatform.Equals(entry.PathA, entry.PathB))
				throw new ArgumentException("A queue entry must contain two distinct non-empty paths.", nameof(entry));
		}

		static LongTermReviewDecisionLoadResult ReadPairRecords(
			Stream stream, Action<string>? warning = null) {
			var result = new LongTermReviewDecisionLoadResult();
			using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true,
				bufferSize: 64 * 1024, leaveOpen: true);
			int lineNumber = 0;
			while (reader.ReadLine() is { } line) {
				lineNumber++;
				if (string.IsNullOrWhiteSpace(line)) {
					result.EmptyLines++;
					continue;
				}
				result.TotalLines++;
				try {
					DeepReviewPairRecord? record = JsonSerializer.Deserialize(
						line, CheckpointJsonContext.Default.DeepReviewPairRecord);
					if (record == null || !TryGetPair(record, out PathPair pair)) {
						result.RecordInvalid(lineNumber, "record has invalid paths", warning);
						continue;
					}
					result.ValidRecordLines++;
					result.Records[pair] = record;
				}
				catch (JsonException ex) {
					result.RecordCorrupt(lineNumber, ex.Message, warning);
				}
			}
			return result;
		}

		static async Task<LongTermReviewDecisionLoadResult> ReadPairRecordsAsync(
			Stream stream, CancellationToken cancellationToken) {
			var result = new LongTermReviewDecisionLoadResult();
			using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true,
				bufferSize: 64 * 1024, leaveOpen: true);
			int lineNumber = 0;
			while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line) {
				cancellationToken.ThrowIfCancellationRequested();
				lineNumber++;
				if (string.IsNullOrWhiteSpace(line)) {
					result.EmptyLines++;
					continue;
				}
				result.TotalLines++;
				try {
					DeepReviewPairRecord? record = JsonSerializer.Deserialize(
						line, CheckpointJsonContext.Default.DeepReviewPairRecord);
					if (record == null || !TryGetPair(record, out PathPair pair)) {
						result.RecordInvalid(lineNumber, "record has invalid paths", warning: null);
						continue;
					}
					result.ValidRecordLines++;
					result.Records[pair] = record;
				}
				catch (JsonException) {
					result.RecordCorrupt(lineNumber, reason: null, warning: null);
				}
			}
			return result;
		}

		static bool TryGetPair(DeepReviewPairRecord record, out PathPair pair) {
			if (string.IsNullOrWhiteSpace(record.PathA) || string.IsNullOrWhiteSpace(record.PathB) ||
				PathComparer.ForCurrentPlatform.Equals(record.PathA, record.PathB)) {
				pair = default;
				return false;
			}
			pair = new PathPair(record.PathA, record.PathB);
			return true;
		}

		static async Task<LongTermReviewDecisionLoadResult> ReadImportAsync(
			string inputPath, CancellationToken cancellationToken) {
			await using var file = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
				64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
			if (!Path.GetExtension(inputPath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
				return await ReadPairRecordsAsync(file, cancellationToken).ConfigureAwait(false);

			using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: false);
			ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(value =>
				value.FullName.Replace('\\', '/').Equals("review/pairs.jsonl", StringComparison.OrdinalIgnoreCase));
			entry ??= archive.Entries.FirstOrDefault(value =>
				value.FullName.Replace('\\', '/').Equals("pairs.jsonl", StringComparison.OrdinalIgnoreCase));
			if (entry == null)
				throw new InvalidDataException("The ZIP does not contain review/pairs.jsonl.");
			await using Stream entryStream = entry.Open();
			return await ReadPairRecordsAsync(entryStream, cancellationToken).ConfigureAwait(false);
		}

		static async Task WriteCompactAsync(
			string path, IEnumerable<DeepReviewPairRecord> records, CancellationToken cancellationToken) {
			string fullPath = Path.GetFullPath(path);
			string? directory = Path.GetDirectoryName(fullPath);
			if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
			string tempPath = Path.Combine(directory ?? Directory.GetCurrentDirectory(),
				$".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
			try {
				await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
					FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
				using (var writer = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true)) {
					foreach (DeepReviewPairRecord record in OrderPairRecords(records)) {
						cancellationToken.ThrowIfCancellationRequested();
						string json = JsonSerializer.Serialize(record, CheckpointJsonContext.Default.DeepReviewPairRecord);
						await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
					}
					await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
					stream.Flush(flushToDisk: true);
				}
				File.Move(tempPath, fullPath, overwrite: true);
			}
			finally {
				if (File.Exists(tempPath)) File.Delete(tempPath);
			}
		}

		static IEnumerable<DeepReviewPairRecord> OrderPairRecords(IEnumerable<DeepReviewPairRecord> records) =>
			records.OrderBy(value => value.PathA, StringComparer.OrdinalIgnoreCase)
				.ThenBy(value => value.PathB, StringComparer.OrdinalIgnoreCase);

		static ManualReviewQueueLoadResult ReadQueueRecords(Stream stream) {
			var result = new ManualReviewQueueLoadResult();
			using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true,
				64 * 1024, leaveOpen: true);
			while (reader.ReadLine() is { } line) {
				if (string.IsNullOrWhiteSpace(line)) continue;
				try {
					LongTermReviewQueueEntry? entry = JsonSerializer.Deserialize(
						line, CheckpointJsonContext.Default.LongTermReviewQueueEntry);
					if (entry == null || !TryGetPair(entry, out PathPair pair)) {
						result.SkippedCorruptLines++;
						continue;
					}
					result.Records[pair] = entry;
				}
				catch (JsonException) {
					result.SkippedCorruptLines++;
				}
			}
			return result;
		}

		static async Task<ManualReviewQueueLoadResult> LoadQueueAsync(
			string path, CancellationToken cancellationToken) {
			if (!File.Exists(path)) return new();
			await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
				64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
			var result = new ManualReviewQueueLoadResult();
			using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true,
				64 * 1024, leaveOpen: true);
			LongTermReviewQueueEntry? previous = null;
			while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line) {
				cancellationToken.ThrowIfCancellationRequested();
				if (string.IsNullOrWhiteSpace(line)) {
					result.NeedsCompaction = true;
					continue;
				}
				try {
					LongTermReviewQueueEntry? entry = JsonSerializer.Deserialize(
						line, CheckpointJsonContext.Default.LongTermReviewQueueEntry);
					if (entry == null || !TryGetPair(entry, out PathPair pair)) {
						result.SkippedCorruptLines++;
						continue;
					}
					if (result.Records.ContainsKey(pair) ||
						previous != null && CompareQueueEntries(previous, entry) > 0)
						result.NeedsCompaction = true;
					previous = entry;
					result.Records[pair] = entry;
				}
				catch (JsonException) {
					result.SkippedCorruptLines++;
				}
			}
			result.NeedsCompaction |= NeedsLineBreak(stream);
			return result;
		}

		static int CompareQueueEntries(LongTermReviewQueueEntry a, LongTermReviewQueueEntry b) {
			int result = a.Priority.CompareTo(b.Priority);
			if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(a.PathA, b.PathA);
			return result != 0 ? result : StringComparer.OrdinalIgnoreCase.Compare(a.PathB, b.PathB);
		}

		static async Task CompactQueueAsync(string path, CancellationToken cancellationToken) {
			SemaphoreSlim gate = GetGate(path);
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try {
				if (!File.Exists(path)) return;
				var current = await LoadQueueAsync(path, cancellationToken).ConfigureAwait(false);
				if (current.SkippedCorruptLines != 0)
					throw new InvalidDataException(
						$"Cannot compact the manual-review queue because it contains {current.SkippedCorruptLines} corrupt line(s).");
				if (!current.NeedsCompaction) return;
				await WriteLongTermQueueCompactAsync(path, current.Records.Values, cancellationToken)
					.ConfigureAwait(false);
			}
			finally {
				gate.Release();
			}
		}

		static bool TryGetPair(LongTermReviewQueueEntry entry, out PathPair pair) {
			if (string.IsNullOrWhiteSpace(entry.PathA) || string.IsNullOrWhiteSpace(entry.PathB) ||
				PathComparer.ForCurrentPlatform.Equals(entry.PathA, entry.PathB)) {
				pair = default;
				return false;
			}
			pair = new PathPair(entry.PathA, entry.PathB);
			return true;
		}

		static async Task WriteLongTermQueueCompactAsync(
			string path, IEnumerable<LongTermReviewQueueEntry> entries,
			CancellationToken cancellationToken) {
			string fullPath = Path.GetFullPath(path);
			string? directory = Path.GetDirectoryName(fullPath);
			if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
			string tempPath = Path.Combine(directory ?? Directory.GetCurrentDirectory(),
				$".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
			try {
				await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
					FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
				using (var writer = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true)) {
					foreach (LongTermReviewQueueEntry entry in entries.Order(Comparer<LongTermReviewQueueEntry>.Create(CompareQueueEntries))) {
						cancellationToken.ThrowIfCancellationRequested();
						string json = JsonSerializer.Serialize(entry, CheckpointJsonContext.Default.LongTermReviewQueueEntry);
						await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
					}
					await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
					stream.Flush(flushToDisk: true);
				}
				File.Move(tempPath, fullPath, overwrite: true);
			}
			finally {
				if (File.Exists(tempPath)) File.Delete(tempPath);
			}
		}
	}

	internal sealed class LongTermReviewDecisionLoadResult {
		public Dictionary<PathPair, DeepReviewPairRecord> Records { get; } = [];
		public int TotalLines { get; set; }
		public int EmptyLines { get; set; }
		public int ValidRecordLines { get; set; }
		public int SkippedCorruptLines { get; set; }
		public int SkippedLines => SkippedCorruptLines;

		internal void RecordCorrupt(int lineNumber, string? reason, Action<string>? warning) {
			SkippedCorruptLines++;
			warning?.Invoke(reason == null
				? $"Skipped malformed review decision line {lineNumber}."
				: $"Skipped malformed review decision line {lineNumber}: {reason}");
		}

		internal void RecordInvalid(int lineNumber, string reason, Action<string>? warning) =>
			RecordCorrupt(lineNumber, reason, warning);
	}

	internal sealed record LongTermReviewImportResult(
		int ImportedRecordLines,
		int ImportedUniquePairs,
		int SkippedCorruptLines,
		int EmptyInputLines,
		int FinalPairCount,
		int ExistingStoreCorruptLines,
		bool StoreReplaced) {
		public int ImportedCount => ImportedRecordLines;
		public int FinalCount => FinalPairCount;
		public int SkippedLines => SkippedCorruptLines;
	}

	/// <summary>
	/// Queue row emitted by a deep-review runner. The relation/disposition are
	/// strings here so a future manual/Codex pass can add labels without changing
	/// the persisted queue schema.
	/// </summary>
	internal sealed class LongTermReviewQueueEntry {
		public int SchemaVersion { get; set; } = 1;
		public string PathA { get; set; } = string.Empty;
		public string PathB { get; set; } = string.Empty;
		public string ContactSheetPathA { get; set; } = string.Empty;
		public string ContactSheetPathB { get; set; } = string.Empty;
		public long FileSizeA { get; set; }
		public long LastWriteTimeUtcTicksA { get; set; }
		public long FileSizeB { get; set; }
		public long LastWriteTimeUtcTicksB { get; set; }
		public int AlgorithmVersion { get; set; }
		public int Priority { get; set; }
		public string PriorityLabel { get; set; } = string.Empty;
		public string Status { get; set; } = "pending";
		public string EffectiveRelation { get; set; } = string.Empty;
		public string EffectiveDisposition { get; set; } = string.Empty;
		public double Confidence { get; set; }
		public string Reason { get; set; } = string.Empty;
		public DateTimeOffset CreatedAtUtc { get; set; }
	}

	internal sealed record LongTermReviewQueueWriteResult(
		int AddedEntries,
		int SkippedCorruptLines,
		int FinalEntryCount) {
		public int FinalCount => FinalEntryCount;
		public int RemovedEntries { get; init; }
		public string? BackupPath { get; init; }
	}

	sealed class ManualReviewQueueLoadResult {
		public Dictionary<PathPair, LongTermReviewQueueEntry> Records { get; } = [];
		public bool NeedsCompaction { get; set; }
		public int SkippedCorruptLines { get; set; }
	}
}
