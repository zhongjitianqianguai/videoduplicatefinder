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

using System.Text;
using System.Text.Json;
using System.Linq;

namespace VDF.Core.Utils {
	public enum DeepReviewDisplayKind {
		None,
		Equivalent,
		RelatedKeepBoth,
		Unrelated,
		ManualReview,
		Mixed,
	}

	public sealed record DeepReviewPairDisplayRecord(
		string PathA,
		string PathB,
		string Status,
		ContentRelation EffectiveRelation,
		PairDisposition EffectiveDisposition,
		double? Confidence,
		string Reason,
		bool AppliedAsExclusion) {
		public bool IsCompleted => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

		public string OtherPath(string path) {
			if (PathComparer.ForCurrentPlatform.Equals(path, PathA)) return PathB;
			if (PathComparer.ForCurrentPlatform.Equals(path, PathB)) return PathA;
			return string.Empty;
		}

		public DeepReviewDisplayKind DisplayKind => !IsCompleted
			? DeepReviewDisplayKind.ManualReview
			: EffectiveDisposition switch {
				PairDisposition.Equivalent => DeepReviewDisplayKind.Equivalent,
				PairDisposition.RelatedKeepBoth => DeepReviewDisplayKind.RelatedKeepBoth,
				PairDisposition.Unrelated => DeepReviewDisplayKind.Unrelated,
				_ => DeepReviewDisplayKind.ManualReview,
			};
	}

	public sealed record DeepReviewItemDisplaySummary(
		DeepReviewDisplayKind Kind,
		double? Confidence,
		IReadOnlyList<DeepReviewPairDisplayRecord> Pairs);

	/// <summary>
	/// Reads the compact pair-review JSONL embedded in a reviewed results package and
	/// produces per-row summaries limited to the row's current compatible group.
	/// </summary>
	public sealed class DeepReviewDisplayIndex {
		readonly Dictionary<string, List<DeepReviewPairDisplayRecord>> recordsByPath;

		DeepReviewDisplayIndex(
			Dictionary<string, List<DeepReviewPairDisplayRecord>> recordsByPath,
			HashSet<PathPair> equivalentPairs,
			int recordCount,
			int skippedRecords) {
			this.recordsByPath = recordsByPath;
			EquivalentPairs = equivalentPairs;
			RecordCount = recordCount;
			SkippedRecords = skippedRecords;
		}

		public int RecordCount { get; }
		internal IEnumerable<PathPair> ReviewedPairs => recordsByPath.Values.SelectMany(records => records)
			.Select(record => new PathPair(record.PathA, record.PathB)).Distinct();
		public int SkippedRecords { get; }
		public IReadOnlySet<PathPair> EquivalentPairs { get; }

		public static DeepReviewDisplayIndex Empty { get; } = new(
			new Dictionary<string, List<DeepReviewPairDisplayRecord>>(PathComparer.ForCurrentPlatform),
			new HashSet<PathPair>(), 0, 0);

		public static DeepReviewDisplayIndex ReadJsonLines(Stream stream) {
			ArgumentNullException.ThrowIfNull(stream);
			var recordsByPath = new Dictionary<string, List<DeepReviewPairDisplayRecord>>(
				PathComparer.ForCurrentPlatform);
			var equivalentPairs = new HashSet<PathPair>();
			int recordCount = 0;
			int skippedRecords = 0;
			using var reader = new StreamReader(stream, new UTF8Encoding(false),
				detectEncodingFromByteOrderMarks: true, leaveOpen: true);
			while (reader.ReadLine() is string line) {
				if (string.IsNullOrWhiteSpace(line)) continue;
				if (!TryParse(line, out DeepReviewPairDisplayRecord? record) || record == null) {
					skippedRecords++;
					continue;
				}
				recordCount++;
				if (record.IsCompleted && record.EffectiveDisposition == PairDisposition.Equivalent)
					equivalentPairs.Add(new PathPair(record.PathA, record.PathB));
				Add(recordsByPath, record.PathA, record);
				if (!PathComparer.ForCurrentPlatform.Equals(record.PathA, record.PathB))
					Add(recordsByPath, record.PathB, record);
			}
			return new DeepReviewDisplayIndex(recordsByPath, equivalentPairs, recordCount, skippedRecords);
		}

		public DeepReviewItemDisplaySummary? Summarize(
			string path,
			IReadOnlySet<string> currentGroupPaths) {
			ArgumentNullException.ThrowIfNull(path);
			ArgumentNullException.ThrowIfNull(currentGroupPaths);
			if (!recordsByPath.TryGetValue(path, out List<DeepReviewPairDisplayRecord>? records))
				return null;

			var relevant = records
				.Where(record => {
					string otherPath = record.OtherPath(path);
					return otherPath.Length > 0 && currentGroupPaths.Contains(otherPath);
				})
				.OrderBy(record => record.OtherPath(path), PathComparer.ForCurrentPlatform)
				.ToList();
			if (relevant.Count == 0) return null;

			DeepReviewDisplayKind[] kinds = relevant.Select(record => record.DisplayKind).Distinct().ToArray();
			DeepReviewDisplayKind kind = kinds.Length == 1 ? kinds[0] : DeepReviewDisplayKind.Mixed;
			double? confidence = kind is DeepReviewDisplayKind.Mixed or DeepReviewDisplayKind.ManualReview
				? null
				: relevant.Where(record => record.IsCompleted && record.Confidence.HasValue)
					.Select(record => record.Confidence!.Value)
					.DefaultIfEmpty(double.NaN)
					.Max();
			if (confidence is double value && double.IsNaN(value)) confidence = null;
			return new DeepReviewItemDisplaySummary(kind, confidence, relevant);
		}

		static void Add(
			Dictionary<string, List<DeepReviewPairDisplayRecord>> recordsByPath,
			string path,
			DeepReviewPairDisplayRecord record) {
			if (!recordsByPath.TryGetValue(path, out List<DeepReviewPairDisplayRecord>? records)) {
				records = [];
				recordsByPath[path] = records;
			}
			records.Add(record);
		}

		static bool TryParse(string line, out DeepReviewPairDisplayRecord? record) {
			record = null;
			try {
				using JsonDocument document = JsonDocument.Parse(line);
				JsonElement root = document.RootElement;
				if (root.ValueKind != JsonValueKind.Object) return false;
				if (!TryGetRequiredString(root, "PathA", out string pathA) ||
					!TryGetRequiredString(root, "PathB", out string pathB) ||
					!TryGetRequiredString(root, "Status", out string status))
					return false;

				ContentRelation relation = ReadEnum(root, "EffectiveRelation", ContentRelation.Unknown);
				PairDisposition disposition = ReadEnum(root, "EffectiveDisposition", PairDisposition.ManualReview);
				double? confidence = null;
				string reviewReason = string.Empty;
				if (root.TryGetProperty("Review", out JsonElement review) && review.ValueKind == JsonValueKind.Object) {
					if (review.TryGetProperty("Confidence", out JsonElement confidenceElement) &&
						confidenceElement.ValueKind == JsonValueKind.Number &&
						confidenceElement.TryGetDouble(out double parsedConfidence))
						confidence = Math.Clamp(parsedConfidence, 0d, 1d);
					if (review.TryGetProperty("Reason", out JsonElement reasonElement) &&
						reasonElement.ValueKind == JsonValueKind.String)
						reviewReason = reasonElement.GetString() ?? string.Empty;
				}

				string decisionReason = ReadString(root, "ExclusionDecisionReason");
				string failureReason = ReadString(root, "FailureReason");
				string reason = string.Join(Environment.NewLine,
					new[] { decisionReason, reviewReason, failureReason }
						.Where(value => !string.IsNullOrWhiteSpace(value))
						.Distinct(StringComparer.Ordinal));
				bool applied = root.TryGetProperty("AppliedAsExclusion", out JsonElement appliedElement) &&
					appliedElement.ValueKind is JsonValueKind.True or JsonValueKind.False &&
					appliedElement.GetBoolean();
				if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
					confidence = null;
				record = new DeepReviewPairDisplayRecord(
					pathA, pathB, status, relation, disposition, confidence, reason, applied);
				return true;
			}
			catch (JsonException) {
				return false;
			}
		}

		static bool TryGetRequiredString(JsonElement root, string name, out string value) {
			value = ReadString(root, name);
			return value.Length > 0;
		}

		static string ReadString(JsonElement root, string name) =>
			root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
				? element.GetString() ?? string.Empty
				: string.Empty;

		static TEnum ReadEnum<TEnum>(JsonElement root, string name, TEnum fallback)
			where TEnum : struct, Enum {
			if (!root.TryGetProperty(name, out JsonElement element)) return fallback;
			if (element.ValueKind == JsonValueKind.String &&
				Enum.TryParse(element.GetString(), ignoreCase: true, out TEnum parsed))
				return parsed;
			if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int numeric) &&
				Enum.IsDefined(typeof(TEnum), numeric))
				return (TEnum)Enum.ToObject(typeof(TEnum), numeric);
			return fallback;
		}
	}
}
