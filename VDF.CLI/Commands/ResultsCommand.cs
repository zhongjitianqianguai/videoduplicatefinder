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

using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core;

namespace VDF.CLI.Commands {
	internal static class ResultsCommand {
		internal static Command Build() {
			var cmd = new Command("results", "Read a GUI scan-results ZIP package without rescanning media.");
			var inputOpt = new Option<FileInfo>("--input", "-i") {
				Description = "Path to a GUI-exported scan-results ZIP package.",
				Required = true
			};
			var formatOpt = new Option<string>("--format", "-f") {
				Description = "Output format: summary (default), text, json, or csv.",
				DefaultValueFactory = _ => "summary"
			};
			var outputOpt = new Option<FileInfo?>("--output", "-o") {
				Description = "Write output to a file instead of stdout."
			};
			var checkPathsOpt = new Option<bool>("--check-paths") {
				Description = "Check whether every distinct result path is accessible on this computer."
			};
			var listGroupsOpt = new Option<bool>("--list-groups") {
				Description = "List group IDs and compact statistics, lowest minimum similarity first."
			};
			var limitOpt = new Option<int>("--limit") {
				Description = "Maximum number of groups returned by --list-groups.",
				DefaultValueFactory = _ => 20
			};
			var groupOpt = new Option<Guid?>("--group") {
				Description = "Return one duplicate group by its ID."
			};
			var extractThumbnailsOpt = new Option<DirectoryInfo?>("--extract-thumbnails") {
				Description = "Extract the selected group's thumbnails and a manifest into an empty directory. Requires --group."
			};

			cmd.Options.Add(inputOpt);
			cmd.Options.Add(formatOpt);
			cmd.Options.Add(outputOpt);
			cmd.Options.Add(checkPathsOpt);
			cmd.Options.Add(listGroupsOpt);
			cmd.Options.Add(limitOpt);
			cmd.Options.Add(groupOpt);
			cmd.Options.Add(extractThumbnailsOpt);

			cmd.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOpt)!;
				if (!input.Exists) {
					Console.Error.WriteLine($"Error: input package not found: {input.FullName}");
					return 1;
				}

				string formatName = parseResult.GetValue(formatOpt) ?? "summary";
				if (!TryParseFormat(formatName, out var format)) {
					Console.Error.WriteLine($"Error: unsupported format '{formatName}'. Use summary, text, json, or csv.");
					return 1;
				}
				bool listGroups = parseResult.GetValue(listGroupsOpt);
				int limit = parseResult.GetValue(limitOpt);
				Guid? groupId = parseResult.GetValue(groupOpt);
				var thumbnailDirectory = parseResult.GetValue(extractThumbnailsOpt);
				if (listGroups && groupId != null) {
					Console.Error.WriteLine("Error: --list-groups and --group cannot be used together.");
					return 1;
				}
				if (listGroups && limit <= 0) {
					Console.Error.WriteLine("Error: --limit must be greater than zero.");
					return 1;
				}
				if (thumbnailDirectory != null && groupId == null) {
					Console.Error.WriteLine("Error: --extract-thumbnails requires --group.");
					return 1;
				}

				string output;
				bool checkPaths = parseResult.GetValue(checkPathsOpt);
				try {
					if (listGroups || groupId != null) {
						var result = ScanResultsPackageReader.ReadGroups(input, groupId, limit, checkPaths, ct);
						if (groupId != null && result.Rows.Count == 0) {
							Console.Error.WriteLine($"Error: group not found: {groupId}");
							return 1;
						}
						var pathCheck = await CheckRequestedPaths(result.ItemCount, result.Paths);
						if (thumbnailDirectory != null) {
							try {
								var extraction = await ScanResultsPackageReader.ExtractGroupThumbnailsAsync(
									input, result.Rows, groupId!.Value, thumbnailDirectory, ct);
								Console.Error.WriteLine($"Extracted {extraction.ExtractedCount:N0}/{extraction.ItemCount:N0} thumbnail(s) to: {extraction.DirectoryPath}");
								Console.Error.WriteLine($"Manifest: {extraction.ManifestPath}");
							}
							catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException) {
								Console.Error.WriteLine($"Error extracting thumbnails: {ex.Message}");
								return 1;
							}
						}
						if (groupId == null)
							output = FormatGroupList(result.Groups, format, result.TotalGroups);
						else {
							var items = result.Rows.Select(row => row.ItemInfo!).ToList();
							output = format == PackageOutputFormat.Summary
								? FormatSelectedGroup(groupId.Value, items, pathCheck)
								: ResultFormatter.Format(items, (OutputFormat)((int)format - 1));
						}
					}
					else {
						var package = await ScanResultsPackageReader.ReadAsync(input, ct);
						var pathCheck = await CheckRequestedPaths(package.Items.Count, package.Items.Select(item => item.Path));
						output = format == PackageOutputFormat.Summary
							? FormatSummary(package, pathCheck)
							: ResultFormatter.Format(package.Items, (OutputFormat)((int)format - 1));
					}
				}
				catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading scan-results package: {ex.Message}");
					return 1;
				}

				async Task<PathCheckSummary?> CheckRequestedPaths(int count, IEnumerable<string>? paths) {
					if (!checkPaths || paths == null) return null;
					Console.Error.WriteLine($"Checking {count:N0} result path(s)...");
					return await CheckPathsAsync(paths, ct);
				}
				var outputFile = parseResult.GetValue(outputOpt);
				if (outputFile != null) {
					await File.WriteAllTextAsync(outputFile.FullName, output, ct);
					Console.Error.WriteLine($"Results written to: {outputFile.FullName}");
				}
				else {
					Console.Write(output);
				}
				return 0;
			});

			return cmd;
		}

		internal static IEnumerable<ScanResultGroupSummary> SummarizeGroups(ScanResultsPackage package) {
			var thumbnailKeys = package.ResultItems
				.Where(item => !string.IsNullOrWhiteSpace(item.ThumbnailKey) && item.ItemInfo != null)
				.GroupBy(item => item.ItemInfo!.GroupId)
				.ToDictionary(group => group.Key, group => group.Count());
			return package.Items
				.GroupBy(item => item.GroupId)
				.Select(group => new ScanResultGroupSummary {
					GroupId = group.Key,
					ItemCount = group.Count(),
					VideoCount = group.Count(item => !item.IsImage),
					ImageCount = group.Count(item => item.IsImage),
					ThumbnailCount = thumbnailKeys.GetValueOrDefault(group.Key),
					MinimumSimilarity = group.Min(item => item.Similarity),
					AverageSimilarity = group.Average(item => item.Similarity),
					MaximumSimilarity = group.Max(item => item.Similarity)
				})
				.OrderBy(group => group.MinimumSimilarity)
				.ThenBy(group => group.GroupId);
		}

		internal static string FormatGroupList(
			IReadOnlyList<ScanResultGroupSummary> groups, PackageOutputFormat format, int totalGroups) {
			if (format == PackageOutputFormat.Json)
				return JsonSerializer.Serialize(groups, CliJsonContext.Default.ListScanResultGroupSummary);

			var sb = new StringBuilder();
			if (format == PackageOutputFormat.Csv) {
				sb.AppendLine("GroupId,Items,Videos,Images,Thumbnails,MinSimilarity,AverageSimilarity,MaxSimilarity");
				foreach (var group in groups) {
					sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
						$"{group.GroupId},{group.ItemCount},{group.VideoCount},{group.ImageCount},{group.ThumbnailCount},{group.MinimumSimilarity:F1},{group.AverageSimilarity:F1},{group.MaximumSimilarity:F1}"));
				}
				return sb.ToString();
			}

			sb.AppendLine($"Showing {groups.Count:N0} of {totalGroups:N0} group(s), lowest minimum similarity first.");
			sb.AppendLine("Group ID                               Items  Video  Image  Thumbs  Similarity min/avg/max");
			foreach (var group in groups) {
				sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
					$"{group.GroupId}  {group.ItemCount,5}  {group.VideoCount,5}  {group.ImageCount,5}  {group.ThumbnailCount,6}  {group.MinimumSimilarity,5:F1}/{group.AverageSimilarity,5:F1}/{group.MaximumSimilarity,5:F1}%"));
			}
			return sb.ToString();
		}

		internal static string FormatSelectedGroup(Guid groupId, List<VDF.Core.ViewModels.DuplicateItem> items, PathCheckSummary? pathCheck) {
			var sb = new StringBuilder();
			sb.AppendLine($"Selected group: {groupId}");
			sb.Append(ResultFormatter.Format(items, OutputFormat.Text));
			if (pathCheck != null)
				sb.AppendLine($"Accessible paths: {pathCheck.Accessible:N0}/{pathCheck.Total:N0}");
			return sb.ToString();
		}

		internal static string FormatSummary(ScanResultsPackage package, PathCheckSummary? pathCheck = null) {
			var items = package.Items;
			int groupCount = items.Select(item => item.GroupId).Distinct().Count();
			int imageCount = items.Count(item => item.IsImage);
			int partialClipCount = items.Count(item => item.Flags.HasFlag(DuplicateFlags.PartialClip));
			var sb = new StringBuilder();
			sb.AppendLine($"Package: {package.Path}");
			sb.AppendLine($"Format version: {package.Version}");
			sb.AppendLine($"Duplicate groups: {groupCount:N0}");
			sb.AppendLine($"Result items: {items.Count:N0}");
			sb.AppendLine($"Videos: {items.Count - imageCount:N0}");
			sb.AppendLine($"Images: {imageCount:N0}");
			sb.AppendLine($"Partial clips: {partialClipCount:N0}");
			sb.AppendLine($"Checked items: {package.CheckedCount:N0}");
			if (items.Count > 0) {
				sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
					$"Similarity: min {items.Min(item => item.Similarity):F1}%, avg {items.Average(item => item.Similarity):F1}%, max {items.Max(item => item.Similarity):F1}%"));
			}
			sb.AppendLine($"scan.json: {FormatBytes(package.ScanJsonBytes)}");
			sb.AppendLine(package.ThumbnailBytes > 0
				? $"Thumbnail pack: {FormatBytes(package.ThumbnailBytes)} (index: {(package.HasThumbnailIndex ? "yes" : "no")})"
				: "Thumbnail pack: none");
			if (pathCheck != null) {
				sb.AppendLine($"Distinct paths checked: {pathCheck.Total:N0}");
				sb.AppendLine($"Accessible paths: {pathCheck.Accessible:N0}");
				sb.AppendLine($"Missing/unavailable paths: {pathCheck.Missing:N0}");
			}
			return sb.ToString();
		}

		internal static async Task<PathCheckSummary> CheckPathsAsync(IEnumerable<string> paths, CancellationToken ct) {
			var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
			var distinctPaths = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(comparer).ToList();
			int accessible = 0;
			await Parallel.ForEachAsync(distinctPaths, new ParallelOptions {
				CancellationToken = ct,
				MaxDegreeOfParallelism = 8
			}, (path, _) => {
				if (File.Exists(path))
					Interlocked.Increment(ref accessible);
				return ValueTask.CompletedTask;
			});
			return new PathCheckSummary(distinctPaths.Count, accessible);
		}

		static bool TryParseFormat(string value, out PackageOutputFormat format) =>
			Enum.TryParse(value, true, out format) && Enum.IsDefined(format);

		static string FormatBytes(long bytes) {
			string[] units = ["B", "KB", "MB", "GB"];
			double value = bytes;
			int unit = 0;
			while (value >= 1024 && unit < units.Length - 1) {
				value /= 1024;
				unit++;
			}
			return string.Create(CultureInfo.InvariantCulture, $"{value:F1} {units[unit]}");
		}

		internal enum PackageOutputFormat { Summary, Text, Json, Csv }

		internal sealed class PathCheckSummary {
			public PathCheckSummary(int total, int accessible) {
				Total = total;
				Accessible = accessible;
			}

			public int Total { get; }
			public int Accessible { get; }
			public int Missing => Total - Accessible;
		}
	}
}
