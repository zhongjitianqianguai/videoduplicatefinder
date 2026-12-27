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

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VDF.CLI.Commands;
using VDF.CLI.Output;
using VDF.Core.Utils;
using VDF.GUI.Data;
using Xunit;

namespace VDF.CLI.Tests;

public class PackageRowsTests {
	[Fact]
	public void StoredRows_AgreeWithSourceSlicesAcrossUtf8AndBufferBoundaries() {
		string huge = new string('测', 45_000);
		string[] raw = ["{\"a\": [1, 2, {\"s\":\"\\\"}\"}]}", $"{{\"b\":\"{huge}\"}}", "[null,true]", "{}"];
		var bytes = System.Text.Encoding.UTF8.GetBytes("{\"Items\":[ " + string.Join(", \r\n", raw) + " ],\"version\":4}");
		using var stream = new MemoryStream(bytes);
		int version = 0;
		var rows = ScanResultRowReader.ReadRowsWithOffsets(stream, default, n => version = n).ToList();
		Assert.Equal(4, version);
		Assert.Equal(raw.Length, rows.Count);
		for (int i = 0; i < rows.Count; i++) {
			var row = rows[i];
			Assert.Equal(raw[i], System.Text.Encoding.UTF8.GetString(row.Payload));
			Assert.True(bytes.AsSpan((int)row.Offset, row.Payload.Length).SequenceEqual(row.Payload));
		}
	}

	[Theory]
	[InlineData("[{\"value\":[1,]}]")]
	[InlineData("[{\"value\":1}]{\"trailing\":true}")]
	[InlineData("{\"items\":[{}],\"version\":\"1\"}")]
	public void InvalidPackage_FailsWithoutDroppingTrailingData(string json) {
		using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
		Assert.ThrowsAny<JsonException>(() => ScanResultRowReader.ReadRowsWithOffsets(stream, default, _ => { }).ToArray());
	}

	[Theory]
	[InlineData(CompressionLevel.NoCompression)]
	[InlineData(CompressionLevel.Optimal)]
	public async Task IndexedPackage_PreservesMixedOrderAndFullOutput(CompressionLevel level) {
		string root = Directory.CreateTempSubdirectory("vdf-rows-").FullName;
		var input = new FileInfo(Path.Combine(root, "in.zip"));
		var output = new FileInfo(Path.Combine(root, "out.zip"));
		try {
			var first = Guid.NewGuid();
			var second = Guid.NewGuid();
			GuiScanResultItem Row(Guid id, string path, bool image) => new() {
				ItemInfo = new() { GroupId = id, Path = path, IsImage = image, Similarity = 97.25f },
				Checked = image, ThumbnailKey = path
			};
			var items = new List<GuiScanResultItem> {
				Row(first, "img.jpg", true), Row(second, "a.mp4", false),
				Row(first, "a.mp4", false), Row(second, "b.mp4", false),
				Row(first, "b.mp4", false), new() { ThumbnailKey = "orphan" }
			};
			using (var zip = ZipFile.Open(input.FullName, ZipArchiveMode.Create)) {
				using (var stream = zip.CreateEntry("thumbs.pack").Open()) stream.WriteByte(32);
				using var writer = new StreamWriter(zip.CreateEntry("scan.json", level).Open());
				writer.Write("{\"items\":");
				writer.Write(JsonSerializer.Serialize(items, CliJsonContext.Default.ListGuiScanResultItem));
				writer.Write(",\"Version\":9}");
			}
			var original = await ScanResultsPackageReader.ReadAsync(input);
			using var rows = new PackageRows(input, default);
			var (groups, videos) = rows.ReadVideos();
			Assert.Equal(2, groups);
			Assert.Equal(new[] { first, first, second, second }, videos.Select(v => v.ItemInfo!.GroupId));
			Assert.Equal(9, rows.Version);
			rows.Index();
			Assert.Equal(5, rows.Count);
			Assert.Equal("orphan", Assert.Single(rows.Ungrouped()).ThumbnailKey);
			Assert.Equal(new[] { "img.jpg", "a.mp4", "b.mp4" }, rows.Group(first).Select(x => x.ItemInfo!.Path));
			foreach (var format in new[] { OutputFormat.Json, OutputFormat.Csv, OutputFormat.Text }) {
				var report = new FileInfo(Path.Combine(root, format.ToString()));
				ResultFormatter.WriteGroups(rows, format, report, default);
				Assert.Equal(ResultFormatter.Format(original.Items, format), File.ReadAllText(report.FullName));
				report.Delete();
			}
			var pairs = new HashSet<PathPair> { new("img.jpg", "a.mp4") };
			var expected = ResolveFalsePositivePairsCommand.Recluster(items, pairs);
			var counts = new ResolveFalsePositivePairsCommand.SplitCounts();
			await ScanResultsPackageReader.WriteUpdatedItemsAsync(input, output, rows.Version,
				ResolveFalsePositivePairsCommand.Recluster(rows, pairs, counts, default));
			var updated = await ScanResultsPackageReader.ReadAsync(output);
			Assert.Equal(9, updated.Version);
			Assert.Equal(1, updated.ThumbnailBytes);
			Assert.Equal(expected.Items.Select(r => (r.ThumbnailKey, r.Checked, r.ItemInfo?.GroupId)),
				updated.ResultItems.Select(r => (r.ThumbnailKey, r.Checked, r.ItemInfo?.GroupId)));
			Assert.Equal(expected.GroupsSplit, counts.GroupsSplit);
			Assert.Equal(expected.Items.Count, counts.RetainedItems);
			Assert.Equal(items.Select(x => x.ThumbnailKey), rows.ReadRows().Select(x => x.ThumbnailKey));
		}
		finally {
			foreach (var name in new[] { "in.zip", "out.zip", "Json", "Text", "Csv" })
				File.Delete(Path.Combine(root, name));
			Directory.Delete(root);
		}
	}
}
