// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or (at your
//     option) any later version.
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

namespace VDF.CLI.Commands {
	internal static class ReviewDecisionsCommand {
		internal static Command Build() {
			var command = new Command("review-decisions",
				"Manage the long-term deep-review decision store.");
			var import = new Command("import",
				"Merge review/pairs.jsonl from a reviewed ZIP or a raw JSONL file into the decision store.");
			var inputOption = new Option<FileInfo>("--input", "-i") {
				Description = "Reviewed ZIP package or raw pairs.jsonl file.",
				Required = true
			};
			var storeOption = new Option<FileInfo>("--store", "-s") {
				Description = "Long-term JSONL decision store to create or update.",
				Required = true
			};
			import.Options.Add(inputOption);
			import.Options.Add(storeOption);
			import.SetAction(async (parseResult, cancellationToken) => {
				FileInfo input = parseResult.GetValue(inputOption)!;
				FileInfo store = parseResult.GetValue(storeOption)!;
				if (!input.Exists) {
					Console.Error.WriteLine($"Review decision input not found: {input.FullName}");
					return 1;
				}

				LongTermReviewImportResult result;
				try {
					result = await VDF.CLI.Output.LongTermReviewDecisionStore.ImportAsync(
						input.FullName, store.FullName, cancellationToken);
				}
				catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) {
					Console.Error.WriteLine($"Error importing review decisions: {ex.Message}");
					return 1;
				}

				Console.Error.WriteLine($"Imported {result.ImportedRecordLines:N0} valid decision record(s) " +
					$"({result.ImportedUniquePairs:N0} unique pair(s)); " +
					$"skipped {result.SkippedCorruptLines:N0} corrupt line(s). ");
				if (result.ExistingStoreCorruptLines > 0)
					Console.Error.WriteLine($"Skipped {result.ExistingStoreCorruptLines:N0} corrupt line(s) already present in the store.");
				Console.Error.WriteLine($"Long-term decision store: {store.FullName}");
				Console.Error.WriteLine($"Final decision count: {result.FinalPairCount:N0}");
				if (!result.StoreReplaced)
					Console.Error.WriteLine("No valid input records were found; the existing store was left unchanged.");
				return 0;
			});
			command.Subcommands.Add(import);

			var pruneMissing = new Command("prune-missing",
				"Preview or remove queue pairs with a source file confirmed missing.");
			var queueOption = new Option<FileInfo>("--queue") {
				Description = "Manual-review queue JSONL file.",
				Required = true
			};
			var applyOption = new Option<bool>("--apply") {
				Description = "Apply the removal. Without this option, only preview the result."
			};
			var pathAOption = new Option<string?>("--path-a") {
				Description = "First absolute source path for pruning one exact unordered pair."
			};
			var pathBOption = new Option<string?>("--path-b") {
				Description = "Second absolute source path for pruning one exact unordered pair."
			};
			pruneMissing.Options.Add(queueOption);
			pruneMissing.Options.Add(applyOption);
			pruneMissing.Options.Add(pathAOption);
			pruneMissing.Options.Add(pathBOption);
			pruneMissing.SetAction(async (parseResult, cancellationToken) => {
				FileInfo queue = parseResult.GetValue(queueOption)!;
				bool apply = parseResult.GetValue(applyOption);
				string? pathA = parseResult.GetValue(pathAOption);
				string? pathB = parseResult.GetValue(pathBOption);
				if ((pathA == null) != (pathB == null)) {
					Console.Error.WriteLine("--path-a and --path-b must be supplied together.");
					return 1;
				}

				LongTermReviewQueueWriteResult result;
				try {
					result = await VDF.CLI.Output.LongTermReviewDecisionStore.PruneMissingManualReviewQueueAsync(
						queue.FullName, apply, pathA, pathB, cancellationToken);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
					ArgumentException or NotSupportedException) {
					Console.Error.WriteLine($"Error pruning manual-review queue: {ex.Message}");
					return 1;
				}

				Console.Error.WriteLine($"{(apply ? "Removed" : "Would remove")} {result.RemovedEntries:N0} queue entr(y/ies).");
				Console.Error.WriteLine($"Final queue count: {result.FinalEntryCount:N0}");
				if (result.SkippedCorruptLines > 0)
					Console.Error.WriteLine($"Skipped {result.SkippedCorruptLines:N0} corrupt queue line(s) during preview.");
				if (result.BackupPath != null)
					Console.Error.WriteLine($"Original queue backup: {result.BackupPath}");
				else if (!apply)
					Console.Error.WriteLine("Preview only; the queue was not changed.");
				return 0;
			});
			command.Subcommands.Add(pruneMissing);
			return command;
		}
	}
}
