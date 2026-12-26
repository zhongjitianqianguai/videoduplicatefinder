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

using System.Text;
using VDF.Core.FFTools;

namespace VDF.IntegrationTests.FFTools;

public sealed class MediaProbeFailureTests {
	[Theory]
	[InlineData("normal", 2)]
	[InlineData("indexed", 5)]
	[InlineData("declared_truncated", 0)]
	[InlineData("declared_disagrees", 0)]
	[InlineData("fragment_sample_spills", 0)]
	[InlineData("no_mvhd_edited", 0)]
	[InlineData("sample_spills", 0)]
	public void FallbackRequiresConsistentMediaAndTrackBoundaries(string fixture, int seconds) {
		var path = Path.Combine(AppContext.BaseDirectory, "TestData", "ProbeContainers", fixture + ".fixture");
		Assert.True(File.Exists(path));
		var info = IsoBmffMetadata.TryRead(path, CancellationToken.None);
		if (seconds == 0) Assert.Null(info);
		else {
			Assert.NotNull(info);
			Assert.Equal(TimeSpan.FromSeconds(seconds), info.Duration);
			Assert.Equal(320, Assert.Single(info.Streams).Width);
		}
	}

	[Fact]
	public void CachedListingWithRenamedAncestorDefersTheRemoval() {
		string root = Directory.CreateTempSubdirectory("vdf-path-").FullName;
		try {
			string sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
			var cache = new Dictionary<string, HashSet<string>>(VDF.Core.Utils.PathComparer.ForCurrentPlatform);
			Assert.False(VDF.Core.Utils.FileAvailability.Probe(Path.Combine(root, "missing.mp4"), cache));
			Directory.Move(sub, sub + "-moved");
			Assert.Null(VDF.Core.Utils.FileAvailability.Probe(Path.Combine(sub, "clip.mp4"), cache));
		}
		finally { Directory.Delete(root, true); }
	}

	[Fact]
	public void OrphanRecycleRecordRequiresBothItsNameAndFullLayout() {
		if (!OperatingSystem.IsWindows()) return;
		string directory = Directory.CreateTempSubdirectory("vdf-probe-").FullName;
		try {
			string path = Path.Combine(directory, "$Irecord.mp4");
			var name = Encoding.Unicode.GetBytes(@"C:\test\original.mp4" + '\0');
			using (var file = new BinaryWriter(File.Create(path))) {
				file.Write(2L);
				file.Write(125L);
				file.Write(DateTime.UtcNow.ToFileTimeUtc());
				file.Write(name.Length / 2);
				file.Write(name);
			}
			Assert.True(FFProbeEngine.IsRecycleBinInfo(path));
			File.AppendAllText(path, "x");
			Assert.False(FFProbeEngine.IsRecycleBinInfo(path));
		}
		finally { Directory.Delete(directory, recursive: true); }
	}
}
