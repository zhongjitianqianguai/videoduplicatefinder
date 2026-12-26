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
using System.IO.Compression;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core.Utils;

namespace VDF.CLI.Commands {
	internal static class ResolveFalsePositivesCommand {
		internal static Command Build() {
			var cmd = new Command("resolve-false-positives",
				"Remove confirmed false-positive groups from a GUI results ZIP while preserving its thumbnail pack.");
			var inputOpt = new Option<FileInfo>("--input", "-i") {
				Description = "Path to the original GUI results ZIP.",
				Required = true,
			};
			var outputOpt = new Option<FileInfo>("--output", "-o") {
				Description = "Path for the filtered GUI results ZIP. The original is never overwritten.",
				Required = true,
			};
			var groupsOpt = new Option<Guid[]>("--group") {
				Description = "Confirmed false-positive group ID. Repeat for multiple groups.",
				Arity = ArgumentArity.OneOrMore,
				AllowMultipleArgumentsPerToken = false,
			};
			var groupsFileOpt = new Option<FileInfo?>("--groups-file") {
				Description = "File containing group IDs as a JSON array or one ID per line. Can be combined with --group."
			};
			var blacklistDbOpt = new Option<DirectoryInfo?>("--blacklist-db") {
				Description = "Also persist the removed path sets as 'not a match' entries in this database folder."
			};
			cmd.Options.Add(inputOpt);
			cmd.Options.Add(outputOpt);
			cmd.Options.Add(groupsOpt);
			cmd.Options.Add(groupsFileOpt);
			cmd.Options.Add(blacklistDbOpt);

			cmd.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOpt)!;
				var output = parseResult.GetValue(outputOpt)!;
				var groupIds = parseResult.GetValue(groupsOpt)?.ToHashSet() ?? new HashSet<Guid>();
				var groupsFile = parseResult.GetValue(groupsFileOpt);
				if (groupsFile != null) {
					if (!groupsFile.Exists) {
						Console.Error.WriteLine($"Group ID file not found: {groupsFile.FullName}");
						return 1;
					}
					try {
						foreach (var groupId in await ReadGroupIdsAsync(groupsFile, ct))
							groupIds.Add(groupId);
					}
					catch (Exception ex) when (ex is FormatException or JsonException or IOException or UnauthorizedAccessException) {
						Console.Error.WriteLine($"Error reading group ID file: {ex.Message}");
						return 1;
					}
				}
				if (groupIds.Count == 0) {
					Console.Error.WriteLine("At least one group ID is required via --group or --groups-file.");
					return 1;
				}
				if (!input.Exists) {
					Console.Error.WriteLine($"Input results package not found: {input.FullName}");
					return 1;
				}
				if (output.Exists) {
					Console.Error.WriteLine($"Output package already exists: {output.FullName}");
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

				var packageGroups = package.Items.Select(item => item.GroupId).ToHashSet();
				var missingGroups = groupIds.Where(id => !packageGroups.Contains(id)).ToList();
				if (missingGroups.Count > 0) {
					Console.Error.WriteLine($"{missingGroups.Count:N0} requested group ID(s) were not found; no output was written.");
					return 1;
				}

				var removedItems = package.ResultItems
					.Where(item => item.ItemInfo != null && groupIds.Contains(item.ItemInfo.GroupId))
					.ToList();
				var retainedItems = package.ResultItems
					.Where(item => item.ItemInfo == null || !groupIds.Contains(item.ItemInfo.GroupId))
					.ToList();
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
					Console.Error.WriteLine($"Error writing filtered package: {ex.Message}");
					return 1;
				}

				var blacklistDb = parseResult.GetValue(blacklistDbOpt);
				int blacklistAdded = 0;
				if (blacklistDb != null) {
					Directory.CreateDirectory(blacklistDb.FullName);
					string blacklistPath = Path.Combine(blacklistDb.FullName, "BlacklistedGroups.json");
					var blacklist = BlacklistStore.Load(blacklistPath, message => Console.Error.WriteLine($"Warning: {message}"));
					foreach (var group in removedItems.GroupBy(item => item.ItemInfo!.GroupId)) {
						var paths = group.Select(item => item.ItemInfo!.Path).ToHashSet(PathComparer.ForCurrentPlatform);
						if (blacklist.Any(existing => existing.SetEquals(paths)))
							continue;
						blacklist.Add(paths);
						blacklistAdded++;
					}
					await BlacklistStore.SaveAsync(blacklistPath, blacklist, ct);
					Console.Error.WriteLine($"Not-a-match blacklist: {blacklistAdded:N0} new group(s) added to {blacklistPath}");
				}

				Console.Error.WriteLine($"Filtered package written: {output.FullName}");
				Console.Error.WriteLine($"Removed {groupIds.Count:N0} confirmed false-positive group(s), {removedItems.Count:N0} item(s).");
				Console.Error.WriteLine($"Retained {retainedItems.Count:N0} item(s); thumbnail pack preserved.");
				return 0;
			});

			return cmd;
		}

		static async Task<IReadOnlyList<Guid>> ReadGroupIdsAsync(FileInfo file, CancellationToken ct) {
			string text = await File.ReadAllTextAsync(file.FullName, ct);
			if (text.TrimStart().StartsWith('[')) {
				using var document = JsonDocument.Parse(text);
				if (document.RootElement.ValueKind != JsonValueKind.Array)
					throw new FormatException("Group ID JSON must be an array.");
				var jsonIds = new List<Guid>();
				foreach (var element in document.RootElement.EnumerateArray()) {
					if (element.ValueKind != JsonValueKind.String || !element.TryGetGuid(out var id))
						throw new FormatException($"Invalid group ID in JSON array: {element}");
					jsonIds.Add(id);
				}
				return jsonIds;
			}

			var tokens = text.Split(['\r', '\n', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
			var result = new List<Guid>(tokens.Length);
			foreach (string token in tokens) {
				if (!Guid.TryParse(token, out var id))
					throw new FormatException($"Invalid group ID: {token}");
				result.Add(id);
			}
			return result;
		}
	}
}
