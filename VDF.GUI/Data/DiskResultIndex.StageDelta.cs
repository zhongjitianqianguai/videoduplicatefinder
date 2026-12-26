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
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		internal void StageDelta(string sourcePackage, string stagedPackage, string stagedIndex, string newPolicyKey,
			IReadOnlySet<Guid> replacedGroups, Func<Guid, IEnumerable<DuplicateItemVM>> replacements,
			IEnumerable<DuplicateItemVM> appendedRows, Action<ZipArchive>? writeExtras, CancellationToken token) {
			bool ownsPackage = false, ownsIndex = false;
			try {
				using var output = new FileStream(stagedPackage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072);
				ownsPackage = true;
				using (File.Open(stagedIndex, FileMode.CreateNew, FileAccess.Write)) { }
				ownsIndex = true;
				using var db = OpenConnection(stagedIndex, create: false);
				using var pressure = new IndexBuildPressure(stagedIndex);
				using var budget = new IndexIoBudget(token, pressure);
				using var sqliteBudget = budget.AttachSqliteProgressHandler(db);
				using var tx = db.BeginTransaction();
				CreateResultTables(db, tx);
				long count = 0;
				long scanDataOffset;
				using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true)) {
					using (var stream = new BufferedStream(zip.CreateEntry("scan.json", CompressionLevel.NoCompression).Open(), 131072)) {
						byte[] header = Encoding.UTF8.GetBytes($"{{\"version\":{ScanResultsEnvelope.CurrentVersion},\"items\":[");
						stream.Write(header);
						stream.Flush();
						scanDataOffset = checked(output.Position - header.Length);
						long offset = output.Position;
						using var insert = db.CreateCommand();
						insert.Transaction = tx;
						insert.CommandText = """
							INSERT INTO rows(group_id,path,checked,image,similarity,size,duration,resolution,created,source_offset,source_length,source_crc)
							VALUES ($g,$p,$c,$i,$s,$b,$d,$r,$t,$o,$n,$crc)
							""";
						foreach (string name in new[] {"$g","$p","$c","$i","$s","$b","$d","$r","$t","$o","$n","$crc"})
							insert.Parameters.Add(new SqliteParameter { ParameterName = name });
						void Write(byte[] bytes) {
							if ((count & 127) == 0) budget.Checkpoint();
							if (count++ > 0) { stream.WriteByte((byte)','); offset++; }
							insert.Parameters[9].Value = offset;
							insert.Parameters[10].Value = bytes.Length;
							insert.Parameters[11].Value = (long)Crc32.HashToUInt32(bytes);
							insert.ExecuteNonQuery();
							stream.Write(bytes);
							offset = checked(offset + bytes.Length);
						}
						void WriteItem(DuplicateItemVM item) {
							token.ThrowIfCancellationRequested();
							var info = item.ItemInfo ?? throw new InvalidDataException("Missing row information.");
							insert.Parameters[0].Value = info.GroupId.ToByteArray();
							insert.Parameters[1].Value = info.Path ?? string.Empty;
							insert.Parameters[2].Value = item.Checked;
							insert.Parameters[3].Value = info.IsImage;
							insert.Parameters[4].Value = info.Similarity;
							insert.Parameters[5].Value = info.SizeLong;
							insert.Parameters[6].Value = info.Duration.Ticks;
							insert.Parameters[7].Value = info.FrameSizeInt;
							insert.Parameters[8].Value = info.DateCreated.Ticks;
							Write(JsonSerializer.SerializeToUtf8Bytes(item, GuiJsonFieldsContext.Default.DuplicateItemVM));
						}
						var emitted = new HashSet<Guid>();
						using var exclusions = ReadExternalExclusions().GetEnumerator();
						bool more = exclusions.MoveNext();
						using var query = Connection.CreateCommand();
						query.CommandText = $"SELECT group_id,path,checked,image,similarity,size,duration,resolution,created,payload,source_offset,source_length,source_crc,id FROM rows r WHERE {LocalRetentionTest} ORDER BY id";
						using var reader = query.ExecuteReader();
						while (reader.Read()) {
							token.ThrowIfCancellationRequested();
							long id = reader.GetInt64(13);
							while (more && exclusions.Current < id) more = exclusions.MoveNext();
							if (more && exclusions.Current == id) continue;
							var group = new Guid(reader.GetFieldValue<byte[]>(0));
							if (replacedGroups.Contains(group)) {
								if (emitted.Add(group))
									foreach (var row in replacements(group)) WriteItem(row);
								continue;
							}
							for (int i = 0; i < 9; i++) insert.Parameters[i].Value = reader.GetValue(i);
							byte[] raw = ReadPayload(reader, 9, 10, 11, 12);
							Write(DeltaGroupPayload(raw, group));
						}
						foreach (var row in appendedRows) WriteItem(row);
						stream.Write("]}"u8);
					}
					using var input = new FileStream(sourcePackage, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
					using var original = new ZipArchive(input, ZipArchiveMode.Read);
					var buffer = new byte[131072];
					foreach (var entry in original.Entries) {
						if (entry.FullName == "scan.json" || (writeExtras != null && entry.FullName is ("thumbs.pack" or "thumbs.idx"))) continue;
						using var src = entry.Open();
						using var dest = zip.CreateEntry(entry.FullName, entry.FullName == "thumbs.idx" ? CompressionLevel.Fastest : CompressionLevel.NoCompression).Open();
						int read;
						while ((read = src.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); dest.Write(buffer, 0, read); }
					}
					writeExtras?.Invoke(zip);
				}
				output.Flush(true);
				output.Dispose();
				using var saved = File.OpenRead(stagedPackage);
				using var archive = new ZipArchive(saved, ZipArchiveMode.Read);
				var identity = ReadSourceIdentity(stagedPackage, saved, archive.GetEntry("scan.json")!);
				if (identity.EntryDataOffset < 0 || identity.EntryDataOffset != scanDataOffset) throw new InvalidDataException("Expected STORED scan.json.");
				token.ThrowIfCancellationRequested();
				using var meta = db.CreateCommand();
				meta.Transaction = tx;
				meta.CommandText = "INSERT INTO store_meta VALUES ($schema,$policy,0,0,0,0,0,0,0);";
				meta.Parameters.AddWithValue("$schema", SchemaVersion);
				meta.Parameters.AddWithValue("$policy", newPolicyKey);
				meta.ExecuteNonQuery();
				IndexResultTables(db, tx);
				UpdateSavedSourceIdentity(db, tx, identity.EntryLength, identity.EntryCrc, identity.FileLength, identity.FileMtimeTicks, identity.EntryDataOffset, count, true);
				token.ThrowIfCancellationRequested();
				tx.Commit();
			}
			catch {
				if (ownsIndex) File.Delete(stagedIndex);
				if (ownsPackage) File.Delete(stagedPackage);
				throw;
			}
		}

		static byte[] DeltaGroupPayload(byte[] raw, Guid group) {
			// An indexed projection may assign a different group than the original JSON.
			var reader = new Utf8JsonReader(raw);
			while (reader.Read()) {
				if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1 || !reader.ValueTextEquals("ItemInfo"u8)) continue;
				if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) break;
				while (reader.Read() && reader.CurrentDepth >= 2) {
					if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 2 || !reader.ValueTextEquals("GroupId"u8)) continue;
					if (!reader.Read() || reader.TokenType != JsonTokenType.String) break;
					if (reader.TryGetGuid(out var original)) {
						if (original == group) return raw;
						if (reader.ValueSpan.Length == 36 && !reader.ValueIsEscaped) {
							group.TryFormat(raw.AsSpan(checked((int)reader.TokenStartIndex + 1), 36), out _, "D");
							return raw;
						}
					}
					break;
				}
				break;
			}
			var item = JsonSerializer.Deserialize(raw, GuiJsonFieldsContext.Default.DuplicateItemVM) ?? throw new InvalidDataException("Missing indexed payload.");
			item.ItemInfo.GroupId = group;
			return JsonSerializer.SerializeToUtf8Bytes(item, GuiJsonFieldsContext.Default.DuplicateItemVM);
		}
	}
}
