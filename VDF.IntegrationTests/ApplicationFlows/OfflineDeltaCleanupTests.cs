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

using System.IO.Compression;
using System.Text.Json;
using VDF.Core.Utils;
using VDF.GUI.Data;

namespace VDF.IntegrationTests.ApplicationFlows;

public sealed class OfflineDeltaCleanupTests : IDisposable {
	readonly string directory = Directory.CreateTempSubdirectory("vdf-offline-deltas-").FullName;
	readonly string package, ignored, settings;
	readonly Guid changed = Guid.NewGuid();
	DiskResultIndex.DirectoryExtension Policy => new([ignored], "\0True\0\0");

	public OfflineDeltaCleanupTests() {
		ignored = Path.Combine(directory, "ignore");
		package = Path.Combine(directory, "backup.scanresults");
		settings = Path.Combine(directory, "settings.json");
		File.WriteAllText(settings, JsonSerializer.Serialize(new { CustomDatabaseFolder = directory, Blacklists = new[] { ignored } }));
		using var zip = ZipFile.Open(package, ZipArchiveMode.Create);
		using (var output = zip.CreateEntry("scan.json").Open()) {
			output.Write("{\"version\":7,\"items\":["u8);
			output.Write(Row(changed, "ignore/old.mp4"));
			output.Write(","u8);
			output.Write(Row(Guid.NewGuid(), "untouched.mp4"));
			output.Write("]}"u8);
		}
		using (var output = zip.CreateEntry("notes").Open()) output.Write("keep"u8);
		using (var output = zip.CreateEntry("thumbs.pack").Open()) output.Write("OLD"u8);
		using (var output = zip.CreateEntry("thumbs.idx").Open()) output.Write("{\"key\":{\"Item1\":0,\"Item2\":3}}"u8);
	}

	byte[] Row(Guid id, string path) => JsonSerializer.SerializeToUtf8Bytes(new {
		ItemInfo = new { GroupId = id, Path = Path.GetFullPath(Path.Combine(directory, path)) },
		ThumbnailKey = "key", Checked = true, Custom = 15
	});

	long Append(bool unused, params (Guid? Original, IEnumerable<byte[]> Rows)[] updates) {
		string stage = Path.Combine(directory, Path.GetRandomFileName());
		using (var zip = ZipFile.Open(stage, ZipArchiveMode.Create)) {
			ResultDeltaRows.Write(zip, updates, default);
			if (unused) {
				using (var output = zip.CreateEntry("thumbs.pack").Open()) output.Write("NEWextra"u8);
				using var index = zip.CreateEntry("thumbs.idx").Open();
				index.Write("{\"key\":{\"Item1\":0,\"Item2\":3},\"extra\":{\"Item1\":3,\"Item2\":5}}"u8);
			}
		}
		using var original = ResultDeltaLog.Open(package);
		using var committed = original.Commit(stage, publish => publish(), default);
		return committed.Generation;
	}

	[Fact]
	public void AutomaticCleanup_OnlyMaterializesOnLogicalExclusionsOrUnusedPreviews() {
		var before = File.ReadAllBytes(package);
		var first = Append(false, (changed, [Row(changed, "remaining.mp4")]));
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
		Assert.Equal(before, File.ReadAllBytes(package));
		using (var snapshot = ResultDeltaLog.Open(package)) Assert.Equal(first, snapshot.Generation);
		var stamp = File.GetLastWriteTimeUtc(Path.Combine(directory, ".vdf-exclusions.state"));
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
		Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(directory, ".vdf-exclusions.state")));
		Append(true, (null, [Row(Guid.NewGuid(), "ignore/remove.mp4")]));
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
		using var current = ResultDeltaLog.Open(package);
		Assert.Empty(current.Paths);
		using var zip = ZipFile.OpenRead(package);
		using var stream = zip.GetEntry("scan.json")!.Open();
		using var doc = JsonDocument.Parse(stream);
		Assert.Equal(7, doc.RootElement.GetProperty("version").GetInt32());
		var rows = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
		Assert.Equal(new[] { "remaining.mp4", "untouched.mp4" },
			rows.Select(row => Path.GetFileName(row.GetProperty("ItemInfo").GetProperty("Path").GetString())));
		Assert.All(rows, row => Assert.Equal(15, row.GetProperty("Custom").GetInt32()));
		using var previews = new StreamReader(zip.GetEntry("thumbs.pack")!.Open());
		Assert.Equal("NEW", previews.ReadToEnd());
		using var notes = new StreamReader(zip.GetEntry("notes")!.Open());
		Assert.Equal("keep", notes.ReadToEnd());
	}

	[Fact]
	public void ExitBatchesSmallOrphansButStillRemovesExcludedRowsFromLargePackage() {
		// A large stored attachment represents the cost of rewriting an otherwise
		// unchanged archive. Keep the test's working set independent of its size.
		string small = package + ".small";
		File.Move(package, small);
		using (var original = ZipFile.OpenRead(small))
		using (var target = ZipFile.Open(package, ZipArchiveMode.Create)) {
			foreach (var entry in original.Entries) {
				using var source = entry.Open();
				using var output = target.CreateEntry(entry.FullName, CompressionLevel.NoCompression).Open();
				source.CopyTo(output);
			}
			using var padding = target.CreateEntry("padding", CompressionLevel.NoCompression).Open();
			var block = new byte[65536];
			for (int i = 0; i < 1024; i++) padding.Write(block);
		}
		long generation = Append(true, (changed, [Row(changed, "remaining.mp4")]));
		var before = ResultPackageRevision.Read(package);
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
		Assert.Equal(before, ResultPackageRevision.Read(package));
		using (var snapshot = ResultDeltaLog.Open(package)) {
			Assert.Equal(generation, snapshot.Generation);
			snapshot.Verify(default);
		}
		Assert.Contains("Deferred orphan previews=1, bytes=5", File.ReadAllText(Path.Combine(directory, ".vdf-exclusions.log")));
		Append(false, (null, [Row(Guid.NewGuid(), "ignore/remove.mp4")]));
		Assert.Equal(0, ExclusionMaintenance.Run(settings));
		Assert.Equal(0, ResultPackageRevision.Read(package).Generation);
		using var archive = ZipFile.OpenRead(package);
		using var doc = JsonDocument.Parse(archive.GetEntry("scan.json")!.Open());
		Assert.Equal(2, doc.RootElement.GetProperty("items").GetArrayLength());
		Assert.Equal(3, archive.GetEntry("thumbs.pack")!.Length);
	}

	[Fact]
	public void Cleanup_OrphanFromDeltaOnlyTriggersCompactionAndDoesNotRepeat() {
		Append(true, (changed, [Row(changed, "remaining.mp4")]));
		Assert.Equal((0L, 1), DiskResultIndex.CompactBackup(package, Policy, default));
		Assert.Equal((0L, 0), DiskResultIndex.CompactBackup(package, Policy, default));
		using var current = ResultDeltaLog.Open(package);
		Assert.Empty(current.Paths);
	}

	[Fact]
	public void Cleanup_CancelAndConcurrentPublicationPreserveAuthoritativeBaseAndHead() {
		var before = File.ReadAllBytes(package);
		long first = Append(true, (changed, [Row(changed, "remaining.mp4")]));
		using var stop = new CancellationTokenSource();
		Assert.Throws<OperationCanceledException>(() => DiskResultIndex.CompactBackup(package, Policy, stop.Token, _ => stop.Cancel()));
		using (var original = ResultDeltaLog.Open(package)) Assert.Equal(first, original.Generation);
		long newer = 0;
		Assert.Throws<IOException>(() => DiskResultIndex.CompactBackup(package, Policy, default,
			_ => newer = Append(false, (null, [Row(Guid.NewGuid(), "new.mp4")]))));
		Assert.NotEqual(0, newer);
		using var winner = ResultDeltaLog.Open(package);
		Assert.Equal(newer, winner.Generation);
		winner.Verify(default);
		Assert.Equal(before, File.ReadAllBytes(package));
	}

	public void Dispose() => Directory.Delete(directory, true);
}
