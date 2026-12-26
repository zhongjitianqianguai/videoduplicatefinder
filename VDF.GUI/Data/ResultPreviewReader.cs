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
			try {
				using var source = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
				using var archive = new ZipArchive(source, ZipArchiveMode.Read);
				return Read(archive, token);
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) {
				token.ThrowIfCancellationRequested();
				return [];
			}
		}

		// Archive order only. Group policy, filesystem checks and sorting belong to the finished index.
		internal static ResultPreviewRow[] Read(ZipArchive archive, CancellationToken token) {
			token.ThrowIfCancellationRequested();
			var rows = new List<ResultPreviewRow>(MaxRows);
			try {
				if (archive.GetEntry("scan.json") is not { } entry) return [];
				using var data = entry.Open();
				using var prefix = new PrefixStream(data);
				int examined = 0;
				foreach (byte[] payload in ScanResultRowReader.ReadRows(prefix, token)) {
					try {
						var info = JsonSerializer.Deserialize(payload, PreviewInputContext.Default.PreviewInput)?.ItemInfo;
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

		sealed class PrefixStream(Stream source) : Stream {
			int remaining = MaxInputBytes;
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
