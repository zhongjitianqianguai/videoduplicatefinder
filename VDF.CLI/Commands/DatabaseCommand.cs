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
using VDF.CLI.Output;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.CLI.Commands {
	internal static class DatabaseCommand {
		internal static Command Build() {
			var cmd = new Command("db", "Database maintenance commands.");
			cmd.Subcommands.Add(BuildClean());
			cmd.Subcommands.Add(BuildClear());
			cmd.Subcommands.Add(BuildExport());
			cmd.Subcommands.Add(BuildImport());
			cmd.Subcommands.Add(BuildSubset());
			return cmd;
		}

		static Command BuildClean() {
			var cmd = new Command("clean",
				"Remove database entries for files that no longer exist on disk or have errors.");
			cmd.Options.Add(SharedOptions.Database);

			cmd.SetAction(async (parseResult, ct) => {
				var db = parseResult.GetValue(SharedOptions.Database);
				if (db != null) DatabaseUtils.CustomDatabaseFolder = db;

				await ScanEngine.LoadDatabase();
				int before = DatabaseUtils.Database.Count;
				Console.Error.WriteLine($"Database loaded: {before:N0} entries.");

				DatabaseUtils.CleanupDatabase();
				int removed = before - DatabaseUtils.Database.Count;
				Console.Error.WriteLine($"Cleanup complete: {removed:N0} entries removed, {DatabaseUtils.Database.Count:N0} remaining.");
				return 0;
			});

			return cmd;
		}

		static Command BuildClear() {
			var cmd = new Command("clear",
				"Delete ALL entries from the scan database. This cannot be undone.");
			cmd.Options.Add(SharedOptions.Database);

			var confirmOpt = new Option<bool>("--yes") {
				Description = "Skip the confirmation prompt."
			};
			cmd.Options.Add(confirmOpt);

			cmd.SetAction(async (parseResult, ct) => {
				var db = parseResult.GetValue(SharedOptions.Database);
				if (db != null) DatabaseUtils.CustomDatabaseFolder = db;

				await ScanEngine.LoadDatabase();
				int count = DatabaseUtils.Database.Count;
				Console.Error.WriteLine($"Database loaded: {count:N0} entries.");

				if (count == 0) {
					// Already in the desired (empty) state — not an error.
					Console.Error.WriteLine("Database is already empty.");
					return 0;
				}

				bool confirmed = parseResult.GetValue(confirmOpt);
				if (!confirmed) {
					Console.Error.Write($"WARNING: This will permanently delete all {count:N0} entries. Type 'yes' to confirm: ");
					string? input = Console.ReadLine();
					if (!string.Equals(input?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) {
						// User declined (or no input in a non-interactive run): nothing was
						// deleted, so report non-zero rather than a misleading success.
						Console.Error.WriteLine("Aborted.");
						return 1;
					}
				}

				ScanEngine.ClearDatabase();
				Console.Error.WriteLine($"Database cleared. {count:N0} entries removed.");
				return 0;
			});

			return cmd;
		}

		static Command BuildExport() {
			var cmd = new Command("export",
				"Export the scan database to a JSON file (includes fingerprints, media info, and perceptual hashes).");

			var outputOpt = new Option<FileInfo>("--output", "-o") {
				Description = "Path for the exported JSON file.",
				Required = true,
			};
			cmd.Options.Add(outputOpt);

			var prettyOpt = new Option<bool>("--pretty") {
				Description = "Write indented (pretty-printed) JSON."
			};
			cmd.Options.Add(prettyOpt);

			cmd.Options.Add(SharedOptions.Database);

			cmd.SetAction(async (parseResult, ct) => {
				var db = parseResult.GetValue(SharedOptions.Database);
				if (db != null) DatabaseUtils.CustomDatabaseFolder = db;

				await ScanEngine.LoadDatabase();
				int count = DatabaseUtils.Database.Count;
				Console.Error.WriteLine($"Database loaded: {count:N0} entries.");

				if (count == 0) {
					Console.Error.WriteLine("Database is empty. Nothing to export.");
					return 1;
				}

				var outputPath = parseResult.GetValue(outputOpt)!;
				bool pretty = parseResult.GetValue(prettyOpt);

				var options = new System.Text.Json.JsonSerializerOptions {
					IncludeFields = true,
					WriteIndented = pretty,
				};

				bool ok = ScanEngine.ExportDataBaseToJson(outputPath.FullName, options);
				if (ok) {
					var fi = new System.IO.FileInfo(outputPath.FullName);
					Console.Error.WriteLine($"Exported {count:N0} entries to {outputPath.FullName} ({fi.Length / 1_048_576.0:F1} MB).");
					return 0;
				} else {
					Console.Error.WriteLine("Export failed.");
					return 1;
				}
			});

			return cmd;
		}

		static Command BuildImport() {
			var cmd = new Command("import",
				"Import a JSON database export, replacing the database in the selected folder.");

			var inputOpt = new Option<FileInfo>("--input", "-i") {
				Description = "Path to the exported database JSON file.",
				Required = true,
			};
			cmd.Options.Add(inputOpt);
			cmd.Options.Add(SharedOptions.Database);

			cmd.SetAction(async (parseResult, ct) => {
				var input = parseResult.GetValue(inputOpt)!;
				if (!input.Exists) {
					Console.Error.WriteLine($"Input database export not found: {input.FullName}");
					return 1;
				}

				var db = parseResult.GetValue(SharedOptions.Database);
				if (db != null)
					Directory.CreateDirectory(db);
				DatabaseUtils.CustomDatabaseFolder = db;
				DatabaseUtils.InvalidateDatabaseFolder();

				Console.Error.WriteLine($"Importing database from {input.FullName}...");
				var options = new System.Text.Json.JsonSerializerOptions {
					IncludeFields = true,
				};
				bool imported = await Task.Run(
					() => ScanEngine.ImportDataBaseFromJson(input.FullName, options), ct);
				if (!imported) {
					Console.Error.WriteLine("Import failed.");
					return 1;
				}

				await Task.Run(ScanEngine.SaveDatabase, ct);
				Console.Error.WriteLine($"Imported {DatabaseUtils.Database.Count:N0} entries successfully.");
				return 0;
			});

			return cmd;
		}

		static Command BuildSubset() {
			var cmd = new Command("subset",
				"Create a smaller database containing only paths present in a GUI results package.");

			var resultsOpt = new Option<FileInfo>("--results") {
				Description = "Path to a GUI-exported scan-results ZIP package.",
				Required = true,
			};
			var outputDbOpt = new Option<DirectoryInfo>("--output-db") {
				Description = "Empty destination folder for the subset database.",
				Required = true,
			};
			cmd.Options.Add(resultsOpt);
			cmd.Options.Add(outputDbOpt);
			cmd.Options.Add(SharedOptions.Database);

			cmd.SetAction(async (parseResult, ct) => {
				var results = parseResult.GetValue(resultsOpt)!;
				if (!results.Exists) {
					Console.Error.WriteLine($"Results package not found: {results.FullName}");
					return 1;
				}

				var outputDb = parseResult.GetValue(outputDbOpt)!;
				string outputPath = Path.GetFullPath(outputDb.FullName);
				string outputFile = Path.Combine(outputPath, "ScannedFiles.db");
				if (File.Exists(outputFile) || outputDb.Exists && outputDb.EnumerateFileSystemInfos().Any()) {
					Console.Error.WriteLine($"Output database folder must be empty: {outputPath}");
					return 1;
				}

				var sourceDb = parseResult.GetValue(SharedOptions.Database);
				if (sourceDb != null) {
					string sourcePath = Path.GetFullPath(sourceDb);
					if (string.Equals(sourcePath, outputPath, StringComparison.OrdinalIgnoreCase)) {
						Console.Error.WriteLine("Source and output database folders must be different.");
						return 1;
					}
					DatabaseUtils.CustomDatabaseFolder = sourcePath;
				}
				else
					DatabaseUtils.CustomDatabaseFolder = null;
				DatabaseUtils.InvalidateDatabaseFolder();

				HashSet<string> resultPaths;
				try {
					using var package = new PackageRows(results, ct);
					resultPaths = package.ReadRows().Where(row => row.ItemInfo != null).Select(row => row.ItemInfo!.Path)
						.ToHashSet(CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
				}
				catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error reading scan-results package: {ex.Message}");
					return 1;
				}

				if (!await ScanEngine.LoadDatabase()) {
					Console.Error.WriteLine("Source database could not be loaded.");
					return 1;
				}

				int sourceCount = DatabaseUtils.Database.Count;
				DatabaseUtils.Database.RemoveWhere(entry => !resultPaths.Contains(entry.Path));
				int subsetCount = DatabaseUtils.Database.Count;

				Directory.CreateDirectory(outputPath);
				DatabaseUtils.CustomDatabaseFolder = outputPath;
				DatabaseUtils.InvalidateDatabaseFolder();
				await Task.Run(ScanEngine.SaveDatabase, ct);

				Console.Error.WriteLine($"Subset database written: {subsetCount:N0} of {sourceCount:N0} source entries.");
				Console.Error.WriteLine($"Result paths not found in source database: {resultPaths.Count - subsetCount:N0}.");
				Console.Error.WriteLine($"Output database: {outputFile}");
				return 0;
			});

			return cmd;
		}
	}
}
