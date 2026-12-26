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

using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public class GeneratedFramesFilterTests {
	[Theory]
	[InlineData("clip_frames.mp4")]
	[InlineData("clip_FRAMES.MP4")]
	[InlineData(@"C:\videos\clip_FrAmEs.Mp4")]
	public void IsGeneratedFramesVideo_MatchesSuffixIgnoringCase(string path) {
		Assert.True(GeneratedFramesFilter.IsGeneratedFramesVideo(path));
	}

	[Theory]
	[InlineData("clip_frames.mp4.bak")]
	[InlineData("clip_frame.mp4")]
	[InlineData("clip_frames.mkv")]
	[InlineData("frames.mp4")]
	public void IsGeneratedFramesVideo_DoesNotMatchSimilarNames(string path) {
		Assert.False(GeneratedFramesFilter.IsGeneratedFramesVideo(path));
	}

	[Fact]
	public void RemoveGeneratedFrames_DropsOnlyAffectedSingletonGroups() {
		Guid affectedSingleton = Guid.NewGuid();
		Guid affectedPair = Guid.NewGuid();
		Guid unaffectedSingleton = Guid.NewGuid();
		var items = new[] {
			(affectedSingleton, "one_frames.mp4"),
			(affectedSingleton, "one.mp4"),
			(affectedPair, "two_frames.mp4"),
			(affectedPair, "two.mp4"),
			(affectedPair, "two-copy.mp4"),
			(unaffectedSingleton, "keep.mp4")
		};

		var result = GeneratedFramesFilter.RemoveGeneratedFramesAndAffectedSingletonGroups(
			items,
			item => item.Item2,
			item => item.Item1,
			excludeGeneratedFrames: true);

		Assert.Equal(3, result.Count);
		Assert.DoesNotContain(result, item => item.Item2.EndsWith("_frames.mp4", StringComparison.OrdinalIgnoreCase));
		Assert.Contains(result, item => item.Item1 == affectedPair && item.Item2 == "two.mp4");
		Assert.Contains(result, item => item.Item1 == affectedPair && item.Item2 == "two-copy.mp4");
		Assert.Contains(result, item => item.Item1 == unaffectedSingleton && item.Item2 == "keep.mp4");
	}

	[Fact]
	public void RemoveGeneratedFrames_DisabledLeavesItemsUnchanged() {
		var items = new[] {
			(Guid.NewGuid(), "clip_frames.mp4"),
			(Guid.NewGuid(), "other.mp4")
		};

		var result = GeneratedFramesFilter.RemoveGeneratedFramesAndAffectedSingletonGroups(
			items,
			item => item.Item2,
			item => item.Item1,
			excludeGeneratedFrames: false);

		Assert.Equal(items, result);
	}
}
