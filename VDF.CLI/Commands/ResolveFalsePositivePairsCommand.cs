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

				var counts = new SplitCounts();
				bool existingOnly = parseResult.GetValue(existingOnlyOpt);
				var existence = new Dictionary<string, bool>(PathComparer.ForCurrentPlatform);
				int missingRows = 0;
				bool Include(GuiScanResultItem row) {
					string? path = row.ItemInfo?.Path;
					if (string.IsNullOrWhiteSpace(path)) return true;
					if (!existence.TryGetValue(path, out bool exists)) existence[path] = exists = File.Exists(path);
					if (!exists) missingRows++;
					return exists;
				}
				try {
					using var package = new PackageRows(input, ct);
					if (existingOnly)
						Console.Error.WriteLine("Checking each distinct result path once; this may take a while on network disks...");
					package.Index(existingOnly ? Include : null);
					await ScanResultsPackageReader.WriteUpdatedItemsAsync(input, output, package.Version,
						Recluster(package, pairs, counts, ct), ct, expectedGeneration: package.Generation);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {
					Console.Error.WriteLine($"Error processing pair-filtered package: {ex.Message}");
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

				Console.Error.WriteLine($"Pair-filtered package written: {output.FullName}");
				Console.Error.WriteLine($"Applied {pairs.Count:N0} explicit false-pair edge(s).");
				if (existingOnly)
					Console.Error.WriteLine($"Checked {existence.Count:N0} distinct path(s); " +
						$"filtered {existence.Count(entry => !entry.Value):N0} missing path(s) from {missingRows:N0} result row(s).");
				Console.Error.WriteLine($"Split {counts.GroupsSplit:N0} mixed group(s), removed {counts.GroupsRemoved:N0} fully disconnected group(s) and {counts.SingletonItemsRemoved:N0} singleton item(s).");
				Console.Error.WriteLine($"Retained {counts.RetainedGroups:N0} group(s), {counts.RetainedItems:N0} item(s); thumbnail pack preserved.");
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

			var counts = new SplitCounts();
			var retained = sourceItems.Where(item => item.ItemInfo == null).ToList();
			foreach (var group in sourceItems.Where(item => item.ItemInfo != null).GroupBy(item => item.ItemInfo!.GroupId))
				retained.AddRange(Split(group.Key, group.ToList(), pairs, counts, default));
			return (retained, counts.GroupsSplit, counts.GroupsRemoved, counts.SingletonItemsRemoved);
		}

		internal sealed class SplitCounts {
			internal int GroupsSplit, GroupsRemoved, SingletonItemsRemoved;
			internal long RetainedGroups, RetainedItems;
		}

		internal static IEnumerable<GuiScanResultItem> Recluster(PackageRows package, IReadOnlySet<PathPair> pairs,
				SplitCounts counts, CancellationToken token) {
			foreach (var row in package.Ungrouped()) {
				counts.RetainedItems++;
				yield return row;
			}
			foreach (var id in package.GroupIds)
				foreach (var item in Split(id, package.Group(id).ToList(), pairs, counts, token))
					yield return item;
		}

		static IEnumerable<GuiScanResultItem> Split(Guid id, List<GuiScanResultItem> items,
				IReadOnlySet<PathPair> pairs, SplitCounts counts, CancellationToken token) {
			var paths = items.Select(item => item.ItemInfo!.Path).ToList();
			bool hasGroup = false;
			foreach (var component in PairBlacklistFilter.EnumerateCompatibleGroups(paths, pairs, token)) {
				if (component.Count < 2) {
					counts.SingletonItemsRemoved++;
					continue;
				}
				bool unchanged = component.Count == items.Count;
				if (!hasGroup && !unchanged) counts.GroupsSplit++;
				hasGroup = true;
				counts.RetainedGroups++;
				Guid componentId = unchanged ? id : CreateComponentGroupId(id, component.Select(index => paths[index]));
				foreach (int index in component) {
					counts.RetainedItems++;
					yield return unchanged ? items[index] : new GuiScanResultItem {
						ItemInfo = items[index].ItemInfo!.CloneForGroup(componentId),
						ThumbnailKey = items[index].ThumbnailKey,
						Checked = items[index].Checked
					};
				}
			}
			if (!hasGroup) counts.GroupsRemoved++;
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
