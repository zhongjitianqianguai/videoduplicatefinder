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

using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VDF.Core.Utils {
	/// <summary>Persistence for unordered path pairs explicitly marked as unrelated.</summary>
	public static class PairBlacklistStore {
		public const int CurrentVersion = 1;

		public sealed class Envelope {
			[JsonPropertyName("version")]
			public int Version { get; set; } = CurrentVersion;
			[JsonPropertyName("pairs")]
			public List<string[]> Pairs { get; set; } = new();
		}

		public static HashSet<PathPair> Load(string path, Action<string>? logWarning = null) {
			try {
				return LoadStrict(path);
			}
			catch (Exception ex) {
				QuarantineCorrupt(path, ex, logWarning);
				return new();
			}
		}

		/// <summary>
		/// Loads a pair list without mutating or quarantining the source. Batch audit
		/// pipelines use this when an unreadable source must abort instead of silently
		/// losing existing exclusions.
		/// </summary>
		public static HashSet<PathPair> LoadStrict(string path) {
			if (!File.Exists(path) || new FileInfo(path).Length == 0) return new();
			using var stream = File.OpenRead(path);
			return ReadStrict(stream);
		}

		internal static HashSet<PathPair> ReadStrict(Stream stream) {
			using var document = JsonDocument.Parse(stream);
			JsonElement pairsElement;
			if (document.RootElement.ValueKind == JsonValueKind.Array)
				pairsElement = document.RootElement;
			else if (document.RootElement.ValueKind == JsonValueKind.Object &&
				document.RootElement.TryGetProperty("pairs", out pairsElement) &&
				pairsElement.ValueKind == JsonValueKind.Array) { }
			else
				throw new JsonException("Unknown BlacklistedPairs.json format");

			var result = new HashSet<PathPair>();
			foreach (var pairElement in pairsElement.EnumerateArray()) {
				if (pairElement.ValueKind != JsonValueKind.Array || pairElement.GetArrayLength() != 2)
					throw new JsonException("Each blacklisted pair must contain exactly two paths");
				string? first = pairElement[0].GetString();
				string? second = pairElement[1].GetString();
				if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
					throw new JsonException("Blacklisted pair paths cannot be empty");
				if (!PathComparer.ForCurrentPlatform.Equals(first, second))
					result.Add(new PathPair(first, second));
			}
			return result;
		}

		public static Task SaveAsync(string path, IEnumerable<PathPair> pairs, CancellationToken ct = default) {
			var comparer = PathComparer.ForCurrentPlatform;
			var serializedPairs = pairs
				.Distinct()
				.Select(pair => comparer.Compare(pair.First, pair.Second) <= 0
					? new[] { pair.First, pair.Second }
					: new[] { pair.Second, pair.First })
				.OrderBy(pair => pair[0], comparer)
				.ThenBy(pair => pair[1], comparer)
				.ToList();
			var envelope = new Envelope { Version = CurrentVersion, Pairs = serializedPairs };
			return AtomicJsonWriter.WriteAsync(path, envelope, CoreJsonContext.Default.PairBlacklistStoreEnvelope, ct);
		}

		public static int PruneMissingFiles(HashSet<PathPair> pairs, Func<string, bool>? exists = null) {
			exists ??= File.Exists;
			return pairs.RemoveWhere(pair => !exists(pair.First) || !exists(pair.Second));
		}

		static void QuarantineCorrupt(string path, Exception ex, Action<string>? logWarning) {
			try {
				string suffix = ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
				string corruptPath = path + suffix;
				int n = 1;
				while (File.Exists(corruptPath))
					corruptPath = path + suffix + "-" + n++;
				File.Move(path, corruptPath);
				logWarning?.Invoke($"BlacklistedPairs.json was unreadable and has been moved aside to {corruptPath}: {ex.Message}");
			}
			catch (Exception moveEx) {
				logWarning?.Invoke($"BlacklistedPairs.json was unreadable and could not be moved aside: {moveEx.Message} (original error: {ex.Message})");
			}
		}
	}
}
