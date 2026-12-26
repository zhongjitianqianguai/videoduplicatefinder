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

using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VDF.Core.Utils {
	internal sealed class IncrementalScanState {
		public const int CurrentVersion = 1;
		public int Version { get; set; } = CurrentVersion;
		public bool NeedsEnumeration { get; set; }
		public List<string> ChangedPaths { get; set; } = new();
		public List<string> RemovedPaths { get; set; } = new();
		public bool HasPendingWork => NeedsEnumeration || ChangedPaths.Count > 0 || RemovedPaths.Count > 0;
	}

	[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
	[JsonSerializable(typeof(IncrementalScanState))]
	internal partial class IncrementalScanStateJsonContext : JsonSerializerContext { }

	internal static class IncrementalScanStateStore {
		internal const string FileName = "IncrementalScanState.json";

		internal static string GetPath(string? customDatabaseFolder) =>
			Path.Combine(CoreUtils.ResolveDatabaseFolder(customDatabaseFolder), FileName);

		internal static bool Exists(string? customDatabaseFolder) =>
			File.Exists(GetPath(customDatabaseFolder));

		internal static IncrementalScanState Load(
			string? customDatabaseFolder,
			Action<string>? log = null) {
			string path = GetPath(customDatabaseFolder);
			if (!File.Exists(path))
				return new IncrementalScanState();
			try {
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
				var state = JsonSerializer.Deserialize(
					stream, IncrementalScanStateJsonContext.Default.IncrementalScanState);
				if (state == null || state.Version != IncrementalScanState.CurrentVersion) {
					log?.Invoke($"Ignored unsupported incremental scan state: '{path}'.");
					return new IncrementalScanState();
				}
				state.ChangedPaths = NormalizePaths(state.ChangedPaths);
				state.RemovedPaths = NormalizePaths(state.RemovedPaths);
				return state;
			}
			catch (Exception ex) {
				log?.Invoke($"Failed to load incremental scan state '{path}': {ex.Message}");
				return new IncrementalScanState();
			}
		}

		internal static void Save(
			string? customDatabaseFolder,
			IEnumerable<string> changedPaths,
			IEnumerable<string> removedPaths,
			bool needsEnumeration = false) {
			ArgumentNullException.ThrowIfNull(changedPaths);
			ArgumentNullException.ThrowIfNull(removedPaths);
			var state = new IncrementalScanState {
				NeedsEnumeration = needsEnumeration,
				ChangedPaths = NormalizePaths(changedPaths),
				RemovedPaths = NormalizePaths(removedPaths),
			};
			if (!state.HasPendingWork) {
				Delete(customDatabaseFolder);
				return;
			}

			string path = GetPath(customDatabaseFolder);
			string tempPath = path + ".tmp";
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			try {
				using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
					JsonSerializer.Serialize(
						stream, state, IncrementalScanStateJsonContext.Default.IncrementalScanState);
					stream.Flush(flushToDisk: true);
				}
				File.Move(tempPath, path, overwrite: true);
			}
			finally {
				try {
					if (File.Exists(tempPath)) File.Delete(tempPath);
				}
				catch { }
			}
		}

		internal static void Delete(string? customDatabaseFolder) {
			string path = GetPath(customDatabaseFolder);
			try {
				if (File.Exists(path)) File.Delete(path);
			}
			catch (DirectoryNotFoundException) { }
		}

		static List<string> NormalizePaths(IEnumerable<string>? paths) {
			if (paths == null) return new List<string>();
			return paths
				.Where(path => !string.IsNullOrWhiteSpace(path))
				.Distinct(PathComparer.ForCurrentPlatform)
				.OrderBy(path => path, PathComparer.ForCurrentPlatform)
				.ToList();
		}
	}
}
