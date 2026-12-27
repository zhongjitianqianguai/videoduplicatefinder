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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using VDF.Core.ViewModels;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class ScanPublicationRegressionTests {
	[Fact]
	public void DetachedRowsKeepInterleavedOverlapsIndependentAndWiredOnce() {
		Guid first = Guid.NewGuid(), second = Guid.NewGuid();
		var pivot = new DuplicateItem { Path = "pivot", GroupId = first, SizeLong = 30, Similarity = 97 };
		DuplicateItem[] matches = [
			pivot,
			new() { GroupId = second, Path = "other", SizeLong = 6 },
			new() { GroupId = first, Path = "peer", SizeLong = 4 },
			pivot.CloneForGroup(second)
		];
		var rows = MainWindowVM.CreateScanRows(matches);
		Assert.Equal(matches.Length, rows.Count);
		for (int i = 0; i < matches.Length; i++) {
			Assert.Same(matches[i], rows[i].ItemInfo);
			Assert.Single(matches[i].ThumbnailsUpdated!.GetInvocationList());
		}
		rows[0].Checked = true;
		Assert.False(rows[3].Checked);
		Assert.Equal(first, rows[0].ItemInfo.GroupId);
		Assert.Equal(second, rows[3].ItemInfo.GroupId);
		Assert.Empty(MainWindowVM.CreateScanRows([]));
	}

	[Fact]
	public void SinglePassSavingsMatchesSumMinusMaximumAcrossGroupsAndInputOrders() {
		var random = new Random(401);
		var groups = Enumerable.Range(0, 71).Select(_ => Guid.NewGuid()).ToArray();
		var samples = Enumerable.Range(0, 8192)
			.Select(i => (Id: groups[i % groups.Length], Size: random.NextInt64(-10, 50) * 1024 * 1024 * 1024))
			.ToArray();
		long reference = samples.GroupBy(r => r.Id).Sum(group =>
			group.Sum(r => Math.Max(0, r.Size)) - group.Max(r => Math.Max(0, r.Size)));
		foreach (var order in new[] { samples, samples.OrderBy(x => x.Size).ToArray(), samples.OrderByDescending(x => x.Size).ToArray() }) {
			var largest = new Dictionary<Guid, long>();
			Assert.Equal(reference, order.Sum(r => MainWindowVM.AddToSavings(largest, r.Id, Math.Max(0, r.Size))));
			Assert.Equal(groups.Length, largest.Count);
		}
	}
}
