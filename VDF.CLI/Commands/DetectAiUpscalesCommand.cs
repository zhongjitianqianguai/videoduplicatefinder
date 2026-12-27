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

using System.Collections.Concurrent;
using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	internal static class DetectAiUpscalesCommand {
		internal static Command Build() {
			var command = new Command("detect-ai-upscales",
				"Batch-confirm AI-upscaled variants in a GUI results package using nine matched frames per pair.");
			var inputOption = new Option<FileInfo>("--input", "-i") {
				Description = "Source GUI scan-results package.",
				Required = true
			};
			var outputOption = new Option<FileInfo>("--output", "-o") {
				Description = "New GUI package containing the AI-upscale classifications.",
				Required = true
			};
			var workersOption = new Option<int>("--workers") {
				Description = "Maximum concurrent analyses across different drive letters. Each drive is read serially.",
				DefaultValueFactory = _ => 1
			};
			var dryRunOption = new Option<bool>("--dry-run") {
				Description = "Count candidates without decoding video or writing the output package."
			};
			var checkpointOption = new Option<FileInfo?>("--checkpoint") {
				Description = "JSONL audit checkpoint. Existing records are resumed automatically."
			};
			var reportOption = new Option<FileInfo?>("--report") {
				Description = "CSV report containing content similarity, AI probability, and alignment evidence."
			};
			command.Options.Add(inputOption);
			command.Options.Add(outputOption);
			command.Options.Add(workersOption);
			command.Options.Add(dryRunOption);
			command.Options.Add(checkpointOption);
			command.Options.Add(reportOption);

			command.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOption)!;
				var output = parseResult.GetValue(outputOption)!;
				int workers = parseResult.GetValue(workersOption);
				bool dryRun = parseResult.GetValue(dryRunOption);
				var checkpoint = parseResult.GetValue(checkpointOption) ??
					new FileInfo(ArtifactPath(output, ".ai-review.jsonl"));
				var report = parseResult.GetValue(reportOption) ??
					new FileInfo(ArtifactPath(output, ".ai-review.csv"));
				if (!input.Exists) {
					Console.Error.WriteLine($"Input results package not found: {input.FullName}");
					return 1;
				}
				if (!dryRun && output.Exists) {
					Console.Error.WriteLine($"Output package already exists: {output.FullName}");
					return 1;
				}
				if (workers is < 1 or > 4) {
					Console.Error.WriteLine("--workers must be between 1 and 4.");
					return 1;
				}

				PackageRows package;
				try {
					if (!dryRun) {
						PackageRows.CheckDestination(input, checkpoint.FullName);
						PackageRows.CheckDestination(input, report.FullName);
					}
					package = new PackageRows(input, ct);
				}
				catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading package: {ex.Message}");
					return 1;
				}
				using var source = package;
				var imagePaths = new HashSet<string>(PathComparer.ForCurrentPlatform);
				var reportOrder = new List<DuplicateItem>();
				List<DuplicateItem> videos;
				try {
					videos = package.ReadVideos(imagePaths, reportOrder).Videos.Select(row => row.ItemInfo!).ToList();
				}
				catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading package: {ex.Message}");
					return 1;
				}
				var explicitItems = videos
					.Where(item => AiUpscaleDetector.TryGetStandaloneHintResult(item, out _))
					.Select(item => item.Path)
					.Distinct(PathComparer.ForCurrentPlatform)
					.ToList();
				var candidatePairs = CollectCandidatePairs(videos);
				Console.Error.WriteLine($"Explicit AI/enhancement labels: {explicitItems.Count:N0} file(s).");
				Console.Error.WriteLine($"Nine-frame candidates: {candidatePairs.Count:N0} unique pair(s), including explicitly named same-resolution variants.");
				if (dryRun) return 0;

				Directory.CreateDirectory(checkpoint.DirectoryName ?? Directory.GetCurrentDirectory());
				var results = new ConcurrentDictionary<PathPair, AiUpscaleDetectionResult>(
					await LoadCheckpointAsync(checkpoint, ct));
				var pendingPairs = InterleaveByStorage(
					candidatePairs.Where(candidate => !results.ContainsKey(candidate.Pair)));
				int storageRootCount = GetStorageRoots(pendingPairs.SelectMany(candidate => new[] {
					candidate.First.Path, candidate.Second.Path
				})).Length;
				int schedulerDepth = Math.Max(workers, Math.Min(16, storageRootCount * 2));
				int completed = candidatePairs.Count - pendingPairs.Count;
				if (completed > 0)
					Console.Error.WriteLine($"Resumed {completed:N0} completed pair(s) from {checkpoint.FullName}.");
				Console.Error.WriteLine($"Drive-aware schedule: {storageRootCount} drive(s), one active read per drive, {schedulerDepth} asynchronous queue slot(s).");
				var analysisCache = new AiUpscaleAnalysisCache();
				var driveGate = new DriveConcurrencyGate();
				await using var checkpointStream = new FileStream(checkpoint.FullName, FileMode.Append, FileAccess.Write,
					FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
				await using var checkpointWriter = new StreamWriter(checkpointStream, new UTF8Encoding(false)) { AutoFlush = true };
				using var checkpointGate = new SemaphoreSlim(1, 1);
				await Parallel.ForEachAsync(pendingPairs, new ParallelOptions {
					CancellationToken = ct,
					MaxDegreeOfParallelism = schedulerDepth
				}, async (candidate, token) => {
					AiUpscaleDetectionResult result;
					try {
						await using var lease = await driveGate.AcquireAsync(
							[candidate.First.Path, candidate.Second.Path], token);
						result = await AiUpscaleDetector.AnalyzeAsync(candidate.First, candidate.Second, analysisCache, token);
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						result = new AiUpscaleDetectionResult {
							LowerResolutionPath = candidate.First.Path,
							HigherResolutionPath = candidate.Second.Path,
							FailureReason = ex.Message
						};
					}
					results[candidate.Pair] = result;
					await checkpointGate.WaitAsync(token);
					try {
						string json = JsonSerializer.Serialize(new AiUpscaleCheckpointEntry {
							PathA = candidate.First.Path,
							PathB = candidate.Second.Path,
							Result = result
						}, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry);
						await checkpointWriter.WriteLineAsync(json.AsMemory(), token);
					}
					finally {
						checkpointGate.Release();
					}
					int done = Interlocked.Increment(ref completed);
					if (done == candidatePairs.Count || done % 100 == 0)
						Console.Error.WriteLine($"Analysed {done:N0}/{candidatePairs.Count:N0} pair(s)...");
				});

				var summary = PrepareResults(videos, results.Values, imagePaths, out var apply);
				IEnumerable<GuiScanResultItem> UpdatedRows() {
					foreach (var row in package.ReadRows()) {
						if (row.ItemInfo != null) apply(row.ItemInfo);
						yield return row;
					}
				}
				await ScanResultsPackageReader.WriteUpdatedItemsAsync(
					input, output, package.Version, UpdatedRows(), ct, expectedGeneration: package.Generation);
				await WriteReportAsync(report, results.Values, reportOrder, ct);
				Console.Error.WriteLine($"AI-reviewed package written: {output.FullName}");
				Console.Error.WriteLine($"Detailed similarity report written: {report.FullName}");
				Console.Error.WriteLine($"Resumable audit log: {checkpoint.FullName}");
				Console.Error.WriteLine($"High-confidence suspected AI/upscales: {summary.Suspected:N0} distinct file(s).");
				Console.Error.WriteLine($"Original candidates: {summary.Originals:N0} distinct file(s).");
				Console.Error.WriteLine($"Conclusive pair analyses: {summary.Conclusive:N0}/{candidatePairs.Count:N0}.");
				return 0;
			});
			return command;
		}

		static string ArtifactPath(FileInfo output, string suffix) => Path.Combine(
			output.DirectoryName ?? Directory.GetCurrentDirectory(),
			Path.GetFileNameWithoutExtension(output.Name) + suffix);

		internal static async Task<Dictionary<PathPair, AiUpscaleDetectionResult>> LoadCheckpointAsync(
			FileInfo checkpoint, CancellationToken ct) {
			var records = await JsonlCheckpointStore.LoadLastWinsAsync(
				checkpoint.FullName, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry,
				entry => new PathPair(entry.PathA, entry.PathB), comparer: null,
				compact: true, ct);
			return records
				.Where(pair => pair.Key.First.Length > 0 && pair.Key.Second.Length > 0)
				.ToDictionary(pair => pair.Key, pair => pair.Value.Result);
		}

		internal static Dictionary<PathPair, AiUpscaleDetectionResult> ParseCheckpoint(ReadOnlySpan<byte> bytes) {
			var result = new Dictionary<PathPair, AiUpscaleDetectionResult>();
			var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowMultipleValues = true });
			while (reader.Read()) {
				if (reader.TokenType != JsonTokenType.StartObject) continue;
				try {
					AiUpscaleCheckpointEntry? entry = JsonSerializer.Deserialize(
						ref reader, CheckpointJsonContext.Default.AiUpscaleCheckpointEntry);
					if (entry == null || entry.PathA.Length == 0 || entry.PathB.Length == 0) continue;
					result[new PathPair(entry.PathA, entry.PathB)] = entry.Result;
				}
				catch (JsonException) {
					// A power loss can leave only the final object incomplete. All prior
					// records remain valid and the damaged pair is analysed again.
					break;
				}
			}
			return result;
		}

		static async Task WriteReportAsync(
			FileInfo report, IEnumerable<AiUpscaleDetectionResult> results,
			IEnumerable<DuplicateItem> items, CancellationToken ct) {
			Directory.CreateDirectory(report.DirectoryName ?? Directory.GetCurrentDirectory());
			await using var stream = new FileStream(report.FullName, FileMode.Create, FileAccess.Write,
				FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
			await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
			await writer.WriteLineAsync("判定,AI放大概率_pct,内容相似度_pct,结构相似度_pct,对齐方式,对齐相似度_pct,时间偏移_秒,对应帧数,疑似AI文件,原片候选,证据,未判定原因");
			var pairResults = results.ToList();
			var comparedDerivedPaths = pairResults.Select(result => result.HigherResolutionPath)
				.Where(path => path.Length > 0).ToHashSet(PathComparer.ForCurrentPlatform);
			var standaloneResults = items
				.Where(item => !comparedDerivedPaths.Contains(item.Path) &&
					AiUpscaleDetector.TryGetStandaloneHintResult(item, out _))
				.GroupBy(item => item.Path, PathComparer.ForCurrentPlatform)
				.Select(group => group.First())
				.Select(item => {
					AiUpscaleDetector.TryGetStandaloneHintResult(item, out var result);
					return result;
				});
			foreach (AiUpscaleDetectionResult result in pairResults.Concat(standaloneResults)
				.OrderByDescending(result => result.IsConclusive)
				.ThenByDescending(result => result.Probability)
				.ThenByDescending(result => result.ContentSimilarity)) {
				ct.ThrowIfCancellationRequested();
				string decision = !result.IsConclusive ? "无法判定" : result.Probability >= 80
					? "高置信度AI放大" : result.Probability >= 60 ? "边界复核" : "低风险";
				string[] fields = [
					decision,
					result.Probability.ToString(CultureInfo.InvariantCulture),
					Metric(result.ContentSimilarity, result.SampleCount),
					Metric(result.CrossScaleSimilarity, result.SampleCount),
					result.AlignmentMethod switch { "visual" => "画面锚点", "audio" => "音频指纹", _ => string.Empty },
					Metric(result.AlignmentSimilarity, result.AlignmentSimilarity > 0 ? 1 : 0),
					result.AlignmentSimilarity > 0 ? result.TimeOffsetSeconds.ToString("F2", CultureInfo.InvariantCulture) : string.Empty,
					result.SampleCount > 0 ? result.SampleCount.ToString(CultureInfo.InvariantCulture) : string.Empty,
					result.HigherResolutionPath,
					result.LowerResolutionPath,
					result.Evidence.ToString(),
					result.FailureReason
				];
				await writer.WriteLineAsync(string.Join(',', fields.Select(EscapeCsv)));
			}

			static string EscapeCsv(string value) => value.IndexOfAny([',', '"', '\r', '\n']) >= 0
				? $"\"{value.Replace("\"", "\"\"")}\"" : value;

			static string Metric(double value, int available) => available > 0
				? (value * 100).ToString("F2", CultureInfo.InvariantCulture) : string.Empty;
		}

		internal static List<AiUpscalePairCandidate> CollectCandidatePairs(IEnumerable<DuplicateItem> items) {
			var result = new Dictionary<PathPair, AiUpscalePairCandidate>();
			var pathExists = new Dictionary<string, bool>(PathComparer.ForCurrentPlatform);
			foreach (var group in items.GroupBy(item => item.GroupId)) {
				var members = group.Where(item => !item.IsImage).ToList();
				for (int left = 0; left < members.Count - 1; left++)
					for (int right = left + 1; right < members.Count; right++) {
						var first = members[left];
						var second = members[right];
						if (!AiUpscaleDetector.CanAnalyzePair(first, second)) continue;
						if (!Exists(first.Path) || !Exists(second.Path)) continue;
						var pair = new PathPair(first.Path, second.Path);
						result.TryAdd(pair, new AiUpscalePairCandidate(pair, first, second));
					}
			}
			return result.Values.ToList();

			bool Exists(string path) {
				if (pathExists.TryGetValue(path, out bool exists)) return exists;
				exists = File.Exists(path);
				pathExists[path] = exists;
				return exists;
			}
		}

		internal static string[] GetStorageRoots(IEnumerable<string> paths) => paths
			.Select(path => Path.GetPathRoot(path) ?? path)
			.Where(root => root.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Order(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		/// <summary>
		/// Keeps independent mechanical drives busy without allowing concurrent reads
		/// on one drive. Single-drive work is interleaved by drive letter first; pairs
		/// spanning several drives follow after it so they do not unnecessarily reserve
		/// two otherwise independent disks early in the audit.
		/// </summary>
		internal static List<AiUpscalePairCandidate> InterleaveByStorage(
			IEnumerable<AiUpscalePairCandidate> candidates) {
			var buckets = candidates
				.GroupBy(candidate => string.Join('|', GetStorageRoots([
					candidate.First.Path, candidate.Second.Path
				])), StringComparer.OrdinalIgnoreCase)
				.Select(group => new StorageBucket(
					group.Key.Split('|', StringSplitOptions.RemoveEmptyEntries).Length,
					group.Key,
					new Queue<AiUpscalePairCandidate>(group)))
				.OrderBy(bucket => bucket.RootCount)
				.ThenBy(bucket => bucket.Key, StringComparer.OrdinalIgnoreCase)
				.ToList();
			var result = new List<AiUpscalePairCandidate>(buckets.Sum(bucket => bucket.Items.Count));
			foreach (var rootCountBuckets in buckets.GroupBy(bucket => bucket.RootCount)) {
				var active = rootCountBuckets.ToList();
				while (active.Count > 0) {
					for (int index = active.Count - 1; index >= 0; index--) {
						result.Add(active[index].Items.Dequeue());
						if (active[index].Items.Count == 0) active.RemoveAt(index);
					}
				}
			}
			return result;
		}

		internal static AiUpscaleBatchSummary ApplyResults(
			IEnumerable<GuiScanResultItem> wrappedItems,
			IEnumerable<AiUpscaleDetectionResult> pairResults) {
			var items = wrappedItems.Where(item => item.ItemInfo != null).Select(item => item.ItemInfo!).ToList();
			var summary = PrepareResults(items, pairResults, null, out var apply);
			foreach (var item in items) apply(item);
			return summary;
		}

		static AiUpscaleBatchSummary PrepareResults(List<DuplicateItem> items, IEnumerable<AiUpscaleDetectionResult> pairResults,
			HashSet<string>? imagePaths, out Action<DuplicateItem> apply) {
			static void ResetAndCheckHint(DuplicateItem item) {
				item.AiUpscaleProbability = 0;
				item.AiUpscaleSourcePath = string.Empty;
				item.AiUpscaleReason = string.Empty;
				item.AiUpscaleDetectionCompleted = false;
				item.AiUpscalePreferredOriginal = false;
				if (!AiUpscaleDetector.TryGetStandaloneHintResult(item, out var explicitResult)) return;
				item.AiUpscaleProbability = explicitResult.Probability;
				item.AiUpscaleDetectionCompleted = true;
				item.AiUpscaleReason = "文件名明确标注为 AI/超分辨率或增强、修复版本。";
			}

			var conclusive = pairResults.Where(result => result.IsConclusive).ToList();
			var bestByHigherPath = conclusive
				.GroupBy(result => result.HigherResolutionPath, PathComparer.ForCurrentPlatform)
				.ToDictionary(group => group.Key, group => group.MaxBy(result => result.Probability)!, PathComparer.ForCurrentPlatform);
			void Score(DuplicateItem item) {
				ResetAndCheckHint(item);
				if (bestByHigherPath.TryGetValue(item.Path, out var result)) {
					item.AiUpscaleProbability = Math.Max(item.AiUpscaleProbability, result.Probability);
					item.AiUpscaleSourcePath = result.LowerResolutionPath;
					item.AiUpscaleDetectionCompleted = true;
					item.AiUpscaleReason = $"已核对 {result.SampleCount} 组对应帧；内容相似度 {result.ContentSimilarity:P1}，" +
						$"结构相似度 {result.CrossScaleSimilarity:P1}，新增细节 {result.NovelDetailRatio:P1}，" +
						$"锐度增量 {result.SharpnessGain:F2}x。";
					if (result.AlignmentSimilarity > 0)
						item.AiUpscaleReason += $" {(result.AlignmentMethod == "visual" ? "画面锚点" : "音频指纹")}对齐 " +
							$"{result.AlignmentSimilarity:P1}，时间偏移 {result.TimeOffsetSeconds:+0.0;-0.0;0.0} 秒。";
				}
			}

			foreach (var item in items) Score(item);
			var suspectedPaths = items.Where(item => item.IsLikelyAiUpscale)
				.Select(item => item.Path).ToHashSet(PathComparer.ForCurrentPlatform);
			if (imagePaths != null)
				foreach (var (path, result) in bestByHigherPath)
					if (result.Probability >= 80 && imagePaths.Contains(path)) suspectedPaths.Add(path);
			var originalPaths = conclusive.Where(result => result.Probability >= 80 && !suspectedPaths.Contains(result.LowerResolutionPath))
				.Select(result => result.LowerResolutionPath).ToHashSet(PathComparer.ForCurrentPlatform);
			apply = item => {
				Score(item);
				if (!originalPaths.Contains(item.Path)) return;
				item.AiUpscalePreferredOriginal = true;
				if (item.AiUpscaleReason.Length == 0)
					item.AiUpscaleReason = "更高分辨率或明确标注的版本已由多组对应帧确认为 AI/算法处理衍生版。";
			};

			return new AiUpscaleBatchSummary(suspectedPaths.Count, originalPaths.Count, conclusive.Count);
		}
	}

	internal sealed record AiUpscalePairCandidate(PathPair Pair, DuplicateItem First, DuplicateItem Second);
	internal sealed record AiUpscaleBatchSummary(int Suspected, int Originals, int Conclusive);
	internal sealed record StorageBucket(int RootCount, string Key, Queue<AiUpscalePairCandidate> Items);

	internal sealed class DriveConcurrencyGate {
		readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.OrdinalIgnoreCase);

		public async ValueTask<IAsyncDisposable> AcquireAsync(
			IEnumerable<string> paths, CancellationToken cancellationToken) {
			string[] roots = DetectAiUpscalesCommand.GetStorageRoots(paths);
			var acquired = new List<SemaphoreSlim>(roots.Length);
			try {
				foreach (string root in roots) {
					SemaphoreSlim gate = gates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
					await gate.WaitAsync(cancellationToken);
					acquired.Add(gate);
				}
				return new DriveLease(acquired);
			}
			catch {
				for (int index = acquired.Count - 1; index >= 0; index--)
					acquired[index].Release();
				throw;
			}
		}

		sealed class DriveLease(List<SemaphoreSlim> gates) : IAsyncDisposable {
			public ValueTask DisposeAsync() {
				for (int index = gates.Count - 1; index >= 0; index--)
					gates[index].Release();
				return ValueTask.CompletedTask;
			}
		}
	}
}
