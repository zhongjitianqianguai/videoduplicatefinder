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

using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		// Relative to scan.json. Keep the envelope, unknown fields and retained rows byte-for-byte.
		readonly record struct Cut(long Start, long End, long Total);

		static (string Path, string? Key) CleanupFields(byte[] row) {
			var json = new Utf8JsonReader(row);
			string? path = null, key = null;
			while (json.Read()) {
				if (json.TokenType != JsonTokenType.PropertyName || json.CurrentDepth != 1) continue;
				if (json.ValueTextEquals("ThumbnailKey"u8)) {
					json.Read();
					key = json.GetString();
				}
				else if (json.ValueTextEquals("ItemInfo"u8)) {
					if (!json.Read() || json.TokenType != JsonTokenType.StartObject) throw new JsonException();
					while (json.Read() && json.CurrentDepth >= 2) {
						if (json.TokenType != JsonTokenType.PropertyName) continue;
						bool wanted = json.ValueTextEquals("Path"u8);
						json.Read();
						if (wanted) path = json.GetString();
						else json.Skip();
					}
				}
			}
			return (path ?? throw new InvalidDataException("Missing result path."), key);
		}

		internal static (long Removed, int Previews) CompactBackup(string package, DirectoryExtension policy, CancellationToken token,
			Action<long>? checkCapacity = null) {
			if (!File.Exists(package)) return default;
			var filter = new ScanEngine.LiveExclusions(policy.Rules);
			var revision = ResultPackageRevision.Read(package);
			if (revision.Generation == 0) {
				checkCapacity?.Invoke(0);
				return CompactSnapshot(package, package, policy, filter, revision, token);
			}
			// A generation change alone is not a reason to rewrite a large archive.
			// Check logical rows, not stale rows superseded by later replacements.
			using var snapshot = ResultDeltaLog.Open(package);
			if (snapshot.Generation != revision.Generation) throw new IOException("Result generation changed before cleanup.");
			var unused = new HashSet<string>(StringComparer.Ordinal);
			long uncompressed = 0;
			void Collect(ZipArchive zip) {
				foreach (var entry in zip.Entries) uncompressed = checked(uncompressed + entry.Length);
				DeltaPreviews.ReadIndex(zip, (key, _, _) => unused.Add(key), token);
			}
			bool excluded = false;
			using (var original = ZipFile.OpenRead(package)) {
				Collect(original);
				foreach (string path in snapshot.Paths) {
					using var segment = ZipFile.OpenRead(path);
					Collect(segment);
				}
				foreach (var row in ResultDeltaReplay.ReadRows(original, snapshot, token)) {
					var (path, key) = CleanupFields(row.Payload);
					if (filter.MatchesFile(path)) { excluded = true; break; }
					if (key != null) unused.Remove(key);
				}
			}
			if (ResultPackageRevision.Read(package) != revision) throw new IOException("Result generation changed during cleanup.");
			if (!excluded && unused.Count == 0) return default;
			checkCapacity?.Invoke(checked(2 * uncompressed));
			using var materialized = IncrementalStageFiles.Create(package, token);
			ResultDeltaReplay.Materialize(package, snapshot, materialized.PackagePath, token);
			// Release our reader lease before CommitReview retires this chain.
			snapshot.Dispose();
			return CompactSnapshot(materialized.PackagePath, package, policy, filter, revision, token);
		}

		static (long Removed, int Previews) CompactSnapshot(string sourcePackage, string package, DirectoryExtension policy,
			ScanEngine.LiveExclusions filter, ResultPackageRevision revision, CancellationToken token) {
			using var files = IncrementalStageFiles.Create(package, token);
			long dropped = 0;
			int discarded = 0;
			var cuts = new List<Cut>();
			SourceIdentity original;
			using (var input = File.OpenRead(sourcePackage))
			using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true)) {
				var scan = zip.GetEntry("scan.json") ?? throw new InvalidDataException("Missing scan.json.");
				original = ReadSourceIdentity(sourcePackage, input, scan);
				var thumbnails = zip.GetEntry("thumbs.idx");
				var pack = zip.GetEntry("thumbs.pack");
				if ((thumbnails == null) != (pack == null)) throw new InvalidDataException("Incomplete preview storage.");
				Dictionary<string, (long off, int len)> index = new();
				if (thumbnails != null) {
					using var entries = thumbnails.Open();
					index = JsonSerializer.Deserialize(entries, GuiJsonFieldsContext.Default.ThumbPackIndex) ?? throw new JsonException();
				}
				var used = new HashSet<string>();
				long lastKeptEnd = -1, firstDrop = -1, lastDropEnd = -1, removedBytes = 0;
				void FinishRun(long next) {
					if (firstDrop < 0) return;
					long start = lastKeptEnd < 0 ? firstDrop : lastKeptEnd;
					long end = lastKeptEnd < 0 && next >= 0 ? next : lastDropEnd;
					removedBytes += end - start;
					cuts.Add(new(start, end, removedBytes));
					firstDrop = -1;
				}
				using (var stream = scan.Open()) {
					foreach (var row in ScanResultRowReader.ReadRowsWithOffsets(stream, token)) {
						var (path, key) = CleanupFields(row.Payload);
						if (filter.MatchesFile(path)) {
							if (firstDrop < 0) firstDrop = row.Offset;
							lastDropEnd = row.Offset + row.Payload.Length;
							dropped++;
							continue;
						}
						FinishRun(row.Offset);
						lastKeptEnd = row.Offset + row.Payload.Length;
						if (key != null && index.ContainsKey(key)) used.Add(key);
					}
					FinishRun(-1);
				}
				discarded = index.Count - used.Count;
				if (dropped == 0 && discarded == 0) return default;
				if (zip.Entries.Count(e => e.FullName == "scan.json") != 1 ||
					zip.Entries.Count(e => e.FullName == "thumbs.idx") > 1 ||
					zip.Entries.Count(e => e.FullName == "thumbs.pack") > 1)
					throw new InvalidDataException("Ambiguous backup entries.");
				var buffer = new byte[256 * 1024];
				void Transfer(Stream from, Stream? to, long length) {
					if (length < 0) throw new InvalidDataException("Invalid stored extent.");
					while (length > 0) {
						token.ThrowIfCancellationRequested();
						int n = (int)Math.Min(length, buffer.Length);
						from.ReadExactly(buffer, 0, n);
						to?.Write(buffer, 0, n);
						length -= n;
					}
				}
				using var output = new FileStream(files.PackagePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072);
				using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true)) {
					using (var from = scan.Open())
					using (var to = target.CreateEntry("scan.json", CompressionLevel.NoCompression).Open()) {
						long position = 0;
						foreach (var cut in cuts) {
							Transfer(from, to, cut.Start - position);
							Transfer(from, null, cut.End - cut.Start);
							position = cut.End;
						}
						Transfer(from, to, scan.Length - position);
						if (from.ReadByte() != -1) throw new InvalidDataException("Result length mismatch.");
					}
					if (pack != null) {
						var retained = new Dictionary<string, (long, int)>();
						using (var from = pack.Open())
						using (var to = target.CreateEntry("thumbs.pack", CompressionLevel.NoCompression).Open()) {
							long position = 0, written = 0;
							foreach (var key in used.OrderBy(key => index[key].off)) {
								var (offset, length) = index[key];
								Transfer(from, null, offset - position);
								Transfer(from, to, length);
								retained.Add(key, (written, length));
								position = checked(offset + length);
								written += length;
							}
						}
						using var dest = target.CreateEntry("thumbs.idx", CompressionLevel.Fastest).Open();
						JsonSerializer.Serialize(dest, retained, GuiJsonFieldsContext.Default.ThumbPackIndex);
					}
					foreach (var entry in zip.Entries) {
						if (entry.FullName is "scan.json" or "thumbs.idx" or "thumbs.pack") continue;
						using var from = entry.Open();
						using var to = target.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
						Transfer(from, to, entry.Length);
					}
				}
				output.Flush(true);
			}
			string cache = package + ".browse.sqlite";
			var fresh = ResultPackageRevision.Read(files.PackagePath);
			if (fresh.ScanBytes != original.EntryLength - (cuts.Count == 0 ? 0 : cuts[^1].Total))
				throw new InvalidDataException("Unexpected compacted result length.");
			// Replaying replacements changes source offsets across the entire base.
			// Its previous generation's index must be rebuilt, never rebased by cuts.
			bool rebound = revision.Generation == 0 && RebaseCompactedCache(cache, original, files, cuts, policy, token);
			files.RecordCommitIntent(revision, fresh);
			revision.CommitReview(files.PackagePath, package, beforeReplace: () => {
				if (!CanReplaceCache(cache)) throw new IOException("Results are still in use.");
			}, afterCommit: () => {
				if (rebound) PromoteOwnedBuild(files.IndexPath, cache);
			}, token: token);
			return (dropped, discarded);
		}

		static bool RebaseCompactedCache(string cache, SourceIdentity original, IncrementalStageFiles files,
			List<Cut> cuts, DirectoryExtension policy, CancellationToken token) {
			if (!File.Exists(cache)) return false;
			if (!CanReplaceCache(cache)) throw new IOException("Result cache still open.");
			string key = policy.Key(policy.Rules.Length);
			using (var source = TryOpenCache(cache, key, original, false, policy.Extends)) {
				if (source == null) return false;
				ExecutePragma(source, "ROLLBACK;");
				using var compact = source.CreateCommand();
				compact.CommandText = "VACUUM INTO $path";
				compact.Parameters.AddWithValue("$path", files.IndexPath);
				using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(source.Handle!));
				compact.ExecuteNonQuery();
			}
			using var saved = File.OpenRead(files.PackagePath);
			using var zip = new ZipArchive(saved, ZipArchiveMode.Read);
			var identity = ReadSourceIdentity(files.PackagePath, saved, zip.GetEntry("scan.json")!);
			using var db = OpenConnection(files.IndexPath, false);
			using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
			ExecutePragma(db, "PRAGMA journal_mode=DELETE; PRAGMA temp.cache_size=-65536;");
			ExecutePragma(db, "CREATE TEMP TABLE excluded_rows(id INTEGER PRIMARY KEY, gid BLOB NOT NULL);");
			CollectExcludedRows(db, policy.Rules, token);
			RemoveExcludedRows(db, null);
			long Rebase(long offset) {
				long relative = offset - original.EntryDataOffset;
				int lo = 0, hi = cuts.Count;
				while (lo < hi) {
					int mid = (lo + hi) / 2;
					if (cuts[mid].End <= relative) lo = mid + 1;
					else hi = mid;
				}
				if (lo < cuts.Count && relative >= cuts[lo].Start)
					throw new InvalidDataException("An excluded result is still referenced.");
				return identity.EntryDataOffset + relative - (lo == 0 ? 0 : cuts[lo - 1].Total);
			}
			db.CreateFunction<long, long>("shift_offset", Rebase);
			using var tx = db.BeginTransaction();
			if (cuts.Count != 0 || identity.EntryDataOffset != original.EntryDataOffset)
				Execute(db, tx, "UPDATE rows SET source_offset=shift_offset(source_offset) WHERE source_offset IS NOT NULL;");
			using var meta = db.CreateCommand();
			meta.Transaction = tx;
			meta.CommandText = "UPDATE store_meta SET policy_key=$key RETURNING source_reference_count";
			meta.Parameters.AddWithValue("$key", key);
			long refs = Convert.ToInt64(meta.ExecuteScalar());
			UpdateSavedSourceIdentity(db, tx, identity.EntryLength, identity.EntryCrc, identity.FileLength,
				identity.FileMtimeTicks, identity.EntryDataOffset, refs, true);
			token.ThrowIfCancellationRequested();
			tx.Commit();
			return true;
		}
	}
}
