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

using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools;

public class BgraFrameExtractionCommandTests {
	[Fact]
	public void Arguments_UseOneConcatInputAndSingleThreadedDecoder() {
		IReadOnlyList<string> arguments = FfmpegEngine.BuildBgraFrameArguments(21, 160, 90);

		int inputIndex = Assert.Single(arguments.Select((value, index) => (value, index)),
			entry => entry.value == "-i").index;
		Assert.Equal("pipe:0", arguments[inputIndex + 1]);
		Assert.DoesNotContain("-ss", arguments);

		var threadValues = arguments.Select((value, index) => (value, index))
			.Where(entry => entry.value == "-threads")
			.Select(entry => arguments[entry.index + 1]);
		Assert.All(threadValues, value => Assert.Equal("1", value));
	}

	[Fact]
	public void ConcatScript_ContainsOneSerialWindowPerPosition() {
		var positions = Enumerable.Range(1, 21).Select(index => TimeSpan.FromSeconds(index * 2 / 22d)).ToList();

		string script = FfmpegEngine.BuildBgraConcatScript(@"C:\clips\owner's video.mp4", positions);

		Assert.StartsWith("ffconcat version 1.0\n", script, StringComparison.Ordinal);
		Assert.Equal(21, script.Split('\n').Count(line => line.StartsWith("file ", StringComparison.Ordinal)));
		Assert.Equal(21, script.Split('\n').Count(line => line.StartsWith("inpoint ", StringComparison.Ordinal)));
		Assert.Equal(21, script.Split('\n').Count(line => line == "duration 1.0000000"));
		Assert.Contains("owner'\\''s video.mp4", script, StringComparison.Ordinal);
	}

	[Fact]
	public void SerialFallbackArguments_UseExactlyOneInputAndOneFrame() {
		IReadOnlyList<string> arguments = FfmpegEngine.BuildSerialBgraFrameArguments(
			@"E:\clips\sample.ts", TimeSpan.FromSeconds(42.5), 160, 90);

		int inputIndex = Assert.Single(arguments.Select((value, index) => (value, index)),
			entry => entry.value == "-i").index;
		Assert.Equal(@"E:\clips\sample.ts", arguments[inputIndex + 1]);
		int framesIndex = Assert.Single(arguments.Select((value, index) => (value, index)),
			entry => entry.value == "-frames:v").index;
		Assert.Equal("1", arguments[framesIndex + 1]);
		Assert.Equal(2, arguments.Count(value => value == "-threads"));
		Assert.All(arguments.Select((value, index) => (value, index))
			.Where(entry => entry.value == "-threads"),
			entry => Assert.Equal("1", arguments[entry.index + 1]));
	}
}
