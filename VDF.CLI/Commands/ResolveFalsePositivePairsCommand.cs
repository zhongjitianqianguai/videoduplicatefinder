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
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core.Utils;

namespace VDF.CLI.Commands {
	internal static class ResolveFalsePositivePairsCommand {
		internal static Command Build() {
			var cmd = new Command("resolve-false-positive-pairs",
				"Remove only confirmed false pair edges and split mixed GUI results into conflict-free compatible groups.");
			var inputOpt = new Option<FileInfo>("--input", "-i") {
				Description = "Path to the original GUI results ZIP.",
				Required = true,
			};
			var outputOpt = new Option<FileInfo>("--output", "-o") {
				Description = "Path for the pair-filtered GUI results ZIP. The original is never overwritten.",
				Required = true,
			};
			var pairsOpt = new Option<FileInfo>("--pairs-file") {
				Description = "BlacklistedPairs.json containing explicit unordered path pairs.",
				Required = true,
			};
			var blacklistDbOpt = new Option<DirectoryInfo?>("--blacklist-db") {
				Description = "Merge the supplied pairs into BlacklistedPairs.json in this database folder."
			};
			var existingOnlyOpt = new Option<bool>("--existing-only") {
				Description = "Omit paths that are no longer accessible before pair reclustering and drop resulting singleton groups."
			};
			cmd.Options.Add(inputOpt);
			cmd.Options.Add(outputOpt);
			cmd.Options.Add(pairsOpt);
			cmd.Options.Add(blacklistDbOpt);
			cmd.Options.Add(existingOnlyOpt);

			cmd.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOpt)!;
				var output = parseResult.GetValue(outputOpt)!;
				var pairFile = parseResult.GetValue(pairsOpt)!;
				if (!input.Exists) {
					Console.Error.WriteLine($"Input results package not found: {input.FullName}");
					return 1;
				}
				if (!pairFile.Exists) {
					Console.Error.WriteLine($"Pair blacklist not found: {pairFile.FullName}");
					return 1;
				}
				if (output.Exists) {
					Console.Error.WriteLine($"Output package already exists: {output.FullName}");
					return 1;
				}

				var pairs = PairBlacklistStore.Load(pairFile.FullName, message => Console.Error.WriteLine($"Warning: {message}"));
				if (pairs.Count == 0) {
					Console.Error.WriteLine("The pair blacklist contains no valid pairs.");
					return 1;
				}

				ScanResultsPackage package;
				try {
					package = await ScanResultsPackageReader.ReadAsync(input, ct);
				}
				catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading scan-results package: {ex.Message}");
					return 1;
				}

				IReadOnlyList<GuiScanResultItem> sourceItems = package.ResultItems;
				ExistingItemsFilterResult? existingFilter = null;
				if (parseResult.GetValue(existingOnlyOpt)) {
					Console.Error.WriteLine("Checking each distinct result path once; this may take a while on network disks...");
					existingFilter = FilterExisting(sourceItems, File.Exists);
					sourceItems = existingFilter.Items;
				}
				var (retainedItems, groupsSplit, groupsRemoved, singletonItemsRemoved) = Recluster(sourceItems, pairs);
				var envelope = new GuiScanResultsEnvelope {
					Version = Math.Max(1, package.Version),
					Items = retainedItems
				};
				string outputDirectory = output.DirectoryName ?? Directory.GetCurrentDirectory();
				Directory.CreateDirectory(outputDirectory);
				string tempPath = Path.Combine(outputDirectory, $".{output.Name}.{Guid.NewGuid():N}.tmp");
				try {
					using var sourceZip = ZipFile.OpenRead(input.FullName);
					await using (var outputStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true)) {
						using var destinationZip = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true);

						var scanEntry = destinationZip.CreateEntry("scan.json", CompressionLevel.NoCompression);
						await using (var scanStream = scanEntry.Open())
							await JsonSerializer.SerializeAsync(scanStream, envelope, GuiPackageJsonContext.Default.GuiScanResultsEnvelope, ct);

						foreach (var sourceEntry in sourceZip.Entries.Where(entry => entry.FullName != "scan.json")) {
							ct.ThrowIfCancellationRequested();
							var destinationEntry = destinationZip.CreateEntry(sourceEntry.FullName, CompressionLevel.NoCompression);
							await using var sourceStream = sourceEntry.Open();
							await using var destinationStream = destinationEntry.Open();
							await sourceStream.CopyToAsync(destinationStream, ct);
						}
					}
					File.Move(tempPath, output.FullName, false);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {
					try { File.Delete(tempPath); } catch { }
					Console.Error.WriteLine($"Error writing pair-filtered package: {ex.Message}");
					return 1;
				}

				var blacklistDb = parseResult.GetValue(blacklistDbOpt);
				if (blacklistDb != null) {
					Directory.CreateDirectory(blacklistDb.FullName);
					string targetPath = Path.Combine(blacklistDb.FullName, "BlacklistedPairs.json");
					var merged = PairBlacklistStore.Load(targetPath, message => Console.Error.WriteLine($"Warning: {message}"));
					int before = merged.Count;
					merged.UnionWith(pairs);
					await PairBlacklistStore.SaveAsync(targetPath, merged, ct);
					Console.Error.WriteLine($"Pair blacklist: {merged.Count - before:N0} new pair(s) added to {targetPath}");
				}

				int retainedGroups = retainedItems
					.Where(item => item.ItemInfo != null)
					.Select(item => item.ItemInfo!.GroupId)
					.Distinct()
					.Count();
				Console.Error.WriteLine($"Pair-filtered package written: {output.FullName}");
				Console.Error.WriteLine($"Applied {pairs.Count:N0} explicit false-pair edge(s).");
				if (existingFilter != null)
					Console.Error.WriteLine($"Checked {existingFilter.PathsChecked:N0} distinct path(s); " +
						$"filtered {existingFilter.MissingPaths:N0} missing path(s) from {existingFilter.RowsRemoved:N0} result row(s).");
				Console.Error.WriteLine($"Split {groupsSplit:N0} mixed group(s), removed {groupsRemoved:N0} fully disconnected group(s) and {singletonItemsRemoved:N0} singleton item(s).");
				Console.Error.WriteLine($"Retained {retainedGroups:N0} group(s), {retainedItems.Count:N0} item(s); thumbnail pack preserved.");
				return 0;
			});

			return cmd;
		}

		internal static ExistingItemsFilterResult FilterExisting(
			IReadOnlyList<GuiScanResultItem> sourceItems,
			Func<string, bool> exists) {
			ArgumentNullException.ThrowIfNull(sourceItems);
			ArgumentNullException.ThrowIfNull(exists);
			var existenceByPath = new Dictionary<string, bool>(PathComparer.ForCurrentPlatform);
			foreach (GuiScanResultItem item in sourceItems) {
				string? path = item.ItemInfo?.Path;
				if (string.IsNullOrWhiteSpace(path) || existenceByPath.ContainsKey(path)) continue;
				existenceByPath[path] = exists(path);
			}

			var retained = sourceItems.Where(item =>
				item.ItemInfo == null ||
				string.IsNullOrWhiteSpace(item.ItemInfo.Path) ||
				existenceByPath.GetValueOrDefault(item.ItemInfo.Path)).ToList();
			return new ExistingItemsFilterResult(
				retained,
				existenceByPath.Count,
				existenceByPath.Count(pair => !pair.Value),
				sourceItems.Count - retained.Count);
		}

		internal static (List<GuiScanResultItem> Items, int GroupsSplit, int GroupsRemoved, int SingletonItemsRemoved)
			Recluster(IReadOnlyList<GuiScanResultItem> sourceItems, IReadOnlySet<PathPair> pairs) {

			var retained = sourceItems.Where(item => item.ItemInfo == null).ToList();
			int groupsSplit = 0;
			int groupsRemoved = 0;
			int singletonItemsRemoved = 0;
			foreach (var group in sourceItems.Where(item => item.ItemInfo != null).GroupBy(item => item.ItemInfo!.GroupId)) {
				var items = group.ToList();
				var paths = items.Select(item => item.ItemInfo!.Path).ToList();
				var components = PairBlacklistFilter.ComputeCompatibleGroups(paths, pairs);
				var retainedComponents = components.Where(component => component.Count >= 2).ToList();
				if (retainedComponents.Count == 0) {
					groupsRemoved++;
					singletonItemsRemoved += items.Count;
					continue;
				}
				bool unchanged = retainedComponents.Count == 1 && retainedComponents[0].Count == items.Count;
				if (!unchanged)
					groupsSplit++;
				foreach (var component in retainedComponents) {
					Guid componentId = unchanged
						? group.Key
						: CreateComponentGroupId(group.Key, component.Select(index => paths[index]));
					foreach (int index in component) {
						if (unchanged) {
							retained.Add(items[index]);
							continue;
						}
						retained.Add(new GuiScanResultItem {
							ItemInfo = items[index].ItemInfo!.CloneForGroup(componentId),
							ThumbnailKey = items[index].ThumbnailKey,
							Checked = items[index].Checked
						});
					}
				}
				singletonItemsRemoved += components.Where(component => component.Count == 1).Sum(component => component.Count);
			}
			return (retained, groupsSplit, groupsRemoved, singletonItemsRemoved);
		}

		static Guid CreateComponentGroupId(Guid originalGroupId, IEnumerable<string> paths) {
			var orderedPaths = paths.OrderBy(path => path, PathComparer.ForCurrentPlatform);
			string value = originalGroupId.ToString("N") + "\0" + string.Join("\0", orderedPaths);
			Span<byte> hash = stackalloc byte[32];
			SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
			Span<byte> guidBytes = hash[..16];
			guidBytes[7] = (byte)(guidBytes[7] & 0x0F | 0x50);
			guidBytes[8] = (byte)(guidBytes[8] & 0x3F | 0x80);
			return new Guid(guidBytes);
		}

		internal sealed record ExistingItemsFilterResult(
			List<GuiScanResultItem> Items,
			int PathsChecked,
			int MissingPaths,
			int RowsRemoved);
	}
}
