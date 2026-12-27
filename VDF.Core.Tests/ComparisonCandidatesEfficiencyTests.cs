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

using VDF.Core;

namespace VDF.Core.Tests;

public sealed class ComparisonCandidatesEfficiencyTests {
	[Fact]
	public void After_ReturnsCorrectSuffixWithoutPerCallAllocation() {
		var candidates = new ScanEngine.ComparisonCandidates();
		const int count = 16_384;
		for (int i = 0; i < count; i++)
			candidates.Add(new FileEntry { compareIndex = i }, i % 16 == 0);

		// Warm the JIT and make sure both spans are materialized before measuring.
		Assert.Equal(count / 16 - 1, candidates.After(0, changedOnly: true).Length);
		Assert.Equal(count - 1, candidates.After(0, changedOnly: false).Length);

		long before = GC.GetAllocatedBytesForCurrentThread();
		long checksum = 0;
		for (int i = 0; i < 100_000; i++) {
			checksum += candidates.After(i % count, changedOnly: (i & 1) == 0).Length;
		}
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.True(checksum > 0);
		Assert.True(allocated < 1024, $"After allocated {allocated} bytes for 100,000 calls");
	}
}
