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

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal readonly record struct DiskResultTotals(
		long Rows,
		long Groups,
		long TotalBytes,
		long SavingsBytes,
		long CheckedRows,
		long CheckedBytes);

	internal sealed partial class DiskResultIndex : IDisposable {
		const int SchemaVersion = 4;
		const int PageCacheKiB = 8192;
		const string StagingSuffix = "-source";

		internal SqliteConnection Connection { get; }
		internal DiskResultTotals Totals { get; private set; }
		internal string DatabasePath { get; }
		internal bool UsesPackageReferences => sourcePayloadReader != null;
		FileStream? sourcePackage;
		StoredPayloadReader? sourcePayloadReader;

		DiskResultIndex(SqliteConnection connection, string databasePath, FileStream? sourcePackage, SourceIdentity identity) {
			Connection = connection;
			DatabasePath = databasePath;
			Totals = ReadTotals(connection);
			this.sourcePackage = sourcePackage;
			sourcePayloadReader = sourcePackage is null
				? null
				: new StoredPayloadReader(sourcePackage, identity.EntryDataOffset, identity.EntryLength);
		}

		void PinViewSnapshot() => ExecutePragma(Connection, "BEGIN DEFERRED; SELECT schema_version FROM store_meta;");

		static SourceIdentity ReadSourceIdentity(string packageFullPath, FileStream source, ZipArchiveEntry scanEntry) {
			long dataOffset = -1;
			if (ZipStoredEntryLocator.TryFindStoredEntry(source, "scan.json", out var storedEntry) &&
				storedEntry.Length == scanEntry.Length && storedEntry.Crc32 == scanEntry.Crc32 &&
				storedEntry.CompressedLength == scanEntry.CompressedLength)
				dataOffset = storedEntry.DataOffset;
			return new SourceIdentity(
				scanEntry.Length,
				scanEntry.Crc32,
				source.Length,
				File.GetLastWriteTimeUtc(packageFullPath).Ticks,
				dataOffset);
		}

		static string GenerationPath(string indexPath, string policyKey, SourceIdentity identity, int slot) {
			var key = FormattableString.Invariant($"{SchemaVersion}:{identity.EntryLength}:{identity.EntryCrc}:{identity.FileLength}:{identity.FileMtimeTicks}:{identity.EntryDataOffset}:{policyKey}");
			string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
			return indexPath + ".generation-" + suffix + (slot == 0 ? "" : "-" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture)) + ".sqlite";
		}

		internal static ResultPackageRevision PublishIncrementalPackage(ResultPackageRevision revision,
			string stagedPackage, string stagedIndex, string destination, string policyKey, Action<Action> commitOnUi,
			CancellationToken token = default) {
			string indexPath = Path.GetFullPath(destination + ".browse.sqlite");
			using var source = new FileStream(stagedPackage, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
			var scan = zip.GetEntry("scan.json") ?? throw new InvalidDataException("Missing staged scan.json.");
			var identity = ReadSourceIdentity(stagedPackage, source, scan);
			using (var validated = TryOpenCache(stagedIndex, policyKey, identity, readOnly: true)
				?? throw new InvalidDataException("The staged result index does not match the package.")) { }
			string? publishedIndex = null;
			var newRevision = ResultPackageRevision.Read(stagedPackage);
			// Windows ReplaceFile needs exclusive access to the replacement.
			zip.Dispose();
			source.Dispose();
			try {
				return revision.CommitReview(stagedPackage, destination, beforeReplace: () => {
					int slot = 0;
					string generation;
					do { generation = GenerationPath(indexPath, policyKey, identity, slot++); }
					while (File.Exists(generation) && !CanReplaceCache(generation));
					PromoteOwnedBuild(stagedIndex, generation);
					publishedIndex = generation;
				}, commitOnUi: commitOnUi, token: token);
			}
			catch {
				if (publishedIndex != null && ResultPackageRevision.Read(destination) != newRevision)
					DeleteOwnedBuildFiles(publishedIndex);
				throw;
			}
		}

		internal static DiskResultIndex OpenExistingForWorker(string packagePath, string indexPath, string policyKey, bool readOnly = true) {
			string fullPath = Path.GetFullPath(packagePath);
			var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
				bufferSize: 131072, FileOptions.RandomAccess);
			bool retained = false;
			try {
				using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
				var entry = archive.GetEntry("scan.json") ?? throw new InvalidDataException("Missing scan.json.");
				using var snapshot = ResultDeltaLog.Open(fullPath);
				var identity = ReadSourceIdentity(fullPath, source, entry) with { Generation = snapshot.Generation };
				string actualPath = Path.GetFullPath(indexPath);
				var connection = FindMatchingCache(ref actualPath, policyKey, identity, readOnly)
					?? throw new InvalidDataException("The result index is missing or does not match the package and import policy.");
				try {
					var keep = HasSourcePayloads(connection) ? source : null;
					var result = new DiskResultIndex(connection, actualPath, keep, identity);
					retained = keep != null;
					return result;
				}
				catch { connection.Dispose(); throw; }
			}
			finally { if (!retained) source.Dispose(); }
		}

		static SqliteConnection? FindMatchingCache(ref string actualPath, string policyKey, SourceIdentity identity, bool readOnly) {
			string canonical = actualPath;
			var connection = TryOpenCache(actualPath, policyKey, identity, readOnly);
			for (int slot = 0; connection == null; slot++) {
				string candidate = GenerationPath(canonical, policyKey, identity, slot);
				if (!File.Exists(candidate)) break;
				actualPath = candidate;
				connection = TryOpenCache(candidate, policyKey, identity, readOnly);
			}
			return connection;
		}

		internal static DiskResultIndex OpenOrBuild(
			string packagePath,
			string indexPath,
			string policyKey,
			Func<List<DuplicateItemVM>, bool, List<DuplicateItemVM>> normalizeGroup,
			CancellationToken token,
			Action<long>? progress = null,
			bool projectedGroups = false, DirectoryExtension? extension = null) {
			ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
			ArgumentException.ThrowIfNullOrWhiteSpace(indexPath);
			ArgumentNullException.ThrowIfNull(policyKey);
			ArgumentNullException.ThrowIfNull(normalizeGroup);
			token.ThrowIfCancellationRequested();

			string packageFullPath = Path.GetFullPath(packagePath);
			string indexFullPath = Path.GetFullPath(indexPath);
			StringComparison pathComparison = OperatingSystem.IsWindows()
				? StringComparison.OrdinalIgnoreCase
				: StringComparison.Ordinal;
			if (string.Equals(packageFullPath, indexFullPath, pathComparison))
				throw new ArgumentException("The result index must not replace its source package.", nameof(indexPath));

			string? indexDirectory = Path.GetDirectoryName(indexFullPath);
			if (string.IsNullOrEmpty(indexDirectory))
				throw new ArgumentException("The result index must have a parent directory.", nameof(indexPath));
			Directory.CreateDirectory(indexDirectory);
			using var buildLease = AcquireBuildLease(indexFullPath, token);
			CleanInterruptedBuilds(indexFullPath);
			IncrementalStageFiles.CleanAbandoned(packageFullPath);

			// Keep the opened package handle stable across an in-session atomic save replacement.
			var source = new FileStream(
				packageFullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.Read | FileShare.Delete,
				bufferSize: 131072,
				FileOptions.RandomAccess);
			bool transferredSource = false;
			try {
				using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
				var scanEntry = archive.GetEntry("scan.json")
					?? throw new InvalidDataException("The result package does not contain scan.json.");
				using var snapshot = ResultDeltaLog.Open(packageFullPath);
				var identity = ReadSourceIdentity(packageFullPath, source, scanEntry) with { Generation = snapshot.Generation };
				long dataOffset = identity.EntryDataOffset;
				int projectedRootKind = 0;
				bool resumableProjectedSource = snapshot.Generation == 0 && projectedGroups && dataOffset >= 0 &&
					TryGetProjectedRootKind(source, identity, out projectedRootKind);

				string actualPath = indexFullPath;
				var cached = FindMatchingCache(ref actualPath, policyKey, identity, readOnly: false);
				if (cached == null && projectedGroups && identity.Generation == 0 && dataOffset >= 0 &&
					File.Exists(indexFullPath) && CanReplaceCache(indexFullPath) &&
					TryRestoreMaterializedIndex(packageFullPath, indexFullPath, scanEntry, identity, policyKey, token, progress)) {
					actualPath = indexFullPath;
					cached = TryOpenCache(indexFullPath, policyKey, identity, false);
				}
				if (cached == null && extension != null && File.Exists(indexFullPath) && CanReplaceCache(indexFullPath)) {
					actualPath = indexFullPath;
					cached = TryExtendExclusions(indexFullPath, identity, policyKey, extension, token);
				}
				if (cached != null && actualPath != indexFullPath && CanReplaceCache(indexFullPath)) {
					cached.Dispose();
					// When an incremental save commits, its old reader still pins the
					// canonical cache. Reclaim that space once both generations are idle.
					try {
						if (CanReplaceCache(actualPath)) PromoteOwnedBuild(actualPath, indexFullPath);
					}
					catch (IOException) { /* A concurrent reader may still hold the cache. */ }
					actualPath = indexFullPath;
					cached = FindMatchingCache(ref actualPath, policyKey, identity, readOnly: false);
				}
				if (cached != null) {
					try {
						FileStream? retainedSource = HasSourcePayloads(cached) ? source : null;
						var result = new DiskResultIndex(cached, actualPath, retainedSource, identity);
						transferredSource = retainedSource != null;
						DeleteOwnedBuildFiles(indexFullPath + ".projection-stage.sqlite");
						return result;
					}
					catch (Exception ex) when (IsCacheReadError(ex)) {
						cached.Dispose();
					}
				}

				string ownedTempPath = indexFullPath + ".tmp-" + Guid.NewGuid().ToString("N");
				try {
					string? projectedStagePath = null;
					if (resumableProjectedSource) {
						string candidateStagePath = indexFullPath + ".projection-stage.sqlite";
						try {
							if (BuildProjectedStage(
								candidateStagePath,
								source,
								identity,
								policyKey,
								projectedRootKind,
								token,
								progress))
								projectedStagePath = candidateStagePath;
						}
						catch (ProjectionStageResumeException) {
							DeleteProjectedStageFiles(candidateStagePath);
						}
					}

					BuildDatabase(
						ownedTempPath,
						scanEntry,
						policyKey,
						identity,
						normalizeGroup,
						token,
						progress,
						projectedGroups && dataOffset >= 0 && snapshot.Generation == 0,
						projectedStagePath, archive, snapshot);
					DeleteOwnedBuildFiles(ownedTempPath + StagingSuffix);
					token.ThrowIfCancellationRequested();
					actualPath = indexFullPath;
					for (int slot = 0; !CanReplaceCache(actualPath); slot++)
						actualPath = GenerationPath(indexFullPath, policyKey, identity, slot);
					PromoteOwnedBuild(ownedTempPath, actualPath);
					var connection = OpenConnection(actualPath, create: false);
					ExecutePragma(connection, "PRAGMA journal_mode = WAL; BEGIN DEFERRED; SELECT schema_version FROM store_meta;");
					FileStream? retainedSource = HasSourcePayloads(connection) ? source : null;
					var result = new DiskResultIndex(connection, actualPath, retainedSource, identity);
					transferredSource = retainedSource != null;
					if (projectedStagePath != null) DeleteOwnedBuildFiles(projectedStagePath);
					return result;
				}
				catch {
					DeleteOwnedBuildFiles(ownedTempPath + StagingSuffix);
					DeleteOwnedBuildFiles(ownedTempPath);
					throw;
				}
			}
			finally {
				if (!transferredSource) source.Dispose();
			}
		}

		static SqliteConnection? TryOpenCache(string indexPath, string policyKey, SourceIdentity identity, bool readOnly,
			Func<string, bool>? acceptPrevious = null) {
			if (!File.Exists(indexPath)) return null;

			SqliteConnection? connection = null;
			try {
				if (readOnly) {
					// Keep the source physically read-only while allowing an independent rank database to be written.
					connection = OpenConnection(":memory:", create: true);
					AttachDatabase(connection, "browse_store", ReadOnlyUri(indexPath));
					ExecutePragma(connection, $"PRAGMA browse_store.cache_size = -{PageCacheKiB}; PRAGMA browse_store.mmap_size = 0;");
				}
				else {
					connection = OpenConnection(indexPath, create: false);
					ExecutePragma(connection, "PRAGMA journal_mode = WAL;");
				}
				// The metadata, totals and all subsequent row reads must describe the same generation.
				ExecutePragma(connection, "BEGIN DEFERRED;");
				using var command = connection.CreateCommand();
				command.CommandText =
					"SELECT schema_version, policy_key, source_entry_length, source_entry_crc, " +
					"source_file_size, source_file_mtime_ticks, source_entry_data_offset, source_reference_count, cache_valid " +
					"FROM store_meta LIMIT 2;";
				using var reader = command.ExecuteReader();
				if (!reader.Read()) {
					connection.Dispose();
					return null;
				}

				bool matches =
					reader.GetInt32(0) == SchemaVersion &&
					(string.Equals(reader.GetString(1), policyKey, StringComparison.Ordinal) || acceptPrevious?.Invoke(reader.GetString(1)) == true) &&
					reader.GetInt64(2) == identity.EntryLength &&
					reader.GetInt64(3) == identity.EntryCrc &&
					reader.GetInt64(4) == identity.FileLength &&
					reader.GetInt64(5) == identity.FileMtimeTicks &&
					reader.GetInt64(6) == identity.EntryDataOffset &&
					reader.GetInt64(7) >= 0 &&
					reader.GetInt32(8) == 1;
				bool oneRowOnly = !reader.Read();
				reader.Close();
				if (!matches || !oneRowOnly || ReadDeltaBase(connection).Generation != identity.Generation) {
					connection.Dispose();
					return null;
				}
				return connection;
			}
			catch (Exception ex) when (IsCacheReadError(ex)) {
				connection?.Dispose();
				return null;
			}
		}

		static bool IsCacheReadError(Exception exception) =>
			exception is SqliteException or InvalidCastException or InvalidOperationException or FormatException;

		static string DatabaseUri(string path, bool readOnly = false) {
			var uri = new Uri(Path.GetFullPath(path));
			string file = uri.IsUnc ? "file:////" + uri.AbsoluteUri["file://".Length..] : uri.AbsoluteUri;
			if (OperatingSystem.IsWindows())
				return file + (readOnly ? "?mode=ro&" : "?") + "vfs=win32-longpath";
			return file + (readOnly ? "?mode=ro" : "");
		}

		static string ReadOnlyUri(string path) => DatabaseUri(path, readOnly: true);

		static void AttachDatabase(SqliteConnection connection, string schema, string path) {
			using var attach = connection.CreateCommand();
			attach.CommandText = $"ATTACH DATABASE $path AS {schema};";
			attach.Parameters.AddWithValue("$path", path);
			attach.ExecuteNonQuery();
		}

		static SqliteConnection OpenConnection(string path, bool create, bool readOnly = false) {
			var connectionString = new SqliteConnectionStringBuilder {
				// URI mode must be enabled at open time for SQLite to honor mode=ro on later ATTACHes.
				DataSource = path == ":memory:" ? "file::memory:" : DatabaseUri(path),
				Mode = readOnly ? SqliteOpenMode.ReadOnly : create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
				Cache = SqliteCacheMode.Private,
				Pooling = false
			}.ToString();
			var connection = new SqliteConnection(connectionString);
			connection.Open();
			ExecutePragma(connection, "PRAGMA busy_timeout = 5000;");
			ExecutePragma(connection, "PRAGMA temp_store = FILE;");
			ExecutePragma(connection, $"PRAGMA cache_size = -{PageCacheKiB};");
			ExecutePragma(connection, "PRAGMA mmap_size = 0;");
			return connection;
		}

		static void BuildDatabase(
			string databasePath,
			ZipArchiveEntry scanEntry,
			string policyKey,
			SourceIdentity identity,
			Func<List<DuplicateItemVM>, bool, List<DuplicateItemVM>> normalizeGroup,
			CancellationToken token,
			Action<long>? progress,
			bool projectedGroups,
			string? persistentProjectionStagePath, ZipArchive archive, ResultDeltaLog snapshot) {
			using var connection = OpenConnection(databasePath, create: true);
			using var pressure = new IndexBuildPressure(databasePath);
			using var budget = new IndexIoBudget(token, pressure);
			using var sqlBudget = budget.AttachSqliteProgressHandler(connection);
			ExecutePragma(connection, "PRAGMA page_size = 4096;");
			ExecutePragma(connection, "PRAGMA journal_mode = DELETE;");
			ExecutePragma(connection, "PRAGMA synchronous = FULL;");
			// Keep staging rows in an owned file so the final commit does not
			// have to compact the normalized database around all the deleted pages.
			using (var attach = connection.CreateCommand()) {
				attach.CommandText = "ATTACH DATABASE $path AS staging;";
				attach.Parameters.AddWithValue("$path", persistentProjectionStagePath ?? databasePath + StagingSuffix);
				attach.ExecuteNonQuery();
			}
			ExecutePragma(connection, $"PRAGMA staging.cache_size = -{PageCacheKiB};");

			using var transaction = connection.BeginTransaction();
			CreateResultTables(connection, transaction);
			if (persistentProjectionStagePath == null)
				Execute(connection, transaction,
					"CREATE TABLE staging.stage_rows (" +
					"id INTEGER PRIMARY KEY, " +
					"source_group_id BLOB NOT NULL, " +
					"path TEXT NOT NULL, " +
					"checked INTEGER NOT NULL, " +
					"image INTEGER NOT NULL, " +
					"similarity REAL NOT NULL, " +
					"size INTEGER NOT NULL, " +
					"duration INTEGER NOT NULL, " +
					"resolution INTEGER NOT NULL, " +
					"created INTEGER NOT NULL, " +
					"source_offset INTEGER, " +
					"source_length INTEGER, " +
					"source_crc INTEGER, " +
					"payload BLOB);");
			bool anyMarkedVariantPath = false;
			long sourceRows = 0;
			if (persistentProjectionStagePath == null) {
			using (var stageInsert = connection.CreateCommand()) {
				stageInsert.Transaction = transaction;
				stageInsert.CommandText =
					"INSERT INTO staging.stage_rows(source_group_id, path, checked, image, similarity, size, duration, resolution, created, " +
					"source_offset, source_length, source_crc, payload) " +
					"VALUES ($group_id, $path, $checked, $image, $similarity, $size, $duration, $resolution, $created, " +
					"$source_offset, $source_length, $source_crc, $payload);";
				var groupParameter = stageInsert.Parameters.Add("$group_id", SqliteType.Blob);
				var stagePathParameter = stageInsert.Parameters.Add("$path", SqliteType.Text);
				var stageCheckedParameter = stageInsert.Parameters.Add("$checked", SqliteType.Integer);
				var stageImageParameter = stageInsert.Parameters.Add("$image", SqliteType.Integer);
				var stageSimilarityParameter = stageInsert.Parameters.Add("$similarity", SqliteType.Real);
				var stageSizeParameter = stageInsert.Parameters.Add("$size", SqliteType.Integer);
				var stageDurationParameter = stageInsert.Parameters.Add("$duration", SqliteType.Integer);
				var stageResolutionParameter = stageInsert.Parameters.Add("$resolution", SqliteType.Integer);
				var stageCreatedParameter = stageInsert.Parameters.Add("$created", SqliteType.Integer);
				var sourceOffsetParameter = stageInsert.Parameters.Add("$source_offset", SqliteType.Integer);
				var sourceLengthParameter = stageInsert.Parameters.Add("$source_length", SqliteType.Integer);
				var sourceCrcParameter = stageInsert.Parameters.Add("$source_crc", SqliteType.Integer);
				var stagePayload = stageInsert.Parameters.Add("$payload", SqliteType.Blob);
				stageInsert.Prepare();

				foreach (ScanResultRow sourceRow in ResultDeltaReplay.ReadRows(archive, snapshot, token)) {
					token.ThrowIfCancellationRequested();
					byte[] json = sourceRow.Payload;
					sourceRows++;
					if ((sourceRows & 127) == 0) {
						budget.Checkpoint();
						progress?.Invoke(sourceRows);
					}

					var item = JsonSerializer.Deserialize(
						json,
						GuiJsonFieldsContext.Default.DuplicateItemVM);
					if (item?.ItemInfo == null) continue;

					var info = item.ItemInfo;
					string path = info.Path ?? string.Empty;
					anyMarkedVariantPath |= RetentionVariantPairFilter.IsMarkedVariantPath(path);
					groupParameter.Value = info.GroupId.ToByteArray();
					stagePathParameter.Value = path;
					stageCheckedParameter.Value = item.Checked ? 1 : 0;
					stageImageParameter.Value = info.IsImage ? 1 : 0;
					stageSimilarityParameter.Value = info.Similarity;
					stageSizeParameter.Value = info.SizeLong;
					stageDurationParameter.Value = info.Duration.Ticks;
					stageResolutionParameter.Value = info.FrameSizeInt;
					stageCreatedParameter.Value = info.DateCreated.Ticks;
					bool hasSourceReference = identity.EntryDataOffset >= 0 && sourceRow.Offset >= 0;
					if (hasSourceReference && (sourceRow.Offset < 0 || sourceRow.Offset > identity.EntryLength - json.Length))
						throw new InvalidDataException("A scan result row is outside the STORED scan.json entry.");
					sourceOffsetParameter.Value = hasSourceReference
						? checked(identity.EntryDataOffset + sourceRow.Offset)
						: DBNull.Value;
					sourceLengthParameter.Value = hasSourceReference ? json.Length : DBNull.Value;
					sourceCrcParameter.Value = hasSourceReference ? (long)Crc32.HashToUInt32(json) : DBNull.Value;
					stagePayload.Value = projectedGroups ? DBNull.Value : json;
					stageInsert.ExecuteNonQuery();
				}
			}
			progress?.Invoke(sourceRows);
			token.ThrowIfCancellationRequested();
			}
			else {
				using var checkpoint = connection.CreateCommand();
				checkpoint.Transaction = transaction;
				checkpoint.CommandText =
					"SELECT last_committed_row_id, any_marked_variant_path, complete " +
					"FROM staging.projection_meta WHERE id = 1;";
				using var reader = checkpoint.ExecuteReader();
				if (!reader.Read())
					throw new InvalidDataException("The projected result stage is incomplete or malformed.");
				sourceRows = reader.GetInt64(0);
				anyMarkedVariantPath = reader.GetInt32(1) != 0;
				if (reader.GetInt32(2) == 0 || reader.Read())
					throw new InvalidDataException("The projected result stage is incomplete or malformed.");
				token.ThrowIfCancellationRequested();
			}

			Execute(connection, transaction,
				"CREATE INDEX IF NOT EXISTS staging.stage_rows_group_id_id ON stage_rows(source_group_id, id);");
			Execute(connection, transaction,
				"CREATE TABLE IF NOT EXISTS staging.stage_groups (first_id INTEGER PRIMARY KEY, source_group_id BLOB NOT NULL UNIQUE);");
			Execute(connection, transaction, "DELETE FROM staging.stage_groups;");
			Execute(connection, transaction,
				"INSERT INTO staging.stage_groups(first_id, source_group_id) " +
				"SELECT MIN(id), source_group_id FROM staging.stage_rows GROUP BY source_group_id;");
			using var groupRowsCommand = connection.CreateCommand();
			groupRowsCommand.Transaction = transaction;
			// Walk groups in first-seen order and members in source order through one cursor.
			groupRowsCommand.CommandText = """
				SELECT r.id, r.source_group_id, r.path, r.checked, r.image, r.similarity, r.size,
				       r.duration, r.resolution, r.created, r.source_offset, r.source_length,
				       r.source_crc, r.payload, g.first_id
				FROM staging.stage_groups AS g CROSS JOIN staging.stage_rows AS r
				WHERE r.source_group_id = g.source_group_id
				ORDER BY g.first_id, r.id;
				""";

			using var rowInsert = connection.CreateCommand();
			rowInsert.Transaction = transaction;
			rowInsert.CommandText =
				"INSERT INTO rows(group_id, path, checked, image, similarity, size, duration, resolution, created, payload, " +
				"source_offset, source_length, source_crc) " +
				"VALUES ($group_id, $path, $checked, $image, $similarity, $size, $duration, $resolution, $created, $payload, " +
				"$source_offset, $source_length, $source_crc);";
			var rowGroupParameter = rowInsert.Parameters.Add("$group_id", SqliteType.Blob);
			var pathParameter = rowInsert.Parameters.Add("$path", SqliteType.Text);
			var checkedParameter = rowInsert.Parameters.Add("$checked", SqliteType.Integer);
			var imageParameter = rowInsert.Parameters.Add("$image", SqliteType.Integer);
			var similarityParameter = rowInsert.Parameters.Add("$similarity", SqliteType.Real);
			var sizeParameter = rowInsert.Parameters.Add("$size", SqliteType.Integer);
			var durationParameter = rowInsert.Parameters.Add("$duration", SqliteType.Integer);
			var resolutionParameter = rowInsert.Parameters.Add("$resolution", SqliteType.Integer);
			var createdParameter = rowInsert.Parameters.Add("$created", SqliteType.Integer);
			var sourceOffsetIndexParameter = rowInsert.Parameters.Add("$source_offset", SqliteType.Integer);
			var sourceLengthIndexParameter = rowInsert.Parameters.Add("$source_length", SqliteType.Integer);
			var sourceCrcIndexParameter = rowInsert.Parameters.Add("$source_crc", SqliteType.Integer);
			var payloadParameter = rowInsert.Parameters.Add("$payload", SqliteType.Blob);
			rowInsert.Prepare();

			// Track only the groups changed by import policy. Their unfiltered
			// originals must not reappear when rebuilding from the immutable ZIP.
			Execute(connection, transaction, "CREATE TABLE delta_projection(source BLOB PRIMARY KEY) WITHOUT ROWID");
			Execute(connection, transaction, "CREATE TABLE delta_origin(gid BLOB PRIMARY KEY, original BLOB NOT NULL)");
			using var rememberOrigin = connection.CreateCommand();
			rememberOrigin.Transaction = transaction;
			rememberOrigin.CommandText = "INSERT OR IGNORE INTO delta_origin VALUES($gid,$original)";
			var projectedId = rememberOrigin.Parameters.Add("$gid", SqliteType.Blob);
			var rawId = rememberOrigin.Parameters.Add("$original", SqliteType.Blob);
			using var mark = connection.CreateCommand();
			mark.Transaction = transaction;
			mark.CommandText = "INSERT OR IGNORE INTO delta_projection VALUES($group)";
			var markedGroup = mark.Parameters.Add("$group", SqliteType.Blob);
			void Mark(Guid group) {
				markedGroup.Value = group.ToByteArray();
				mark.ExecuteNonQuery();
			}
			long sourceReferenceCount = 0;
			int processedGroups = 0;
			using var rowsReader = groupRowsCommand.ExecuteReader();
			bool hasRow = rowsReader.Read();
			while (hasRow) {
				if ((processedGroups++ & 15) == 0) budget.Checkpoint();
				var firstRow = rowsReader.GetInt64(14);
				var originalItems = new List<DuplicateItemVM>();
				var originals = new Dictionary<long, (StageRow Row, DuplicateItemVM Item)>();
				do {
					token.ThrowIfCancellationRequested();
					var stageRow = ReadStageRow(rowsReader);
					var item = projectedGroups
						? CreateProjectedItem(stageRow)
						: JsonSerializer.Deserialize(
							stageRow.Payload ?? throw new InvalidDataException("A staged result row is missing its payload."),
							GuiJsonFieldsContext.Default.DuplicateItemVM);
					if (item?.ItemInfo == null) continue;
					item.IndexedResultId = stageRow.Id;
					originalItems.Add(item);
					originals.Add(stageRow.Id, (stageRow, item));
				} while ((hasRow = rowsReader.Read()) && rowsReader.GetInt64(14) == firstRow);
				var originalGroup = new Guid(originals.First().Value.Row.SourceGroupId);
				var normalizedItems = normalizeGroup(originalItems, anyMarkedVariantPath)
					?? throw new InvalidDataException("The result-group normalizer returned null.");

				if (originals.Count != normalizedItems.Count || normalizedItems.Any(row => row?.ItemInfo?.GroupId != originalGroup)) {
					Mark(originalGroup);
					foreach (var normalized in normalizedItems) {
						if (normalized?.ItemInfo is not { } member || member.GroupId == originalGroup) continue;
						Mark(member.GroupId);
						projectedId.Value = member.GroupId.ToByteArray();
						rawId.Value = originalGroup.ToByteArray();
						rememberOrigin.ExecuteNonQuery();
					}
				}
				for (int i = 0; i < normalizedItems.Count; i++) {
					token.ThrowIfCancellationRequested();
					var item = normalizedItems[i];
					if (item?.ItemInfo == null) continue;
					var info = item.ItemInfo;
					bool matched = originals.TryGetValue(item.IndexedResultId, out var original);
					if (projectedGroups && !matched)
						throw new InvalidDataException("The result-group normalizer returned a row without its source id.");
					var stageRow = original.Row;
					if (projectedGroups && (!stageRow.SourceOffset.HasValue || !stageRow.SourceLength.HasValue || !stageRow.SourceCrc.HasValue))
						throw new InvalidDataException("The projected result row has no STORED source reference.");
					if (projectedGroups && !MatchesProjectedMetadata(item, stageRow))
						throw new InvalidDataException("The projected result normalizer changed fields outside the projected group id.");

					bool unchangedPayload = !projectedGroups && matched &&
						ReferenceEquals(original.Item, item) &&
						item.Checked == stageRow.Checked && info.GroupId == new Guid(stageRow.SourceGroupId) &&
						info.Path == stageRow.Path && info.IsImage == stageRow.Image &&
						info.Similarity == (float)stageRow.Similarity && info.SizeLong == stageRow.Size &&
						info.Duration.Ticks == stageRow.Duration && info.FrameSizeInt == stageRow.Resolution &&
						info.DateCreated.Ticks == stageRow.Created;
					byte[]? payload = projectedGroups || (unchangedPayload && stageRow.SourceOffset.HasValue)
						? null
						: unchangedPayload
							? stageRow.Payload
							: JsonSerializer.SerializeToUtf8Bytes(item, GuiJsonFieldsContext.Default.DuplicateItemVM);
					rowGroupParameter.Value = info.GroupId.ToByteArray();
					pathParameter.Value = projectedGroups ? stageRow.Path : info.Path ?? string.Empty;
					checkedParameter.Value = projectedGroups ? (stageRow.Checked ? 1 : 0) : (item.Checked ? 1 : 0);
					imageParameter.Value = projectedGroups ? (stageRow.Image ? 1 : 0) : (info.IsImage ? 1 : 0);
					similarityParameter.Value = projectedGroups ? stageRow.Similarity : info.Similarity;
					sizeParameter.Value = projectedGroups ? stageRow.Size : info.SizeLong;
					durationParameter.Value = projectedGroups ? stageRow.Duration : info.Duration.Ticks;
					resolutionParameter.Value = projectedGroups ? stageRow.Resolution : info.FrameSizeInt;
					createdParameter.Value = projectedGroups ? stageRow.Created : info.DateCreated.Ticks;
					payloadParameter.Value = payload is null ? (object)DBNull.Value : payload;
					sourceOffsetIndexParameter.Value = payload == null ? stageRow.SourceOffset!.Value : DBNull.Value;
					sourceLengthIndexParameter.Value = payload == null ? stageRow.SourceLength!.Value : DBNull.Value;
					sourceCrcIndexParameter.Value = payload == null ? stageRow.SourceCrc!.Value : DBNull.Value;
					rowInsert.ExecuteNonQuery();
					if (payload == null) sourceReferenceCount++;
				}
			}

			rowsReader.Close();

			IndexResultTables(connection, transaction);
			using (var metadataInsert = connection.CreateCommand()) {
				metadataInsert.Transaction = transaction;
				metadataInsert.CommandText =
					"INSERT INTO store_meta(schema_version, policy_key, source_entry_length, source_entry_crc, " +
					"source_file_size, source_file_mtime_ticks, source_entry_data_offset, source_reference_count, cache_valid) " +
					"VALUES ($schema, $policy, $entry_length, $entry_crc, $file_size, $mtime, $data_offset, $source_refs, 1);";
				metadataInsert.Parameters.AddWithValue("$schema", SchemaVersion);
				metadataInsert.Parameters.AddWithValue("$policy", policyKey);
				metadataInsert.Parameters.AddWithValue("$entry_length", identity.EntryLength);
				metadataInsert.Parameters.AddWithValue("$entry_crc", (long)identity.EntryCrc);
				metadataInsert.Parameters.AddWithValue("$file_size", identity.FileLength);
				metadataInsert.Parameters.AddWithValue("$mtime", identity.FileMtimeTicks);
				metadataInsert.Parameters.AddWithValue("$data_offset", identity.EntryDataOffset);
				metadataInsert.Parameters.AddWithValue("$source_refs", sourceReferenceCount);
				metadataInsert.ExecuteNonQuery();
				if (identity.Generation != 0) {
					Execute(connection, transaction, "ALTER TABLE store_meta ADD COLUMN delta_generation INTEGER NOT NULL DEFAULT 0");
					metadataInsert.CommandText = "UPDATE store_meta SET delta_generation=$generation";
					metadataInsert.Parameters.AddWithValue("$generation", identity.Generation);
					metadataInsert.ExecuteNonQuery();
				}
			}

			token.ThrowIfCancellationRequested();
			transaction.Commit();
		}

		static void CreateResultTables(SqliteConnection connection, SqliteTransaction transaction) {
			Execute(connection, transaction,
				"CREATE TABLE store_meta (" +
				"schema_version INTEGER NOT NULL, " +
				"policy_key TEXT NOT NULL, " +
				"source_entry_length INTEGER NOT NULL, " +
				"source_entry_crc INTEGER NOT NULL, " +
				"source_file_size INTEGER NOT NULL, " +
				"source_file_mtime_ticks INTEGER NOT NULL, " +
				"source_entry_data_offset INTEGER NOT NULL, " +
				"source_reference_count INTEGER NOT NULL, " +
				"cache_valid INTEGER NOT NULL);");
			Execute(connection, transaction,
				"CREATE TABLE rows (" +
				"id INTEGER PRIMARY KEY, " +
				"group_id BLOB NOT NULL, " +
				"path TEXT NOT NULL, " +
				"checked INTEGER NOT NULL, " +
				"image INTEGER NOT NULL, " +
				"similarity REAL NOT NULL, " +
				"size INTEGER NOT NULL, " +
				"duration INTEGER NOT NULL, " +
				"resolution INTEGER NOT NULL, " +
				"created INTEGER NOT NULL, " +
				"payload BLOB, " +
				"source_offset INTEGER, " +
				"source_length INTEGER, " +
				"source_crc INTEGER, " +
				"CHECK ((payload IS NOT NULL AND source_offset IS NULL AND source_length IS NULL AND source_crc IS NULL) OR " +
				"(payload IS NULL AND source_offset IS NOT NULL AND source_length > 0 AND source_crc IS NOT NULL)));");
			Execute(connection, transaction,
				"CREATE TABLE group_stats (" +
				"group_id BLOB PRIMARY KEY, " +
				"first_row INTEGER NOT NULL, " +
				"row_count INTEGER NOT NULL, " +
				"total_size INTEGER NOT NULL, " +
				"positive_size INTEGER NOT NULL, " +
				"savings INTEGER NOT NULL, " +
				"checked_count INTEGER NOT NULL, " +
				"checked_bytes INTEGER NOT NULL);");
		}

		static void IndexResultTables(SqliteConnection connection, SqliteTransaction transaction) {
			Execute(connection, transaction,
				"CREATE INDEX rows_group_id_id ON rows(group_id, id, size, checked);");
			Execute(connection, transaction,
				"INSERT INTO group_stats(group_id, first_row, row_count, total_size, positive_size, savings, checked_count, checked_bytes) " +
				"SELECT group_id, MIN(id), COUNT(*), COALESCE(SUM(size), 0), " +
				"COALESCE(SUM(max(size, 0)), 0), " +
				"COALESCE(SUM(CASE WHEN size > 0 THEN size ELSE 0 END), 0) - " +
				"COALESCE(MAX(CASE WHEN size > 0 THEN size ELSE 0 END), 0), " +
				"COALESCE(SUM(CASE WHEN checked <> 0 THEN 1 ELSE 0 END), 0), " +
				"COALESCE(SUM(CASE WHEN checked <> 0 AND size > 0 THEN size ELSE 0 END), 0) " +
				"FROM rows GROUP BY group_id;");
			Execute(connection, transaction,
				"CREATE INDEX rows_path_group_id ON rows(path, group_id);");
			Execute(connection, transaction,
				"CREATE INDEX group_stats_total_size_first_row ON group_stats(total_size, first_row);");
			Execute(connection, transaction,
				"CREATE INDEX group_stats_row_count_first_row ON group_stats(row_count, first_row);");
			Execute(connection, transaction, "CREATE INDEX group_stats_first ON group_stats(first_row);");
			Execute(connection, transaction, "CREATE INDEX group_stats_bytes_desc ON group_stats(total_size DESC, first_row);");
			Execute(connection, transaction, "CREATE INDEX group_stats_count_desc ON group_stats(row_count DESC, first_row);");
			Execute(connection, transaction, """
				CREATE TABLE store_totals AS SELECT
				    (SELECT COALESCE(SUM(row_count), 0) FROM group_stats) AS rows,
				    (SELECT COUNT(*) FROM group_stats) AS groups,
				    (SELECT COALESCE(SUM(positive_size), 0) FROM group_stats) AS bytes,
				    (SELECT COALESCE(SUM(savings), 0) FROM group_stats) AS savings,
				    (SELECT COALESCE(SUM(checked_count), 0) FROM group_stats) AS checked_rows,
				    (SELECT COALESCE(SUM(checked_bytes), 0) FROM group_stats) AS checked_bytes;
				""");
		}

		static DiskResultTotals ReadTotals(SqliteConnection connection) {
			using var command = connection.CreateCommand();
			command.CommandText = "SELECT rows, groups, bytes, savings, checked_rows, checked_bytes FROM store_totals;";
			using var reader = command.ExecuteReader();
			if (!reader.Read()) return default;
			return new DiskResultTotals(
				reader.GetInt64(0),
				reader.GetInt64(1),
				reader.GetInt64(2),
				reader.GetInt64(3),
				reader.GetInt64(4),
				reader.GetInt64(5));
		}

		static StageRow ReadStageRow(SqliteDataReader reader) => new(
			reader.GetInt64(0),
			reader.GetFieldValue<byte[]>(1),
			reader.GetString(2),
			reader.GetBoolean(3),
			reader.GetBoolean(4),
			reader.GetDouble(5),
			reader.GetInt64(6),
			reader.GetInt64(7),
			reader.GetInt64(8),
			reader.GetInt64(9),
			reader.IsDBNull(10) ? null : reader.GetInt64(10),
			reader.IsDBNull(11) ? null : reader.GetInt32(11),
			reader.IsDBNull(12) ? null : reader.GetInt64(12),
			reader.IsDBNull(13) ? null : reader.GetFieldValue<byte[]>(13));

		static DuplicateItemVM CreateProjectedItem(StageRow row) {
			var item = new DuplicateItemVM {
				ItemInfo = new DuplicateItem {
					GroupId = new Guid(row.SourceGroupId),
					Path = row.Path,
					Folder = Path.GetDirectoryName(row.Path) ?? string.Empty,
					IsImage = row.Image,
					Similarity = (float)row.Similarity,
					SizeLong = row.Size,
					Duration = TimeSpan.FromTicks(row.Duration),
					FrameSizeInt = checked((int)row.Resolution),
					DateCreated = new DateTime(row.Created)
				},
				Checked = row.Checked
			};
			item.IndexedResultId = row.Id;
			return item;
		}

		static bool MatchesProjectedMetadata(DuplicateItemVM item, StageRow row) =>
			item.Checked == row.Checked && item.ItemInfo.Path == row.Path &&
			item.ItemInfo.IsImage == row.Image && item.ItemInfo.Similarity == (float)row.Similarity &&
			item.ItemInfo.SizeLong == row.Size && item.ItemInfo.Duration.Ticks == row.Duration &&
			item.ItemInfo.FrameSizeInt == row.Resolution && item.ItemInfo.DateCreated.Ticks == row.Created;

		static bool HasSourcePayloads(SqliteConnection connection) {
			using var command = connection.CreateCommand();
			command.CommandText = "SELECT source_reference_count FROM store_meta LIMIT 1;";
			return Convert.ToInt64(command.ExecuteScalar()) != 0;
		}

		byte[] ReadPayload(SqliteDataReader reader, int payloadColumn, int offsetColumn, int lengthColumn, int crcColumn) =>
			ReadPayload(reader, payloadColumn, offsetColumn, lengthColumn, crcColumn, null, out _);

		byte[] ReadPayload(SqliteDataReader reader, int payloadColumn, int offsetColumn, int lengthColumn, int crcColumn,
			byte[]? buffer, out int size) {
			size = 0;
			if (!reader.IsDBNull(payloadColumn)) {
				byte[] embedded = reader.GetFieldValue<byte[]>(payloadColumn);
				size = embedded.Length;
				return embedded;
			}
			if (sourcePayloadReader is null || reader.IsDBNull(offsetColumn) || reader.IsDBNull(lengthColumn) || reader.IsDBNull(crcColumn))
				throw new InvalidDataException("An indexed result row has no readable payload.");

			long length = reader.GetInt64(lengthColumn);
			if (length <= 0 || length > Array.MaxLength)
				throw new InvalidDataException("An indexed result row has an invalid source payload length.");
			size = checked((int)length);
			byte[] payload;
			if (buffer != null && size <= buffer.Length) {
				payload = buffer;
				sourcePayloadReader.Read(reader.GetInt64(offsetColumn), payload.AsSpan(0, size));
			}
			else payload = sourcePayloadReader.Read(reader.GetInt64(offsetColumn), size);
			if (Crc32.HashToUInt32(payload.AsSpan(0, size)) != unchecked((uint)reader.GetInt64(crcColumn)))
				throw new InvalidDataException("An indexed result row failed its source payload CRC check.");
			return payload;
		}

		DuplicateItemVM ReadIndexedItem(SqliteDataReader reader, int payloadColumn, int offsetColumn,
			int lengthColumn, int crcColumn, int groupColumn) {
			var item = JsonSerializer.Deserialize(
				ReadPayload(reader, payloadColumn, offsetColumn, lengthColumn, crcColumn),
				GuiJsonFieldsContext.Default.DuplicateItemVM)
				?? throw new InvalidDataException("An indexed result row is missing.");
			if (item.ItemInfo == null) throw new InvalidDataException("An indexed result row has no file information.");
			item.ItemInfo.GroupId = new Guid(reader.GetFieldValue<byte[]>(groupColumn));
			return item;
		}

		IEnumerable<long> ReadExternalExclusions() {
			if (!HasPrunedRows || rankConnection == null) yield break;
			using var command = rankConnection.CreateCommand();
			command.CommandText = "SELECT id FROM result_excluded_rows ORDER BY id";
			using var rows = command.ExecuteReader();
			while (rows.Read()) yield return rows.GetInt64(0);
		}

		internal IEnumerable<(long Id, DuplicateItemVM Item)> ReadAll(CancellationToken token) {
			using var excluded = ReadExternalExclusions().GetEnumerator();
			bool hasExcluded = excluded.MoveNext();
			using var command = Connection.CreateCommand();
			command.CommandText = $"SELECT r.id, r.payload, r.source_offset, r.source_length, r.source_crc, r.group_id " +
				$"FROM rows r WHERE {LocalRetentionTest} ORDER BY r.id;";
			using var reader = command.ExecuteReader();
			while (reader.Read()) {
				token.ThrowIfCancellationRequested();
				long id = reader.GetInt64(0);
				while (hasExcluded && excluded.Current < id) hasExcluded = excluded.MoveNext();
				if (hasExcluded && excluded.Current == id) continue;
				var item = ReadIndexedItem(reader, 1, 2, 3, 4, 5);
				yield return (id, item);
			}
		}

		// A successful archive save is authoritative. Update just the edited cached
		// rows so a normal review session does not force another full index build.
		internal void RebaseSavedPackage(string packagePath,
			IReadOnlyDictionary<long, DiskResultRowEdit> edits, IReadOnlyDictionary<long, bool> checkedEdits,
			DiskResultSaveMap? savedRows = null) {
			FileStream? candidatePackage = null;
			StoredPayloadReader? candidatePayloadReader = null;
			bool transactionCommitted = false;
			bool attachedPruning = false;
			ExecutePragma(Connection, "COMMIT;");
			try {
				if (HasPrunedRows && ownedRankPath != null) {
					AttachDatabase(Connection, "save_rank", ReadOnlyUri(ownedRankPath));
					attachedPruning = true;
				}
				string packageFullPath = Path.GetFullPath(packagePath);
				candidatePackage = new FileStream(packageFullPath, FileMode.Open, FileAccess.Read,
					FileShare.Read | FileShare.Delete, bufferSize: 131072, FileOptions.RandomAccess);
				long savedEntryLength;
				uint savedEntryCrc;
				long savedDataOffset;
				using (var zip = new ZipArchive(candidatePackage, ZipArchiveMode.Read, leaveOpen: true)) {
					var entry = zip.GetEntry("scan.json") ?? throw new InvalidDataException("Missing saved scan.json.");
					savedEntryLength = entry.Length;
					savedEntryCrc = entry.Crc32;
					savedDataOffset =
						ZipStoredEntryLocator.TryFindStoredEntry(candidatePackage, "scan.json", out var storedEntry) &&
						storedEntry.Length == entry.Length && storedEntry.Crc32 == entry.Crc32 &&
						storedEntry.CompressedLength == entry.CompressedLength
							? storedEntry.DataOffset
							: -1;
				}
				long savedFileLength = candidatePackage.Length;
				long savedFileMtimeTicks = File.GetLastWriteTimeUtc(packageFullPath).Ticks;
				bool rebindReferences = savedRows != null && savedDataOffset >= 0;
				long retainedSourceReferenceCount = 0;
				if (rebindReferences) {
					savedRows!.EnsureComplete();
					retainedSourceReferenceCount = ValidateSavedMapRows(savedRows);
				}

				long sourceReferenceCount;
				using (var transaction = Connection.BeginTransaction()) {
					using (var sourceRefsRead = Connection.CreateCommand()) {
						sourceRefsRead.Transaction = transaction;
						sourceRefsRead.CommandText = "SELECT source_reference_count FROM store_meta LIMIT 1;";
						sourceReferenceCount = Convert.ToInt64(sourceRefsRead.ExecuteScalar());
					}
					if (HasPrunedRows) {
						using var prunedRefs = Connection.CreateCommand();
						prunedRefs.Transaction = transaction;
						prunedRefs.CommandText = "SELECT count(*) FROM rows r WHERE r.source_offset IS NOT NULL AND NOT (" +
							RetainedRowTest + ");";
						sourceReferenceCount -= Convert.ToInt64(prunedRefs.ExecuteScalar());
						Execute(Connection, transaction, "DELETE FROM rows AS r WHERE NOT (" + RetainedRowTest + ");");
						string schema = attachedPruning ? "save_rank" : "temp";
						Execute(Connection, transaction, $"""
							DELETE FROM group_stats WHERE group_id IN (SELECT group_id FROM {schema}.result_pruned_groups);
							INSERT INTO group_stats SELECT * FROM {schema}.result_remaining_group_stats;
							DELETE FROM store_totals;
							INSERT INTO store_totals
							SELECT coalesce(sum(row_count),0), count(*), coalesce(sum(positive_size),0),
							       coalesce(sum(savings),0), coalesce(sum(checked_count),0), coalesce(sum(checked_bytes),0)
							FROM group_stats;
							""");
					}
					using var read = Connection.CreateCommand();
					read.Transaction = transaction;
					read.CommandText = "SELECT group_id, checked, max(size, 0), payload, source_offset, source_length, source_crc FROM rows WHERE id = $id";
					var readId = read.Parameters.Add("$id", SqliteType.Integer);
					using var write = Connection.CreateCommand();
					write.Transaction = transaction;
					write.CommandText = "UPDATE rows SET checked = $checked, payload = $payload, " +
						"source_offset = NULL, source_length = NULL, source_crc = NULL WHERE id = $id";
					var writeId = write.Parameters.Add("$id", SqliteType.Integer);
					var writeChecked = write.Parameters.Add("$checked", SqliteType.Integer);
					var payload = write.Parameters.Add("$payload", SqliteType.Blob);
					using var aggregate = Connection.CreateCommand();
					aggregate.Transaction = transaction;
					aggregate.CommandText = """
						UPDATE group_stats SET checked_count = checked_count + $count,
						                       checked_bytes = checked_bytes + $bytes WHERE group_id = $group;
						UPDATE store_totals SET checked_rows = checked_rows + $count, checked_bytes = checked_bytes + $bytes;
						""";
					var setGroup = aggregate.Parameters.Add("$group", SqliteType.Blob);
					var setCount = aggregate.Parameters.Add("$count", SqliteType.Integer);
					var setBytes = aggregate.Parameters.Add("$bytes", SqliteType.Integer);
					long editedSourceReferenceCount = 0;
					foreach (var (id, edit) in edits) {
						readId.Value = id;
						byte[] group;
						bool originallyChecked;
						bool originallyReferencedSource;
						long bytes;
						DuplicateItemVM saved;
						using (var reader = read.ExecuteReader()) {
							if (!reader.Read()) continue;
							group = (byte[])reader[0];
							originallyChecked = reader.GetBoolean(1);
							bytes = reader.GetInt64(2);
							originallyReferencedSource = !reader.IsDBNull(4);
							saved = ReadIndexedItem(reader, 3, 4, 5, 6, 0);
						}
						bool selected = checkedEdits.TryGetValue(id, out var value) ? value : originallyChecked;
						edit.Apply(saved);
						saved.Checked = selected;
						writeId.Value = id;
						writeChecked.Value = selected ? 1 : 0;
						payload.Value = JsonSerializer.SerializeToUtf8Bytes(saved, GuiJsonFieldsContext.Default.DuplicateItemVM);
						write.ExecuteNonQuery();
						if (originallyReferencedSource) {
							sourceReferenceCount--;
							editedSourceReferenceCount++;
						}
						int delta = (selected ? 1 : 0) - (originallyChecked ? 1 : 0);
						if (delta == 0) continue;
						setGroup.Value = group;
						setCount.Value = delta;
						setBytes.Value = delta * bytes;
						aggregate.ExecuteNonQuery();
					}
					if (sourceReferenceCount < 0)
						throw new InvalidDataException("The result index source-reference count is inconsistent.");

					// An explicit full save incorporates all current rows and patches.
					Execute(Connection, transaction, "CREATE TABLE IF NOT EXISTS delta_projection(source BLOB PRIMARY KEY) WITHOUT ROWID; DELETE FROM delta_projection; DROP TABLE IF EXISTS delta_origin;");
					using (var meta = Connection.CreateCommand()) {
						meta.Transaction = transaction;
						meta.CommandText = "SELECT count(*) FROM pragma_table_info('store_meta') WHERE name='delta_generation'";
						if (Convert.ToInt32(meta.ExecuteScalar()) == 1)
							Execute(Connection, transaction, "UPDATE store_meta SET delta_generation=0");
					}
					if (rebindReferences) {
						if (retainedSourceReferenceCount - editedSourceReferenceCount != sourceReferenceCount)
							throw new InvalidDataException("The saved result map does not cover every referenced index row.");
						RebindSourceReferences(transaction, savedRows!, savedDataOffset, savedEntryLength);
						if (sourceReferenceCount > 0)
							candidatePayloadReader = new StoredPayloadReader(candidatePackage!, savedDataOffset, savedEntryLength);
						UpdateSavedSourceIdentity(Connection, transaction, savedEntryLength, savedEntryCrc,
							savedFileLength, savedFileMtimeTicks, savedDataOffset, sourceReferenceCount, cacheValid: true);
					}
					else if (sourceReferenceCount > 0) {
						using var meta = Connection.CreateCommand();
						meta.Transaction = transaction;
						meta.CommandText = "UPDATE store_meta SET source_reference_count = $source_refs, cache_valid = 0;";
						meta.Parameters.AddWithValue("$source_refs", sourceReferenceCount);
						meta.ExecuteNonQuery();
					}
					else {
						UpdateSavedSourceIdentity(Connection, transaction, savedEntryLength, savedEntryCrc,
							savedFileLength, savedFileMtimeTicks, savedDataOffset, 0, cacheValid: true);
					}
					transaction.Commit();
					transactionCommitted = true;
					if (rebindReferences) {
						var oldPackage = sourcePackage;
						if (sourceReferenceCount > 0) {
							sourcePackage = candidatePackage;
							sourcePayloadReader = candidatePayloadReader;
							candidatePackage = null;
							candidatePayloadReader = null;
						}
						else {
							sourcePackage = null;
							sourcePayloadReader = null;
						}
						oldPackage?.Dispose();
					}
					else if (sourceReferenceCount == 0) {
						var oldPackage = sourcePackage;
						sourcePackage = null;
						sourcePayloadReader = null;
						oldPackage?.Dispose();
					}
				}
				HasPrunedRows = false;
				Totals = ReadTotals(Connection);
			}
			catch {
				if (!transactionCommitted) InvalidateCacheBestEffort();
				throw;
			}
			finally {
				candidatePackage?.Dispose();
				if (attachedPruning) ExecutePragma(Connection, "DETACH DATABASE save_rank;");
				PinViewSnapshot();
			}
		}

		long ValidateSavedMapRows(DiskResultSaveMap savedRows) {
			using var mapRows = savedRows.ReadRecords().GetEnumerator();
			using var command = Connection.CreateCommand();
			command.CommandText = $"SELECT r.id, r.source_offset FROM rows r WHERE {RetainedRowTest} ORDER BY r.id;";
			using var reader = command.ExecuteReader();
			long sourceReferences = 0;
			while (reader.Read()) {
				if (!mapRows.MoveNext() || mapRows.Current.Id != reader.GetInt64(0))
					throw new InvalidDataException("The saved result map does not match the indexed output rows.");
				if (!reader.IsDBNull(1)) sourceReferences++;
			}
			if (mapRows.MoveNext())
				throw new InvalidDataException("The saved result map contains extra rows.");
			return sourceReferences;
		}

		void RebindSourceReferences(SqliteTransaction transaction, DiskResultSaveMap savedRows,
			long dataOffset, long entryLength) {
			using var update = Connection.CreateCommand();
			update.Transaction = transaction;
			update.CommandText = "UPDATE rows SET source_offset = $offset, source_length = $length, source_crc = $crc " +
				"WHERE id = $id AND source_offset IS NOT NULL;";
			var id = update.Parameters.Add("$id", SqliteType.Integer);
			var offset = update.Parameters.Add("$offset", SqliteType.Integer);
			var length = update.Parameters.Add("$length", SqliteType.Integer);
			var crc = update.Parameters.Add("$crc", SqliteType.Integer);
			foreach (var record in savedRows.ReadRecords()) {
				if (record.Offset > entryLength - record.Length)
					throw new InvalidDataException("A saved result map row is outside scan.json.");
				id.Value = record.Id;
				offset.Value = checked(dataOffset + record.Offset);
				length.Value = record.Length;
				crc.Value = (long)record.Crc32;
				update.ExecuteNonQuery();
			}
		}

		static void UpdateSavedSourceIdentity(SqliteConnection connection, SqliteTransaction transaction,
			long entryLength, uint entryCrc,
			long fileLength, long fileMtimeTicks, long dataOffset, long sourceReferenceCount, bool cacheValid) {
			using var meta = connection.CreateCommand();
			meta.Transaction = transaction;
			meta.CommandText = """
				UPDATE store_meta SET source_entry_length = $length, source_entry_crc = $crc,
				                      source_file_size = $size, source_file_mtime_ticks = $mtime,
				                      source_entry_data_offset = $data_offset, source_reference_count = $source_refs,
				                      cache_valid = $cache_valid;
				""";
			meta.Parameters.AddWithValue("$length", entryLength);
			meta.Parameters.AddWithValue("$crc", (long)entryCrc);
			meta.Parameters.AddWithValue("$size", fileLength);
			meta.Parameters.AddWithValue("$mtime", fileMtimeTicks);
			meta.Parameters.AddWithValue("$data_offset", dataOffset);
			meta.Parameters.AddWithValue("$source_refs", sourceReferenceCount);
			meta.Parameters.AddWithValue("$cache_valid", cacheValid ? 1 : 0);
			meta.ExecuteNonQuery();
		}

		void InvalidateCacheBestEffort() {
			try {
				using var command = Connection.CreateCommand();
				command.CommandText = "UPDATE store_meta SET cache_valid = 0;";
				command.ExecuteNonQuery();
			}
			catch (SqliteException) { }
			catch (InvalidOperationException) { }
		}

		public void Dispose() {
			try { Connection.Dispose(); }
			finally {
				sourcePackage?.Dispose();
				ReleaseQueryOrder();
			}
		}

		static bool CanReplaceCache(string path) {
			if (!File.Exists(path) || !File.Exists(path + "-shm")) return true;
			try {
				using var old = OpenConnection(path, create: false);
				ExecutePragma(old, "PRAGMA busy_timeout = 0;");
				using var mode = old.CreateCommand();
				// A busy generation can be kept intact. Do not spend the driver's
				// default 30 seconds retrying this optional replacement probe.
				mode.CommandTimeout = 1;
				mode.CommandText = "PRAGMA journal_mode = DELETE;";
				return string.Equals(mode.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase);
			}
			catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) {
				// Another viewer still has this generation open. Its WAL and row
				// offsets remain valid while the new viewer uses its own derived file.
				return false;
			}
		}

		static void ExecutePragma(SqliteConnection connection, string sql) {
			using var command = connection.CreateCommand();
			command.CommandText = sql;
			command.ExecuteNonQuery();
		}

		static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql) {
			using var command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = sql;
			command.ExecuteNonQuery();
		}

		static void PromoteOwnedBuild(string tempPath, string indexPath) {
			if (File.Exists(indexPath)) {
				File.Replace(tempPath, indexPath, destinationBackupFileName: null);
				return;
			}

			try {
				File.Move(tempPath, indexPath);
			}
			catch (IOException) when (File.Exists(indexPath)) {
				File.Replace(tempPath, indexPath, destinationBackupFileName: null);
			}
		}

		static void DeleteOwnedBuildFiles(string tempPath) {
			foreach (string path in new[] { tempPath, tempPath + "-journal", tempPath + "-wal", tempPath + "-shm" }) {
				try {
					if (File.Exists(path)) File.Delete(path);
				}
				catch { /* Best-effort cleanup is limited to this invocation's unique temporary name. */ }
			}
		}

		readonly record struct SourceIdentity(
			long EntryLength,
			uint EntryCrc,
			long FileLength,
			long FileMtimeTicks,
			long EntryDataOffset, long Generation = 0);

		readonly record struct StageRow(
			long Id,
			byte[] SourceGroupId,
			string Path,
			bool Checked,
			bool Image,
			double Similarity,
			long Size,
			long Duration,
			long Resolution,
			long Created,
			long? SourceOffset,
			int? SourceLength,
			long? SourceCrc,
			byte[]? Payload);

		internal sealed class StoredPayloadReader {
			const int ReadAheadSize = 1024 * 1024;
			const int MinimumSequentialBytes = 4 * 1024;
			const long SequentialGapLimit = 64;
			readonly SafeFileHandle handle;
			readonly long sourceEntryStart;
			readonly long sourceEntryEnd;
			readonly byte[] readAhead = new byte[ReadAheadSize];
			readonly object gate = new();
			long readAheadStart = -1;
			int readAheadLength;
			long previousEnd = -1;
			int sequentialBytes;
			internal long BytesRead { get; private set; }

			internal StoredPayloadReader(FileStream source, long entryStart, long entryLength) {
				handle = source.SafeFileHandle;
				sourceEntryStart = entryStart;
				sourceEntryEnd = checked(entryStart + entryLength);
			}

			internal byte[] Read(long offset, int length) {
				ValidateExtent(offset, length);
				var payload = new byte[length];
				Read(offset, payload);
				return payload;
			}

			void ValidateExtent(long offset, int length) {
				if (length <= 0 || offset < sourceEntryStart || offset > sourceEntryEnd - length)
					throw new InvalidDataException("An indexed result row points outside scan.json.");
			}

			internal void Read(long offset, Span<byte> payload) {
				int length = payload.Length;
				ValidateExtent(offset, length);
				lock (gate) {
					bool continuous = previousEnd >= 0 && offset >= previousEnd && offset - previousEnd <= SequentialGapLimit;
					// A pair of adjacent rows often ends a group. Only speculate after
					// a sustained run and never prefetch more than the run has consumed.
					int window = continuous ? sequentialBytes : 0;
					sequentialBytes = (int)Math.Min(ReadAheadSize, (long)window + length);
					if (!CopyFromReadAhead(offset, payload)) {
						if (window >= MinimumSequentialBytes && length <= window) {
							FillReadAhead(offset, window);
							readAhead.AsSpan(0, length).CopyTo(payload);
						}
						else ReadExactlyAt(offset, payload);
					}
					previousEnd = checked(offset + length);
				}
			}

			bool CopyFromReadAhead(long offset, Span<byte> destination) {
				if (readAheadStart < 0 || offset < readAheadStart) return false;
				long relative = offset - readAheadStart;
				if (relative > readAheadLength || destination.Length > readAheadLength - relative) return false;
				readAhead.AsSpan(checked((int)relative), destination.Length).CopyTo(destination);
				return true;
			}

			void FillReadAhead(long offset, int window) {
				int length = checked((int)Math.Min(window, sourceEntryEnd - offset));
				ReadExactlyAt(offset, readAhead.AsSpan(0, length));
				readAheadStart = offset;
				readAheadLength = length;
			}

			void ReadExactlyAt(long offset, Span<byte> destination) {
				int read = 0;
				while (read < destination.Length) {
					int count = RandomAccess.Read(handle, destination[read..], checked(offset + read));
					if (count == 0) throw new EndOfStreamException("The indexed result source package was truncated.");
					read += count;
					BytesRead += count;
				}
			}
		}
	}
}
