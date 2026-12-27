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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using VDF.Core.Utils;

namespace VDF.GUI.Data {
	public sealed record ResultPreviewRow(string Path, Guid GroupId, long SizeBytes, float Similarity) {
		[JsonIgnore] public string SizeDisplay => VDF.Core.Utils.Extensions.BytesToString(SizeBytes);
		[JsonIgnore] public string SimilarityDisplay => $"{Similarity:0.#}%";
	}

	internal static class ResultPreviewReader {
		internal const int MaxRows = 80;
		internal const int MaxInputBytes = 2 * 1024 * 1024;

		internal static ResultPreviewRow[] Read(string packagePath, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
			try {
				using var source = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
				using var archive = new ZipArchive(source, ZipArchiveMode.Read);
				using var delta = ResultDeltaLog.Open(packagePath);
				if (delta.Generation == 0) return Read(archive, token);
				// The preview is optional; never delay the actual build for a
				// full journal replay. Charge decompressed changes to the same
				// budget as the base prefix. Never sample obsolete base rows.
				budget.CancelAfter(TimeSpan.FromSeconds(1));
				int remaining = MaxInputBytes;
				for (int i = delta.Paths.Count - 1; i >= 0; i--) {
					budget.Token.ThrowIfCancellationRequested();
					using var zip = ZipFile.OpenRead(delta.Paths[i]);
					var changes = zip.GetEntry("changes.bin") ?? throw new InvalidDataException("Missing incremental rows.");
					if (changes.Length > remaining) {
						// Only the newest patch is guaranteed not to be superseded.
						// If even that exceeds the budget wait for the normal index.
						if (i == delta.Paths.Count - 1) return [];
						return Read(archive, budget.Token, [delta.Paths[^1]], 0);
					}
					remaining -= (int)changes.Length;
					if (zip.GetEntry("projection.bin") is { } projection) {
						if (projection.Length > remaining) return [];
						remaining -= (int)projection.Length;
					}
				}
				return Read(archive, budget.Token, delta.Paths, remaining);
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested) {
				return [];
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) {
				token.ThrowIfCancellationRequested();
				return [];
			}
		}

		// Archive order only. Group policy, filesystem checks and sorting belong to the finished index.
		internal static ResultPreviewRow[] Read(ZipArchive archive, CancellationToken token) =>
			Read(archive, token, [], MaxInputBytes);

		static ResultPreviewRow[] Read(ZipArchive archive, CancellationToken token, IReadOnlyList<string> changes, int inputBytes) {
			token.ThrowIfCancellationRequested();
			var rows = new List<ResultPreviewRow>(MaxRows);
			try {
				if (archive.GetEntry("scan.json") is not { } entry) return [];
				using var data = entry.Open();
				using var prefix = new PrefixStream(data, inputBytes);
				IEnumerable<ScanResultRow> source = inputBytes == 0 ? [] : ScanResultRowReader.ReadRowsWithOffsets(prefix, token);
				if (changes.Count != 0) source = ResultDeltaReplay.Replay(source, changes, token);
				int examined = 0;
				foreach (var row in source) {
					try {
						var info = JsonSerializer.Deserialize(row.Payload, PreviewInputContext.Default.PreviewInput)?.ItemInfo;
						if (info?.Path is { Length: > 0 and <= 32767 } path && !string.IsNullOrWhiteSpace(path)
							&& float.IsFinite(info.Similarity))
							rows.Add(new(path, info.GroupId, info.SizeLong, info.Similarity));
					}
					catch (JsonException) {
						// A structurally complete row can still have invalid field types.
					}
					if (++examined == MaxRows) break;
				}
			}
			catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) {
				// The prefix may end mid-row. Keep complete rows before it or before corrupt data.
			}
			token.ThrowIfCancellationRequested();
			return rows.ToArray();
		}

		sealed class PrefixStream(Stream source, int limit) : Stream {
			int remaining = limit;
			public override int Read(byte[] buffer, int offset, int count) {
				if (remaining == 0) return 0;
				int read = source.Read(buffer, offset, Math.Min(count, remaining));
				remaining -= read;
				return read;
			}
			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => throw new NotSupportedException();
			public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
			public override void Flush() { }
			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
			public override void SetLength(long value) => throw new NotSupportedException();
			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		}
	}

	// Mirrors only the persisted fields needed for preview; no VM hooks or thumbnail materialization.
	internal sealed record PreviewInput(PreviewInputInfo? ItemInfo);
	internal sealed record PreviewInputInfo(string? Path, Guid GroupId, long SizeLong, float Similarity);

	[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
	[JsonSerializable(typeof(PreviewInput))]
	internal partial class PreviewInputContext : JsonSerializerContext { }
}
