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

using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests.Utils;

public sealed class IncrementalResultMergerTests {
	static readonly Guid G1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
	static readonly Guid G2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
	static readonly Guid CandidateGroup = Guid.Parse("99999999-9999-9999-9999-999999999999");

	[Fact]
	public void NoNewHit_PreservesCuratedRowsAndGroups() {
		var first = Item("old-a.mp4", G1);
		var second = Item("old-b.mp4", G1);

		var merged = IncrementalResultMerger.Merge(
			[first, second],
			Array.Empty<DuplicateItem>(),
			["new.mp4"]);

		Assert.Equal(new[] { "old-a.mp4", "old-b.mp4" }, merged.Items.Select(item => item.Path));
		Assert.All(merged.Items, item => Assert.Equal(G1, item.GroupId));
		Assert.Same(first, merged.Items[0]);
		Assert.Equal(0, merged.AddedRows);
		Assert.Equal(0, merged.RemovedRows);
		Assert.Equal(0, merged.NewGroups);
	}

	[Fact]
	public void NewItemMatchingOneCuratedGroup_IsAppendedToThatGroup() {
		var baseline = new[] { Item("old-a.mp4", G1), Item("old-b.mp4", G1) };
		var candidate = new[] { Item("old-a.mp4", CandidateGroup), Item("old-b.mp4", CandidateGroup), Item("new-a.mp4", CandidateGroup, 99) };

		var merged = IncrementalResultMerger.Merge(baseline, candidate, ["new-a.mp4"]);

		Assert.Equal(3, merged.Items.Count);
		Assert.All(merged.Items, item => Assert.Equal(G1, item.GroupId));
		Assert.Contains(merged.Items, item => item.Path == "new-a.mp4");
		Assert.Equal(1, merged.AddedRows);
		Assert.Equal(0, merged.RemovedRows);
		Assert.Equal(0, merged.NewGroups);
	}

	[Fact]
	public void ReviewedSubset_DoesNotRejoinAnUnverifiedOrExcludedEndpoint() {
		var baseline = new[] { Item("a.mp4", G1), Item("b.mp4", G1) };
		var raw = new[] { Item("a.mp4", CandidateGroup), Item("b.mp4", CandidateGroup), Item("c.mp4", CandidateGroup) };
		var reviewed = EquivalentPairFilter.Recluster(raw, new HashSet<PathPair> { new("a.mp4", "c.mp4") });

		var merged = IncrementalResultMerger.Merge(baseline, reviewed, ["c.mp4"]);

		Assert.Equal(4, merged.Items.Count);
		Assert.Equal(2, merged.Items.Count(item => item.GroupId == G1));
		Assert.Same(baseline[0], merged.Items.First(item => item.GroupId == G1));
		Assert.DoesNotContain(merged.Items.GroupBy(item => item.GroupId), group =>
			group.Any(item => item.Path == "b.mp4") && group.Any(item => item.Path == "c.mp4"));
		Assert.Contains(merged.Items.GroupBy(item => item.GroupId), group =>
			group.Any(item => item.Path == "a.mp4") && group.Any(item => item.Path == "c.mp4"));
	}

	[Fact]
	public void TwoNewItemsFormANewGroup() {
		var candidate = new[] {
			Item("new-b.mp4", CandidateGroup, 97),
			Item("new-a.mp4", CandidateGroup, 98),
		};

		var merged = IncrementalResultMerger.Merge(
			Array.Empty<DuplicateItem>(), candidate, ["new-a.mp4", "new-b.mp4"]);

		Assert.Equal(2, merged.Items.Count);
		Assert.Equal(1, merged.NewGroups);
		Assert.Equal(2, merged.AddedRows);
		Assert.Single(merged.Items.Select(item => item.GroupId).Distinct());
		Assert.Equal(new[] { "new-a.mp4", "new-b.mp4" }, merged.Items.Select(item => item.Path));
	}

	[Fact]
	public void NewItemBridgingTwoCuratedGroups_AddsOneVerifiedGroup() {
		var baseline = new[] {
			Item("old-a1.mp4", G1), Item("old-a2.mp4", G1),
			Item("old-b1.mp4", G2), Item("old-b2.mp4", G2),
		};
		var candidate = new[] {
			Item("old-a1.mp4", CandidateGroup),
			Item("old-b1.mp4", CandidateGroup),
			Item("new-bridge.mp4", CandidateGroup, 99),
		};

		var merged = IncrementalResultMerger.Merge(baseline, candidate, ["new-bridge.mp4"]);

		Assert.Equal(7, merged.Items.Count);
		Assert.Equal(1, merged.BridgedCandidateGroups);
		Assert.Equal(2, merged.MaxMatchedBaselineGroups);
		Assert.Equal(3, merged.RowsInSplitGroups);
		Assert.Equal(0, merged.RowsInExistingGroups);
		Assert.Single(merged.Items, item => item.Path == "new-bridge.mp4");
		Assert.Equal(2, merged.Items.Count(item => item.GroupId == G1));
		Assert.Equal(2, merged.Items.Count(item => item.GroupId == G2));
		Assert.Contains(merged.Items.GroupBy(item => item.GroupId), group =>
			group.Any(item => item.Path == "old-a1.mp4") && group.Any(item => item.Path == "old-b1.mp4"));
		Assert.DoesNotContain(merged.Items.GroupBy(item => item.GroupId), group =>
			group.Any(item => item.Path == "old-a2.mp4") && group.Any(item => item.Path == "old-b1.mp4"));
		Assert.DoesNotContain(merged.Items.GroupBy(item => item.GroupId), group =>
			group.Any(item => item.Path == "old-b2.mp4") && group.Any(item => item.Path == "new-bridge.mp4"));
		for (int left = 0; left < candidate.Length - 1; left++)
			for (int right = left + 1; right < candidate.Length; right++)
				Assert.Contains(merged.Items.GroupBy(item => item.GroupId), group =>
					group.Any(item => item.Path == candidate[left].Path) && group.Any(item => item.Path == candidate[right].Path));
	}

	[Fact]
	public void ThousandsOfDistinctOverlaps_AddOneGroupAndReplayWithoutGrowth() {
		const int anchors = 12;
		const int baselineGroups = 1 << anchors;
		string[] peers = Enumerable.Range(0, anchors).Select(i => $"peer-{i}.mp4").ToArray();
		var baseline = new List<DuplicateItem>();
		for (int mask = 0; mask < baselineGroups; mask++) {
			Guid id = Guid.NewGuid();
			baseline.Add(Item("anchor.mp4", id));
			baseline.Add(Item("outside-candidate.mp4", id));
			for (int bit = 0; bit < peers.Length; bit++)
				if ((mask & (1 << bit)) != 0)
					baseline.Add(Item(peers[bit], id));
		}
		var candidate = peers.Append("anchor.mp4").Append("added.mp4")
			.Select(path => Item(path, CandidateGroup)).ToArray();
		Guid duplicateGroup = Guid.NewGuid();
		var candidates = candidate.Concat(candidate.Select(item => item.CloneForGroup(duplicateGroup))).ToArray();

		var merged = IncrementalResultMerger.Merge(baseline, candidates, ["added.mp4"]);
		Assert.Equal(baselineGroups, merged.MaxMatchedBaselineGroups);
		Assert.Equal(candidate.Length, merged.AddedRows);
		Assert.Equal(baseline.Count + candidate.Length, merged.Items.Count);
		Assert.Single(merged.Items.Skip(baseline.Count).Select(row => row.GroupId).Distinct());
		Assert.Equal(baseline, merged.Items.Take(baseline.Count));

		var replay = IncrementalResultMerger.Merge(merged.Items, candidates, ["added.mp4"]);
		Assert.Equal(0, replay.NewGroups);
		Assert.Equal(merged.Items.Count, replay.Items.Count);
		Assert.Equal(Assert.Single(merged.Items, item => item.Path == "added.mp4").GroupId,
			Assert.Single(replay.Items, item => item.Path == "added.mp4").GroupId);
	}

	[Fact]
	public void MultipleFullyVerifiedGroups_ExtendsOnlyTheLargest() {
		var baseline = new[] {
			Item("a.mp4", G1), Item("b.mp4", G1),
			Item("a.mp4", G2), Item("b.mp4", G2), Item("c.mp4", G2),
		};
		var candidate = new[] { "a.mp4", "b.mp4", "c.mp4", "new.mp4" }
			.Select(path => Item(path, CandidateGroup)).ToArray();

		var merged = IncrementalResultMerger.Merge(baseline, candidate, ["new.mp4"]);
		Assert.Equal(1, merged.AddedRows);
		Assert.Equal(0, merged.NewGroups);
		Assert.Equal(G2, Assert.Single(merged.Items, item => item.Path == "new.mp4").GroupId);
		Assert.Equal(baseline, merged.Items.Take(baseline.Length));
	}

	[Fact]
	public void SubsetCandidateDoesNotLeaveAnExtraGroupOnReplay() {
		var candidates = new[] { "u.mp4", "x.mp4", "y.mp4" }.Select(path => Item(path, G1))
			.Concat(new[] { "u.mp4", "v.mp4", "x.mp4", "y.mp4" }.Select(path => Item(path, G2)))
			.ToArray();
		var merged = IncrementalResultMerger.Merge([], candidates, ["x.mp4", "y.mp4"]);
		Assert.Equal(4, merged.Items.Count);
		Guid group = Assert.Single(merged.Items.Select(item => item.GroupId).Distinct());

		var replay = IncrementalResultMerger.Merge(merged.Items, candidates, ["x.mp4", "y.mp4"]);
		Assert.Equal(4, replay.Items.Count);
		Assert.Equal(0, replay.NewGroups);
		Assert.All(replay.Items, item => Assert.Equal(group, item.GroupId));
	}

	[Fact]
	public void SharedAnchorInMultipleCuratedGroups_DoesNotCloneIdenticalSplitGroup() {
		var first = Item("anchor.mp4", G1);
		var second = Item("anchor.mp4", G2);
		var baseline = new[] { first, Item("old-a.mp4", G1), second, Item("old-b.mp4", G2) };
		var candidates = new[] { Item("anchor.mp4", CandidateGroup), Item("new.mp4", CandidateGroup) };

		var merged = IncrementalResultMerger.Merge(baseline, candidates, ["new.mp4"]);

		Assert.Equal(2, merged.MaxMatchedBaselineGroups);
		Assert.Equal(2, merged.AddedRows);
		Assert.Equal(2, merged.RowsInSplitGroups);
		Assert.Equal(1, merged.NewGroups);
		Assert.Contains(first, merged.Items);
		Assert.Contains(second, merged.Items);
	}

	[Fact]
	public void ChangedOldPath_IsRemovedThenAddedBackWithFreshMetadata() {
		var stale = Item("changed.mp4", G1, 10);
		var other = Item("other.mp4", G1, 10);
		var candidate = new[] {
			Item("changed.mp4", CandidateGroup, 99),
			Item("other.mp4", CandidateGroup, 99),
		};

		var merged = IncrementalResultMerger.Merge(
			[stale, other], candidate, ["changed.mp4"]);

		Assert.Equal(2, merged.Items.Count);
		Assert.DoesNotContain(stale, merged.Items);
		var replacement = Assert.Single(merged.Items, item => item.Path == "changed.mp4");
		Assert.Equal(99f, replacement.Similarity);
		Assert.Equal(G1, replacement.GroupId);
		Assert.Equal(1, merged.AddedRows);
		Assert.Equal(1, merged.RemovedRows);
	}

	[Fact]
	public void RemovedChangedPath_LeavesNoSingletonGroup() {
		var changed = Item("changed.mp4", G1);
		var other = Item("other.mp4", G1);

		var merged = IncrementalResultMerger.Merge([changed, other], [], ["changed.mp4"]);

		Assert.Empty(merged.Items);
		Assert.Equal(2, merged.RemovedRows);
	}

	[Fact]
	public void NewItemMatchingPreviouslyUniqueOldFile_CreatesNewGroup() {
		var candidate = new[] {
			Item("previously-unique.mp4", CandidateGroup),
			Item("new.mp4", CandidateGroup, 99),
		};

		var merged = IncrementalResultMerger.Merge(
			Array.Empty<DuplicateItem>(), candidate, ["new.mp4"]);

		Assert.Equal(2, merged.Items.Count);
		Assert.Contains(merged.Items, item => item.Path == "previously-unique.mp4");
		Assert.Contains(merged.Items, item => item.Path == "new.mp4");
		Assert.Single(merged.Items.Select(item => item.GroupId).Distinct());
		Assert.Equal(2, merged.AddedRows);
		Assert.Equal(1, merged.NewGroups);
	}

	[Fact]
	public void ExistingSingletonGroupsAreDropped() {
		var singleton = Item("only.mp4", G2);
		var baseline = new[] { Item("old-a.mp4", G1), Item("old-b.mp4", G1), singleton };

		var merged = IncrementalResultMerger.Merge(baseline, [], []);

		Assert.Equal(2, merged.Items.Count);
		Assert.DoesNotContain(merged.Items, item => item.Path == singleton.Path);
		Assert.Equal(1, merged.RemovedRows);
	}

	static DuplicateItem Item(string path, Guid groupId, float similarity = 95) => new() {
		Path = path,
		GroupId = groupId,
		Similarity = similarity,
		SizeLong = 1,
	};
}
