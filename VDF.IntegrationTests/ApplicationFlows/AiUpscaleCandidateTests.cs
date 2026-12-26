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
using VDF.Core.ViewModels;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class AiUpscaleCandidateTests {
	static DuplicateItemVM Video(string path, string frameSize) => new(new DuplicateItem {
		Path = path, Duration = TimeSpan.FromSeconds(60), FrameSize = frameSize
	});

	[Fact]
	public void CandidateProbeStopsAfterFirstAndEnumerationPreservesExclusions() {
		var low = Video("a.mp4", "1280x720");
		var high = Video("b.mp4", "2560x1440");
		var other = Video("c.mp4", "2560x1440");
		var analyzed = new HashSet<PathPair>();
		// Reaching the sentinel would show that probing still materializes all pairs.
		Assert.True(MainWindowVM.UndetectedAiUpscaleCandidates([low, high, null!], analyzed).Any());
		var candidates = MainWindowVM.UndetectedAiUpscaleCandidates([low, high, other], analyzed);
		Assert.Equal(new[] { high, other }, candidates.Select(pair => pair.Second));
		analyzed.Add(new PathPair("b.mp4", "a.mp4"));
		Assert.Same(other, Assert.Single(candidates).Second);
		other.ItemInfo.AiUpscaleSourcePath = "a.mp4";
		Assert.Empty(candidates);
	}

	[Fact]
	public void CandidateEnumerationCanBeStoppedBetweenRows() {
		var low = Video("a.mp4", "1280x720");
		var high = Video("b.mp4", "2560x1440");
		using var source = new CancellationTokenSource();
		source.Cancel();
		var candidates = MainWindowVM.UndetectedAiUpscaleCandidates([low, high], [], source.Token);
		Assert.Throws<OperationCanceledException>(() => candidates.ToList());
	}
}
