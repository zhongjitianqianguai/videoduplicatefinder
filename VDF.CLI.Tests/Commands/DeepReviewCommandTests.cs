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

using VDF.CLI.Commands;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Commands;

public class DeepReviewCommandTests {
	[Fact]
	public void CollectCandidatePairs_EnumeratesEveryUniqueVideoEdge() {
		var groupId = Guid.NewGuid();
		var first = Video(groupId, @"E:\video-a.mp4");
		var second = Video(groupId, @"E:\video-b.mp4");
		var third = Video(groupId, @"G:\video-c.mp4");
		var image = new DuplicateItem {
			GroupId = groupId,
			Path = @"E:\poster.jpg",
			IsImage = true
		};

		var candidates = DeepReviewCommand.CollectCandidatePairs([
			first, second, third, image, Video(groupId, first.Path)
		]);

		Assert.Equal(3, candidates.Count);
		Assert.All(candidates, candidate => Assert.Equal(groupId, candidate.GroupId));
		Assert.Contains(candidates, candidate => candidate.Pair == new PathPair(first.Path, second.Path));
		Assert.Contains(candidates, candidate => candidate.Pair == new PathPair(first.Path, third.Path));
		Assert.Contains(candidates, candidate => candidate.Pair == new PathPair(second.Path, third.Path));
		Assert.DoesNotContain(candidates, candidate => candidate.First.IsImage || candidate.Second.IsImage);
	}

	[Fact]
	public void CollectCandidatePairs_DeduplicatesPairRepeatedAcrossGroups() {
		var firstGroup = Guid.NewGuid();
		var secondGroup = Guid.NewGuid();
		string pathA = @"E:\a.mp4";
		string pathB = @"E:\b.mp4";
		var candidates = DeepReviewCommand.CollectCandidatePairs([
			Video(firstGroup, pathA),
			Video(firstGroup, pathB),
			Video(firstGroup, @"E:\c.mp4"),
			Video(secondGroup, pathB),
			Video(secondGroup, pathA),
			Video(secondGroup, @"G:\d.mp4")
		]);

		Assert.Equal(5, candidates.Count);
		DeepReviewPairCandidate repeated = Assert.Single(candidates, candidate =>
			candidate.Pair == new PathPair(pathA, pathB));
		Assert.Equal(firstGroup, repeated.GroupId);
		Assert.Equal(pathA, repeated.First.Path);
		Assert.Equal(pathB, repeated.Second.Path);
	}

	static DuplicateItem Video(Guid groupId, string path) => new() {
		GroupId = groupId,
		Path = path,
		IsImage = false
	};
}
