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

using BenchmarkDotNet.Attributes;
using VDF.Core;

namespace VDF.Benchmarks.Micro;

/// <summary>
/// Measures the binary-search and span-slice used when an incremental scan
/// compares an entry with later candidates. This is intentionally in-memory so
/// a regression in the candidate index is visible without FFmpeg or disk I/O.
/// </summary>
[MemoryDiagnoser]
public class ComparisonCandidatesBench {
	ScanEngine.ComparisonCandidates _candidates = null!;
	int[] _indices = null!;
	int _cursor;

	[Params(1024, 8192)]
	public int CandidateCount { get; set; }

	[GlobalSetup]
	public void Setup() {
		_candidates = new ScanEngine.ComparisonCandidates();
		for (int i = 0; i < CandidateCount; i++)
			_candidates.Add(new FileEntry { compareIndex = i }, i % 16 == 0);
		_indices = Enumerable.Range(0, CandidateCount).ToArray();
		_cursor = 0;
	}

	[Benchmark(Baseline = true)]
	public int AfterAll() {
		int index = _indices[_cursor++ & (_indices.Length - 1)];
		return _candidates.After(index, changedOnly: false).Length;
	}

	[Benchmark]
	public int AfterChangedOnly() {
		int index = _indices[_cursor++ & (_indices.Length - 1)];
		return _candidates.After(index, changedOnly: true).Length;
	}
}
