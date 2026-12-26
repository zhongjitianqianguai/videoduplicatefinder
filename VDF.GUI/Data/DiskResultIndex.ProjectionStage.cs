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
//     along with this program.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System;
using System.IO;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using VDF.Core.Utils;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		const int ProjectionStageVersion = 1;
		const int ProjectionStageBatchRows = 8192;
		const string ProjectionStageStrategy = "projected-groups-stored-v1";

		static bool TryGetProjectedRootKind(FileStream source, SourceIdentity identity, out int rootKind) {
			rootKind = 0;
			if (identity.EntryDataOffset < 0 || identity.EntryLength <= 0) return false;

			var handle = source.SafeFileHandle;
			var buffer = new byte[4096];
			long offset = 0;
			bool firstBuffer = true;
			while (offset < identity.EntryLength) {
				int length = checked((int)Math.Min(buffer.Length, identity.EntryLength - offset));
				int read = RandomAccess.Read(handle, buffer.AsSpan(0, length), checked(identity.EntryDataOffset + offset));
				if (read == 0) throw new EndOfStreamException("The STORED scan.json entry was truncated.");
				int index = 0;
				if (firstBuffer && read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
					index = 3;
				firstBuffer = false;
				for (; index < read; index++) {
					byte value = buffer[index];
					if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
					if (value == (byte)'[') rootKind = (int)ProjectionRootKind.Array;
					else if (value == (byte)'{') rootKind = (int)ProjectionRootKind.Envelope;
					return rootKind != 0;
				}
				offset += read;
			}
			return false;
		}

		static bool BuildProjectedStage(
			string stagePath,
			FileStream source,
			SourceIdentity identity,
			string policyKey,
			int rootKind,
			CancellationToken token,
			Action<long>? progress) {
			using var connection = OpenOrCreateProjectedStage(stagePath, identity, policyKey, rootKind, out var state);
			using var pressure = new IndexBuildPressure(stagePath);
			using var budget = new IndexIoBudget(token, pressure);
			using var sqlBudget = budget.AttachSqliteProgressHandler(connection);
			progress?.Invoke(state.LastCommittedRowId);

			try {
			while (!state.Complete) {
				token.ThrowIfCancellationRequested();
				long batchStartOffset = state.NextReadOffset;
				long sourceRows = state.LastCommittedRowId;
				bool anyMarkedVariantPath = state.AnyMarkedVariantPath;
				int rowsInBatch = 0;
				bool complete;
				long nextReadOffset;
				using var transaction = connection.BeginTransaction();
				using var stageInsert = connection.CreateCommand();
				stageInsert.Transaction = transaction;
				stageInsert.CommandText =
					"INSERT INTO stage_rows(id, source_group_id, path, checked, image, similarity, size, duration, resolution, created, " +
					"source_offset, source_length, source_crc, payload) " +
					"VALUES ($id, $group_id, $path, $checked, $image, $similarity, $size, $duration, $resolution, $created, " +
					"$source_offset, $source_length, $source_crc, NULL);";
				var idParameter = stageInsert.Parameters.Add("$id", SqliteType.Integer);
				var groupParameter = stageInsert.Parameters.Add("$group_id", SqliteType.Blob);
				var pathParameter = stageInsert.Parameters.Add("$path", SqliteType.Text);
				var checkedParameter = stageInsert.Parameters.Add("$checked", SqliteType.Integer);
				var imageParameter = stageInsert.Parameters.Add("$image", SqliteType.Integer);
				var similarityParameter = stageInsert.Parameters.Add("$similarity", SqliteType.Real);
				var sizeParameter = stageInsert.Parameters.Add("$size", SqliteType.Integer);
				var durationParameter = stageInsert.Parameters.Add("$duration", SqliteType.Integer);
				var resolutionParameter = stageInsert.Parameters.Add("$resolution", SqliteType.Integer);
				var createdParameter = stageInsert.Parameters.Add("$created", SqliteType.Integer);
				var sourceOffsetParameter = stageInsert.Parameters.Add("$source_offset", SqliteType.Integer);
				var sourceLengthParameter = stageInsert.Parameters.Add("$source_length", SqliteType.Integer);
				var sourceCrcParameter = stageInsert.Parameters.Add("$source_crc", SqliteType.Integer);
				stageInsert.Prepare();

				using (var stream = CreateProjectedResumeStream(source.SafeFileHandle, identity, batchStartOffset, rootKind))
			using (var rows = ScanResultRowReader.ReadRowsWithOffsets(stream, token).GetEnumerator()) {
					while (rowsInBatch < ProjectionStageBatchRows && rows.MoveNext()) {
						token.ThrowIfCancellationRequested();
						var sourceRow = rows.Current;
						long rowOffset = MapProjectedRowOffset(sourceRow.Offset, batchStartOffset, rootKind);
						if (rowOffset < batchStartOffset || rowOffset > identity.EntryLength - sourceRow.Payload.Length)
							throw new InvalidDataException("A projected scan row is outside scan.json.");
						sourceRows = checked(sourceRows + 1);
						rowsInBatch++;
						if ((sourceRows & 127) == 0) {
							budget.Checkpoint();
						progress?.Invoke(sourceRows);
						// Progress handlers can cancel the active scan; keep the current batch atomic.
						token.ThrowIfCancellationRequested();
					}

					var item = JsonSerializer.Deserialize(
						sourceRow.Payload,
						GuiJsonFieldsContext.Default.DuplicateItemVM);
					if (item?.ItemInfo == null) continue;

					var info = item.ItemInfo;
					string path = info.Path ?? string.Empty;
					anyMarkedVariantPath |= RetentionVariantPairFilter.IsMarkedVariantPath(path);
					idParameter.Value = sourceRows;
					groupParameter.Value = info.GroupId.ToByteArray();
					pathParameter.Value = path;
					checkedParameter.Value = item.Checked ? 1 : 0;
					imageParameter.Value = info.IsImage ? 1 : 0;
					similarityParameter.Value = info.Similarity;
					sizeParameter.Value = info.SizeLong;
					durationParameter.Value = info.Duration.Ticks;
					resolutionParameter.Value = info.FrameSizeInt;
					createdParameter.Value = info.DateCreated.Ticks;
					sourceOffsetParameter.Value = checked(identity.EntryDataOffset + rowOffset);
					sourceLengthParameter.Value = sourceRow.Payload.Length;
					sourceCrcParameter.Value = (long)Crc32.HashToUInt32(sourceRow.Payload);
					stageInsert.ExecuteNonQuery();
				}

				// Looking ahead gives a safe token boundary for the next physical read. If this
				// returns false, the reader also validates the closing delimiter and document tail.
				if (rows.MoveNext()) {
					nextReadOffset = MapProjectedRowOffset(rows.Current.Offset, batchStartOffset, rootKind);
					complete = false;
				}
				else {
					nextReadOffset = identity.EntryLength;
					complete = true;
				}
				if (!complete && (nextReadOffset < batchStartOffset || nextReadOffset >= identity.EntryLength))
					throw new InvalidDataException("The projected stage parser returned an unsafe resume position.");
			}

				using (var checkpoint = connection.CreateCommand()) {
					checkpoint.Transaction = transaction;
					checkpoint.CommandText =
						"UPDATE projection_meta SET last_committed_row_id = $row_id, next_read_offset = $next_offset, " +
						"any_marked_variant_path = $marked, complete = $complete WHERE id = 1;";
					checkpoint.Parameters.AddWithValue("$row_id", sourceRows);
					checkpoint.Parameters.AddWithValue("$next_offset", nextReadOffset);
					checkpoint.Parameters.AddWithValue("$marked", anyMarkedVariantPath ? 1 : 0);
					checkpoint.Parameters.AddWithValue("$complete", complete ? 1 : 0);
					checkpoint.ExecuteNonQuery();
				}
				budget.Checkpoint();
				token.ThrowIfCancellationRequested();
				transaction.Commit();
				state = new ProjectionStageSnapshot(sourceRows, nextReadOffset, anyMarkedVariantPath, complete);
				if ((state.LastCommittedRowId & 127) != 0) progress?.Invoke(state.LastCommittedRowId);
			}
			}
			catch (Exception ex) when (state.LastCommittedRowId > 0 && (ex is JsonException or InvalidDataException)) {
				throw new ProjectionStageResumeException(ex);
			}

			return true;
		}

		static SqliteConnection OpenOrCreateProjectedStage(
			string stagePath,
			SourceIdentity identity,
			string policyKey,
			int rootKind,
			out ProjectionStageSnapshot state) {
			if (File.Exists(stagePath)) {
				SqliteConnection? existing = null;
				try {
					existing = OpenConnection(stagePath, create: false);
					if (TryReadProjectedStage(existing, identity, policyKey, rootKind, out state)) return existing;
				}
				catch (Exception ex) when (IsInvalidProjectedStageError(ex)) {
				}
				existing?.Dispose();
				DeleteProjectedStageFiles(stagePath);
			}
			else if (File.Exists(stagePath + "-journal") || File.Exists(stagePath + "-wal") || File.Exists(stagePath + "-shm"))
				DeleteProjectedStageFiles(stagePath);

			var connection = OpenConnection(stagePath, create: true);
			try {
				ExecutePragma(connection, "PRAGMA page_size = 4096;");
				ExecutePragma(connection, "PRAGMA journal_mode = DELETE;");
				ExecutePragma(connection, "PRAGMA synchronous = FULL;");
				using (var transaction = connection.BeginTransaction()) {
				Execute(connection, transaction,
					"CREATE TABLE projection_meta (" +
					"id INTEGER PRIMARY KEY CHECK (id = 1), " +
					"stage_version INTEGER NOT NULL, " +
					"source_schema_version INTEGER NOT NULL, " +
					"strategy TEXT NOT NULL, " +
					"policy_key TEXT NOT NULL, " +
					"source_entry_length INTEGER NOT NULL, " +
					"source_entry_crc INTEGER NOT NULL, " +
					"source_file_length INTEGER NOT NULL, " +
					"source_file_mtime_ticks INTEGER NOT NULL, " +
					"source_entry_data_offset INTEGER NOT NULL, " +
					"root_kind INTEGER NOT NULL, " +
					"last_committed_row_id INTEGER NOT NULL, " +
					"next_read_offset INTEGER NOT NULL, " +
					"any_marked_variant_path INTEGER NOT NULL, " +
					"complete INTEGER NOT NULL);");
				Execute(connection, transaction,
					"CREATE TABLE stage_rows (" +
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
					"source_offset INTEGER NOT NULL, " +
					"source_length INTEGER NOT NULL, " +
					"source_crc INTEGER NOT NULL, " +
					"payload BLOB);");
				using var insert = connection.CreateCommand();
				insert.Transaction = transaction;
				insert.CommandText =
					"INSERT INTO projection_meta(id, stage_version, source_schema_version, strategy, policy_key, " +
					"source_entry_length, source_entry_crc, source_file_length, source_file_mtime_ticks, source_entry_data_offset, " +
					"root_kind, last_committed_row_id, next_read_offset, any_marked_variant_path, complete) " +
					"VALUES (1, $stage_version, $schema, $strategy, $policy, $entry_length, $entry_crc, $file_length, $mtime, " +
					"$data_offset, $root_kind, 0, 0, 0, 0);";
				insert.Parameters.AddWithValue("$stage_version", ProjectionStageVersion);
				insert.Parameters.AddWithValue("$schema", SchemaVersion);
				insert.Parameters.AddWithValue("$strategy", ProjectionStageStrategy);
				insert.Parameters.AddWithValue("$policy", policyKey);
				insert.Parameters.AddWithValue("$entry_length", identity.EntryLength);
				insert.Parameters.AddWithValue("$entry_crc", (long)identity.EntryCrc);
				insert.Parameters.AddWithValue("$file_length", identity.FileLength);
				insert.Parameters.AddWithValue("$mtime", identity.FileMtimeTicks);
				insert.Parameters.AddWithValue("$data_offset", identity.EntryDataOffset);
				insert.Parameters.AddWithValue("$root_kind", rootKind);
				insert.ExecuteNonQuery();
					transaction.Commit();
				}
				state = new ProjectionStageSnapshot(0, 0, false, false);
				return connection;
			}
			catch {
				connection.Dispose();
				DeleteOwnedBuildFiles(stagePath);
				throw;
			}
		}

		static bool TryReadProjectedStage(
			SqliteConnection connection,
			SourceIdentity identity,
			string policyKey,
			int rootKind,
			out ProjectionStageSnapshot state) {
			using var command = connection.CreateCommand();
			command.CommandText =
				"SELECT stage_version, source_schema_version, strategy, policy_key, source_entry_length, source_entry_crc, " +
				"source_file_length, source_file_mtime_ticks, source_entry_data_offset, root_kind, last_committed_row_id, " +
				"next_read_offset, any_marked_variant_path, complete FROM projection_meta LIMIT 2;";
			using var reader = command.ExecuteReader();
			if (!reader.Read()) {
				state = default;
				return false;
			}
			long lastRowId = reader.GetInt64(10);
			long nextReadOffset = reader.GetInt64(11);
			bool anyMarkedVariantPath = reader.GetInt32(12) != 0;
			bool complete = reader.GetInt32(13) != 0;
			bool matches =
				reader.GetInt32(0) == ProjectionStageVersion &&
				reader.GetInt32(1) == SchemaVersion &&
				string.Equals(reader.GetString(2), ProjectionStageStrategy, StringComparison.Ordinal) &&
				string.Equals(reader.GetString(3), policyKey, StringComparison.Ordinal) &&
				reader.GetInt64(4) == identity.EntryLength &&
				reader.GetInt64(5) == identity.EntryCrc &&
				reader.GetInt64(6) == identity.FileLength &&
				reader.GetInt64(7) == identity.FileMtimeTicks &&
				reader.GetInt64(8) == identity.EntryDataOffset &&
				reader.GetInt32(9) == rootKind;
			bool oneRowOnly = !reader.Read();
			reader.Close();
			if (!matches || !oneRowOnly || lastRowId < 0 || nextReadOffset < 0 || nextReadOffset > identity.EntryLength ||
				(complete && nextReadOffset != identity.EntryLength) || (!complete && nextReadOffset >= identity.EntryLength)) {
				state = default;
				return false;
			}
			using (var verify = connection.CreateCommand()) {
				verify.CommandText = "SELECT COALESCE(MAX(id), 0) FROM stage_rows;";
				using var verifyReader = verify.ExecuteReader();
				if (!verifyReader.Read() || verifyReader.GetInt64(0) > lastRowId) {
					state = default;
					return false;
				}
			}
			state = new ProjectionStageSnapshot(lastRowId, nextReadOffset, anyMarkedVariantPath, complete);
			return true;
		}

		static Stream CreateProjectedResumeStream(SafeFileHandle handle, SourceIdentity identity, long offset, int rootKind) {
			if (offset < 0 || offset > identity.EntryLength) throw new InvalidDataException("The projected stage read offset is invalid.");
			byte[] prefix = offset == 0
				? Array.Empty<byte>()
				: rootKind == (int)ProjectionRootKind.Array
					? new byte[] { (byte)'[' }
					: Encoding.UTF8.GetBytes("{\"items\":[");
			return new ProjectedResumeStream(handle, checked(identity.EntryDataOffset + offset), identity.EntryLength - offset, prefix);
		}

		static long MapProjectedRowOffset(long parserOffset, long resumeOffset, int rootKind) {
			int prefixLength = resumeOffset == 0 ? 0 : rootKind == (int)ProjectionRootKind.Array ? 1 : 10;
			long relative = checked(parserOffset - prefixLength);
			if (relative < 0) throw new InvalidDataException("The projected scan parser returned an invalid row offset.");
			return checked(resumeOffset + relative);
		}

		static void DeleteProjectedStageFiles(string stagePath) {
			foreach (string path in new[] { stagePath, stagePath + "-journal", stagePath + "-wal", stagePath + "-shm" })
				if (File.Exists(path)) File.Delete(path);
		}

		static bool IsInvalidProjectedStageError(Exception exception) =>
			exception is InvalidCastException or InvalidOperationException or FormatException ||
			exception is SqliteException sqlite && sqlite.SqliteErrorCode is 1 or 11 or 17 or 26;

		readonly record struct ProjectionStageSnapshot(
			long LastCommittedRowId,
			long NextReadOffset,
			bool AnyMarkedVariantPath,
			bool Complete);

		sealed class ProjectionStageResumeException : Exception {
			internal ProjectionStageResumeException(Exception innerException)
				: base("The projected stage cannot safely resume at its saved JSON offset.", innerException) { }
		}

		enum ProjectionRootKind {
			Array = 1,
			Envelope = 2
		}

		sealed class ProjectedResumeStream : Stream {
			readonly SafeFileHandle handle;
			readonly long sourceOffset;
			readonly long sourceLength;
			readonly byte[] prefix;
			int prefixOffset;
			long sourcePosition;

			internal ProjectedResumeStream(SafeFileHandle handle, long sourceOffset, long sourceLength, byte[] prefix) {
				this.handle = handle;
				this.sourceOffset = sourceOffset;
				this.sourceLength = sourceLength;
				this.prefix = prefix;
			}

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => checked(prefix.Length + sourceLength);
			public override long Position { get => checked(prefixOffset + sourcePosition); set => throw new NotSupportedException(); }

			public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

			public override int Read(Span<byte> buffer) {
				if (buffer.IsEmpty) return 0;
				int written = 0;
				if (prefixOffset < prefix.Length) {
					int prefixBytes = Math.Min(buffer.Length, prefix.Length - prefixOffset);
					prefix.AsSpan(prefixOffset, prefixBytes).CopyTo(buffer);
					prefixOffset += prefixBytes;
					written += prefixBytes;
					buffer = buffer[prefixBytes..];
				}
				if (buffer.IsEmpty || sourcePosition >= sourceLength) return written;
				int read = RandomAccess.Read(
					handle,
					buffer[..checked((int)Math.Min(buffer.Length, sourceLength - sourcePosition))],
					checked(sourceOffset + sourcePosition));
				sourcePosition = checked(sourcePosition + read);
				return written + read;
			}

			public override void Flush() { }
			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
			public override void SetLength(long value) => throw new NotSupportedException();
			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		}
	}
}
