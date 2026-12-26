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
using System.Text.Json;
using Avalonia.Collections;
using VDF.Core.ViewModels;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class ScanResultsImportTests {
	[Fact]
	public void GroupIndexKeepsRowsHiddenByTheView() {
		var index = new MainWindowVM.DuplicateGroupRows();
		Guid groupA = Guid.NewGuid();
		Guid groupB = Guid.NewGuid();
		var first = CreateItem("first.mp4", groupA, 100, 95);
		var filtered = CreateItem("filtered.mp4", groupA, 200, 40);
		var last = CreateItem("last.mp4", groupA, 300, 99);
		var other = CreateItem("other.mp4", groupB, 400, 90);
		filtered.IsVisibleInFilter = false;
		foreach (var row in new[] { first, filtered, last, other })
			index.Add(row);

		Assert.Equal(new[] { first, filtered, last }, index.GetRows(groupA));
		Assert.Equal(new[] { other }, index.GetRows(groupB));
		Assert.Empty(index.GetRows(Guid.NewGuid()));
	}

	[Fact]
	public void GroupIndexTracksCollectionMutationsAndPreservesRowOrder() {
		var index = new MainWindowVM.DuplicateGroupRows();
		var rows = new AvaloniaList<DuplicateItemVM>();
		rows.CollectionChanged += (_, args) => index.ApplyCollectionChange(rows, args);
		Guid groupA = Guid.NewGuid();
		Guid groupB = Guid.NewGuid();
		var a1 = CreateItem("a1.mp4", groupA, 100, 95);
		var a2 = CreateItem("a2.mp4", groupA, 200, 95);
		var b1 = CreateItem("b1.mp4", groupB, 300, 95);
		rows.AddRange(new[] { a1, a2, b1 });

		var a3 = CreateItem("a3.mp4", groupA, 400, 95);
		rows.Add(a3);
		Assert.Equal(new[] { a1, a2, a3 }, index.GetRows(groupA));

		rows.Remove(a2);
		Assert.Equal(new[] { a1, a3 }, index.GetRows(groupA));

		var b2 = CreateItem("b2.mp4", groupB, 500, 95);
		rows.Insert(1, b2);
		Assert.Equal(new[] { b2, b1 }, index.GetRows(groupB));

		var b0 = CreateItem("b0.mp4", groupB, 600, 95);
		rows[0] = b0;
		Assert.Equal(new[] { b0, b2, b1 }, index.GetRows(groupB));

		rows.Move(2, 0);
		Assert.Equal(new[] { b1, b0, b2 }, index.GetRows(groupB));

		rows.Clear();
		Assert.Empty(index.GetRows(groupA));
		Assert.Empty(index.GetRows(groupB));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ReadsBothFormatsFromCompressedZipEntry(bool legacy) {
		const string items = """[{"ItemInfo":{"Path":"movie.mp4","GroupId":"bffc01cd-3805-4026-9221-350f21558d83","SizeLong":123},"ThumbnailKey":"preview","Checked":true}]""";
		string json = legacy ? items : """{"version":{"future":1},"items":""" + items + "}";
		using var buffer = CreatePackage(new string(' ', 20_000) + "\r\n\t" + json);
		using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);

		var item = Assert.Single(MainWindowVM.ReadScanResultsItems(zip.GetEntry("scan.json")!));
		Assert.Equal("movie.mp4", item.ItemInfo.Path);
		Assert.Equal(Guid.Parse("bffc01cd-3805-4026-9221-350f21558d83"), item.ItemInfo.GroupId);
		Assert.Equal(123L, item.ItemInfo.SizeLong);
		Assert.Equal("preview", item.ThumbnailKey);
		Assert.True(item.Checked);
	}

	[Theory]
	[InlineData("{}")]
	[InlineData("{\"items\":null}")]
	[InlineData("{\"items\":{}}")]
	[InlineData("{\"items\":[]")]
	[InlineData("[] true")]
	public void RejectsMalformedResultPackages(string json) {
		using var buffer = CreatePackage(json);
		using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
		Assert.ThrowsAny<JsonException>(() => MainWindowVM.ReadScanResultsItems(zip.GetEntry("scan.json")!));
	}

	static MemoryStream CreatePackage(string json) {
		var buffer = new MemoryStream();
		using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true)) {
			using var writer = new StreamWriter(zip.CreateEntry("scan.json", CompressionLevel.Optimal).Open(), Encoding.UTF8);
			writer.Write(json);
		}
		buffer.Position = 0;
		return buffer;
	}

	static DuplicateItemVM CreateItem(string path, Guid groupId, long size, float similarity) =>
		new(new DuplicateItem {
			GroupId = groupId,
			Path = path,
			SizeLong = size,
			Similarity = similarity
		});
}
