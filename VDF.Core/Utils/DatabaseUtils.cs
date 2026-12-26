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

using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using MemoryPack;

namespace VDF.Core.Utils {
	sealed class DatabaseSaveException : IOException {
		internal DatabaseSaveException(string message, Exception innerException)
			: base(message, innerException) { }
	}

	static class DatabaseUtils {
		static DatabaseUtils() => MemoryPackRegistration.Register();
		// Sampling workers hold this only while publishing cached values. A checkpoint
		// can serialize a consistent database without racing dictionary insertions.
		internal static readonly object SyncRoot = new();

		// New databases are MemoryPack payloads behind this magic header; files without
		// it are protobuf-net databases from 3.x / early 4.x, decoded by
		// LegacyDatabaseReader and migrated to the new format on the next save.
		static ReadOnlySpan<byte> FormatMagic => "VDFDB001"u8;

		internal static HashSet<FileEntry> Database => DbWrapper.Entries;
		internal static int DbVersion => DbWrapper.Version;
		static DatabaseWrapper DbWrapper = new();
		internal static string? CustomDatabaseFolder;
		static string? _resolvedDatabaseFolder;
		static string? _loadedDatabaseFolder;
		static DatabaseDiskState? _loadedDatabaseState;
		static long revision;
		static long savedRevision = -1;
		internal static void MarkDirty() => Interlocked.Increment(ref revision);

		// Only scan-internal saves may be coalesced. Explicit user saves must also
		// persist direct edits to public FileEntry fields.
		internal static bool SaveScanChanges() {
			lock (SyncRoot) {
				try {
					ValidateDatabaseFolder(CustomDatabaseFolder);
					if (savedRevision == Volatile.Read(ref revision) &&
						_loadedDatabaseState is { Main.Length: > 0, Temporary: null } state &&
						PathComparer.ForCurrentPlatform.Equals(_loadedDatabaseFolder, Path.GetFullPath(DatabaseFolder)) &&
						ReadDatabaseDiskState() == state)
						return false;
				}
				catch (Exception ex) {
					_loadedDatabaseState = null;
					throw new DatabaseSaveException("Cannot verify the scan database before saving.", ex);
				}
				SaveDatabase();
				return true;
			}
		}

		readonly record struct DatabaseFileState(long Length, DateTime ModifiedUtc, DateTime CreatedUtc);
		readonly record struct DatabaseDiskState(DatabaseFileState? Main, DatabaseFileState? Temporary);

		static string ResolveDatabaseFolder() => CoreUtils.ResolveDatabaseFolder(CustomDatabaseFolder);

		internal static void InvalidateDatabaseFolder() => _resolvedDatabaseFolder = null;

		internal static void InvalidateLoadedDatabaseState() {
			lock (SyncRoot)
				_loadedDatabaseState = null;
		}

		static string DatabaseFolder => _resolvedDatabaseFolder ??= ResolveDatabaseFolder();

		static string CurrentDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, "ScannedFiles.db");
		static string TempDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, "ScannedFiles_new.db");

		internal static bool LoadDatabase(string? customDatabaseFolder, bool onlyIfNeeded) {
			lock (SyncRoot) {
				ValidateDatabaseFolder(customDatabaseFolder);
				CustomDatabaseFolder = customDatabaseFolder;
				InvalidateDatabaseFolder();
				return LoadCurrentDatabase(onlyIfNeeded);
			}
		}

		static void ValidateDatabaseFolder(string? folder) {
			if (!string.IsNullOrWhiteSpace(folder) && !Directory.Exists(folder))
				throw new DirectoryNotFoundException($"The selected database folder does not exist or is inaccessible: '{folder}'.");
		}

		internal static bool LoadDatabase() {
			lock (SyncRoot) {
				ValidateDatabaseFolder(CustomDatabaseFolder);
				return LoadCurrentDatabase(onlyIfNeeded: false);
			}
		}

		static DatabaseFileState? ReadDatabaseFileState(string path) {
			var file = new FileInfo(path);
			return file.Exists ? new DatabaseFileState(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
		}

		static DatabaseDiskState ReadDatabaseDiskState() =>
			new(ReadDatabaseFileState(CurrentDatabasePath), ReadDatabaseFileState(TempDatabasePath));

		static bool LoadCurrentDatabase(bool onlyIfNeeded) {
			string folder = Path.GetFullPath(DatabaseFolder);
			var state = ReadDatabaseDiskState();
			if (onlyIfNeeded && PathComparer.ForCurrentPlatform.Equals(_loadedDatabaseFolder, folder) &&
				_loadedDatabaseState == state) {
				Logger.Instance.Info($"Reusing the loaded scan database ({Database.Count:N0} files); disk files unchanged.");
				return true;
			}

			_loadedDatabaseState = null;
			savedRevision = -1;
			bool success = LoadDatabaseCore();
			if (success && state == ReadDatabaseDiskState()) {
				_loadedDatabaseFolder = folder;
				_loadedDatabaseState = state;
			}
			return success;
		}

		static bool LoadDatabaseCore() {
			FileInfo tempDatabaseFile = new(TempDatabasePath);
			if (tempDatabaseFile.Exists && tempDatabaseFile.Length == 0) {
				Logger.Instance.Info($"Ignoring empty temporary database '{tempDatabaseFile.FullName}' and retrying with the main database file.");
				try { tempDatabaseFile.Delete(); }
				catch (Exception ex) { Logger.Instance.Info($"Failed to delete empty temporary database: {ex.Message}"); }
			}
			FileInfo databaseFile = tempDatabaseFile.Exists && tempDatabaseFile.Length > 0
				? tempDatabaseFile
				: new(CurrentDatabasePath);

			if (databaseFile.Exists && databaseFile.Length == 0) //invalid data
			{
				databaseFile.Delete();
				DbWrapper = new DatabaseWrapper();
				MigrateImageHashesIfNeeded();
				return true;
			}
			if (!databaseFile.Exists) {
				DbWrapper = new DatabaseWrapper();
				MigrateImageHashesIfNeeded();
				return true;
			}

			Logger.Instance.Info("Found previously scanned files, importing...");
			var st = Stopwatch.StartNew();
			try {
				using var file = new FileStream(databaseFile.FullName, FileMode.Open, FileAccess.Read);
				Span<byte> header = stackalloc byte[8];
				int headerRead = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
				bool modern = headerRead == header.Length && header.SequenceEqual(FormatMagic);
				DbWrapper = ReadDatabase(file, modern);
				if (modern && databaseFile.FullName == Path.GetFullPath(CurrentDatabasePath) &&
					DbWrapper.ImageHashPipeline >= CurrentImageHashPipeline)
					savedRevision = Volatile.Read(ref revision);
				if (!modern)
					Logger.Instance.Info("Legacy database format detected — it will be stored in the new format on the next save.");
			}
			catch (Exception ex) when (ex is not (InvalidDataException or MemoryPackSerializationException)) {
				Logger.Instance.Info($"Could not load scanned files from '{databaseFile.FullName}': {ex}");
				return false;
			}
			catch (Exception ex) {
				st.Stop();
				// A broken temp file (e.g. a crash mid-save) must not block startup:
				// drop it and retry with the real database file.
				if (databaseFile.FullName == new FileInfo(TempDatabasePath).FullName) {
					Logger.Instance.Info($"Importing previously scanned files from '{databaseFile.FullName}' has failed; retrying with the main database file.");
					try { databaseFile.Delete(); }
					catch (Exception deleteError) {
						Logger.Instance.Info($"Could not remove damaged temporary database: {deleteError.Message}");
						return false;
					}
					return LoadDatabase();
				}
				Logger.Instance.Info($"Importing previously scanned files has failed because of: {ex}");
				try {
					File.Move(databaseFile.FullName, Path.ChangeExtension(databaseFile.FullName, "_DAMAGED.db"), true);
				}
				catch (Exception) { }
				return false;
			}

			st.Stop();
			Logger.Instance.Info($"Previously scanned files imported. {Database.Count:N0} files in {st.Elapsed}");
			MigrateImageHashesIfNeeded();
			return true;
		}

		static unsafe DatabaseWrapper ReadDatabase(FileStream file, bool modern) {
			long offset = modern ? FormatMagic.Length : 0;
			long length = file.Length - offset;
			if (length == 0)
				throw new InvalidDataException("Missing database payload.");
			if (length <= int.MaxValue) {
				try {
					using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
						MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
					using var view = mapping.CreateViewAccessor(offset, length, MemoryMappedFileAccess.Read);
					byte* pointer = null;
					view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
					try {
						var data = new ReadOnlySpan<byte>(pointer + view.PointerOffset, (int)length);
						return modern
							? MemoryPackSerializer.Deserialize<DatabaseWrapper>(data) ?? new DatabaseWrapper()
							: LegacyDatabaseReader.Read(data);
					}
					finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
				}
				catch (PlatformNotSupportedException) { /* Use the stream decoder on platforms without mappings. */ }
			}

			file.Position = offset;
			if (modern)
				return MemoryPackSerializer.DeserializeAsync<DatabaseWrapper>(file)
					.AsTask().GetAwaiter().GetResult() ?? new DatabaseWrapper();
			var raw = new byte[checked((int)length)];
			file.ReadExactly(raw);
			return LegacyDatabaseReader.Read(raw);
		}

		/// <summary>
		/// One-time migration: image gray bytes/pHashes produced by the old ImageSharp
		/// pipeline are not comparable with the FFmpeg pipeline (different luma weights
		/// and resampler), so clear them and let the next scan recompute. Cheap — images
		/// re-hash at one decode per file. Videos are unaffected (always FFmpeg-hashed).
		/// </summary>
		internal const int CurrentImageHashPipeline = 1;
		static void MigrateImageHashesIfNeeded() {
			if (DbWrapper.ImageHashPipeline >= CurrentImageHashPipeline)
				return;
			int cleared = 0;
			foreach (FileEntry entry in DbWrapper.Entries) {
				if (!entry.IsImage)
					continue;
				if (entry.grayBytes.Count > 0 || entry.PHashes.Count > 0 || entry.Flags.Has(EntryFlags.TooDark)) {
					entry.grayBytes.Clear();
					entry.PHashes.Clear();
					entry.Flags.Set(EntryFlags.TooDark, false);
					cleared++;
				}
			}
			DbWrapper.ImageHashPipeline = CurrentImageHashPipeline;
			if (cleared > 0)
				Logger.Instance.Info($"Image hash migration: cleared cached hashes of {cleared:N0} image(s) — they will be re-hashed with the FFmpeg pipeline on the next scan.");
		}
		internal static void Create16x16Database() {
			DbWrapper.Version = 1;
			SaveDatabase();
		}
		internal static void CleanupDatabase() {
			lock (SyncRoot) {
				int oldCount = Database.Count;
				var st = Stopwatch.StartNew();

				Database.RemoveWhere(a => !File.Exists(a.Path) || a.Flags.Any(EntryFlags.MetadataError | EntryFlags.ThumbnailError));

				st.Stop();
				Logger.Instance.Info(
					$"Database cleanup has finished in: {st.Elapsed}, {oldCount - Database.Count} entries have been removed");
				SaveDatabase();
			}
		}
		// Offline only. Never adopt or discard a pending checkpoint, and never touch
		// the caller's live DbWrapper. The cache file is the only write target.
		internal static int CompactExcluded(string folder, ScanEngine.LiveExclusions filter, CancellationToken token) {
			var path = Path.Combine(folder, "ScannedFiles.db");
			var pending = Path.Combine(folder, "ScannedFiles_new.db");
			if (File.Exists(pending)) throw new IOException("Unresolved scan checkpoint.");
			if (!File.Exists(path)) return 0;
			var original = ReadDatabaseFileState(path);
			DatabaseWrapper data;
			using (var source = File.OpenRead(path)) {
				Span<byte> header = stackalloc byte[8];
				source.ReadExactly(header);
				if (!header.SequenceEqual(FormatMagic)) throw new InvalidDataException("Unsupported scan cache.");
				data = ReadDatabase(source, true);
			}
			int changed = 0;
			data.Entries.RemoveWhere(entry => {
				token.ThrowIfCancellationRequested();
				if (!filter.MatchesFile(entry.Path)) return false;
				if (entry.Flags.Has(EntryFlags.ManuallyExcluded)) {
					// Keep the user's explicit decision even if the folder is later included again.
					if (entry.grayBytes.Count == 0 && entry.PHashes.Count == 0 && entry.mediaInfo == null && entry.AudioFingerprint == null)
						return false;
					entry.grayBytes.Clear();
					entry.PHashes.Clear();
					entry.mediaInfo = null;
					entry.AudioFingerprint = null;
					changed++;
					return false;
				}
				changed++;
				return true;
			});
			if (changed == 0) return 0;
			string staged = path + ".compact-" + Guid.NewGuid().ToString("N");
			try {
				using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					output.Write(FormatMagic);
					MemoryPackSerializer.SerializeAsync(output, data, cancellationToken: token).AsTask().GetAwaiter().GetResult();
					output.Flush(true);
				}
				token.ThrowIfCancellationRequested();
				int retained = data.Entries.Count;
				data = null!;
				using (var check = File.OpenRead(staged)) {
					if (ReadDatabase(check, true).Entries.Count != retained)
						throw new InvalidDataException("Compacted cache failed verification.");
				}
				token.ThrowIfCancellationRequested();
				if (File.Exists(pending) || ReadDatabaseFileState(path) != original)
					throw new IOException("Scan database changed during cleanup.");
				File.Move(staged, path, overwrite: true);
				return changed;
			}
			finally { File.Delete(staged); }
		}

		internal static void SaveDatabase() {
			lock (SyncRoot) {
				try {
					ValidateDatabaseFolder(CustomDatabaseFolder);
					long writingRevision = Volatile.Read(ref revision);
					Logger.Instance.TryInfo($"Save scanned files to disk ({Database.Count:N0} files).");
					using (FileStream stream = new(TempDatabasePath, FileMode.Create, FileAccess.Write, FileShare.None)) {
						stream.Write(FormatMagic);
						MemoryPackSerializer.SerializeAsync(stream, DbWrapper).AsTask().GetAwaiter().GetResult();
						// A normal dispose only flushes into the operating-system cache. Force the
						// completed temp database to stable storage before the atomic rename so an
						// abrupt power loss keeps either the old database or this complete one.
						stream.Flush(flushToDisk: true);
					}
					var written = ReadDatabaseFileState(TempDatabasePath);
					//Reason: https://github.com/0x90d/videoduplicatefinder/issues/247
					File.Move(TempDatabasePath, CurrentDatabasePath, true);
					var state = ReadDatabaseDiskState();
					_loadedDatabaseFolder = Path.GetFullPath(DatabaseFolder);
					// Renaming over the old name can retain its creation time on Windows.
					if (written is { } saved && state.Main is { } current && state.Temporary == null &&
						saved.Length == current.Length && saved.ModifiedUtc == current.ModifiedUtc) {
						_loadedDatabaseState = state;
						savedRevision = writingRevision;
					}
					else
						_loadedDatabaseState = null;
				}
				catch (Exception ex) {
					_loadedDatabaseState = null;
					throw new DatabaseSaveException(
						$"Failed to save the scanned-files database in '{CustomDatabaseFolder ?? _resolvedDatabaseFolder}'.", ex);
				}
			}
		}
		internal static void ClearDatabase() {
			lock (SyncRoot) {
				Database.Clear();
				SaveDatabase();
			}
		}
		internal static void BlacklistFileEntry(string filePath) {
			if (!Database.TryGetValue(new FileEntry(filePath), out FileEntry? actualValue))
				return;
			actualValue.Flags.Set(EntryFlags.ManuallyExcluded);
			MarkDirty();
		}
		internal static void UpdateFilePath(string newPath, FileEntry dbEntry) {
			lock (SyncRoot) {
				Database.Remove(dbEntry);
				dbEntry.Path = newPath;
				Database.Add(dbEntry);
				MarkDirty();
			}
		}
		// Typed JsonTypeInfo overloads only: the generic overloads carry
		// RequiresUnreferencedCode/RequiresDynamicCode and pollute Native AOT publish
		// logs even though metadata is source-generated. WriteIndented is the only
		// caller-supplied option that matters here; everything else is fixed by the
		// contexts (IncludeFields, case-insensitive names).
		internal static bool ExportDatabaseToJson(string jsonFile, JsonSerializerOptions options) {
			try {
				// File.Create, not OpenWrite: overwriting a previously larger export with
				// OpenWrite leaves trailing garbage that breaks re-import.
				using var stream = File.Create(jsonFile);
				JsonSerializer.Serialize(stream, DbWrapper, options.WriteIndented
					? CoreJsonPrettyContext.Default.DatabaseWrapper
					: CoreJsonContext.Default.DatabaseWrapper);
				stream.Close();
			}
			catch (JsonException e) {
				Logger.Instance.Info($"Failed to serialize database to json because: {e}");
				return false;
			}
			catch (Exception e) {
				Logger.Instance.Info($"Failed to export database to json because: {e}");
				return false;
			}
			return true;
		}
		internal static bool ImportDatabaseFromJson(string jsonFile, JsonSerializerOptions options) {
			try {
				using var stream = File.OpenRead(jsonFile);
				var imported = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.DatabaseWrapper)!;
				lock (SyncRoot) {
					DbWrapper = imported;
					_loadedDatabaseState = null;
				}
			}
			catch (JsonException e) {
				Logger.Instance.Info($"Failed to deserialize database from json because: {e}");
				return false;
			}
			catch (Exception e) {
				Logger.Instance.Info($"Failed to import database from json because: {e}");
				return false;
			}
			return true;
		}
	}
}
