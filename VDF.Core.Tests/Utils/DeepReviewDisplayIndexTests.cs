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
using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public class DeepReviewDisplayIndexTests {
	[Fact]
	public void Summarize_TwoItemGroup_ReturnsEquivalentConfidence() {
		DeepReviewDisplayIndex index = Read(Equivalent(@"E:\a.mp4", @"E:\b.mp4", 0.987));

		DeepReviewItemDisplaySummary? summary = index.Summarize(@"E:\a.mp4",
			new HashSet<string>([@"E:\a.mp4", @"E:\b.mp4"], StringComparer.OrdinalIgnoreCase));

		Assert.NotNull(summary);
		Assert.Equal(DeepReviewDisplayKind.Equivalent, summary.Kind);
		Assert.Equal(0.987, summary.Confidence);
		Assert.Single(summary.Pairs);
		Assert.Equal(@"E:\b.mp4", summary.Pairs[0].OtherPath(@"E:\a.mp4"));
		Assert.Contains(new PathPair(@"E:\a.mp4", @"E:\b.mp4"), index.EquivalentPairs);
	}

	[Fact]
	public void Summarize_MixedMultiItemGroup_DoesNotInventOneScore() {
		DeepReviewDisplayIndex index = Read(
			Equivalent(@"E:\a.mp4", @"E:\b.mp4", 0.98),
			Unrelated(@"E:\a.mp4", @"E:\c.mp4", 0.96));

		DeepReviewItemDisplaySummary? mixed = index.Summarize(@"E:\a.mp4",
			new HashSet<string>([@"E:\a.mp4", @"E:\b.mp4", @"E:\c.mp4"], StringComparer.OrdinalIgnoreCase));
		DeepReviewItemDisplaySummary? filtered = index.Summarize(@"E:\a.mp4",
			new HashSet<string>([@"E:\a.mp4", @"E:\b.mp4"], StringComparer.OrdinalIgnoreCase));

		Assert.NotNull(mixed);
		Assert.Equal(DeepReviewDisplayKind.Mixed, mixed.Kind);
		Assert.Null(mixed.Confidence);
		Assert.Equal(2, mixed.Pairs.Count);
		Assert.Single(index.EquivalentPairs);
		Assert.DoesNotContain(new PathPair(@"E:\a.mp4", @"E:\c.mp4"), index.EquivalentPairs);
		Assert.NotNull(filtered);
		Assert.Equal(DeepReviewDisplayKind.Equivalent, filtered.Kind);
		Assert.Equal(0.98, filtered.Confidence);
	}

	[Fact]
	public void ReadJsonLines_UnavailableBecomesManualAndMalformedLineIsSkipped() {
		DeepReviewDisplayIndex index = Read(
			"{not-json}",
			"[]",
			"""{"PathA":"E:\\a.mp4","PathB":"E:\\b.mp4","Status":"unavailable","Review":{"Confidence":0.999,"Reason":"Stale partial evidence."},"EffectiveRelation":"Unknown","EffectiveDisposition":"ManualReview","AppliedAsExclusion":false,"FailureReason":"Video file not found."}""");

		DeepReviewItemDisplaySummary? summary = index.Summarize(@"E:\a.mp4",
			new HashSet<string>([@"E:\a.mp4", @"E:\b.mp4"], StringComparer.OrdinalIgnoreCase));

		Assert.Equal(1, index.RecordCount);
		Assert.Equal(2, index.SkippedRecords);
		Assert.NotNull(summary);
		Assert.Equal(DeepReviewDisplayKind.ManualReview, summary.Kind);
		Assert.Null(summary.Confidence);
		Assert.Null(summary.Pairs[0].Confidence);
		Assert.Contains("not found", summary.Pairs[0].Reason, StringComparison.OrdinalIgnoreCase);
	}

	static DeepReviewDisplayIndex Read(params string[] lines) {
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
		return DeepReviewDisplayIndex.ReadJsonLines(stream);
	}

	static string Equivalent(string pathA, string pathB, double confidence) => $$"""
		{"PathA":"{{Escape(pathA)}}","PathB":"{{Escape(pathB)}}","Status":"completed","Review":{"Confidence":{{confidence}},"Reason":"Strong aligned anchors."},"EffectiveRelation":"SameTimeline","EffectiveDisposition":"Equivalent","AppliedAsExclusion":false,"ExclusionDecisionReason":"Not excluded."}
		""";

	static string Unrelated(string pathA, string pathB, double confidence) => $$"""
		{"PathA":"{{Escape(pathA)}}","PathB":"{{Escape(pathB)}}","Status":"completed","Review":{"Confidence":{{confidence}},"Reason":"No structural anchors."},"EffectiveRelation":"Unrelated","EffectiveDisposition":"Unrelated","AppliedAsExclusion":false,"ExclusionDecisionReason":"Suppressed for this fixture."}
		""";

	static string Escape(string value) => value.Replace("\\", "\\\\");
}
