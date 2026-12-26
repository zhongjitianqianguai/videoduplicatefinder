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

using System.Collections.Concurrent;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public sealed class ImportResultFilterTests {
	sealed record Item(string Path, Guid GroupId);

	[Fact]
	public void IsBlackListed_UsesExactOrDescendantBoundaryAndIgnoresCase() {
		string root = Path.Combine(Path.GetTempPath(), "vdf-blacklist-root");

		Assert.True(ScanEngine.IsBlackListed(root, root.ToUpperInvariant()));
		Assert.True(ScanEngine.IsBlackListed(Path.Combine(root, "child"), root));
		Assert.True(ScanEngine.IsBlackListed(Path.Combine(root, ".hidden"), root));
		Assert.True(ScanEngine.IsBlackListed(root + Path.DirectorySeparatorChar, root));
		Assert.False(ScanEngine.IsBlackListed(root + "2", root));
	}

	[Fact]
	public void IsBlackListed_PreservesSegmentWildcardSemantics() {
		string folder = Path.Combine(Path.GetTempPath(), "vdf-wildcard", "clip.actors");
		Assert.Equal(OperatingSystem.IsWindows(),
			ScanEngine.IsBlackListed(folder, "*.ACTORS"));
		Assert.False(ScanEngine.IsBlackListed(
			Path.Combine(Path.GetTempPath(), "vdf-wildcard", "clip.mp4"), "*.actors"));
	}

	[Fact]
	public void FilterBlacklisted_IsFastAndDoesNotNeedFileProbes() {
		Guid groupId = Guid.NewGuid();
		int matcherCalls = 0;
		var result = ImportResultFilter.FilterBlacklisted(
			[new Item(Path.Combine(Path.GetTempPath(), "ignored", "video.mp4"), groupId)],
			[Path.Combine(Path.GetTempPath(), "ignored")],
			value => value.Path,
			value => value.GroupId,
			(_, _) => {
				matcherCalls++;
				return true;
			});

		Assert.Empty(result.Items);
		Assert.Equal(1, result.IgnoredRows);
		Assert.Equal(1, matcherCalls);
	}

	[Fact]
	public void FindMissingPathsByRoot_UsesOneSequentialWorkerPerRoot() {
		if (!OperatingSystem.IsWindows()) return;

		string[] paths = [
			@"D:\vdf-root-a-1.mp4", @"D:\vdf-root-a-2.mp4",
			@"E:\vdf-root-b-1.mp4", @"E:\vdf-root-b-2.mp4",
			@"G:\vdf-root-c-1.mp4", @"G:\vdf-root-c-2.mp4",
		];
		var active = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		var maximum = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		var seen = new ConcurrentDictionary<string, ConcurrentBag<string>>(StringComparer.OrdinalIgnoreCase);

		var result = ImportResultFilter.FindMissingPathsByRoot(
			paths,
			_ => true,
			path => {
				string root = Path.GetPathRoot(path)!;
				int now = active.AddOrUpdate(root, 1, (_, value) => value + 1);
				maximum.AddOrUpdate(root, now, (_, value) => Math.Max(value, now));
				seen.GetOrAdd(root, _ => new()).Add(path);
				Thread.Sleep(5);
				active.AddOrUpdate(root, 0, (_, value) => value - 1);
				return true;
			});

		Assert.Equal(6, result.PathsChecked);
		Assert.Equal(3, result.RootCount);
		Assert.Empty(result.MissingPaths);
		Assert.All(maximum.Values, value => Assert.Equal(1, value));
		Assert.All(seen.Values, value => Assert.Equal(2, value.Count));
	}

	[Fact]
	public void Filter_RootUnavailableKeepsRowsAndDoesNotProbeFiles() {
		var item = new Item(Path.Combine(Path.GetTempPath(), "offline", "video.mp4"), Guid.NewGuid());
		int fileProbeCalls = 0;

		var result = ImportResultFilter.Filter(
			[item],
			Array.Empty<string>(),
			value => value.Path,
			value => value.GroupId,
			(_, _) => false,
			_ => false,
			_ => { fileProbeCalls++; return false; });

		Assert.Single(result.Items);
		Assert.Equal(0, result.MissingRows);
		Assert.Equal(1, result.UnavailableRoots);
		Assert.Equal(0, fileProbeCalls);
	}

	[Fact]
	public void Filter_MissingRowIsRemovedAndNewSingletonGroupIsDropped() {
		Guid groupId = Guid.NewGuid();
		var items = new[] {
			new Item(Path.Combine(Path.GetTempPath(), "present.mp4"), groupId),
			new Item(Path.Combine(Path.GetTempPath(), "missing.mp4"), groupId),
		};

		var result = ImportResultFilter.Filter(
			items,
			Array.Empty<string>(),
			value => value.Path,
			value => value.GroupId,
			(_, _) => false,
			_ => true,
			path => !path.EndsWith("missing.mp4", StringComparison.Ordinal));

		Assert.Empty(result.Items);
		Assert.Equal(1, result.MissingRows);
		Assert.Equal(1, result.MissingPaths);
		Assert.Equal(1, result.SingletonRowsRemoved);
	}

	[Fact]
	public void Filter_FiveItemGroupWithTwoMissingRowsKeepsThree() {
		Guid groupId = Guid.NewGuid();
		var items = Enumerable.Range(1, 5)
			.Select(index => new Item(Path.Combine(Path.GetTempPath(), $"vdf-group-{index}.mp4"), groupId))
			.ToList();
		var missing = items.Skip(3).Select(item => item.Path).ToHashSet(PathComparer.ForCurrentPlatform);

		var result = ImportResultFilter.Filter(
			items,
			Array.Empty<string>(),
			value => value.Path,
			value => value.GroupId,
			(_, _) => false,
			_ => true,
			path => !missing.Contains(path));

		Assert.Equal(3, result.Items.Count);
		Assert.Equal(2, result.MissingRows);
		Assert.Equal(2, result.MissingPaths);
		Assert.Equal(0, result.SingletonRowsRemoved);
	}
}
