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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.CommandLine;
using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	internal static class UpscaleCommand {
		internal static Command Build() {
			var command = new Command("upscale-pair", "Estimate whether the higher-resolution video was enlarged from the lower-resolution video.");
			var firstOption = new Option<FileInfo>("--file-a") { Required = true, Description = "First video file." };
			var secondOption = new Option<FileInfo>("--file-b") { Required = true, Description = "Second video file." };
			command.Options.Add(firstOption);
			command.Options.Add(secondOption);
			command.SetAction(async (parseResult, cancellationToken) => {
				FileInfo firstFile = parseResult.GetValue(firstOption)!;
				FileInfo secondFile = parseResult.GetValue(secondOption)!;
				if (!firstFile.Exists || !secondFile.Exists) {
					if (!firstFile.Exists) Console.Error.WriteLine($"Error: file not found: {firstFile.FullName}");
					if (!secondFile.Exists) Console.Error.WriteLine($"Error: file not found: {secondFile.FullName}");
					return 1;
				}
				DuplicateItem? first = ReadItem(firstFile);
				DuplicateItem? second = ReadItem(secondFile);
				if (first == null || second == null) {
					Console.Error.WriteLine("Error: FFprobe could not read both video files.");
					return 2;
				}
				AiUpscaleDetectionResult result = await AiUpscaleDetector.AnalyzeAsync(first, second, cancellationToken);
				Console.WriteLine(JsonSerializer.Serialize(result, CliJsonContext.Default.AiUpscaleDetectionResult));
				return result.IsConclusive ? 0 : 3;
			});
			return command;
		}

		static DuplicateItem? ReadItem(FileInfo file) {
			var entry = new FileEntry(file);
			entry.mediaInfo = FFProbeEngine.GetMediaInfo(file.FullName, extendedLogging: false);
			return entry.mediaInfo == null ? null : new DuplicateItem(entry, 0, Guid.Empty, DuplicateFlags.None);
		}
	}
}
