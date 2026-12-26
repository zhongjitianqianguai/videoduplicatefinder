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

using System.Text.Json;
using VDF.CLI.Output;
using VDF.Core.Utils;

namespace VDF.CLI.Tests.Output {
	public sealed class JsonlCheckpointStoreTests {
		[Fact]
		public async Task LoadLastWinsAsync_RepairsTornTailBeforeAppend() {
			string directory = CreateTempDirectory();
			try {
				string path = Path.Combine(directory, "files.jsonl");
				var first = FileRecord(@"D:\video-a.mp4", "completed", 10);
				var second = FileRecord(@"E:\video-b.mp4", "completed", 20);
				string firstJson = JsonSerializer.Serialize(
					first, CheckpointJsonContext.Default.DeepReviewFileRecord);
				string secondJson = JsonSerializer.Serialize(
					second, CheckpointJsonContext.Default.DeepReviewFileRecord);
				await File.WriteAllTextAsync(path,
					firstJson + Environment.NewLine + secondJson + Environment.NewLine +
					"{\"AlgorithmVersion\":1,\"Path\":\"G:\\\\unfinished");

				var records = await JsonlCheckpointStore.LoadLastWinsAsync(
					path, CheckpointJsonContext.Default.DeepReviewFileRecord,
					record => record.Path, PathComparer.ForCurrentPlatform,
					compact: true, CancellationToken.None);

				Assert.Equal(2, records.Count);
				Assert.DoesNotContain("unfinished", await File.ReadAllTextAsync(path));
				string[] lines = await File.ReadAllLinesAsync(path);
				Assert.Equal(2, lines.Length);
				Assert.All(lines, line => Assert.NotNull(JsonSerializer.Deserialize(
					line, CheckpointJsonContext.Default.DeepReviewFileRecord)));
			}
			finally {
				Directory.Delete(directory, recursive: true);
			}
		}

		[Fact]
		public async Task LoadLastWinsAsync_ReadsLegacyIndentedValuesAndCompactsDuplicates() {
			string directory = CreateTempDirectory();
			try {
				string path = Path.Combine(directory, "files.jsonl");
				var old = FileRecord(@"D:\same.mp4", "error", 10);
				var current = FileRecord(@"D:\same.mp4", "completed", 11);
				var other = FileRecord(@"E:\other.mp4", "completed", 12);
				string legacy = string.Join(Environment.NewLine, new[] { old, other, current }
					.Select(record => JsonSerializer.Serialize(
						record, CliJsonContext.Default.DeepReviewFileRecord)));
				await File.WriteAllTextAsync(path, legacy);

				var records = await JsonlCheckpointStore.LoadLastWinsAsync(
					path, CheckpointJsonContext.Default.DeepReviewFileRecord,
					record => record.Path, PathComparer.ForCurrentPlatform,
					compact: true, CancellationToken.None);

				Assert.Equal(2, records.Count);
				Assert.Equal("completed", records[@"D:\same.mp4"].Status);
				Assert.Equal(11, records[@"D:\same.mp4"].FileSize);
				string[] lines = await File.ReadAllLinesAsync(path);
				Assert.Equal(2, lines.Length);
				Assert.All(lines, line => Assert.DoesNotContain(Environment.NewLine, line));
				Assert.DoesNotContain("\n  \"", await File.ReadAllTextAsync(path));
			}
			finally {
				Directory.Delete(directory, recursive: true);
			}
		}

		static DeepReviewFileRecord FileRecord(string path, string status, long fileSize) => new() {
			AlgorithmVersion = 1,
			Path = path,
			FileSize = fileSize,
			LastWriteTimeUtcTicks = fileSize * 100,
			Status = status,
			CompletedAtUtc = DateTimeOffset.UtcNow
		};

		static string CreateTempDirectory() {
			string path = Path.Combine(Path.GetTempPath(), $"vdf-jsonl-tests-{Guid.NewGuid():N}");
			Directory.CreateDirectory(path);
			return path;
		}
	}
}
