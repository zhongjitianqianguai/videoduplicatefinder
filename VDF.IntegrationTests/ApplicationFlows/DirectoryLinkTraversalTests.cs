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

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class DirectoryLinkTraversalTests : IDisposable {
	readonly DirectoryInfo area = Directory.CreateTempSubdirectory("vdf-directory-links-");
	readonly List<string> links = new();

	public void Dispose() {
		// Detach the aliases before cleaning the isolated tree.
		foreach (string link in links) Directory.Delete(link);
		area.Delete(true);
	}

	[Fact]
	public void BranchOnlyRejectsKnownAncestors_UnknownIdentityIsNotTreatedAsAbsent() {
		var root = area.CreateSubdirectory("root");
		var outside = area.CreateSubdirectory("outside");
		var rootId = new HardLinkUtils.DirectoryIdentity(1, 10);
		var outsideId = new HardLinkUtils.DirectoryIdentity(1, 20);
		var first = new FileUtils.DirectoryBranch(root, null, rootId);
		var parent = new FileUtils.DirectoryBranch(outside, first, outsideId);
		Assert.False(parent.ReturnsToAncestor());
		Assert.True(new FileUtils.DirectoryBranch(outside.CreateSubdirectory("reentry"), parent, rootId).ReturnsToAncestor());
		Assert.False(new FileUtils.DirectoryBranch(outside.CreateSubdirectory("other"), parent,
			new HardLinkUtils.DirectoryIdentity(2, 10)).ReturnsToAncestor());
		Assert.Null(new FileUtils.DirectoryBranch(outside.CreateSubdirectory("unresolved"), parent, null).ReturnsToAncestor());
		Assert.True(new FileUtils.DirectoryBranch(root, parent, null).ReturnsToAncestor());
		Assert.Null(HardLinkUtils.TryGetDirectoryIdentity(Path.Combine(area.FullName, "missing")));
	}

	void Link(DirectoryInfo folder, string name, DirectoryInfo target) {
		string path = Path.Combine(folder.FullName, name);
		try {
			Directory.CreateSymbolicLink(path, target.FullName);
			links.Add(path);
		}
		catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException ||
			ex is IOException && OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314) {
			Skip.If(true, $"Directory symlinks unavailable: {ex.Message}");
		}
	}

	[SkippableFact]
	public void Traversal_ReturnThroughOrdinaryChildStopsAtRoot_SiblingAliasesRemainVisible() {
		var root = area.CreateSubdirectory("A");
		var sibling = area.CreateSubdirectory("B");
		File.WriteAllText(Path.Combine(root.FullName, "root.mp4"), "");
		File.WriteAllText(Path.Combine(sibling.FullName, "peer.mp4"), "");
		Link(root, "up", area);
		Link(root, "back", root);
		Link(root, "alias", sibling);

		string[] Scan(bool ignoreLinks, bool recursive) => FileUtils.EnumerateFilesRecursive(
			root.FullName, false, ignoreLinks, recursive, false, [], default)
			.Take(8).Select(file => Path.GetRelativePath(root.FullName, file.FullName)).Order().ToArray();

		Assert.Equal(new[] { "root.mp4" }, Scan(true, true));
		Assert.Equal(new[] { "root.mp4" }, Scan(false, false));
		var expected = new[] { "root.mp4", Path.Combine("up", "B", "peer.mp4"), Path.Combine("alias", "peer.mp4") };
		Assert.Equal(expected.Order().ToArray(), Scan(false, true));

		// Simulate a provider returning no physical IDs. An exact link target
		// still proves the return; a sibling alias must continue to be visited.
		var first = new FileUtils.DirectoryBranch(root, null, null);
		var up = new FileUtils.DirectoryBranch(new DirectoryInfo(Path.Combine(root.FullName, "up")), first, null);
		Assert.Null(up.ReturnsToAncestor());
		var back = new DirectoryInfo(Path.Combine(root.FullName, "up", "A"));
		Assert.True(new FileUtils.DirectoryBranch(back, up, null).ReturnsToAncestor());
		var alias = new DirectoryInfo(Path.Combine(root.FullName, "alias"));
		Assert.Null(new FileUtils.DirectoryBranch(alias, first, null).ReturnsToAncestor());
	}
}
