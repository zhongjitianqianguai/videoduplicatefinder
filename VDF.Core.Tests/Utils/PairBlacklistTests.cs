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

using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public class PairBlacklistTests {
	[Fact]
	public void PathPair_IsUnordered() {
		var pairs = new HashSet<PathPair> { new("a", "b") };

		Assert.Contains(new PathPair("b", "a"), pairs);
	}

	[Fact]
	public async Task Store_RoundTripsPairsAndDeduplicatesReverseOrder() {
		string path = Path.Combine(Path.GetTempPath(), $"vdf-pairs-{Guid.NewGuid():N}.json");
		try {
			await PairBlacklistStore.SaveAsync(path, [new("a", "b"), new("b", "a"), new("c", "d")]);

			var loaded = PairBlacklistStore.Load(path);

			Assert.Equal(2, loaded.Count);
			Assert.Contains(new PathPair("a", "b"), loaded);
			Assert.Contains(new PathPair("d", "c"), loaded);
		}
		finally {
			try { File.Delete(path); } catch { }
		}
	}

	[Fact]
	public async Task StrictLoad_ThrowsWithoutMovingCorruptSource() {
		string path = Path.Combine(Path.GetTempPath(), $"vdf-pairs-corrupt-{Guid.NewGuid():N}.json");
		try {
			await File.WriteAllTextAsync(path, "{not-json");

			Assert.ThrowsAny<Exception>(() => PairBlacklistStore.LoadStrict(path));
			Assert.True(File.Exists(path));
			Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!,
				Path.GetFileName(path) + ".corrupt-*"));
		}
		finally {
			try { File.Delete(path); } catch { }
		}
	}

	[Fact]
	public void Components_PreserveRealSubPairWhenOtherEdgesAreBlacklisted() {
		string[] paths = ["a", "b", "c", "d", "e"];
		var blacklist = new HashSet<PathPair>();
		for (int i = 0; i < paths.Length; i++) {
			for (int j = i + 1; j < paths.Length; j++) {
				if (paths[i] == "a" && paths[j] == "b") continue;
				blacklist.Add(new PathPair(paths[i], paths[j]));
			}
		}

		var components = PairBlacklistFilter.ComputeCompatibleGroups(paths, blacklist);

		Assert.Contains(components, component => component.SequenceEqual([0, 1]));
		Assert.Equal(3, components.Count(component => component.Count == 1));
	}

	[Fact]
	public void CompatibleGroups_OneFalseEdgeNeverCoexistsButPreservesOtherPairs() {
		string[] paths = ["a", "b", "c"];
		var blacklist = new HashSet<PathPair> { new("a", "b") };

		var components = PairBlacklistFilter.ComputeCompatibleGroups(paths, blacklist);

		Assert.Equal(2, components.Count);
		Assert.Contains(components, component => component.SequenceEqual([0, 2]));
		Assert.Contains(components, component => component.SequenceEqual([1, 2]));
		Assert.DoesNotContain(components, component => component.Contains(0) && component.Contains(1));
	}

	[Theory]
	[InlineData(@"D:\media\movie.mp4", @"D:\media\movie.lada.mp4")]
	[InlineData(@"D:\media\movie.MP4", @"E:\processed\MOVIE.LADA.mp4")]
	public void RetentionVariant_LadaSuffixKeepsBothVersions(string original, string processed) {
		Assert.True(RetentionVariantPairFilter.ShouldKeepBoth(original, processed));
		Assert.True(RetentionVariantPairFilter.ShouldKeepBoth(processed, original));

		var components = PairBlacklistFilter.ComputeCompatibleGroups(
			[original, processed], new HashSet<PathPair>());
		Assert.Equal(2, components.Count);
		Assert.All(components, component => Assert.Single(component));
	}

	[Theory]
	[InlineData("movie.mp4", "other.lada.mp4")]
	[InlineData("movie.mp4", "movie.lada.mkv")]
	[InlineData("movie.mp4", "movie-lada.mp4")]
	[InlineData("movie.lada.mp4", "movie.lada.mp4")]
	public void RetentionVariant_DoesNotBroadlyMatchLadaText(string first, string second) {
		Assert.False(RetentionVariantPairFilter.ShouldKeepBoth(first, second));
	}

	[Fact]
	public void RetentionVariant_OnlyDisconnectsOriginalFromLadaInMixedGroup() {
		string[] paths = ["movie.mp4", "movie.lada.mp4", "other-copy.mp4"];

		var components = PairBlacklistFilter.ComputeCompatibleGroups(paths, new HashSet<PathPair>());

		Assert.Equal(2, components.Count);
		Assert.Contains(components, component => component.SequenceEqual([0, 2]));
		Assert.Contains(components, component => component.SequenceEqual([1, 2]));
	}
}
