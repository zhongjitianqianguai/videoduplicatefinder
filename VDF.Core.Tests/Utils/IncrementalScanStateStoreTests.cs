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

namespace VDF.Core.Tests.Utils;

public sealed class IncrementalScanStateStoreTests {
	[Fact]
	public void SaveLoad_RoundTripsAndDeduplicatesPaths() {
		WithTempFolder(folder => {
			IncrementalScanStateStore.Save(folder,
				[Path.Combine(folder, "new.mp4"), Path.Combine(folder, "new.mp4")],
				[Path.Combine(folder, "removed.mp4")]);

			IncrementalScanState state = IncrementalScanStateStore.Load(folder);

			Assert.Single(state.ChangedPaths);
			Assert.Single(state.RemovedPaths);
			Assert.True(state.HasPendingWork);
			Assert.False(File.Exists(IncrementalScanStateStore.GetPath(folder) + ".tmp"));
		});
	}

	[Fact]
	public void SaveEmpty_RemovesCompletedState() {
		WithTempFolder(folder => {
			IncrementalScanStateStore.Save(folder, [Path.Combine(folder, "new.mp4")], []);
			Assert.True(IncrementalScanStateStore.Exists(folder));

			IncrementalScanStateStore.Save(folder, [], []);

			Assert.False(IncrementalScanStateStore.Exists(folder));
		});
	}

	[Fact]
	public void EnumerationMarker_SurvivesRestartUntilFileListIsDurable() {
		WithTempFolder(folder => {
			IncrementalScanStateStore.Save(folder, [], [], needsEnumeration: true);

			IncrementalScanState state = IncrementalScanStateStore.Load(folder);

			Assert.True(state.NeedsEnumeration);
			Assert.True(state.HasPendingWork);
			Assert.True(IncrementalScanStateStore.Exists(folder));

			IncrementalScanStateStore.Save(folder, [], []);

			Assert.False(IncrementalScanStateStore.Exists(folder));
		});
	}

	[Fact]
	public void LoadCorruptState_ReturnsEmptyAndReportsFailure() {
		WithTempFolder(folder => {
			File.WriteAllText(IncrementalScanStateStore.GetPath(folder), "{not-json");
			var messages = new List<string>();

			IncrementalScanState state = IncrementalScanStateStore.Load(folder, messages.Add);

			Assert.False(state.HasPendingWork);
			Assert.Single(messages);
			Assert.Contains("Failed to load", messages[0]);
		});
	}

	static void WithTempFolder(Action<string> action) {
		string folder = Path.Combine(Path.GetTempPath(), "VDF-incremental-state-tests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try {
			action(folder);
		}
		finally {
			Directory.Delete(folder, recursive: true);
		}
	}
}
