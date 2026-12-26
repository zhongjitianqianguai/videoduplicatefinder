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

using System.IO.Compression;
using System.Text;
using VDF.Core.Utils;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class ManualPackageImportTests : IDisposable {
	readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vdf-manual-import-");
	const string group = "cccccccc-1111-2222-3333-444444444444";
	const string other = "eeeeeeee-1111-2222-3333-444444444444";

	[Theory]
	[InlineData(true, false, false)]
	[InlineData(false, true, false)]
	[InlineData(false, false, true)]
	public void ExternalPackageKeepsSourceUntouchedAndExportsOriginalAndAddedPreviews(
		bool legacy, bool compressed, bool largeIndex) {
		string package = CreatePackage(legacy, compressed, largeIndex);
		byte[] original = File.ReadAllBytes(package);
		string folder = directory.CreateSubdirectory("session").FullName;
		string[] excluded = [Path.GetFullPath("ignored")];
		var imported = MainWindowVM.ReadScanResultsPackage(package, folder, excluded);
		try {
			Assert.Equal(1, imported.Rows.IgnoredRows);
			Assert.Equal(1, imported.Rows.SingletonRowsRemoved);
			Assert.Equal(1, imported.ReviewIndex.RecordCount);
			var prepared = MainWindowVM.PrepareImportedResultItems(imported.Rows.Items, imported.ReviewIndex,
				excluded, [], [], false, log: false, filteredRows: imported.Rows);
			Assert.Equal(new[] { "a.mp4", "b.mp4" }, prepared.Paths);
			Assert.True(prepared.Items[0].Checked);
			Assert.Equal("a", prepared.Items[0].ThumbnailKey);
			Assert.Equal(DeepReviewDisplayKind.Equivalent, prepared.Items[1].ItemInfo.DeepReviewKind);
			Assert.Equal(1, prepared.Items[1].ItemInfo.DeepReviewPairCount);
			Assert.Equal(compressed ? 1024L : 0L, new FileInfo(Path.Combine(folder, "thumbs.pack")).Length);
			Assert.Equal(largeIndex, File.Exists(Path.Combine(folder, "import-thumbs.sqlite")));

			File.Move(package, package + ".renamed");
			using (var preview = imported.Provider.OpenKey("a")) {
				Assert.NotNull(preview);
				byte[] value = new byte[3];
				preview.ReadExactly(value);
				Assert.Equal(new byte[] { 1, 2, 3 }, value);
			}
			Assert.Equal((1024L, 2), imported.Provider.AppendIfMissing("new", stream => stream.Write([9, 8])));
			imported.Provider.FlushIndex();
			using var output = new MemoryStream();
			imported.Provider.CopyTo(output);
			Assert.Equal(1026L, output.Length);
			Assert.Equal(new byte[] { 1, 2, 3, 9, 8 }, output.ToArray()[^5..]);
			Assert.Equal(original, File.ReadAllBytes(package + ".renamed"));
			Assert.Single(Directory.GetFiles(Path.GetDirectoryName(package)!));
		}
		finally { imported.Provider.Dispose(); }
	}

	[Fact]
	public void NoExclusionsKeepAllRowsAndFullReviewIndex() {
		string package = CreatePackage(false, false, false);
		var imported = MainWindowVM.ReadScanResultsPackage(package, directory.CreateSubdirectory("session").FullName, []);
		try {
			Assert.Equal(4, imported.Rows.Items.Count);
			Assert.Equal(0, imported.Rows.IgnoredRows);
			Assert.Equal(1, imported.ReviewIndex.RecordCount);
			Assert.True(imported.Provider.TryGetReadableEntry("a", out var offset, out var length));
			Assert.Equal(1021L, offset);
			Assert.Equal(3, length);
		}
		finally { imported.Provider.Dispose(); }
	}

	string CreatePackage(bool legacy, bool compressed, bool largeIndex) {
		var source = directory.CreateSubdirectory("external");
		string path = Path.Combine(source.FullName, "media.zip");
		using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
		string items = $$$"""
		[
			{"ItemInfo":{"Path":"a.mp4","GroupId":"{{{group}}}"},"ThumbnailKey":"a","Checked":true},
			{"ItemInfo":{"Path":"ignored/drop.mp4","GroupId":"{{{other}}}"}},
			{"ItemInfo":{"Path":"b.mp4","GroupId":"{{{group}}}"}},
			{"ItemInfo":{"Path":"orphan.mp4","GroupId":"{{{other}}}"}}
		]
		""";
		using (var stream = zip.CreateEntry("scan.json", CompressionLevel.Optimal).Open())
			stream.Write(Encoding.UTF8.GetBytes(legacy ? items : """{"version":{"future":1},"items":""" + items + "}"));
		using (var stream = zip.CreateEntry("review/pairs.jsonl").Open())
			stream.Write("""{"PathA":"a.mp4","PathB":"b.mp4","Status":"completed","EffectiveDisposition":"Equivalent","Review":{"Confidence":0.98}}"""u8);
		using (var stream = zip.CreateEntry("thumbs.idx", CompressionLevel.Fastest).Open()) {
			if (largeIndex) {
				var spaces = Encoding.UTF8.GetBytes(new string(' ', 8192));
				for (int i = 0; i < 1024; i++) stream.Write(spaces);
			}
			stream.Write("""{"a":{"Item1":1021,"Item2":3}}"""u8);
		}
		using (var pack = zip.CreateEntry("thumbs.pack", compressed ? CompressionLevel.Optimal : CompressionLevel.NoCompression).Open()) {
			pack.Write(new byte[1021]);
			pack.Write([1, 2, 3]);
		}
		return path;
	}

	public void Dispose() => directory.Delete(recursive: true);
}
