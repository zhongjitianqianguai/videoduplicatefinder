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

using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Avalonia.Media;
using VDF.Core.Utils;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data;

internal sealed record AiReview(int Id, string PathA, string PathB, long SizeA, long SizeB,
	long TicksA, long TicksB, string Verdict, string Reason) {
	public string NameA => Path.GetFileName(PathA);
	public string NameB => Path.GetFileName(PathB);
	public string Label => App.Lang["AiReview." + Verdict];

	internal bool IsCurrent() => Matches(PathA, SizeA, TicksA) && Matches(PathB, SizeB, TicksB);

	static bool Matches(string path, long size, long ticks) {
		try {
			var file = new FileInfo(path);
			return file.Exists && file.Length == size && file.LastWriteTimeUtc.Ticks == ticks;
		}
		catch (Exception e) when (FileAvailability.IsUnavailableException(e)) {
			return false;
		}
	}
}

[JsonSerializable(typeof(List<AiReview>))]
internal partial class AiReviewJsonContext : JsonSerializerContext { }

internal sealed class AiReviewCatalog {
	readonly Dictionary<string, List<AiReview>> byPath = new(PathComparer.ForCurrentPlatform);
	internal IReadOnlyList<AiReview> Records { get; }
	internal static string FilePath => Path.Combine(CoreUtils.CurrentFolder, "AIReviews.json");
	static readonly SemaphoreSlim probes = new(3);

	internal AiReviewCatalog(List<AiReview> records) {
		Records = records;
		var pairs = new HashSet<PathPair>();
		var ids = new HashSet<int>();
		foreach (var row in records) {
			if (row == null || !ids.Add(row.Id) || row.Id <= 0 || string.IsNullOrWhiteSpace(row.PathA) ||
				string.IsNullOrWhiteSpace(row.PathB) || PathComparer.ForCurrentPlatform.Equals(row.PathA, row.PathB) ||
				string.IsNullOrWhiteSpace(row.Reason) || row.SizeA < 0 || row.SizeB < 0 || row.TicksA <= 0 || row.TicksB <= 0 ||
				row.Verdict is not ("Identical" or "SameVideo" or "Strong" or "Related" or "Uncertain" or "Unrelated") ||
				!pairs.Add(new PathPair(row.PathA, row.PathB)))
				throw new InvalidDataException("Invalid AI review record.");
			Add(row.PathA, row);
			Add(row.PathB, row);
		}
	}

	void Add(string path, AiReview review) {
		if (!byPath.TryGetValue(path, out var list)) byPath.Add(path, list = new());
		list.Add(review);
	}

	internal static AiReviewCatalog Read(string file) {
		using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		return new(JsonSerializer.Deserialize(stream, AiReviewJsonContext.Default.ListAiReview)
			?? throw new InvalidDataException("Empty AI review data."));
	}

	internal List<AiReview>? Find(string path, IReadOnlyList<DuplicateItemVM> group) {
		if (!byPath.TryGetValue(path, out var candidates)) return null;
		var comparer = PathComparer.ForCurrentPlatform;
		var members = new Dictionary<string, long>(comparer);
		foreach (var row in group) members[row.ItemInfo.Path] = row.ItemInfo.SizeLong;
		List<AiReview>? matches = null;
		foreach (var pair in candidates) {
			if (!members.TryGetValue(pair.PathA, out long sizeA) || !members.TryGetValue(pair.PathB, out long sizeB)) continue;
			if (sizeA >= 0 && sizeA != pair.SizeA || sizeB >= 0 && sizeB != pair.SizeB) continue;
			(matches ??= new()).Add(pair);
		}
		return matches;
	}

	internal static async Task<bool> CheckAsync(AiReview review, CancellationToken token) {
		await probes.WaitAsync(token);
		try {
			return await Task.Run(review.IsCurrent, token);
		}
		finally { probes.Release(); }
	}

	internal static AiReviewBadge Describe(string path, List<AiReview> current, int total) {
		string kind = current.Count == 0 ? "Stale" :
			current.All(pair => pair.Verdict == current[0].Verdict) && current.Count == total
				? current[0].Verdict : "Mixed";
		string text = App.Lang["AiReview." + kind];
		if (total > 1) text = string.Format(App.Lang["DeepReview.Display.PairCount"], text, total);
		var details = current.Select(pair => {
			string other = PathComparer.ForCurrentPlatform.Equals(pair.PathA, path) ? pair.PathB : pair.PathA;
			return $"#{pair.Id}  {pair.Label}  ·  {other}{Environment.NewLine}{pair.Reason}";
		}).ToList();
		if (current.Count < total) details.Add(App.Lang["AiReview.Stale"]);
		var color = kind switch {
			"Identical" => Brushes.SeaGreen,
			"SameVideo" or "Strong" => Brushes.MediumSeaGreen,
			"Related" => Brushes.DodgerBlue,
			"Unrelated" => Brushes.OrangeRed,
			_ => Brushes.DarkGoldenrod
		};
		return new(text, string.Join(Environment.NewLine + Environment.NewLine, details), color);
	}
}
