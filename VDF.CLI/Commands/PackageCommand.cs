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
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	internal static class PackageCommand {
		internal static Command Build() {
			var cmd = new Command("package",
				"Convert CLI JSON results into a ZIP package that can be opened by the desktop GUI.");
			var inputOpt = new Option<FileInfo>("--input", "-i") {
				Description = "Path to a CLI JSON results file.",
				Required = true,
			};
			var outputOpt = new Option<FileInfo>("--output", "-o") {
				Description = "Path for the GUI-compatible ZIP package.",
				Required = true,
			};
			var existingOnlyOpt = new Option<bool>("--existing-only") {
				Description = "Omit paths that are not currently accessible and drop groups left with fewer than two items."
			};
			cmd.Options.Add(inputOpt);
			cmd.Options.Add(outputOpt);
			cmd.Options.Add(existingOnlyOpt);

			cmd.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOpt)!;
				if (!input.Exists) {
					Console.Error.WriteLine($"Input results file not found: {input.FullName}");
					return 1;
				}

				var output = parseResult.GetValue(outputOpt)!;
				if (output.Exists) {
					Console.Error.WriteLine($"Output package already exists: {output.FullName}");
					return 1;
				}

				List<DuplicateGroup>? groups;
				try {
					await using var inputStream = input.OpenRead();
					groups = await JsonSerializer.DeserializeAsync(
						inputStream, CliJsonContext.Default.ListDuplicateGroup, ct);
				}
				catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading CLI results: {ex.Message}");
					return 1;
				}

				if (groups == null || groups.Count == 0) {
					Console.Error.WriteLine("The CLI results file contains no duplicate groups.");
					return 1;
				}

				bool existingOnly = parseResult.GetValue(existingOnlyOpt);
				int inaccessible = 0;
				int droppedSingletons = 0;
				var items = new List<DuplicateItem>();
				foreach (var group in groups) {
					ct.ThrowIfCancellationRequested();
					var selected = existingOnly
						? group.Items.Where(item => {
							bool exists = File.Exists(item.Path);
							if (!exists) inaccessible++;
							return exists;
						}).ToList()
						: group.Items;
					if (selected.Count < 2) {
						droppedSingletons += selected.Count;
						continue;
					}
					items.AddRange(selected);
				}

				if (items.Count == 0) {
					Console.Error.WriteLine("No duplicate groups remain after filtering.");
					return 1;
				}

				var envelope = new GuiScanResultsEnvelope {
					Version = 1,
					Items = items.Select(item => new GuiScanResultItem { ItemInfo = item }).ToList()
				};
				string outputDirectory = output.DirectoryName ?? Directory.GetCurrentDirectory();
				Directory.CreateDirectory(outputDirectory);
				string tempPath = Path.Combine(outputDirectory, $".{output.Name}.{Guid.NewGuid():N}.tmp");
				try {
					await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true)) {
						using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
						var jsonEntry = zip.CreateEntry("scan.json", CompressionLevel.Optimal);
						await using var jsonStream = jsonEntry.Open();
						await JsonSerializer.SerializeAsync(
							jsonStream, envelope, GuiPackageJsonContext.Default.GuiScanResultsEnvelope, ct);
					}
					File.Move(tempPath, output.FullName, false);
				}
				catch {
					try { File.Delete(tempPath); } catch { }
					throw;
				}

				int finalGroups = items.Select(item => item.GroupId).Distinct().Count();
				Console.Error.WriteLine($"GUI package written: {output.FullName}");
				Console.Error.WriteLine($"Included {items.Count:N0} items in {finalGroups:N0} groups.");
				if (existingOnly)
					Console.Error.WriteLine($"Filtered {inaccessible:N0} inaccessible items and {droppedSingletons:N0} resulting singleton items.");
				Console.Error.WriteLine("The package has no embedded thumbnails; the GUI can load them from the original media paths.");
				return 0;
			});

			return cmd;
		}
	}
}
