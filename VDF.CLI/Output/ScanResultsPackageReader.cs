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

using System.IO.Compression;
using System.Text.Json;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;

namespace VDF.CLI.Output {
	internal sealed class ScanResultsPackage {
		public required string Path { get; init; }
		public int Version { get; init; }
		public required List<GuiScanResultItem> ResultItems { get; init; }
		public required List<DuplicateItem> Items { get; init; }
		public int CheckedCount { get; init; }
		public long ScanJsonBytes { get; init; }
		public long ThumbnailBytes { get; init; }
		public bool HasThumbnailIndex { get; init; }
	}

	internal static class ScanResultsPackageReader {
		// Group IDs can be interleaved. Stream through the end (including validation
		// of trailing JSON), retaining either the selected rows or one summary per ID.
		internal static (List<GuiScanResultItem> Rows, List<ScanResultGroupSummary> Groups, int TotalGroups,
			int ItemCount, HashSet<string>? Paths) ReadGroups(
			FileInfo input, Guid? groupId, int limit, bool checkPaths, CancellationToken ct) {
			using var archive = ZipFile.OpenRead(input.FullName);
			var jsonEntry = archive.GetEntry("scan.json") ??
				throw new InvalidDataException("The package does not contain scan.json.");
			using var source = jsonEntry.Open();
			var summaries = new Dictionary<Guid, ScanResultGroupSummary>();
			var rows = new List<GuiScanResultItem>();
			var paths = checkPaths ? new HashSet<string>(PathComparer.ForCurrentPlatform) : null;
			int count = 0;
			foreach (byte[] payload in ScanResultRowReader.ReadRows(source, ct)) {
				var row = JsonSerializer.Deserialize(payload, CliJsonContext.Default.GroupQueryRow);
				if (row.ItemInfo is not { } item || groupId != null && item.GroupId != groupId) continue;
				count++;
				if (!string.IsNullOrWhiteSpace(item.Path)) paths?.Add(item.Path);
				if (groupId != null) {
					rows.Add(JsonSerializer.Deserialize(payload, CliJsonContext.Default.GuiScanResultItem)!);
					continue;
				}
				if (!summaries.TryGetValue(item.GroupId, out var summary)) {
					summary = new ScanResultGroupSummary {
						GroupId = item.GroupId, MinimumSimilarity = item.Similarity, MaximumSimilarity = item.Similarity
					};
					summaries.Add(item.GroupId, summary);
				}
				summary.ItemCount++;
				if (item.IsImage) summary.ImageCount++;
				else summary.VideoCount++;
				if (!string.IsNullOrWhiteSpace(row.ThumbnailKey)) summary.ThumbnailCount++;
				summary.MinimumSimilarity = Math.Min(summary.MinimumSimilarity, item.Similarity);
				summary.MaximumSimilarity = Math.Max(summary.MaximumSimilarity, item.Similarity);
				summary.AverageSimilarity += item.Similarity;
			}
			var groups = summaries.Values.OrderBy(value => value.MinimumSimilarity).ThenBy(value => value.GroupId)
				.Take(limit).ToList();
			foreach (var summary in groups)
				summary.AverageSimilarity = (float)(summary.AverageSimilarity / summary.ItemCount);
			return (rows, groups, summaries.Count, count, paths);
		}

		public static async Task<ScanResultsPackage> ReadAsync(FileInfo input, CancellationToken ct = default) {
			if (!input.Exists)
				throw new FileNotFoundException("Scan-results package not found.", input.FullName);

			using var archive = ZipFile.OpenRead(input.FullName);
			var jsonEntry = archive.GetEntry("scan.json") ??
				throw new InvalidDataException("The package does not contain scan.json.");

			int firstToken;
			await using (var tokenStream = jsonEntry.Open())
				firstToken = await ReadFirstJsonTokenAsync(tokenStream, ct);

			int version;
			List<GuiScanResultItem> wrappedItems;
			await using (var jsonStream = jsonEntry.Open()) {
				if (firstToken == '{') {
					var envelope = await JsonSerializer.DeserializeAsync(
						jsonStream, CliJsonContext.Default.GuiScanResultsEnvelope, ct) ??
						throw new JsonException("scan.json contains an empty envelope.");
					version = envelope.Version;
					wrappedItems = envelope.Items;
				}
				else if (firstToken == '[') {
					version = 0;
					wrappedItems = await JsonSerializer.DeserializeAsync(
						jsonStream, CliJsonContext.Default.ListGuiScanResultItem, ct) ?? new();
				}
				else {
					throw new JsonException("scan.json must contain an object or an array.");
				}
			}

			var items = wrappedItems
				.Where(item => item.ItemInfo != null)
				.Select(item => item.ItemInfo!)
				.ToList();

			return new ScanResultsPackage {
				Path = input.FullName,
				Version = version,
				ResultItems = wrappedItems,
				Items = items,
				CheckedCount = wrappedItems.Count(item => item.ItemInfo != null && item.Checked),
				ScanJsonBytes = jsonEntry.Length,
				ThumbnailBytes = archive.GetEntry("thumbs.pack")?.Length ?? 0,
				HasThumbnailIndex = archive.GetEntry("thumbs.idx") != null
			};
		}

		public static async Task WriteUpdatedItemsAsync(
			FileInfo input, FileInfo output, int version, List<GuiScanResultItem> items,
			CancellationToken ct = default,
			IReadOnlyDictionary<string, string>? additionalFiles = null) {
			if (!input.Exists)
				throw new FileNotFoundException("Scan-results package not found.", input.FullName);
			if (output.Exists)
				throw new IOException($"Output package already exists: {output.FullName}");

			string outputDirectory = output.DirectoryName ?? Directory.GetCurrentDirectory();
			Directory.CreateDirectory(outputDirectory);
			string tempPath = Path.Combine(outputDirectory, $".{output.Name}.{Guid.NewGuid():N}.tmp");
			try {
				using var sourceZip = ZipFile.OpenRead(input.FullName);
				await using (var outputStream = new FileStream(
					tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true)) {
					using var destinationZip = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true);
					var scanEntry = destinationZip.CreateEntry("scan.json", CompressionLevel.NoCompression);
					await using (var scanStream = scanEntry.Open())
						await JsonSerializer.SerializeAsync(scanStream, new GuiScanResultsEnvelope {
							Version = Math.Max(1, version),
							Items = items
						}, GuiPackageJsonContext.Default.GuiScanResultsEnvelope, ct);

					var replacementEntries = additionalFiles?.Keys.ToHashSet(StringComparer.Ordinal) ?? new();
					foreach (var sourceEntry in sourceZip.Entries.Where(entry =>
						entry.FullName != "scan.json" && !replacementEntries.Contains(entry.FullName))) {
						ct.ThrowIfCancellationRequested();
						var destinationEntry = destinationZip.CreateEntry(sourceEntry.FullName, CompressionLevel.NoCompression);
						await using var sourceStream = sourceEntry.Open();
						await using var destinationStream = destinationEntry.Open();
						await sourceStream.CopyToAsync(destinationStream, ct);
					}

					if (additionalFiles != null) {
						foreach (var (entryName, sourcePath) in additionalFiles) {
							ct.ThrowIfCancellationRequested();
							if (string.IsNullOrWhiteSpace(entryName) || entryName == "scan.json")
								throw new InvalidDataException($"Invalid additional ZIP entry name: '{entryName}'.");
							var destinationEntry = destinationZip.CreateEntry(entryName, CompressionLevel.NoCompression);
							await using var sourceStream = new FileStream(
								sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, true);
							await using var destinationStream = destinationEntry.Open();
							await sourceStream.CopyToAsync(destinationStream, ct);
						}
					}
				}
				File.Move(tempPath, output.FullName, false);
			}
			catch {
				try { File.Delete(tempPath); } catch { }
				throw;
			}
		}

		public static Task<ThumbnailExtractionResult> ExtractGroupThumbnailsAsync(
			FileInfo input, ScanResultsPackage package, Guid groupId, DirectoryInfo outputDirectory,
			CancellationToken ct = default) =>
			ExtractGroupThumbnailsAsync(input, package.ResultItems, groupId, outputDirectory, ct);

		internal static async Task<ThumbnailExtractionResult> ExtractGroupThumbnailsAsync(
			FileInfo input, List<GuiScanResultItem> rows, Guid groupId, DirectoryInfo outputDirectory, CancellationToken ct) {
			var groupItems = rows
				.Where(item => item.ItemInfo?.GroupId == groupId)
				.ToList();
			if (groupItems.Count == 0)
				throw new InvalidOperationException($"Group not found in package: {groupId}");

			if (outputDirectory.Exists && outputDirectory.EnumerateFileSystemInfos().Any())
				throw new IOException($"Thumbnail output directory is not empty: {outputDirectory.FullName}");
			Directory.CreateDirectory(outputDirectory.FullName);

			using var archive = ZipFile.OpenRead(input.FullName);
			var indexEntry = archive.GetEntry("thumbs.idx") ??
				throw new InvalidDataException("The package does not contain thumbs.idx.");
			var packEntry = archive.GetEntry("thumbs.pack") ??
				throw new InvalidDataException("The package does not contain thumbs.pack.");

			Dictionary<string, ThumbnailPackIndexEntry> index;
			await using (var indexStream = indexEntry.Open()) {
				index = await JsonSerializer.DeserializeAsync(
					indexStream, CliJsonContext.Default.DictionaryStringThumbnailPackIndexEntry, ct) ?? new();
			}

			var requestedEntries = groupItems
				.Select(item => item.ThumbnailKey)
				.Where(key => !string.IsNullOrWhiteSpace(key) && index.ContainsKey(key))
				.Select(key => key!)
				.Distinct(StringComparer.Ordinal)
				.Select(key => (Key: key, Entry: index[key]))
				.OrderBy(item => item.Entry.Item1)
				.ToList();

			var thumbnailBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			await using (var packStream = packEntry.Open()) {
				long position = 0;
				var skipBuffer = new byte[128 * 1024];
				foreach (var requested in requestedEntries) {
					ct.ThrowIfCancellationRequested();
					long offset = requested.Entry.Item1;
					int length = requested.Entry.Item2;
					if (offset < position || length <= 0 || offset > packEntry.Length - length)
						throw new InvalidDataException($"Invalid thumbnail index entry for key '{requested.Key}'.");

					position += await SkipExactlyAsync(packStream, offset - position, skipBuffer, ct);
					var bytes = new byte[length];
					await packStream.ReadExactlyAsync(bytes, ct);
					position += length;
					thumbnailBytes[requested.Key] = bytes;
				}
			}

			var manifest = new ExtractedThumbnailManifest {
				SourcePackage = input.FullName,
				GroupId = groupId,
				ExtractedAtUtc = DateTimeOffset.UtcNow
			};
			int extracted = 0;
			for (int i = 0; i < groupItems.Count; i++) {
				var wrapped = groupItems[i];
				var item = wrapped.ItemInfo!;
				string? thumbnailFile = null;
				if (wrapped.ThumbnailKey != null && thumbnailBytes.TryGetValue(wrapped.ThumbnailKey, out var bytes)) {
					thumbnailFile = $"{i + 1:D3}{GetThumbnailExtension(bytes)}";
					await File.WriteAllBytesAsync(Path.Combine(outputDirectory.FullName, thumbnailFile), bytes, ct);
					extracted++;
				}
				manifest.Items.Add(new ExtractedThumbnailItem {
					Number = i + 1,
					SourcePath = item.Path,
					Similarity = item.Similarity,
					IsImage = item.IsImage,
					Checked = wrapped.Checked,
					ThumbnailKey = wrapped.ThumbnailKey,
					ThumbnailFile = thumbnailFile
				});
			}

			string manifestPath = Path.Combine(outputDirectory.FullName, "manifest.json");
			await using (var manifestStream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
				await JsonSerializer.SerializeAsync(
					manifestStream, manifest, CliJsonContext.Default.ExtractedThumbnailManifest, ct);

			return new ThumbnailExtractionResult(outputDirectory.FullName, manifestPath, groupItems.Count, extracted);
		}

		static async Task<long> SkipExactlyAsync(Stream stream, long bytesToSkip, byte[] buffer, CancellationToken ct) {
			long skipped = 0;
			while (skipped < bytesToSkip) {
				int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytesToSkip - skipped)), ct);
				if (read == 0)
					throw new EndOfStreamException("Unexpected end of thumbnail pack.");
				skipped += read;
			}
			return skipped;
		}

		static string GetThumbnailExtension(ReadOnlySpan<byte> bytes) {
			if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
				return ".jpg";
			if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
				return ".png";
			if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
				return ".webp";
			return ".bin";
		}

		static async Task<int> ReadFirstJsonTokenAsync(Stream stream, CancellationToken ct) {
			var buffer = new byte[4096];
			while (true) {
				int read = await stream.ReadAsync(buffer, ct);
				if (read == 0)
					throw new JsonException("scan.json is empty.");
				for (int i = 0; i < read; i++) {
					byte b = buffer[i];
					if (b == 0xEF && i + 2 < read && buffer[i + 1] == 0xBB && buffer[i + 2] == 0xBF) {
						i += 2;
						continue;
					}
					if (!char.IsWhiteSpace((char)b))
						return b;
				}
			}
		}
	}

	internal sealed record ThumbnailExtractionResult(
		string DirectoryPath, string ManifestPath, int ItemCount, int ExtractedCount);
}
