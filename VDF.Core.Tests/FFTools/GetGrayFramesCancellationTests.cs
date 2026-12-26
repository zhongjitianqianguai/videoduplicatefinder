// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools;

public class GetGrayFramesCancellationTests {
	[Fact]
	public void GetGrayFrames_AlreadyCanceled_ThrowsBeforeReturningEmptyResult() {
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();

		Assert.ThrowsAny<OperationCanceledException>(() =>
			FfmpegEngine.GetGrayFrames("unused.mp4", Array.Empty<double>(), false, cancellation.Token));
	}

	[Fact]
	public void GetGrayFrames_DefaultTokenKeepsExistingCallShape() =>
		Assert.Empty(FfmpegEngine.GetGrayFrames("unused.mp4", Array.Empty<double>(), false));
}
