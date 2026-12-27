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

namespace VDF.CLI.Output {
	internal sealed class ScanResultsPackage {
		public required string Path { get; init; }
		public int Version { get; init; }
		public long Generation { get; init; }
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
			int ItemCount, HashSet<string>? Paths, long Generation) ReadGroups(
			FileInfo input, Guid? groupId, int limit, bool checkPaths, CancellationToken ct) {
			using var archive = ZipFile.OpenRead(input.FullName);
			using var snapshot = ResultDeltaLog.Open(input.FullName);
			var summaries = new Dictionary<Guid, ScanResultGroupSummary>();
			var rows = new List<GuiScanResultItem>();
			var paths = checkPaths ? new HashSet<string>(PathComparer.ForCurrentPlatform) : null;
			int count = 0;
			foreach (var sourceRow in ResultDeltaReplay.ReadRows(archive, snapshot, ct)) {
				var payload = sourceRow.Payload;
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
			return (rows, groups, summaries.Count, count, paths, snapshot.Generation);
		}

		public static Task<ScanResultsPackage> ReadAsync(FileInfo input, CancellationToken ct = default) {
			using var source = new PackageRows(input, ct);
			var rows = source.ReadRows().ToList();
			return Task.FromResult(new ScanResultsPackage {
				Path = input.FullName, Version = source.Version, Generation = source.Generation,
				ResultItems = rows, Items = rows.Where(row => row.ItemInfo != null).Select(row => row.ItemInfo!).ToList(),
				CheckedCount = rows.Count(row => row.ItemInfo != null && row.Checked),
				ScanJsonBytes = source.JsonSize, ThumbnailBytes = source.ThumbnailBytes,
				HasThumbnailIndex = source.HasThumbnailIndex
			});
		}

		static void CheckGeneration(long? expected, ResultDeltaLog snapshot) {
			if (expected.HasValue && snapshot.Generation != expected.Value)
				throw new IOException("The result delta chain changed during the operation.");
		}

		public static async Task WriteUpdatedItemsAsync(
			FileInfo input, FileInfo output, int version, IEnumerable<GuiScanResultItem> items,
			CancellationToken ct = default,
			IReadOnlyDictionary<string, string>? additionalFiles = null, long? expectedGeneration = null) {
			if (!input.Exists)
				throw new FileNotFoundException("Scan-results package not found.", input.FullName);
			if (output.Exists)
				throw new IOException($"Output package already exists: {output.FullName}");

			string outputDirectory = output.DirectoryName ?? Directory.GetCurrentDirectory();
			Directory.CreateDirectory(outputDirectory);
			string tempPath = Path.Combine(outputDirectory, $".{output.Name}.{Guid.NewGuid():N}.tmp");
			try {
				using var sourceZip = ZipFile.OpenRead(input.FullName);
				using var snapshot = ResultDeltaLog.Open(input.FullName);
				CheckGeneration(expectedGeneration, snapshot);
				await using (var outputStream = new FileStream(
					tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true)) {
					using var destinationZip = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true);
					var scanEntry = destinationZip.CreateEntry("scan.json", CompressionLevel.NoCompression);
					await using (var scanStream = scanEntry.Open()) {
						using var writer = new Utf8JsonWriter(scanStream);
						writer.WriteStartObject();
						writer.WriteNumber("version", Math.Max(1, version));
						writer.WriteStartArray("items");
						foreach (var item in items) {
							ct.ThrowIfCancellationRequested();
							JsonSerializer.Serialize(writer, item, GuiPackageJsonContext.Default.GuiScanResultItem);
							if (writer.BytesPending >= 128 * 1024) await writer.FlushAsync(ct);
						}
						writer.WriteEndArray();
						writer.WriteEndObject();
						await writer.FlushAsync(ct);
					}

					var replacementEntries = additionalFiles?.Keys.ToHashSet(StringComparer.Ordinal) ?? new();
					if (snapshot.Generation != 0) {
						if (replacementEntries.Contains("thumbs.idx") || replacementEntries.Contains("thumbs.pack"))
							throw new InvalidDataException("Cannot replace the merged thumbnail directory.");
						DeltaPreviews.WriteMerged(sourceZip, snapshot.Paths, destinationZip, ct);
						replacementEntries.UnionWith(["thumbs.idx", "thumbs.pack"]);
					}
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
				snapshot.Verify(ct);
				using var current = ResultDeltaLog.Open(input.FullName);
				CheckGeneration(snapshot.Generation, current);
				ct.ThrowIfCancellationRequested();
				File.Move(tempPath, output.FullName, false);
				output.Refresh();
			}
			catch {
				try { File.Delete(tempPath); } catch { }
				throw;
			}
		}

		public static Task<ThumbnailExtractionResult> ExtractGroupThumbnailsAsync(
			FileInfo input, ScanResultsPackage package, Guid groupId, DirectoryInfo outputDirectory,
			CancellationToken ct = default) =>
			ExtractGroupThumbnailsAsync(input, package.ResultItems, groupId, outputDirectory, ct, package.Generation);

		internal static async Task<ThumbnailExtractionResult> ExtractGroupThumbnailsAsync(
			FileInfo input, List<GuiScanResultItem> rows, Guid groupId, DirectoryInfo outputDirectory, CancellationToken ct, long? expectedGeneration = null) {
			var groupItems = rows
				.Where(item => item.ItemInfo?.GroupId == groupId)
				.ToList();
			if (groupItems.Count == 0)
				throw new InvalidOperationException($"Group not found in package: {groupId}");

			if (outputDirectory.Exists && outputDirectory.EnumerateFileSystemInfos().Any())
				throw new IOException($"Thumbnail output directory is not empty: {outputDirectory.FullName}");
			Directory.CreateDirectory(outputDirectory.FullName);

			using var archive = ZipFile.OpenRead(input.FullName);
			using var snapshot = ResultDeltaLog.Open(input.FullName);
			CheckGeneration(expectedGeneration, snapshot);
			var keys = groupItems.Select(row => row.ThumbnailKey).Where(key => !string.IsNullOrWhiteSpace(key))
				.Select(key => key!).ToHashSet(StringComparer.Ordinal);
			var thumbnailBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
			bool foundDirectory = false;
			// Newer keys supersede earlier entries. Only read requested thumbnails.
			for (int i = snapshot.Paths.Count - 1; i >= 0; i--) {
				using var delta = ZipFile.OpenRead(snapshot.Paths[i]);
				await ReadPreviews(delta);
			}
			await ReadPreviews(archive);
			if (!foundDirectory) throw new InvalidDataException("The package does not contain thumbs.idx.");
			snapshot.Verify(ct);

			async Task ReadPreviews(ZipArchive zip) {
				var locations = new Dictionary<string, (long Offset, int Length)>(StringComparer.Ordinal);
				DeltaPreviews.ReadIndex(zip, (key, offset, length) => {
					if (keys.Contains(key) && !thumbnailBytes.ContainsKey(key)) locations[key] = (offset, length);
				}, ct);
				if (zip.GetEntry("thumbs.pack") is not { } pack) return;
				foundDirectory = true;
				if (locations.Count == 0) return;
				await using var packStream = pack.Open();
				var skipBuffer = new byte[128 * 1024];
				long position = 0;
				foreach (var requested in locations.GroupBy(entry => entry.Value).OrderBy(group => group.Key.Offset)) {
					ct.ThrowIfCancellationRequested();
					var (offset, length) = requested.Key;
					if (offset < position || length <= 0 || offset > pack.Length - length)
						throw new InvalidDataException("Invalid thumbnail index range.");
					position += await SkipExactlyAsync(packStream, offset - position, skipBuffer, ct);
					var bytes = new byte[length];
					await packStream.ReadExactlyAsync(bytes, ct);
					position += length;
					foreach (var entry in requested) thumbnailBytes[entry.Key] = bytes;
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

	}

	internal sealed record ThumbnailExtractionResult(
		string DirectoryPath, string ManifestPath, int ItemCount, int ExtractedCount);
}
