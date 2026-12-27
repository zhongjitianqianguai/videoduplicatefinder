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

public class ResultDeltaReplayTests : IDisposable {
	readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vdf-replay-");
	readonly FileInfo package;
	readonly Guid first = Guid.NewGuid(), untouched = Guid.NewGuid(), deleted = Guid.NewGuid();

	public ResultDeltaReplayTests() {
		package = File("base.zip");
		using var archive = ZipFile.Open(package.FullName, ZipArchiveMode.Create);
		using (var stream = archive.CreateEntry("scan.json", CompressionLevel.NoCompression).Open()) {
			stream.Write("{\"version\":7,\"items\":["u8);
			stream.Write(Row(first, "first-1"));
			stream.Write(","u8);
			stream.Write(Row(untouched, "unchanged-1"));
			stream.Write(","u8);
			stream.Write(Row(first, "first-2"));
			stream.Write(","u8);
			stream.Write(Row(deleted, "removed"));
			stream.Write(","u8);
			stream.Write(Row(untouched, "unchanged-2"));
			stream.Write("]}"u8);
		}
		using (var extra = archive.CreateEntry("review/history.bin").Open()) extra.Write("untouched"u8);
		AddThumb(archive, 1);
	}

	FileInfo File(string name) => new(Path.Combine(directory.FullName, name));
	static byte[] Row(Guid id, string name) =>
		System.Text.Encoding.UTF8.GetBytes($"{{ \"ItemInfo\": {{\"GroupId\":\"{id}\", \"Path\":\"{name}.mp4\"}}, \"custom\":12,\"ThumbnailKey\":\"same\" }}");

	static void AddThumb(ZipArchive archive, byte number) {
		using (var stream = archive.CreateEntry("thumbs.pack").Open()) stream.Write([0xff, 0xd8, 0xff, number]);
		using var index = archive.CreateEntry("thumbs.idx").Open();
		index.Write("{\"same\":{\"Item1\":0,\"Item2\":4}}"u8);
	}

	long Commit(byte thumb, params (Guid? Original, IEnumerable<byte[]> Rows)[] operations) {
		var staged = File(Path.GetRandomFileName());
		using (var archive = ZipFile.Open(staged.FullName, ZipArchiveMode.Create)) {
			ResultDeltaRows.Write(archive, operations, default);
			if (thumb > 0) AddThumb(archive, thumb);
		}
		using var log = ResultDeltaLog.Open(package.FullName);
		using var committed = log.Commit(staged.FullName, publish => publish(), default);
		return committed.Generation;
	}

	[Fact]
	public async Task MultiGeneration_PreservesSplitAndAppendOrderAndLatestPreviews() {
		var split = Guid.NewGuid();
		var sibling = Guid.NewGuid();
		var projected = Guid.NewGuid();
		var append = Guid.NewGuid();
		var tail = Guid.NewGuid();
		var last = Guid.NewGuid();
		Commit(2, (first, [Row(split, "new-1"), Row(split, "new-2"), Row(sibling, "sibling")]),
			(deleted, []), (projected, [Row(projected, "projected")]), (Guid.NewGuid(), []),
			(null, [Row(append, "extra")]));
		Commit(3, (split, [Row(split, "replacement")]), (sibling, []), (append, [Row(append, "appended")]),
			(projected, [Row(projected, "projected-2")]), (null, [Row(tail, "last")]));
		long generation = Commit(0, (split, [Row(last, "final")]));
		string[] names = ["final.mp4", "unchanged-1.mp4", "unchanged-2.mp4", "projected-2.mp4", "appended.mp4", "last.mp4"];
		var query = ScanResultsPackageReader.ReadGroups(package, null, 10, true, default);
		Assert.Equal(5, query.TotalGroups);
		Assert.Equal(6, query.ItemCount);
		Assert.Equal(generation, query.Generation);
		Assert.Equal(names.Order(), query.Paths!.Order());
		using (var rows = new PackageRows(package, default)) {
			Assert.Equal(names, rows.ReadRows().Select(row => row.ItemInfo!.Path));
			Assert.Equal(names, rows.ReadVideos().Videos.Select(row => row.ItemInfo!.Path));
			rows.Index();
			Assert.Equal(names, rows.GroupIds.SelectMany(id => rows.Group(id)).Select(row => row.ItemInfo!.Path));
			Assert.Equal(7, rows.Version);
		}
		var standard = File("standard.zip");
		using (var snapshot = ResultDeltaLog.Open(package.FullName))
			ResultDeltaReplay.Materialize(package.FullName, snapshot, standard.FullName, default);
		using (var zip = ZipFile.OpenRead(standard.FullName)) {
			using var extra = zip.GetEntry("review/history.bin")!.Open();
			Assert.Equal("untouched", await new StreamReader(extra).ReadToEndAsync());
			using var scan = zip.GetEntry("scan.json")!.Open();
			var raw = ScanResultRowReader.ReadRows(scan).ToArray();
			Assert.Equal(Row(untouched, "unchanged-1"), raw[1]);
			Assert.Equal(Row(untouched, "unchanged-2"), raw[2]);
		}
		var input = await ScanResultsPackageReader.ReadAsync(package);
		var output = File("export.zip");
		await ScanResultsPackageReader.WriteUpdatedItemsAsync(package, output, input.Version, input.ResultItems, expectedGeneration: generation);
		foreach (var source in new[] { package, standard, output }) {
			var archive = await ScanResultsPackageReader.ReadAsync(source);
			Assert.Equal(7, archive.Version);
			Assert.Equal(names, archive.Items.Select(row => row.Path));
			var destination = directory.CreateSubdirectory("thumbs-" + source.Name);
			var result = await ScanResultsPackageReader.ExtractGroupThumbnailsAsync(source, archive, last, destination);
			Assert.Equal(1, result.ExtractedCount);
			Assert.Equal(new byte[] { 0xff, 0xd8, 0xff, 3 }, System.IO.File.ReadAllBytes(Path.Combine(destination.FullName, "001.jpg")));
		}
	}

	[Fact]
	public async Task Cli_QueriesAndFiltersTheLogicalPackageOnly() {
		var added = Guid.NewGuid();
		Commit(2, (first, []), (null, [Row(added, "added-1"), Row(added, "added-2")]));
		var csv = File("results.csv");
		var list = ResultsCommand.Build().Parse(["--input", package.FullName, "--output", csv.FullName, "--format", "csv"]);
		Assert.Empty(list.Errors);
		Assert.Equal(0, await list.InvokeAsync());
		string content = await System.IO.File.ReadAllTextAsync(csv.FullName);
		Assert.Contains("added-1.mp4", content);
		Assert.DoesNotContain("first-1.mp4", content);
		var output = File("filtered.zip");
		var remove = ResolveFalsePositivesCommand.Build().Parse(["--input", package.FullName, "--output", output.FullName,
			"--group", added.ToString()]);
		Assert.Empty(remove.Errors);
		Assert.Equal(0, await remove.InvokeAsync());
		var filtered = await ScanResultsPackageReader.ReadAsync(output);
		Assert.Equal(0, filtered.Generation);
		Assert.Equal(new[] { "unchanged-1.mp4", "removed.mp4", "unchanged-2.mp4" }, filtered.Items.Select(item => item.Path));
		var source = await ScanResultsPackageReader.ReadAsync(package);
		Assert.Equal(5, source.Items.Count);
		var plan = new DeepReviewPlan(package, directory, 1, [], InputGeneration: source.Generation);
		string digest = await PersistentDeepReviewRunner.ComputePackageSha256Async(plan, default);
		Commit(0, (added, []));
		await Assert.ThrowsAsync<IOException>(() => PersistentDeepReviewRunner.ComputePackageSha256Async(plan, default));
		Assert.NotEqual(digest, await PersistentDeepReviewRunner.ComputePackageSha256Async(plan with { InputGeneration = null }, default));
	}

	[Fact]
	public async Task StaleAndCancelledExports_NeverPublishOrOverwrite() {
		var prior = await ScanResultsPackageReader.ReadAsync(package);
		Commit(0, (first, []));
		var output = File("cancelled.zip");
		await Assert.ThrowsAsync<IOException>(() => ScanResultsPackageReader.WriteUpdatedItemsAsync(
			package, output, prior.Version, prior.ResultItems, expectedGeneration: prior.Generation));
		using var snapshot = ResultDeltaLog.Open(package.FullName);
		foreach (var path in new[] { package.FullName, package.FullName + ".delta.head", snapshot.Paths[0] }) {
			var collision = ResultsCommand.Build().Parse(["--input", package.FullName, "--output", path]);
			Assert.Equal(1, await collision.InvokeAsync());
		}
		snapshot.Verify(default);
		Assert.Throws<OperationCanceledException>(() =>
			ResultDeltaReplay.Materialize(package.FullName, snapshot, output.FullName, new CancellationToken(true)));
		Assert.False(System.IO.File.Exists(output.FullName));
		System.IO.File.WriteAllText(output.FullName, "keep");
		Assert.Throws<IOException>(() => ResultDeltaReplay.Materialize(package.FullName, snapshot, output.FullName, default));
		Assert.Equal("keep", System.IO.File.ReadAllText(output.FullName));
	}

	public void Dispose() => directory.Delete(true);
}
