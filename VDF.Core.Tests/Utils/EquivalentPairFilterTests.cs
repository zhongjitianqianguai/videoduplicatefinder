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

public sealed class EquivalentPairFilterTests {
	static readonly Guid Group = Guid.Parse("11111111-1111-1111-1111-111111111111");

	[Fact]
	public void OnlyEquivalentPair_IsRetained() {
		var items = new[] { Item("a"), Item("b"), Item("c") };

		List<DuplicateItem> result = EquivalentPairFilter.Recluster(items,
			new HashSet<PathPair> { new("a", "b") });

		Assert.Equal(new[] { "a", "b" }, result.Select(item => item.Path).Order());
		Assert.Single(result.Select(item => item.GroupId).Distinct());
	}

	[Fact]
	public void MissingTransitiveEdge_DoesNotCreateThreeItemGroup() {
		var items = new[] { Item("a"), Item("b"), Item("c") };

		List<DuplicateItem> result = EquivalentPairFilter.Recluster(items,
			new HashSet<PathPair> { new("a", "b"), new("b", "c") });

		Assert.Equal(4, result.Count);
		Assert.Equal(2, result.Select(item => item.GroupId).Distinct().Count());
		Assert.DoesNotContain(result.GroupBy(item => item.GroupId), group => group.Count() == 3);
	}

	[Fact]
	public void AllEquivalentEdges_PreserveOriginalGroup() {
		var items = new[] { Item("a"), Item("b"), Item("c") };
		var pairs = new HashSet<PathPair> { new("a", "b"), new("a", "c"), new("b", "c") };

		List<DuplicateItem> result = EquivalentPairFilter.Recluster(items, pairs);

		Assert.Equal(3, result.Count);
		Assert.All(result, item => Assert.Equal(Group, item.GroupId));
	}

	[Fact]
	public void NoEquivalentEdges_RemovesWholeRawGroup() {
		Assert.Empty(EquivalentPairFilter.Recluster([Item("a"), Item("b")], new HashSet<PathPair>()));
	}

	static DuplicateItem Item(string path) => new() { Path = path, GroupId = Group, Similarity = 97 };
}
