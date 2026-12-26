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
using System.Text.Json.Serialization.Metadata;

namespace VDF.CLI.Output {
	/// <summary>
	/// Reads append-only JSON checkpoints one top-level value at a time. A final
	/// incomplete value is ignored, while every complete value before it remains
	/// available for resume. Optional compaction atomically replaces the checkpoint
	/// with one compact, last-wins record per key before another writer appends.
	/// </summary>
	internal static class JsonlCheckpointStore {
		static readonly byte[] NewLine = "\n"u8.ToArray();

		internal static async Task<Dictionary<TKey, TValue>> LoadLastWinsAsync<TValue, TKey>(
			string path,
			JsonTypeInfo<TValue> typeInfo,
			Func<TValue, TKey> keySelector,
			IEqualityComparer<TKey>? comparer,
			bool compact,
			CancellationToken cancellationToken)
			where TKey : notnull {
			var values = new Dictionary<TKey, TValue>(comparer);
			if (!File.Exists(path)) return values;

			await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
				FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan)) {
				try {
					await foreach (TValue? value in JsonSerializer.DeserializeAsyncEnumerable(
						stream, typeInfo, topLevelValues: true, cancellationToken)) {
						if (value != null) values[keySelector(value)] = value;
					}
				}
				catch (JsonException) {
					// A process can stop between writing the start and end of its final
					// value. All earlier values have already been yielded and are safe.
				}
			}

			if (compact)
				await RewriteCompactAsync(path, values.Values, typeInfo, cancellationToken);
			return values;
		}

		static async Task RewriteCompactAsync<TValue>(
			string path, IEnumerable<TValue> values, JsonTypeInfo<TValue> typeInfo,
			CancellationToken cancellationToken) {
			string tempPath = path + $".{Guid.NewGuid():N}.tmp";
			try {
				await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
					FileShare.None, 64 * 1024, FileOptions.Asynchronous)) {
					foreach (TValue value in values) {
						cancellationToken.ThrowIfCancellationRequested();
						await JsonSerializer.SerializeAsync(stream, value, typeInfo, cancellationToken);
						await stream.WriteAsync(NewLine, cancellationToken);
					}
					await stream.FlushAsync(cancellationToken);
				}
				File.Move(tempPath, path, overwrite: true);
			}
			finally {
				if (File.Exists(tempPath)) File.Delete(tempPath);
			}
		}
	}
}
