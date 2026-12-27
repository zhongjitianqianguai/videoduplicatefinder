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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.IO.Compression;
using System.Text.Json;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class DeltaPreviewTests : IDisposable {
	readonly string directory = Directory.CreateTempSubdirectory("vdf-preview-delta-").FullName;
	public void Dispose() => Directory.Delete(directory, true);

	string Package(string name, Action<ZipArchive> fill) {
		var path = Path.Combine(directory, name + ".zip");
		using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
		fill(archive);
		return path;
	}

	static void Add(ZipArchive archive, string key, ReadOnlySpan<byte> bytes) {
		using var stream = archive.CreateEntry(key, CompressionLevel.NoCompression).Open();
		stream.Write(bytes);
	}

	static byte[] Read(Stream? input) {
		Assert.NotNull(input);
		using (input) {
			using var output = new MemoryStream();
			input.CopyTo(output);
			return output.ToArray();
		}
	}

	static byte[] Entry(ZipArchive archive, string key) => Read(archive.GetEntry(key)!.Open());

	static byte[] Row(Guid id, string path) =>
		JsonSerializer.SerializeToUtf8Bytes(new { ItemInfo = new { GroupId = id, Path = path, SizeLong = 42, Similarity = 99f } });

	[Fact]
	public void ManualImportReadsLatestRowsAndSameKeyPreviewFromOneGeneration() {
		Guid group = Guid.NewGuid();
		var original = Package("gui", zip => {
			Add(zip, "thumbs.pack", [1]);
			Add(zip, "thumbs.idx", """{"photo":{"Item1":0,"Item2":1}}"""u8);
			using var stream = zip.CreateEntry("scan.json").Open();
			using var json = new Utf8JsonWriter(stream);
			json.WriteStartArray();
			json.WriteRawValue(Row(group, "old"));
			json.WriteEndArray();
		});
		var patch = Package("patch", zip => {
			var updated = JsonSerializer.SerializeToUtf8Bytes(new {
				ItemInfo = new { GroupId = group, Path = "new" }, ThumbnailKey = "photo"
			});
			ResultDeltaRows.Write(zip, [(group, [updated])], default);
			Add(zip, "thumbs.pack", [3, 4]);
			Add(zip, "thumbs.idx", """{"photo":{"Item1":0,"Item2":2}}"""u8);
		});
		using var log = ResultDeltaLog.Open(original);
		using var committed = log.Commit(patch, publish => publish(), default);
		var imported = MainWindowVM.ReadScanResultsPackage(original,
			Directory.CreateDirectory(Path.Combine(directory, "manual")).FullName, []);
		try {
			var row = Assert.Single(imported.Rows.Items);
			Assert.Equal("new", row.ItemInfo.Path);
			Assert.Equal(new byte[] { 3, 4 }, Read(imported.Provider.OpenKey(row.ThumbnailKey)));
			using var empty = ZipFile.OpenRead(Package("repeat", zip => imported.Provider.WriteDeltaEntries(zip, default)));
			Assert.Empty(empty.Entries);
		}
		finally { imported.Provider.Dispose(); }
	}

	[Fact]
	public void WorkerPreviewReplaysDeletionReplacementAndNewGroupInOrder() {
		Guid old = Guid.NewGuid(), gone = Guid.NewGuid(), peer = Guid.NewGuid(), added = Guid.NewGuid();
		var original = Package("rows", zip => {
			using var stream = zip.CreateEntry("scan.json").Open();
			using var writer = new Utf8JsonWriter(stream);
			writer.WriteStartArray();
			writer.WriteRawValue(Row(old, "old"));
			writer.WriteRawValue(Row(gone, "gone"));
			writer.WriteRawValue(Row(peer, "keep"));
			writer.WriteEndArray();
		});
		using var snapshot = ResultDeltaLog.Open(original);
		string first = Package("first", zip => ResultDeltaRows.Write(zip,
			[(old, [Row(old, "temporary")]), (gone, []), (null, [Row(added, "new")])], default));
		using var next = snapshot.Commit(first, publish => publish(), default);
		string second = Package("second", zip =>
			ResultDeltaRows.Write(zip, [(old, [Row(old, "latest")])], default));
		using var last = next.Commit(second, publish => publish(), default);
		var preview = ResultPreviewReader.Read(original, default);
		Assert.Equal(new[] { "latest", "keep", "new" }, preview.Select(row => row.Path));
		Assert.Equal(42, preview[0].SizeBytes);
		Assert.Throws<OperationCanceledException>(() => ResultPreviewReader.Read(original, new(true)));
	}

	[Fact]
	public void WorkerPreviewNeverFallsBackToStaleBaseAndKeepsOriginalLimits() {
		var original = Package("base", zip => Add(zip, "scan.json", """[{"ItemInfo":{"Path":"stale"}}]"""u8));
		using var snapshot = ResultDeltaLog.Open(original);
		var gid = Guid.NewGuid();
		string huge = Package("huge", zip => ResultDeltaRows.Write(zip,
			[(null, [Row(gid, new string('x', ResultPreviewReader.MaxInputBytes))])], default));
		using var first = snapshot.Commit(huge, publish => publish(), default);
		Assert.Empty(ResultPreviewReader.Read(original, default));
		string latest = Package("latest", zip => ResultDeltaRows.Write(zip,
			[(gid, Enumerable.Range(0, 100).Select(n => Row(gid, $"visible-{n}")))], default));
		using var second = first.Commit(latest, publish => publish(), default);
		var preview = ResultPreviewReader.Read(original, default);
		Assert.Equal(ResultPreviewReader.MaxRows, preview.Length);
		Assert.Equal("visible-0", preview[0].Path);
		Assert.Equal("visible-79", preview[^1].Path);
	}

	[Fact]
	public void ConsecutiveCommitsSkipPriorBytesAndRetainLaterReplacementOfSameKey() {
		var provider = ThumbPack.Open(directory);
		try {
			provider.AppendIfMissing("old", stream => stream.Write([1, 2, 3]));
			provider.MarkDeltaBoundary();
			var first = provider.AppendIfMissing("x", stream => stream.Write([4, 5]));
			using var one = ZipFile.OpenRead(Package("one", zip => provider.WriteDeltaEntries(zip, default)));
			Assert.Equal(new byte[] { 4, 5 }, Entry(one, "thumbs.pack"));
			provider.MarkDeltaBoundary();
			using var empty = ZipFile.OpenRead(Package("empty", zip => provider.WriteDeltaEntries(zip, default)));
			Assert.Empty(empty.Entries);
			provider.ReportFailedDecode(first.off, first.len);
			provider.AppendIfMissing("x", stream => stream.Write([6, 7, 8]));
			using var two = ZipFile.OpenRead(Package("two", zip => provider.WriteDeltaEntries(zip, default)));
			Assert.Equal(new byte[] { 6, 7, 8 }, Entry(two, "thumbs.pack"));
			var keys = new List<(string, long, int)>();
			DeltaPreviews.ReadIndex(two, (key, off, len) => keys.Add((key, off, len)), default);
			Assert.Equal(("x", 0L, 3), Assert.Single(keys));
			provider.MarkDeltaBoundary();
			using var after = ZipFile.OpenRead(Package("after", zip => provider.WriteDeltaEntries(zip, default)));
			Assert.Empty(after.Entries);
		}
		finally { provider.Dispose(); }
	}

	[Fact]
	public void StoredAndSessionOffsets_ReplayLatestValue_RetryAndExportRemainByteExact() {
		var root = Directory.CreateDirectory(Path.Combine(directory, "session")).FullName;
		File.WriteAllBytes(Path.Combine(root, "thumbs.idx"), """{"x":{"Item1":0,"Item2":2},"X":{"Item1":2,"Item2":2}}"""u8.ToArray());
		string original = Package("base", zip => {
			Add(zip, "thumbs.pack", [1, 2, 3, 4]);
			Add(zip, "thumbs.idx", File.ReadAllBytes(Path.Combine(root, "thumbs.idx")));
		});
		string baseFile = Path.Combine(root, "stored.bin");
		File.WriteAllBytes(baseFile, [100, 1, 2, 3, 4, 200]);
		var provider = ThumbPack.Open(root);
		string first;
		try {
			provider.UseStoredPack(File.OpenRead(baseFile), 1, 4);
			provider.ReportFailedDecode(0, 2);
			provider.AppendIfMissing("x", stream => stream.Write([5, 6]));
			provider.ReportFailedDecode(4, 2);
			provider.AppendIfMissing("x", stream => stream.Write([7, 8]));
			provider.AppendIfMissing("标签", stream => stream.Write([9, 10, 11]));
			first = Package("first", zip => provider.WriteDeltaEntries(zip, default));
			string retry = Package("retry", zip => provider.WriteDeltaEntries(zip, default));
			using var saved = ZipFile.OpenRead(first);
			using var again = ZipFile.OpenRead(retry);
			Assert.Equal(new byte[] { 7, 8, 9, 10, 11 }, Entry(saved, "thumbs.pack"));
			Assert.Equal(Entry(saved, "thumbs.idx"), Entry(again, "thumbs.idx"));
			var metadata = new Dictionary<string, (long, int)>();
			DeltaPreviews.ReadIndex(saved, (key, off, len) => metadata.Add(key, (off, len)), default);
			Assert.Equal((0L, 2), metadata["x"]);
			Assert.Equal((2L, 3), metadata["标签"]);
			Assert.False(metadata.ContainsKey("X"));
		}
		finally { provider.Dispose(); }

		string second;
		var restored = ThumbPack.Open(Path.Combine(directory, "restored"));
		try {
			restored.ApplyDeltaEntries([original, first], default);
			Assert.Equal(new byte[] { 3, 4 }, Read(restored.OpenKey("X")));
			Assert.Equal(new byte[] { 7, 8 }, Read(restored.OpenKey("x")));
			Assert.Equal(new byte[] { 9, 10, 11 }, Read(restored.OpenKey("标签")));
			string empty = Package("empty", zip => restored.WriteDeltaEntries(zip, default));
			using var nothing = ZipFile.OpenRead(empty);
			Assert.Empty(nothing.Entries);
			restored.AppendIfMissing("new", stream => stream.Write([12, 13]));
			second = Package("second", zip => restored.WriteDeltaEntries(zip, default));
			using var delta = ZipFile.OpenRead(second);
			Assert.Equal(new byte[] { 12, 13 }, Entry(delta, "thumbs.pack"));
		}
		finally { restored.Dispose(); }

		using var archive = ZipFile.OpenRead(original);
		string full = Package("full", output => DeltaPreviews.WriteMerged(archive, [first, second], output, default));
		using var result = ZipFile.OpenRead(full);
		var bytes = Entry(result, "thumbs.pack");
		var entries = new Dictionary<string, byte[]>();
		DeltaPreviews.ReadIndex(result, (key, off, len) => entries.Add(key, bytes.AsSpan((int)off, len).ToArray()), default);
		Assert.Equal(4, entries.Count);
		Assert.Equal(new byte[] { 7, 8 }, entries["x"]);
		Assert.Equal(new byte[] { 3, 4 }, entries["X"]);
		Assert.Equal(new byte[] { 9, 10, 11 }, entries["标签"]);
		Assert.Equal(new byte[] { 12, 13 }, entries["new"]);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ReplayFailureRollsBackDirectoryAndData(bool large) {
		var root = Directory.CreateDirectory(Path.Combine(directory, "cache")).FullName;
		IndexedThumbnailDirectory? disk = null;
		using var budget = new IndexIoBudget(default);
		if (large) {
			string idx = Path.Combine(root, "thumbs.idx");
			using (var stream = File.Create(idx)) {
				var padding = Enumerable.Repeat((byte)' ', 65536).ToArray();
				for (int i = 0; i < 128; i++) stream.Write(padding);
				stream.Write("{}"u8);
			}
			disk = IndexedThumbnailDirectory.Open(idx, Path.Combine(root, "db"), Path.Combine(root, "changes"),
				42, new FileInfo(idx).Length, budget, default);
		}
		var provider = ThumbPack.Open(root, disk);
		try {
			string valid = Package("valid", zip => {
				Add(zip, "thumbs.pack", [8, 9]);
				Add(zip, "thumbs.idx", """{"a":{"Item1":0,"Item2":2}}"""u8);
			});
			string broken = Package("broken", zip => {
				Add(zip, "thumbs.pack", [1]);
				Add(zip, "thumbs.idx", """{"b":{"Item1":1,"Item2":1}}"""u8);
			});
			Assert.Throws<InvalidDataException>(() => provider.ApplyDeltaEntries([valid, broken], default));
			Assert.Equal(0, new FileInfo(Path.Combine(root, "thumbs.pack")).Length);
			Assert.False(provider.Contains("a"));
			Assert.Throws<OperationCanceledException>(() => provider.ApplyDeltaEntries([valid], new(true)));
			provider.ApplyDeltaEntries([valid], default);
			Assert.Equal(new byte[] { 8, 9 }, Read(provider.OpenKey("a")));
			provider.AppendIfMissing("new", stream => stream.Write([10]));
			using var next = ZipFile.OpenRead(Package("next", zip => provider.WriteDeltaEntries(zip, default)));
			Assert.Equal(new byte[] { 10 }, Entry(next, "thumbs.pack"));
		}
		finally { provider.Dispose(); }
	}

	[Fact]
	public void AbsentEntriesAreOptionalButPartialOrCorruptPacksFailClosed() {
		var empty = Package("rows", zip => Add(zip, "scan.json", "[]"u8));
		var incomplete = Package("half", zip => Add(zip, "thumbs.pack", [1]));
		var broken = Package("corrupt", zip => {
			Add(zip, "thumbs.pack", "unique-preview-bytes"u8);
			Add(zip, "thumbs.idx", """{"key":{"Item1":0,"Item2":20}}"""u8);
		});
		var bytes = File.ReadAllBytes(broken);
		int index = bytes.AsSpan().IndexOf("unique-preview-bytes"u8);
		Assert.True(index >= 0);
		bytes[index] ^= 1;
		File.WriteAllBytes(broken, bytes);
		using var original = ZipFile.OpenRead(empty);
		string output = Package("none", zip => DeltaPreviews.WriteMerged(original, [empty], zip, default));
		using var none = ZipFile.OpenRead(output);
		Assert.Empty(none.Entries);
		Assert.Throws<InvalidDataException>(() => Package("invalid-pair", zip =>
			DeltaPreviews.WriteMerged(original, [incomplete], zip, default)));
		Assert.Throws<InvalidDataException>(() => Package("invalid-pack", zip =>
			DeltaPreviews.WriteMerged(original, [broken], zip, default)));
	}

	[Fact]
	public void LargeReplayWithNoBaseIndexUsesDiskAndOnlyExportsNewBytes() {
		var delta = Package("large", zip => {
			Add(zip, "thumbs.pack", [7]);
			using var stream = zip.CreateEntry("thumbs.idx").Open();
			var padding = Enumerable.Repeat((byte)' ', 65536).ToArray();
			for (int i = 0; i < 128; i++) stream.Write(padding);
			stream.Write("""{"a":{"Item1":0,"Item2":1}}"""u8);
		});
		var provider = ThumbPack.Open(Path.Combine(directory, "session"));
		try {
			provider.ApplyDeltaEntries([delta], default);
			Assert.Equal(new byte[] { 7 }, Read(provider.OpenKey("a")));
			provider.AppendIfMissing("b", stream => stream.Write([8]));
			using var next = ZipFile.OpenRead(Package("new", zip => provider.WriteDeltaEntries(zip, default)));
			Assert.Equal(new byte[] { 8 }, Entry(next, "thumbs.pack"));
			provider.FlushIndex();
			using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(provider.Folder, "thumbs.idx")));
			Assert.Equal(0L, json.RootElement.GetProperty("a").GetProperty("Item1").GetInt64());
			Assert.Equal(1L, json.RootElement.GetProperty("b").GetProperty("Item1").GetInt64());
		}
		finally { provider.Dispose(); }
	}

	[Fact]
	public void MergeSpillsLargeIndexAndResolvesExactKeysAcrossPartitions() {
		const int count = 65540;
		string first = Package("many", zip => {
			Add(zip, "thumbs.pack", [1]);
			using var stream = zip.CreateEntry("thumbs.idx").Open();
			using var json = new Utf8JsonWriter(stream);
			json.WriteStartObject();
			for (int i = 0; i < count; i++) DeltaPreviews.WriteEntry(json, i.ToString(), 0, 1);
			json.WriteEndObject();
		});
		string last = Package("last", zip => {
			Add(zip, "thumbs.pack", [2]);
			Add(zip, "thumbs.idx", """{"0":{"Item1":0,"Item2":1}}"""u8);
		});
		using var original = ZipFile.OpenRead(first);
		string result = Package("merged", zip => DeltaPreviews.WriteMerged(original, [last], zip, default));
		using var merged = ZipFile.OpenRead(result);
		int seen = 0;
		DeltaPreviews.ReadIndex(merged, (key, off, len) => {
			Assert.Equal(key == "0" ? 1L : 0L, off);
			Assert.Equal(1, len);
			seen++;
		}, default);
		Assert.Equal(count, seen);
	}
}
