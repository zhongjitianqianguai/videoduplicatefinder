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
using System.Text;
using System.Text.Json;
using VDF.CLI.Commands;
using VDF.CLI.Output;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Output;

public sealed class ScanResultsPackageReaderTests : IDisposable {
	readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"vdf-results-{Guid.NewGuid():N}");

	public ScanResultsPackageReaderTests() => Directory.CreateDirectory(_tempDir);

	[Fact]
	public async Task ReadAsync_GuiEnvelope_LoadsMetadataAndThumbnails() {
		string packagePath = Path.Combine(_tempDir, "results.zip");
		var groupId = Guid.NewGuid();
		await CreatePackage(packagePath, new GuiScanResultsEnvelope {
			Version = 1,
			Items = [
				new GuiScanResultItem {
					Checked = true,
					ThumbnailKey = "thumb-a",
					ItemInfo = new DuplicateItem { GroupId = groupId, Path = "D:\\video-a.mp4", Similarity = 100f }
				},
				new GuiScanResultItem {
					ThumbnailKey = "thumb-b",
					ItemInfo = new DuplicateItem { GroupId = groupId, Path = "D:\\video-b.mp4", Similarity = 97f }
				}
			]
		}, includeThumbnails: true);

		var package = await ScanResultsPackageReader.ReadAsync(new FileInfo(packagePath));

		Assert.Equal(1, package.Version);
		Assert.Equal(2, package.Items.Count);
		Assert.Equal(1, package.CheckedCount);
		Assert.Equal(4, package.ThumbnailBytes);
		Assert.True(package.HasThumbnailIndex);
		Assert.Equal("thumb-a", package.ResultItems[0].ThumbnailKey);
		Assert.Contains("Duplicate groups: 1", ResultsCommand.FormatSummary(package));
	}

	[Fact]
	public async Task ExtractGroupThumbnailsAsync_ReadsIndexedSlicesAndWritesManifest() {
		string packagePath = Path.Combine(_tempDir, "extract.zip");
		string outputPath = Path.Combine(_tempDir, "output");
		var groupId = Guid.NewGuid();
		var jpegA = new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 };
		var jpegB = new byte[] { 0xFF, 0xD8, 0xFF, 4, 5 };
		await CreatePackage(packagePath, new GuiScanResultsEnvelope {
			Version = 1,
			Items = [
				new GuiScanResultItem {
					ThumbnailKey = "a",
					ItemInfo = new DuplicateItem { GroupId = groupId, Path = "D:\\a.mp4", Similarity = 96f }
				},
				new GuiScanResultItem {
					ThumbnailKey = "b",
					ItemInfo = new DuplicateItem { GroupId = groupId, Path = "D:\\b.mp4", Similarity = 99f }
				}
			]
		}, jpegA.Concat(jpegB).ToArray(), new Dictionary<string, ThumbnailPackIndexEntry> {
			["a"] = new() { Item1 = 0, Item2 = jpegA.Length },
			["b"] = new() { Item1 = jpegA.Length, Item2 = jpegB.Length }
		});
		var package = await ScanResultsPackageReader.ReadAsync(new FileInfo(packagePath));

		var result = await ScanResultsPackageReader.ExtractGroupThumbnailsAsync(
			new FileInfo(packagePath), package, groupId, new DirectoryInfo(outputPath));

		Assert.Equal(2, result.ExtractedCount);
		Assert.Equal(jpegA, await File.ReadAllBytesAsync(Path.Combine(outputPath, "001.jpg")));
		Assert.Equal(jpegB, await File.ReadAllBytesAsync(Path.Combine(outputPath, "002.jpg")));
		Assert.True(File.Exists(Path.Combine(outputPath, "manifest.json")));
	}

	[Fact]
	public async Task ReadAsync_LegacyArray_IsAccepted() {
		string packagePath = Path.Combine(_tempDir, "legacy.zip");
		var items = new List<GuiScanResultItem> {
			new() { ItemInfo = new DuplicateItem { GroupId = Guid.NewGuid(), Path = "D:\\legacy.mp4" } }
		};
		using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create)) {
			var entry = archive.CreateEntry("scan.json");
			await using var stream = entry.Open();
			await JsonSerializer.SerializeAsync(stream, items, CliJsonContext.Default.ListGuiScanResultItem);
		}

		var package = await ScanResultsPackageReader.ReadAsync(new FileInfo(packagePath));

		Assert.Equal(0, package.Version);
		Assert.Single(package.Items);
	}

	[Fact]
	public async Task WriteUpdatedItemsAsync_PreservesThumbnailEntriesAndUpdatesMetadata() {
		string inputPath = Path.Combine(_tempDir, "source.zip");
		string outputPath = Path.Combine(_tempDir, "reviewed.zip");
		var thumbnailBytes = new byte[] { 7, 8, 9, 10 };
		await CreatePackage(inputPath, new GuiScanResultsEnvelope {
			Version = 1,
			Items = [new GuiScanResultItem {
				ThumbnailKey = "thumb",
				ItemInfo = new DuplicateItem { GroupId = Guid.NewGuid(), Path = "D:\\video.mp4" }
			}]
		}, thumbnailBytes, new Dictionary<string, ThumbnailPackIndexEntry> {
			["thumb"] = new() { Item1 = 0, Item2 = thumbnailBytes.Length }
		});
		var package = await ScanResultsPackageReader.ReadAsync(new FileInfo(inputPath));
		package.Items[0].AiUpscaleProbability = 93;
		package.Items[0].AiUpscaleDetectionCompleted = true;

		await ScanResultsPackageReader.WriteUpdatedItemsAsync(
			new FileInfo(inputPath), new FileInfo(outputPath), package.Version, package.ResultItems);

		var reviewed = await ScanResultsPackageReader.ReadAsync(new FileInfo(outputPath));
		Assert.Equal(93, reviewed.Items[0].AiUpscaleProbability);
		Assert.True(reviewed.Items[0].AiUpscaleDetectionCompleted);
		using var archive = ZipFile.OpenRead(outputPath);
		await using var packStream = archive.GetEntry("thumbs.pack")!.Open();
		using var copy = new MemoryStream();
		await packStream.CopyToAsync(copy);
		Assert.Equal(thumbnailBytes, copy.ToArray());
		Assert.NotNull(archive.GetEntry("thumbs.idx"));
	}

	[Fact]
	public void GuiPackageJsonContext_WritesNumericFlagsExpectedByDesktopGui() {
		var envelope = new GuiScanResultsEnvelope {
			Version = 1,
			Items = [
				new GuiScanResultItem {
					ItemInfo = new DuplicateItem {
						GroupId = Guid.NewGuid(),
						Path = "D:\\video.mp4",
						Flags = DuplicateFlags.None
					}
				}
			]
		};

		string json = JsonSerializer.Serialize(
			envelope, GuiPackageJsonContext.Default.GuiScanResultsEnvelope);

		Assert.Contains("\"Flags\":0", json);
		Assert.DoesNotContain("\"Flags\":\"None\"", json);
	}

	[Fact]
	public void PairRecluster_PreservesTrueSubPairAndDropsUnrelatedSingletons() {
		var groupId = Guid.NewGuid();
		string[] paths = ["a", "b", "c", "d", "e"];
		var items = paths.Select((path, index) => new GuiScanResultItem {
			ThumbnailKey = $"thumb-{index}",
			ItemInfo = new DuplicateItem { GroupId = groupId, Path = path }
		}).ToList();
		var pairs = new HashSet<PathPair>();
		for (int i = 0; i < paths.Length; i++) {
			for (int j = i + 1; j < paths.Length; j++) {
				if (paths[i] == "a" && paths[j] == "b") continue;
				pairs.Add(new PathPair(paths[i], paths[j]));
			}
		}

		var result = ResolveFalsePositivePairsCommand.Recluster(items, pairs);

		Assert.Equal(2, result.Items.Count);
		Assert.Equal(["a", "b"], result.Items.Select(item => item.ItemInfo!.Path));
		Assert.Single(result.Items.Select(item => item.ItemInfo!.GroupId).Distinct());
		Assert.Equal(["thumb-0", "thumb-1"], result.Items.Select(item => item.ThumbnailKey));
		Assert.Equal(1, result.GroupsSplit);
		Assert.Equal(0, result.GroupsRemoved);
		Assert.Equal(3, result.SingletonItemsRemoved);
	}

	[Fact]
	public void PairRecluster_UsesOverlappingGroupsToPreserveUnknownPairs() {
		var groupId = Guid.NewGuid();
		var items = new[] { "a", "b", "c" }.Select((path, index) => new GuiScanResultItem {
			ThumbnailKey = $"thumb-{index}",
			ItemInfo = new DuplicateItem { GroupId = groupId, Path = path }
		}).ToList();

		var result = ResolveFalsePositivePairsCommand.Recluster(items, new HashSet<PathPair> { new("a", "b") });

		Assert.Equal(4, result.Items.Count);
		var groups = result.Items.GroupBy(item => item.ItemInfo!.GroupId)
			.Select(group => group.Select(item => item.ItemInfo!.Path).Order().ToArray()).ToList();
		Assert.Contains(groups, group => group.SequenceEqual(["a", "c"]));
		Assert.Contains(groups, group => group.SequenceEqual(["b", "c"]));
		Assert.DoesNotContain(groups, group => group.Contains("a") && group.Contains("b"));
	}

	[Fact]
	public void PairRecluster_RemovesTwoItemOriginalAndLadaVariantGroup() {
		var groupId = Guid.NewGuid();
		var items = new[] { @"D:\media\movie.mp4", @"D:\media\movie.lada.mp4" }
			.Select(path => new GuiScanResultItem {
				ItemInfo = new DuplicateItem { GroupId = groupId, Path = path }
			}).ToList();

		var result = ResolveFalsePositivePairsCommand.Recluster(items, new HashSet<PathPair>());

		Assert.Empty(result.Items);
		Assert.Equal(0, result.GroupsSplit);
		Assert.Equal(1, result.GroupsRemoved);
		Assert.Equal(2, result.SingletonItemsRemoved);
	}

	[Fact]
	public void PairFilterExisting_ChecksUniquePathsOnceAndRemovesEveryMissingRow() {
		var groupId = Guid.NewGuid();
		var items = new[] { "a", "missing", "missing", "b" }
			.Select(path => new GuiScanResultItem {
				ItemInfo = new DuplicateItem { GroupId = groupId, Path = path }
			}).ToList();
		int checks = 0;

		var result = ResolveFalsePositivePairsCommand.FilterExisting(items, path => {
			checks++;
			return path != "missing";
		});

		Assert.Equal(3, checks);
		Assert.Equal(3, result.PathsChecked);
		Assert.Equal(1, result.MissingPaths);
		Assert.Equal(2, result.RowsRemoved);
		Assert.Equal(["a", "b"], result.Items.Select(item => item.ItemInfo!.Path));
	}

	[Fact]
	public void AiBatchApplyResults_MarksOnlyDerivedFileAndPreservesOriginalCandidate() {
		var groupId = Guid.NewGuid();
		var original = new DuplicateItem { GroupId = groupId, Path = "D:\\original.mp4" };
		var derived = new DuplicateItem { GroupId = groupId, Path = "D:\\original_AI修复.mp4" };
		var items = new List<GuiScanResultItem> {
			new() { ItemInfo = original },
			new() { ItemInfo = derived }
		};
		var pairResult = new AiUpscaleDetectionResult {
			LowerResolutionPath = original.Path,
			HigherResolutionPath = derived.Path,
			Probability = 98,
			IsConclusive = true,
			ContentSimilarity = 0.974,
			CrossScaleSimilarity = 0.83,
			SampleCount = 9,
			AlignmentSimilarity = 0.89,
			TimeOffsetSeconds = -296
		};

		var summary = DetectAiUpscalesCommand.ApplyResults(items, [pairResult]);

		Assert.Equal(1, summary.Suspected);
		Assert.Equal(1, summary.Originals);
		Assert.True(derived.IsLikelyAiUpscale);
		Assert.Equal(original.Path, derived.AiUpscaleSourcePath);
		Assert.True(original.AiUpscalePreferredOriginal);
		Assert.Contains("97.4", derived.AiUpscaleReason);
		Assert.Contains("-296.0", derived.AiUpscaleReason);
	}

	[Fact]
	public void AiCheckpointParser_ResumesLegacyMultilineAndCompactRecords() {
		var legacy = new AiUpscaleCheckpointEntry {
			PathA = "D:\\a.mp4",
			PathB = "D:\\b.mp4",
			Result = new AiUpscaleDetectionResult { Probability = 81, IsConclusive = true }
		};
		var compact = new AiUpscaleCheckpointEntry {
			PathA = "D:\\c.mp4",
			PathB = "D:\\d.mp4",
			Result = new AiUpscaleDetectionResult { Probability = 92, IsConclusive = true }
		};
		string content = JsonSerializer.Serialize(legacy, CliJsonContext.Default.AiUpscaleCheckpointEntry) +
			Environment.NewLine + JsonSerializer.Serialize(compact, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry) +
			Environment.NewLine + "{";

		var results = DetectAiUpscalesCommand.ParseCheckpoint(Encoding.UTF8.GetBytes(content));

		Assert.Equal(2, results.Count);
		Assert.Contains(results.Values, result => result.Probability == 81);
		Assert.Contains(results.Values, result => result.Probability == 92);
	}

	[Fact]
	public async Task AiCheckpointResume_RepairsTornTailBeforeAppendingNextPair() {
		string path = Path.Combine(_tempDir, "ai-review.jsonl");
		var first = new AiUpscaleCheckpointEntry {
			PathA = @"D:\a.mp4",
			PathB = @"D:\b.mp4",
			Result = new AiUpscaleDetectionResult { Probability = 71, IsConclusive = true }
		};
		var second = new AiUpscaleCheckpointEntry {
			PathA = @"E:\c.mp4",
			PathB = @"E:\d.mp4",
			Result = new AiUpscaleDetectionResult { Probability = 92, IsConclusive = true }
		};
		var invalid = new AiUpscaleCheckpointEntry {
			PathA = string.Empty,
			PathB = @"E:\empty-path.mp4",
			Result = new AiUpscaleDetectionResult { Probability = 99, IsConclusive = true }
		};
		string firstJson = JsonSerializer.Serialize(
			first, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry);
		string secondJson = JsonSerializer.Serialize(
			second, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry);
		string invalidJson = JsonSerializer.Serialize(
			invalid, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry);
		await File.WriteAllTextAsync(path,
			firstJson + Environment.NewLine + invalidJson + Environment.NewLine + "{");

		var beforeAppend = await DetectAiUpscalesCommand.LoadCheckpointAsync(
			new FileInfo(path), CancellationToken.None);
		Assert.Single(beforeAppend);

		await using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
		await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
			await writer.WriteLineAsync(secondJson);

		var recovered = await DetectAiUpscalesCommand.LoadCheckpointAsync(
			new FileInfo(path), CancellationToken.None);
		Assert.Equal(2, recovered.Count);
		Assert.Equal(71, recovered[new PathPair(first.PathA, first.PathB)].Probability);
		Assert.Equal(92, recovered[new PathPair(second.PathA, second.PathB)].Probability);
	}

	[Fact]
	public async Task DriveConcurrencyGate_SerializesSameDriveAndAllowsDifferentDrive() {
		var gate = new DriveConcurrencyGate();
		IAsyncDisposable first = await gate.AcquireAsync(["E:\\one.mp4"], CancellationToken.None);
		Task<IAsyncDisposable> sameDrive = gate.AcquireAsync(["e:\\two.mp4"], CancellationToken.None).AsTask();
		Task<IAsyncDisposable> otherDrive = gate.AcquireAsync(["G:\\three.mp4"], CancellationToken.None).AsTask();

		IAsyncDisposable otherLease = await otherDrive.WaitAsync(TimeSpan.FromSeconds(1));
		Assert.False(sameDrive.IsCompleted);
		await otherLease.DisposeAsync();
		await first.DisposeAsync();
		IAsyncDisposable sameLease = await sameDrive.WaitAsync(TimeSpan.FromSeconds(1));
		await sameLease.DisposeAsync();
	}

	[Fact]
	public void StorageRoots_DeduplicatesDriveLettersCaseInsensitively() {
		Assert.Equal(["E:\\", "G:\\"], DetectAiUpscalesCommand.GetStorageRoots([
			"E:\\a.mp4", "e:\\folder\\b.mp4", "G:\\c.mp4"
		]));
	}

	[Fact]
	public void StorageInterleave_RoundRobinsSingleDrivesBeforeCrossDrivePairs() {
		AiUpscalePairCandidate Candidate(string first, string second) => new(
			new PathPair(first, second), new DuplicateItem { Path = first }, new DuplicateItem { Path = second });
		var candidates = new[] {
			Candidate("E:\\1.mp4", "E:\\2.mp4"),
			Candidate("E:\\3.mp4", "E:\\4.mp4"),
			Candidate("G:\\1.mp4", "G:\\2.mp4"),
			Candidate("G:\\3.mp4", "G:\\4.mp4"),
			Candidate("D:\\1.mp4", "G:\\5.mp4")
		};

		var ordered = DetectAiUpscalesCommand.InterleaveByStorage(candidates);

		Assert.Single(DetectAiUpscalesCommand.GetStorageRoots([
			ordered[0].First.Path, ordered[0].Second.Path]));
		Assert.Single(DetectAiUpscalesCommand.GetStorageRoots([
			ordered[1].First.Path, ordered[1].Second.Path]));
		Assert.NotEqual(Path.GetPathRoot(ordered[0].First.Path), Path.GetPathRoot(ordered[1].First.Path));
		Assert.Equal(2, DetectAiUpscalesCommand.GetStorageRoots([
			ordered[^1].First.Path, ordered[^1].Second.Path]).Length);
	}

	[Fact]
	public async Task ReadAsync_MissingScanJson_Throws() {
		string packagePath = Path.Combine(_tempDir, "invalid.zip");
		using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
			archive.CreateEntry("thumbs.pack");

		await Assert.ThrowsAsync<InvalidDataException>(() =>
			ScanResultsPackageReader.ReadAsync(new FileInfo(packagePath)));
	}

	static async Task CreatePackage(string path, GuiScanResultsEnvelope envelope, bool includeThumbnails) {
		await CreatePackage(path, envelope, includeThumbnails ? new byte[] { 1, 2, 3, 4 } : null, null);
	}

	static async Task CreatePackage(string path, GuiScanResultsEnvelope envelope, byte[]? thumbnailPack,
		Dictionary<string, ThumbnailPackIndexEntry>? thumbnailIndex) {
		using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
		var json = archive.CreateEntry("scan.json");
		await using (var stream = json.Open())
			await JsonSerializer.SerializeAsync(stream, envelope, GuiPackageJsonContext.Default.GuiScanResultsEnvelope);
		if (thumbnailPack == null) return;
		var pack = archive.CreateEntry("thumbs.pack");
		await using (var stream = pack.Open())
			await stream.WriteAsync(thumbnailPack);
		var index = archive.CreateEntry("thumbs.idx");
		if (thumbnailIndex != null) {
			await using var stream = index.Open();
			await JsonSerializer.SerializeAsync(
				stream, thumbnailIndex, CliJsonContext.Default.DictionaryStringThumbnailPackIndexEntry);
		}
	}

	public void Dispose() {
		try { Directory.Delete(_tempDir, true); } catch { }
	}
}
