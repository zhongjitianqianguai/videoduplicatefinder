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

using System.CommandLine;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	/// <summary>
	/// Builds a complete pair inventory for the durable, second-pass review pipeline.
	/// The command deliberately does not infer that an AI-upscale negative is a
	/// duplicate negative: every unique video pair in every result group is included.
	/// </summary>
	internal static class DeepReviewCommand {
		internal static Command Build(IDeepReviewRunner? runner = null) {
			runner ??= new PersistentDeepReviewRunner();
			var command = new Command("deep-review",
				"Deep-review every unique video pair in a GUI results package using a resumable output directory.");
			var inputOption = new Option<FileInfo>("--input", "-i") {
				Description = "Source GUI scan-results ZIP package.",
				Required = true
			};
			var outputDirectoryOption = new Option<DirectoryInfo>("--output-dir") {
				Description = "Persistent directory for checkpoints, pair decisions, reports, and the reviewed package.",
				Required = true
			};
			var workersOption = new Option<int>("--workers") {
				Description = "Maximum concurrent analyses across independent storage roots. Each root must be read serially.",
				DefaultValueFactory = _ => 1
			};
			var dryRunOption = new Option<bool>("--dry-run") {
				Description = "Inventory the ZIP metadata only. Media paths are not probed and the output directory is not created."
			};
			var decisionStoreOption = new Option<FileInfo?>("--decision-store") {
				Description = "Optional append-only long-term pair decision store shared by deep-review jobs."
			};
			var featureCacheDirectoryOption = new Option<DirectoryInfo?>("--feature-cache-dir") {
				Description = "Optional shared directory for the durable 21-frame feature cache and contact-sheet JPGs."
			};
			command.Options.Add(inputOption);
			command.Options.Add(outputDirectoryOption);
			command.Options.Add(workersOption);
			command.Options.Add(dryRunOption);
			command.Options.Add(decisionStoreOption);
			command.Options.Add(featureCacheDirectoryOption);

			command.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOption)!;
				var outputDirectory = parseResult.GetValue(outputDirectoryOption)!;
				int workers = parseResult.GetValue(workersOption);
				bool dryRun = parseResult.GetValue(dryRunOption);
				FileInfo? decisionStore = parseResult.GetValue(decisionStoreOption);
				DirectoryInfo? featureCacheDirectory = parseResult.GetValue(featureCacheDirectoryOption);
				if (!input.Exists) {
					Console.Error.WriteLine($"Input results package not found: {input.FullName}");
					return 1;
				}
				if (workers is < 1 or > 4) {
					Console.Error.WriteLine("--workers must be between 1 and 4.");
					return 1;
				}

				DeepReviewInventory inventory;
				long generation;
				try {
					using var package = new PackageRows(input, ct);
					var (totalGroups, videos) = package.ReadVideos();
					generation = package.Generation;
					inventory = BuildInventory(videos.Select(row => row.ItemInfo!), totalGroups);
				}
				catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading package: {ex.Message}");
					return 1;
				}

				WriteInventory(inventory, dryRun);
				if (dryRun) {
					Console.Error.WriteLine("Dry run complete: only ZIP metadata was read; media paths were not checked and no directory was created.");
					return 0;
				}

				var plan = new DeepReviewPlan(input, outputDirectory, workers,
					InterleaveByStorage(inventory.Candidates), decisionStore, featureCacheDirectory, generation);
				return await runner.RunAsync(plan, ct);
			});
			return command;
		}

		internal static DeepReviewInventory BuildInventory(IEnumerable<DuplicateItem> sourceItems, int? totalGroups = null) {
			var items = sourceItems.ToList();
			var candidates = CollectCandidatePairs(items);
			var uniquePaths = candidates
				.SelectMany(candidate => new[] { candidate.First.Path, candidate.Second.Path })
				.Distinct(PathComparer.ForCurrentPlatform)
				.ToList();
			var roots = GetStorageRoots(uniquePaths);
			int videoGroupCount = items
				.Where(item => !item.IsImage)
				.GroupBy(item => item.GroupId)
				.Count(group => group.Select(item => item.Path)
					.Distinct(PathComparer.ForCurrentPlatform).Skip(1).Any());
			return new DeepReviewInventory(
				totalGroups ?? items.Select(item => item.GroupId).Distinct().Count(),
				videoGroupCount,
				uniquePaths.Count,
				roots,
				candidates);
		}

		/// <summary>
		/// Enumerates the complete graph of videos inside each group. Path pairs are
		/// unordered and globally deduplicated because compatible subgroup rebuilding
		/// can make the same physical pair appear in more than one result group.
		/// </summary>
		internal static List<DeepReviewPairCandidate> CollectCandidatePairs(
			IEnumerable<DuplicateItem> sourceItems) {
			var candidates = new Dictionary<PathPair, DeepReviewPairCandidate>();
			foreach (var group in sourceItems.GroupBy(item => item.GroupId)) {
				var members = group
					.Where(item => !item.IsImage)
					.GroupBy(item => item.Path, PathComparer.ForCurrentPlatform)
					.Select(pathGroup => pathGroup.First())
					.ToList();
				for (int left = 0; left < members.Count - 1; left++) {
					for (int right = left + 1; right < members.Count; right++) {
						var pair = new PathPair(members[left].Path, members[right].Path);
						candidates.TryAdd(pair, new DeepReviewPairCandidate(
							group.Key, pair, members[left], members[right]));
					}
				}
			}
			return candidates.Values.ToList();
		}

		internal static string[] GetStorageRoots(IEnumerable<string> paths) => paths
			.Select(path => Path.GetPathRoot(path) ?? path)
			.Where(root => root.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Order(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		/// <summary>
		/// Round-robins independent single-root work before pairs spanning multiple
		/// roots. A future runner can use the existing <see cref="DriveConcurrencyGate"/>
		/// to enforce one active read per root while retaining cross-drive concurrency.
		/// </summary>
		internal static List<DeepReviewPairCandidate> InterleaveByStorage(
			IEnumerable<DeepReviewPairCandidate> candidates) {
			var buckets = candidates
				.GroupBy(candidate => string.Join('|', GetStorageRoots([
					candidate.First.Path, candidate.Second.Path
				])), StringComparer.OrdinalIgnoreCase)
				.Select(group => new DeepReviewStorageBucket(
					group.Key.Split('|', StringSplitOptions.RemoveEmptyEntries).Length,
					group.Key,
					new Queue<DeepReviewPairCandidate>(group)))
				.OrderBy(bucket => bucket.RootCount)
				.ThenBy(bucket => bucket.Key, StringComparer.OrdinalIgnoreCase)
				.ToList();
			var result = new List<DeepReviewPairCandidate>(buckets.Sum(bucket => bucket.Items.Count));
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

		static void WriteInventory(DeepReviewInventory inventory, bool dryRun) {
			Console.Error.WriteLine(dryRun ? "Deep-review dry-run inventory:" : "Deep-review inventory:");
			Console.Error.WriteLine($"Duplicate groups: {inventory.GroupCount:N0}.");
			Console.Error.WriteLine($"Video groups with pair edges: {inventory.VideoGroupCount:N0}.");
			Console.Error.WriteLine($"Unique video pair edges: {inventory.Candidates.Count:N0}.");
			Console.Error.WriteLine($"Unique video files in those edges: {inventory.UniqueVideoFileCount:N0}.");
			Console.Error.WriteLine(inventory.StorageRoots.Length == 0
				? "Storage roots: none."
				: $"Storage roots ({inventory.StorageRoots.Length:N0}): {string.Join(", ", inventory.StorageRoots)}");
		}
	}

	/// <summary>
	/// Integration boundary for the expensive decoder and verdict writer. The command
	/// owns trustworthy inventory construction; an injected runner owns checkpoints,
	/// media reads, pair verdicts, and creation of the reviewed result package.
	/// </summary>
	internal interface IDeepReviewRunner {
		Task<int> RunAsync(DeepReviewPlan plan, CancellationToken cancellationToken);
	}

	internal sealed record DeepReviewPlan(
		FileInfo Input,
		DirectoryInfo OutputDirectory,
		int Workers,
		IReadOnlyList<DeepReviewPairCandidate> Candidates,
		FileInfo? DecisionStore = null,
		DirectoryInfo? FeatureCacheDirectory = null,
		long? InputGeneration = null);

	internal sealed record DeepReviewInventory(
		int GroupCount,
		int VideoGroupCount,
		int UniqueVideoFileCount,
		string[] StorageRoots,
		IReadOnlyList<DeepReviewPairCandidate> Candidates);

	internal sealed record DeepReviewPairCandidate(
		Guid GroupId,
		PathPair Pair,
		DuplicateItem First,
		DuplicateItem Second);

	internal sealed record DeepReviewStorageBucket(
		int RootCount,
		string Key,
		Queue<DeepReviewPairCandidate> Items);
}
