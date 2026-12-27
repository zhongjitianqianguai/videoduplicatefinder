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
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace VDF.GUI.Data {
	/// <summary>
	/// Disk-backed thumbnail-index lookup for packages whose JSON index is too large
	/// to keep as a Dictionary. The base SQLite file is derived from one ZIP entry;
	/// new entries remain in a disposable session database until a full index is exported.
	/// </summary>
	internal sealed class IndexedThumbnailDirectory : IDisposable {
		const int SchemaVersion = 1;
		const long LargeIndexThreshold = 8L * 1024 * 1024;
		const int PageCacheKiB = 2048;
		const int RowsPerCheckpoint = 256;

		static readonly object cacheBuildGate = new();

		readonly object gate = new();
		readonly string sessionPath;
		readonly SqliteConnection baseConnection;
		readonly SqliteConnection sessionConnection;
		readonly SqliteCommand baseLookup;
		readonly SqliteCommand sessionLookup;
		readonly SqliteCommand sessionInsert;
		readonly SqliteCommand baseEnumerate;
		readonly SqliteCommand sessionEnumerate;
		bool disposed;

		readonly record struct Entry(string Key, long Offset, int Length);

		IndexedThumbnailDirectory(string sessionPath, SqliteConnection baseConnection, SqliteConnection sessionConnection) {
			this.sessionPath = sessionPath;
			this.baseConnection = baseConnection;
			this.sessionConnection = sessionConnection;
			baseLookup = Prepare(baseConnection, "SELECT payload_offset, payload_length FROM entries WHERE key = $key LIMIT 1;");
			sessionLookup = Prepare(sessionConnection, "SELECT payload_offset, payload_length FROM added WHERE key = $key LIMIT 1;");
			sessionInsert = Prepare(sessionConnection,
				"INSERT INTO added(key, payload_offset, payload_length) VALUES ($key, $offset, $length) " +
				"ON CONFLICT(key) DO UPDATE SET payload_offset = excluded.payload_offset, payload_length = excluded.payload_length;");
			baseEnumerate = Prepare(baseConnection,
				"SELECT key, payload_offset, payload_length FROM entries ORDER BY key;");
			sessionEnumerate = Prepare(sessionConnection,
				"SELECT key, payload_offset, payload_length FROM added ORDER BY key;");
		}

		internal static bool ShouldUse(long indexLength) => indexLength > LargeIndexThreshold;

		internal static void PrepareForWorker(string packagePath, CancellationToken token) {
			using var zip = System.IO.Compression.ZipFile.OpenRead(packagePath);
			var entry = zip.GetEntry("thumbs.idx");
			if (entry == null || !ShouldUse(entry.Length)) return;
			string cache = packagePath + ".browse-thumbs.sqlite";
			using var lease = DiskResultIndex.AcquireBuildLease(cache, token);
			CleanPreviewBuildFiles(cache);
			using (var cached = TryOpenCache(cache, entry.Crc32, entry.Length)) {
				if (cached != null) return;
			}
			using var pressure = new IndexBuildPressure(packagePath);
			using var budget = new IndexIoBudget(token, pressure);
			string path = cache + ".input";
			try {
			using var directory = Open(path, cache,
				cache + ".changes", entry.Crc32, entry.Length, budget, token, () => {
					using var from = entry.Open();
					using var to = File.Create(path);
					var buffer = new byte[64 * 1024];
					int bytes;
					while ((bytes = from.Read(buffer)) != 0) {
						to.Write(buffer, 0, bytes);
						budget.Checkpoint();
					}
				});
			}
			finally { CleanPreviewBuildFiles(cache); }
		}

		internal static void CleanStoppedPreviewBuild(string packagePath) {
			string cache = packagePath + ".browse-thumbs.sqlite";
			if (!File.Exists(cache + ".build.lock")) return;
			try {
				using var lease = File.Open(cache + ".build.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
				CleanPreviewBuildFiles(cache);
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}

		static void CleanPreviewBuildFiles(string cache) {
			File.Delete(cache + ".input");
			DeleteOwnedDatabase(cache + ".changes");
			string prefix = Path.GetFileName(cache) + ".building-";
			foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(cache)!, prefix + "*")) {
				string suffix = Path.GetFileName(path)[prefix.Length..];
				if (suffix.Length >= 32 && Guid.TryParseExact(suffix[..32], "N", out _) &&
					suffix[32..] is "" or "-journal" or "-wal" or "-shm") File.Delete(path);
			}
		}

		internal static IndexedThumbnailDirectory Open(
			string sourceIndexPath,
			string cachePath,
			string sessionPath,
			long sourceEntryCrc,
			long sourceEntryLength,
			IndexIoBudget budget,
			CancellationToken token,
			Action? materializeSource = null, bool allowSmallBase = false) {
			ArgumentException.ThrowIfNullOrWhiteSpace(sourceIndexPath);
			ArgumentException.ThrowIfNullOrWhiteSpace(cachePath);
			ArgumentException.ThrowIfNullOrWhiteSpace(sessionPath);
			ArgumentNullException.ThrowIfNull(budget);
			if (!ShouldUse(sourceEntryLength) && !allowSmallBase)
				throw new ArgumentOutOfRangeException(nameof(sourceEntryLength), "The disk-backed path is only for indexes larger than 8 MiB.");
			token.ThrowIfCancellationRequested();

			string sourceFullPath = Path.GetFullPath(sourceIndexPath);
			string cacheFullPath = Path.GetFullPath(cachePath);
			string sessionFullPath = Path.GetFullPath(sessionPath);
			if (PathEquals(sourceFullPath, cacheFullPath) || PathEquals(sourceFullPath, sessionFullPath) ||
				PathEquals(cacheFullPath, sessionFullPath))
				throw new ArgumentException("Source, persistent cache, and session index paths must be different.");
			if (File.Exists(sessionFullPath))
				throw new IOException("The session thumbnail-index database path already exists.");

			string? cacheDirectory = Path.GetDirectoryName(cacheFullPath);
			string? sessionDirectory = Path.GetDirectoryName(sessionFullPath);
			if (string.IsNullOrEmpty(cacheDirectory) || string.IsNullOrEmpty(sessionDirectory))
				throw new ArgumentException("The thumbnail-index databases must have parent directories.");
			Directory.CreateDirectory(cacheDirectory);
			Directory.CreateDirectory(sessionDirectory);

			SqliteConnection? baseConnection = null;
			SqliteConnection? sessionConnection = null;
			try {
				lock (cacheBuildGate) {
					token.ThrowIfCancellationRequested();
					baseConnection = TryOpenCache(cacheFullPath, sourceEntryCrc, sourceEntryLength);
					if (baseConnection == null) {
						token.ThrowIfCancellationRequested();
						materializeSource?.Invoke();
						if (!File.Exists(sourceFullPath))
							throw new FileNotFoundException("The thumbnail index must be materialized to build its cache.", sourceFullPath);
						if (new FileInfo(sourceFullPath).Length != sourceEntryLength)
							throw new InvalidDataException("The extracted thumbnail index length does not match its ZIP entry.");
						BuildCache(sourceFullPath, cacheFullPath, sourceEntryCrc, sourceEntryLength, budget, token);
						baseConnection = TryOpenCache(cacheFullPath, sourceEntryCrc, sourceEntryLength)
							?? throw new InvalidDataException("The thumbnail-index cache could not be reopened after creation.");
					}
				}

				sessionConnection = OpenConnection(sessionFullPath, create: true);
				ExecutePragma(sessionConnection, "PRAGMA journal_mode = MEMORY;");
				ExecutePragma(sessionConnection, "PRAGMA synchronous = OFF;");
				ExecutePragma(sessionConnection, "PRAGMA temp_store = FILE;");
				ExecutePragma(sessionConnection, $"PRAGMA cache_size = -{PageCacheKiB};");
				ExecutePragma(sessionConnection, "PRAGMA mmap_size = 0;");
				using (var command = sessionConnection.CreateCommand()) {
					command.CommandText =
						"CREATE TABLE added (key TEXT PRIMARY KEY COLLATE BINARY, " +
						"payload_offset INTEGER NOT NULL, payload_length INTEGER NOT NULL) WITHOUT ROWID;";
					command.ExecuteNonQuery();
				}

				return new IndexedThumbnailDirectory(sessionFullPath, baseConnection, sessionConnection);
			}
			catch {
				sessionConnection?.Dispose();
				baseConnection?.Dispose();
				DeleteOwnedDatabase(sessionFullPath);
				throw;
			}
		}

		internal bool ContainsKey(string key) {
			ArgumentNullException.ThrowIfNull(key);
			return TryGetEntry(key, out _, out _);
		}

		internal bool TryGetEntry(string key, out long offset, out int length) {
			ArgumentNullException.ThrowIfNull(key);
			lock (gate) {
				ThrowIfDisposed();
				if (TryRead(sessionLookup, key, out offset, out length)) return true;
				return TryRead(baseLookup, key, out offset, out length);
			}
		}

		internal void AddSessionEntry(string key, long offset, int length) {
			ArgumentNullException.ThrowIfNull(key);
			if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
			lock (gate) {
				ThrowIfDisposed();
				sessionInsert.Parameters["$key"].Value = key;
				sessionInsert.Parameters["$offset"].Value = offset;
				sessionInsert.Parameters["$length"].Value = length;
				sessionInsert.ExecuteNonQuery();
			}
		}

		internal void ReplaySession(Action<Action<string, long, int>> replay) {
			lock (gate) {
				ThrowIfDisposed();
				using var transaction = sessionConnection.BeginTransaction();
				sessionInsert.Transaction = transaction;
				try {
					replay(AddSessionEntry);
					transaction.Commit();
				}
				finally { sessionInsert.Transaction = null; }
			}
		}

		internal void ReadSessionFrom(long start, Action<string, long, int> visit, CancellationToken token) {
			lock (gate) {
				ThrowIfDisposed();
				using var command = sessionConnection.CreateCommand();
				command.CommandText = """
					SELECT key,payload_offset,payload_length FROM added
					WHERE payload_offset >= $start ORDER BY payload_offset,key
					""";
				command.Parameters.AddWithValue("$start", start);
				using var rows = command.ExecuteReader();
				while (rows.Read()) {
					token.ThrowIfCancellationRequested();
					visit(rows.GetString(0), rows.GetInt64(1), rows.GetInt32(2));
				}
			}
		}

		internal void WriteJson(Stream destination, IndexIoBudget budget) {
			ArgumentNullException.ThrowIfNull(destination);
			ArgumentNullException.ThrowIfNull(budget);
			lock (gate) {
				ThrowIfDisposed();
				using var baseProgress = budget.AttachSqliteProgressHandler(baseConnection);
				using var sessionProgress = budget.AttachSqliteProgressHandler(sessionConnection);
				baseProgress.Run(() => {
					using var writer = new Utf8JsonWriter(destination);
					using var baseRows = baseEnumerate.ExecuteReader();
					using var sessionRows = sessionEnumerate.ExecuteReader();
					writer.WriteStartObject();

					bool hasBase = baseRows.Read();
					bool hasSession = sessionRows.Read();
					Entry currentBase = hasBase ? ReadEntry(baseRows) : default;
					Entry currentSession = hasSession ? ReadEntry(sessionRows) : default;
					long written = 0;
					while (hasBase || hasSession) {
						Entry next;
						if (!hasBase) {
							next = currentSession;
							hasSession = sessionRows.Read();
							if (hasSession) currentSession = ReadEntry(sessionRows);
						}
						else if (!hasSession) {
							next = currentBase;
							hasBase = baseRows.Read();
							if (hasBase) currentBase = ReadEntry(baseRows);
						}
						else {
							int order = string.CompareOrdinal(currentBase.Key, currentSession.Key);
							if (order < 0) {
								next = currentBase;
								hasBase = baseRows.Read();
								if (hasBase) currentBase = ReadEntry(baseRows);
							}
							else if (order > 0) {
								next = currentSession;
								hasSession = sessionRows.Read();
								if (hasSession) currentSession = ReadEntry(sessionRows);
							}
							else {
								next = currentSession;
								hasBase = baseRows.Read();
								if (hasBase) currentBase = ReadEntry(baseRows);
								hasSession = sessionRows.Read();
								if (hasSession) currentSession = ReadEntry(sessionRows);
							}
						}

						writer.WritePropertyName(next.Key);
						writer.WriteStartObject();
						writer.WriteNumber("Item1", next.Offset);
						writer.WriteNumber("Item2", next.Length);
						writer.WriteEndObject();
						if ((++written % RowsPerCheckpoint) == 0 || writer.BytesPending >= 65536) {
							writer.Flush();
							budget.Checkpoint();
						}
					}
					writer.WriteEndObject();
					writer.Flush();
				});
			}
		}

		bool TryRead(SqliteCommand command, string key, out long offset, out int length) {
			command.Parameters["$key"].Value = key;
			using var reader = command.ExecuteReader();
			if (!reader.Read()) {
				offset = 0;
				length = 0;
				return false;
			}
			offset = reader.GetInt64(0);
			length = reader.GetInt32(1);
			return true;
		}

		static Entry ReadEntry(SqliteDataReader reader) => new(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2));

		void ThrowIfDisposed() {
			if (disposed) throw new ObjectDisposedException(nameof(IndexedThumbnailDirectory));
		}

		public void Dispose() {
			lock (gate) {
				if (disposed) return;
				disposed = true;
				baseLookup.Dispose();
				sessionLookup.Dispose();
				sessionInsert.Dispose();
				baseEnumerate.Dispose();
				sessionEnumerate.Dispose();
				sessionConnection.Dispose();
				baseConnection.Dispose();
			}
			DeleteOwnedDatabase(sessionPath);
		}


		static SqliteCommand Prepare(SqliteConnection connection, string sql) {
			var command = connection.CreateCommand();
			command.CommandText = sql;
			if (sql.Contains("$key", StringComparison.Ordinal))
				command.Parameters.Add("$key", SqliteType.Text);
			if (sql.Contains("$offset", StringComparison.Ordinal))
				command.Parameters.Add("$offset", SqliteType.Integer);
			if (sql.Contains("$length", StringComparison.Ordinal))
				command.Parameters.Add("$length", SqliteType.Integer);
			command.Prepare();
			return command;
		}

		static void BuildCache(
			string sourceIndexPath,
			string cachePath,
			long sourceEntryCrc,
			long sourceEntryLength,
			IndexIoBudget budget,
			CancellationToken token,
			Action? materializeSource = null) {
			string stagedPath = cachePath + ".building-" + Guid.NewGuid().ToString("N");
			try {
				using (var connection = OpenConnection(stagedPath, create: true)) {
					ExecutePragma(connection, "PRAGMA page_size = 4096;");
					ExecutePragma(connection, "PRAGMA journal_mode = DELETE;");
					ExecutePragma(connection, "PRAGMA synchronous = FULL;");
					ExecutePragma(connection, "PRAGMA temp_store = FILE;");
					ExecutePragma(connection, $"PRAGMA cache_size = -{PageCacheKiB};");
					ExecutePragma(connection, "PRAGMA mmap_size = 0;");
					using var progress = budget.AttachSqliteProgressHandler(connection);
					progress.Run(() => {
						using var transaction = connection.BeginTransaction();
						Execute(connection, transaction,
							"CREATE TABLE store_meta (" +
							"schema_version INTEGER NOT NULL, entry_length INTEGER NOT NULL, entry_crc INTEGER NOT NULL);");
						Execute(connection, transaction,
							"CREATE TABLE entries (key TEXT PRIMARY KEY COLLATE BINARY, " +
							"payload_offset INTEGER NOT NULL, payload_length INTEGER NOT NULL) WITHOUT ROWID;");
						using (var meta = connection.CreateCommand()) {
							meta.Transaction = transaction;
							meta.CommandText = "INSERT INTO store_meta VALUES ($version, $length, $crc);";
							meta.Parameters.AddWithValue("$version", SchemaVersion);
							meta.Parameters.AddWithValue("$length", sourceEntryLength);
							meta.Parameters.AddWithValue("$crc", sourceEntryCrc);
							meta.ExecuteNonQuery();
						}
						using var insert = connection.CreateCommand();
						insert.Transaction = transaction;
						insert.CommandText =
							"INSERT INTO entries(key, payload_offset, payload_length) VALUES ($key, $offset, $length) " +
							"ON CONFLICT(key) DO UPDATE SET payload_offset = excluded.payload_offset, payload_length = excluded.payload_length;";
						insert.Parameters.Add("$key", SqliteType.Text);
						insert.Parameters.Add("$offset", SqliteType.Integer);
						insert.Parameters.Add("$length", SqliteType.Integer);
						insert.Prepare();
						using var source = new FileStream(sourceIndexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
						ImportJson(source, insert, budget, token);
						transaction.Commit();
					});
					budget.Checkpoint();
				}

				try {
					File.Move(stagedPath, cachePath, overwrite: true);
				}
				catch (IOException) {
					var existing = TryOpenCache(cachePath, sourceEntryCrc, sourceEntryLength);
					if (existing == null) throw;
					existing.Dispose();
					DeleteOwnedDatabase(stagedPath);
				}
			}
			catch {
				DeleteOwnedDatabase(stagedPath);
				throw;
			}
		}

		static void ImportJson(Stream source, SqliteCommand insert, IndexIoBudget budget, CancellationToken token) {
			const int bufferSize = 64 * 1024;
			var buffer = new byte[bufferSize];
			var state = new JsonReaderState(new JsonReaderOptions {
				AllowTrailingCommas = false,
				CommentHandling = JsonCommentHandling.Disallow,
				MaxDepth = 8
			});
			int bufferLength = 0;
			bool finalBlock = false;
			bool prefixChecked = false;
			bool rootStarted = false;
			bool rootClosed = false;
			bool inEntry = false;
			string? key = null;
			string? member = null;
			long offset = 0;
			int length = 0;
			bool hasOffset = false;
			bool hasLength = false;
			long entries = 0;

			while (true) {
				token.ThrowIfCancellationRequested();
				if (!finalBlock && bufferLength < buffer.Length) {
					int read = source.Read(buffer, bufferLength, buffer.Length - bufferLength);
					if (read == 0) finalBlock = true;
					else bufferLength += read;
				}

				if (!prefixChecked) {
					while (bufferLength < 3 && !finalBlock) {
						int read = source.Read(buffer, bufferLength, 3 - bufferLength);
						if (read == 0) finalBlock = true;
						else bufferLength += read;
					}
					if (bufferLength >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) {
						Buffer.BlockCopy(buffer, 3, buffer, 0, bufferLength - 3);
						bufferLength -= 3;
					}
					prefixChecked = true;
				}

				var reader = new Utf8JsonReader(buffer.AsSpan(0, bufferLength), finalBlock, state);
				while (reader.Read()) {
					token.ThrowIfCancellationRequested();
					if (rootClosed) throw new JsonException("The thumbnail index contains trailing JSON data.");
					switch (reader.TokenType) {
						case JsonTokenType.StartObject:
							if (reader.CurrentDepth == 0) {
								if (rootStarted) throw new JsonException("The thumbnail index contains more than one root object.");
								rootStarted = true;
							}
							else if (reader.CurrentDepth == 1) {
								if (!rootStarted || key == null || inEntry)
									throw new JsonException("The thumbnail index contains an invalid entry.");
								inEntry = true;
								offset = 0;
								length = 0;
								hasOffset = false;
								hasLength = false;
							}
							else if (reader.CurrentDepth == 2 && (member is "Item1" or "Item2"))
								throw new JsonException("A thumbnail tuple member must be an integer.");
							break;

						case JsonTokenType.PropertyName:
							if (reader.CurrentDepth == 1) {
								if (!rootStarted || key != null || inEntry)
									throw new JsonException("The thumbnail index contains an invalid key.");
								key = reader.GetString() ?? throw new JsonException("The thumbnail key is null.");
							}
							else if (reader.CurrentDepth == 2 && inEntry)
								member = reader.GetString();
							break;

						case JsonTokenType.Number:
							if (reader.CurrentDepth == 1 && key != null && !inEntry)
								throw new JsonException("Thumbnail index entries must be objects.");
							if (reader.CurrentDepth == 2 && inEntry) {
								if (member == "Item1") {
									if (!reader.TryGetInt64(out offset)) throw new JsonException("A thumbnail offset is invalid.");
									hasOffset = true;
								}
								else if (member == "Item2") {
									if (!reader.TryGetInt32(out length)) throw new JsonException("A thumbnail length is invalid.");
									hasLength = true;
								}
								member = null;
							}
							break;

						case JsonTokenType.EndObject:
							if (reader.CurrentDepth == 1 && inEntry) {
								if (key == null || !hasOffset || !hasLength)
									throw new JsonException("A thumbnail index entry is missing Item1 or Item2.");
								insert.Parameters["$key"].Value = key;
								insert.Parameters["$offset"].Value = offset;
								insert.Parameters["$length"].Value = length;
								insert.ExecuteNonQuery();
								key = null;
								member = null;
								inEntry = false;
								if ((++entries % RowsPerCheckpoint) == 0) budget.Checkpoint();
							}
							else if (reader.CurrentDepth == 0 && rootStarted) {
								if (key != null || inEntry) throw new JsonException("The thumbnail index is incomplete.");
								rootClosed = true;
							}
							else if (reader.CurrentDepth == 2 && (member is "Item1" or "Item2"))
								throw new JsonException("A thumbnail tuple member is missing its value.");
							break;

						case JsonTokenType.String:
						case JsonTokenType.True:
						case JsonTokenType.False:
						case JsonTokenType.Null:
							if (reader.CurrentDepth == 1 && key != null && !inEntry)
								throw new JsonException("Thumbnail index entries must be objects.");
							if (reader.CurrentDepth == 2 && inEntry) {
								if (member is "Item1" or "Item2")
									throw new JsonException("A thumbnail tuple member must be an integer.");
								member = null;
							}
							break;

						case JsonTokenType.StartArray:
							if (reader.CurrentDepth == 1 && key != null && !inEntry)
								throw new JsonException("Thumbnail index entries must be objects.");
							if (reader.CurrentDepth == 2 && inEntry && (member is "Item1" or "Item2"))
								throw new JsonException("A thumbnail tuple member must be an integer.");
							break;

						case JsonTokenType.EndArray:
							if (reader.CurrentDepth == 1 && key != null && !inEntry)
								throw new JsonException("Thumbnail index entries must be objects.");
							break;
					}
				}

				int consumed = checked((int)reader.BytesConsumed);
				state = reader.CurrentState;
				int remaining = bufferLength - consumed;
				if (remaining > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
				bufferLength = remaining;
				if (finalBlock) break;
				if (bufferLength == buffer.Length)
					throw new JsonException("A thumbnail index JSON token exceeds the bounded parser buffer.");
			}

			if (!rootStarted || !rootClosed || key != null || inEntry || bufferLength != 0)
				throw new JsonException("The thumbnail index JSON is incomplete.");
		}

		static SqliteConnection? TryOpenCache(string path, long sourceEntryCrc, long sourceEntryLength) {
			if (!File.Exists(path)) return null;
			SqliteConnection? connection = null;
			try {
				connection = OpenConnection(path, create: false);
				using var command = connection.CreateCommand();
				command.CommandText = "SELECT schema_version, entry_length, entry_crc FROM store_meta LIMIT 2;";
				using var reader = command.ExecuteReader();
				if (!reader.Read()) {
					connection.Dispose();
					return null;
				}
				bool matches = reader.GetInt32(0) == SchemaVersion &&
					reader.GetInt64(1) == sourceEntryLength && reader.GetInt64(2) == sourceEntryCrc;
				bool oneRowOnly = !reader.Read();
				reader.Close();
				if (!matches || !oneRowOnly) {
					connection.Dispose();
					return null;
				}
				using var probe = connection.CreateCommand();
				probe.CommandText = "SELECT key FROM entries LIMIT 1;";
				probe.ExecuteScalar();
				return connection;
			}
			catch (Exception ex) when (IsCacheReadError(ex)) {
				connection?.Dispose();
				return null;
			}
		}

		static bool IsCacheReadError(Exception exception) =>
			exception is SqliteException or InvalidCastException or InvalidOperationException or FormatException;

		static SqliteConnection OpenConnection(string path, bool create) {
			var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
				DataSource = path,
				Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
				Cache = SqliteCacheMode.Private,
				Pooling = false
			}.ToString());
			try {
				connection.Open();
				ExecutePragma(connection, "PRAGMA busy_timeout = 5000;");
				ExecutePragma(connection, "PRAGMA temp_store = FILE;");
				ExecutePragma(connection, $"PRAGMA cache_size = -{PageCacheKiB};");
				ExecutePragma(connection, "PRAGMA mmap_size = 0;");
				return connection;
			}
			catch {
				connection.Dispose();
				throw;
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

		static void DeleteOwnedDatabase(string path) {
			foreach (string owned in new[] { path, path + "-journal" }) {
				try { File.Delete(owned); }
				catch (IOException) { }
				catch (UnauthorizedAccessException) { }
			}
		}

		static bool PathEquals(string left, string right) =>
			string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
	}
}
