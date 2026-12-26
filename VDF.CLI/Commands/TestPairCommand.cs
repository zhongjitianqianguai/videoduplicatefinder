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
using VDF.Core;

namespace VDF.CLI.Commands {
	internal static class TestPairCommand {
		internal static Command Build() {
			var cmd = new Command("test-pair", "Explain how the duplicate detector evaluates two media files.");
			var firstOpt = new Option<FileInfo>("--file-a") {
				Description = "First media file.",
				Required = true
			};
			var secondOpt = new Option<FileInfo>("--file-b") {
				Description = "Second media file.",
				Required = true
			};
			var percentOpt = new Option<float>("--percent") {
				Description = "Minimum luminance or pHash similarity percentage. Default: 95.",
				DefaultValueFactory = _ => 95f
			};
			var thumbnailCountOpt = new Option<int>("--thumbnail-count") {
				Description = "Number of evenly-spaced frames to sample. Default: 1.",
				DefaultValueFactory = _ => 1
			};
			var usePHashOpt = new Option<bool>("--use-phash") {
				Description = "Use pHash as the primary comparison method."
			};
			var outputOpt = new Option<FileInfo?>("--output", "-o") {
				Description = "Write the diagnostic report to a file instead of stdout."
			};

			cmd.Options.Add(firstOpt);
			cmd.Options.Add(secondOpt);
			cmd.Options.Add(percentOpt);
			cmd.Options.Add(thumbnailCountOpt);
			cmd.Options.Add(usePHashOpt);
			cmd.Options.Add(outputOpt);

			cmd.SetAction(async (parseResult, _) => {
				var first = parseResult.GetValue(firstOpt)!;
				var second = parseResult.GetValue(secondOpt)!;
				if (!first.Exists || !second.Exists) {
					if (!first.Exists) Console.Error.WriteLine($"Error: file not found: {first.FullName}");
					if (!second.Exists) Console.Error.WriteLine($"Error: file not found: {second.FullName}");
					return 1;
				}
				int thumbnailCount = parseResult.GetValue(thumbnailCountOpt);
				if (thumbnailCount <= 0) {
					Console.Error.WriteLine("Error: --thumbnail-count must be greater than zero.");
					return 1;
				}

				var engine = new ScanEngine();
				engine.Settings.Percent = parseResult.GetValue(percentOpt);
				engine.Settings.ThumbnailCount = thumbnailCount;
				engine.Settings.UsePHashing = parseResult.GetValue(usePHashOpt);
				// A standalone pair test should evaluate the supplied files directly rather
				// than warn that no scan include directories were configured.
				engine.Settings.ScanAgainstEntireDatabase = true;
				string report = await engine.TestFilePairAsync(first.FullName, second.FullName);
				var output = parseResult.GetValue(outputOpt);
				if (output != null) {
					await File.WriteAllTextAsync(output.FullName, report);
					Console.Error.WriteLine($"Diagnostic written to: {output.FullName}");
				}
				else {
					Console.Write(report);
				}
				return 0;
			});
			return cmd;
		}
	}
}
