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

using VDF.CLI.Output;

namespace VDF.CLI.Tests.Output;

public sealed class QueueSourceAvailabilityTests : IDisposable {
	readonly string _directory = Path.Combine(Path.GetTempPath(), $"vdf-source-probe-{Guid.NewGuid():N}");

	public QueueSourceAvailabilityTests() => Directory.CreateDirectory(_directory);

	[Fact]
	public void Get_ExistingFileIsPresent_AndMissingChildIsConfirmedOnlyAfterEnumeration() {
		string presentPath = Path.Combine(_directory, "present.mp4");
		File.WriteAllText(presentPath, "source");
		var cache = new QueueSourceAvailabilityCache();

		Assert.Equal(QueueSourceAvailability.Present, cache.Get(presentPath));
		Assert.Equal(QueueSourceAvailability.ConfirmedMissing,
			cache.Get(Path.Combine(_directory, "missing.mp4")));
		Assert.Equal(QueueSourceAvailability.ConfirmedMissing,
			cache.Get(Path.Combine(_directory, "missing-directory", "nested.mp4")));
	}

	[Fact]
	public void Get_RelativePathIsUnavailable_AndInjectedUnavailableResultIsCached() {
		Assert.Equal(QueueSourceAvailability.Unavailable,
			new QueueSourceAvailabilityCache(_ => QueueSourceAvailability.Present).Get("relative.mp4"));

		string path = Path.Combine(_directory, "inaccessible.mp4");
		int probeCount = 0;
		var cache = new QueueSourceAvailabilityCache(_ => {
			probeCount++;
			return QueueSourceAvailability.Unavailable;
		});
		Assert.Equal(QueueSourceAvailability.Unavailable, cache.Get(path));
		Assert.Equal(QueueSourceAvailability.Unavailable, cache.Get(path));
		Assert.Equal(1, probeCount);
	}

	public void Dispose() {
		if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
	}
}
