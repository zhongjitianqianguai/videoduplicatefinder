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

namespace VDF.Core.Tests.Utils;

public sealed class LinkReplacementTests : IDisposable {
	readonly string directory = Path.Combine(Path.GetTempPath(), $"vdf-link-test-{Guid.NewGuid():N}");

	public LinkReplacementTests() => Directory.CreateDirectory(directory);

	[Fact]
	public void SuccessfulReplacement_CreatesHardLinkAndLeavesNoTemporaryFile() {
		string original = Write("original.bin", "original bytes");
		string keeper = Write("keeper.bin", "keeper bytes");
		HardLinkUtils.ReplaceWithLink(original, keeper, hardLink: true);
		Assert.Equal("keeper bytes", File.ReadAllText(original));
		Assert.True(HardLinkUtils.AreSameFile(original, keeper));
		Assert.Equal(2, Directory.GetFiles(directory).Length);
	}

	[Fact]
	public void MissingKeeper_RetainsOriginal() {
		string original = Write("original.bin", "irreplaceable bytes");
		Assert.Throws<FileNotFoundException>(() => HardLinkUtils.ReplaceWithLink(
			original, Path.Combine(directory, "missing.bin"), hardLink: true));
		Assert.Equal("irreplaceable bytes", File.ReadAllText(original));
		Assert.Single(Directory.GetFiles(directory));
	}

	[Fact]
	public void WindowsRenameFailure_AfterLinkCreation_RetainsOriginalAndCleansTemporaryLink() {
		if (!OperatingSystem.IsWindows()) return;
		string original = Write("original.bin", "irreplaceable bytes");
		string keeper = Write("keeper.bin", "keeper bytes");
		using (var opened = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read)) {
			Exception? error = Record.Exception(() => HardLinkUtils.ReplaceWithLink(original, keeper, hardLink: true));
			Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
		}
		Assert.Equal("irreplaceable bytes", File.ReadAllText(original));
		Assert.Equal("keeper bytes", File.ReadAllText(keeper));
		Assert.Equal(2, Directory.GetFiles(directory).Length);
	}

	[Fact]
	public void SelfLink_RetainsOriginal() {
		string original = Write("original.bin", "original bytes");
		Assert.Throws<IOException>(() => HardLinkUtils.ReplaceWithLink(original, original, hardLink: true));
		Assert.Equal("original bytes", File.ReadAllText(original));
	}

	string Write(string name, string content) {
		string path = Path.Combine(directory, name);
		File.WriteAllText(path, content);
		return path;
	}

	public void Dispose() => Directory.Delete(directory, recursive: true);
}
