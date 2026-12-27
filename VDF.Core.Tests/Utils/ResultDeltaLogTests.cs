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
using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public sealed class ResultDeltaLogTests : IDisposable {
	readonly string root = Directory.CreateTempSubdirectory("vdf-deltalog-").FullName;
	readonly string package, stage;
	string Head => package + ".delta.head";

	public ResultDeltaLogTests() {
		package = Path.Combine(root, "saved.scanresults");
		stage = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "stage")).FullName, "new.zip");
		Write(package, "base");
		Write(stage, "first");
	}

	static void Write(string path, string scan, string pack = "a", string index = "1", string name = "scan.json") {
		using var file = File.Create(path);
		using var zip = new ZipArchive(file, ZipArchiveMode.Create);
		foreach (var (key, value) in new[] { (name, scan), ("thumbs.pack", pack), ("thumbs.idx", index) }) {
			var entry = zip.CreateEntry(key, CompressionLevel.NoCompression);
			entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 1, 1, 1, TimeSpan.Zero);
			using var writer = new StreamWriter(entry.Open());
			writer.Write(value);
		}
	}

	static string Read(string path) {
		using var zip = ZipFile.OpenRead(path);
		using var reader = new StreamReader(zip.GetEntry("scan.json")!.Open());
		return reader.ReadToEnd();
	}

	static void Apply(Action publish) => publish();

	[Fact]
	public void ReopenPreservesOrderAndConcurrentWritersCannotOverwriteGeneration() {
		byte[] original = File.ReadAllBytes(package);
		using var initial = ResultDeltaLog.Open(package);
		using var other = ResultDeltaLog.Open(package);
		Assert.Equal(0, initial.Generation);
		using var first = initial.Commit(stage, Apply, default);
		Assert.True(first.Generation > 0);
		Write(stage, "second");
		Assert.Throws<IOException>(() => other.Commit(stage, Apply, default));
		using var second = first.Commit(stage, Apply, default);
		Assert.NotEqual(first.Generation, second.Generation);
		using var current = ResultDeltaLog.Open(package);
		Assert.Equal(second.Generation, current.Generation);
		Assert.Equal(new[] { "first", "second" }, current.Paths.Select(Read));
		Assert.All(current.Paths, path => Assert.True(Path.IsPathFullyQualified(path)));
		Assert.Equal("first", Read(Assert.Single(first.Paths)));
		current.Verify(default);
		Assert.Equal(original, File.ReadAllBytes(package));
	}

	[Fact]
	public void CommitChecksHeadAndBaseInsidePublishAndCleansOnlyItsOwnUncommittedWrites() {
		using var initial = ResultDeltaLog.Open(package);
		using var cancel = new CancellationTokenSource();
		Assert.Throws<OperationCanceledException>(() => initial.Commit(stage, action => {
			cancel.Cancel();
			action();
		}, cancel.Token));
		Assert.Throws<IOException>(() => initial.Commit(stage, _ => { }, default));
		Assert.Throws<IOException>(() => initial.Commit(stage, action => {
			Write(package, "changed-base");
			action();
		}, default));
		Assert.False(File.Exists(Head));
		Assert.Empty(Directory.GetFiles(root, "*.delta-*"));
		using var current = ResultDeltaLog.Open(package);
		Assert.Throws<IOException>(() => current.Commit(stage, action => {
			using var other = current.Commit(stage, Apply, default);
			action();
		}, default));
		using var winner = ResultDeltaLog.Open(package);
		Assert.Single(winner.Paths);
		Assert.Single(Directory.GetFiles(root, "*.delta-*"));
	}

	[Fact]
	public void ExceptionAfterPublishDoesNotRemoveCommittedSegment() {
		using var initial = ResultDeltaLog.Open(package);
		Assert.Throws<InvalidOperationException>(() => initial.Commit(stage, action => {
			action();
			throw new InvalidOperationException();
		}, default));
		using var current = ResultDeltaLog.Open(package);
		Assert.Equal("first", Read(Assert.Single(current.Paths)));
		current.Verify(default);
	}

	[Theory]
	[InlineData("next", "a", "1")]
	[InlineData("base", "b", "1")]
	[InlineData("base", "a", "2")]
	public void ReplacedBaseWithSameSizeAndTimestampDoesNotReplayOldDeltas(string scan, string pack, string index) {
		using var initial = ResultDeltaLog.Open(package);
		using var saved = initial.Commit(stage, Apply, default);
		long length = new FileInfo(package).Length;
		var original = File.GetLastWriteTimeUtc(package);
		Write(package, scan, pack, index);
		File.SetLastWriteTimeUtc(package, original);
		Assert.Equal(length, new FileInfo(package).Length);
		using var replacement = ResultDeltaLog.Open(package);
		Assert.Empty(replacement.Paths);
		Assert.Equal(0, replacement.Generation);
		using var newChain = replacement.Commit(stage, Apply, default);
		saved.Retire();
		using var reopened = ResultDeltaLog.Open(package);
		Assert.Equal(newChain.Generation, reopened.Generation);
		Assert.Single(reopened.Paths);
	}

	[Fact]
	public void RetireProtectsReadersNewerWritersAndUnrelatedFiles() {
		using var initial = ResultDeltaLog.Open(package);
		using var first = initial.Commit(stage, Apply, default);
		using var second = first.Commit(stage, Apply, default);
		using var reader = ResultDeltaLog.Open(package);
		var other = package + ".delta-ffffffffffffffff.zip";
		File.WriteAllText(other, "foreign");
		Write(package, "replacement");
		first.Retire();
		second.Retire();
		Assert.True(File.Exists(Head));
		reader.Verify(default);
		reader.Dispose();
		second.Retire();
		Assert.False(File.Exists(Head));
		Assert.All(second.Paths, path => Assert.False(File.Exists(path)));
		Assert.Equal("foreign", File.ReadAllText(other));
	}

	[Fact]
	public void IdenticalFullReplacementAndConfirmedDeletionNeverResurrectOldHead() {
		byte[] bytes = File.ReadAllBytes(package);
		var originalTime = File.GetLastWriteTimeUtc(package);
		using var initial = ResultDeltaLog.Open(package);
		using var first = initial.Commit(stage, Apply, default);
		using var reader = ResultDeltaLog.Open(package);
		string replacement = Path.Combine(root, "replacement.zip");
		File.WriteAllBytes(replacement, bytes);
		File.SetLastWriteTimeUtc(replacement, originalTime);
		first.ReplaceBase(() => File.Move(replacement, package, overwrite: true));
		Assert.False(File.Exists(Head));
		Assert.Equal("first", Read(Assert.Single(reader.Paths)));
		reader.Verify(default);
		using var after = ResultDeltaLog.Open(package);
		Assert.Empty(after.Paths);
		using var second = after.Commit(stage, Apply, default);
		using var another = ResultDeltaLog.Open(package);
		second.DeleteBase();
		Assert.False(File.Exists(package));
		Assert.False(File.Exists(Head));
		File.WriteAllBytes(package, bytes);
		File.SetLastWriteTimeUtc(package, originalTime);
		using var recreated = ResultDeltaLog.Open(package);
		Assert.Equal(0, recreated.Generation);
		another.Verify(default);
		another.Dispose();
		reader.Dispose();
		Assert.False(File.Exists(Assert.Single(reader.Paths)));
		Assert.False(File.Exists(Assert.Single(another.Paths)));
	}

	[Fact]
	public void OlderReaderCanReclaimWholeRetiredChainButNeverNewerLiveSegments() {
		using var initial = ResultDeltaLog.Open(package);
		using var first = initial.Commit(stage, Apply, default);
		using var second = first.Commit(stage, Apply, default);
		second.ReplaceBase(() => Write(package, "new"));
		Assert.All(second.Paths, path => Assert.True(File.Exists(path)));
		using var reset = ResultDeltaLog.Open(package);
		using var next = reset.Commit(stage, Apply, default);
		first.Dispose();
		Assert.All(second.Paths, path => Assert.False(File.Exists(path)));
		next.Verify(default);
		using var reopened = ResultDeltaLog.Open(package);
		Assert.Equal(next.Generation, reopened.Generation);
	}

	[Fact]
	public void ReplacementFailureRestoresHeadAndLockedHeadPreventsBaseMutation() {
		using var initial = ResultDeltaLog.Open(package);
		using var saved = initial.Commit(stage, Apply, default);
		byte[] previous = File.ReadAllBytes(Head);
		Assert.Throws<InvalidOperationException>(() => saved.ReplaceBase(() => throw new InvalidOperationException()));
		Assert.Equal(previous, File.ReadAllBytes(Head));
		if (OperatingSystem.IsWindows()) {
			bool called = false;
			using (var held = File.Open(Head, FileMode.Open, FileAccess.Read, FileShare.Read))
				Assert.ThrowsAny<IOException>(() => saved.ReplaceBase(() => called = true));
			Assert.False(called);
		}
		using var reopened = ResultDeltaLog.Open(package);
		Assert.Equal(saved.Generation, reopened.Generation);
		reopened.Verify(default);
	}

	[Fact]
	public void InterruptedReplacementNeverSilentlyShowsStaleBase() {
		using var initial = ResultDeltaLog.Open(package);
		using var saved = initial.Commit(stage, Apply, default);
		File.Move(Head, Head + ".replacing");
		Assert.Throws<IOException>(() => ResultDeltaLog.Open(package));
		Assert.True(File.Exists(Head + ".replacing"));
		Assert.True(File.Exists(Assert.Single(saved.Paths)));
	}

	[Fact]
	public void CopiedChainWithNewTimestampsRetainsValidatedDeltas() {
		using var initial = ResultDeltaLog.Open(package);
		using var saved = initial.Commit(stage, Apply, default);
		var folder = Directory.CreateDirectory(Path.Combine(root, "moved")).FullName;
		foreach (string source in new[] { package, Head, saved.Paths.Single() }) {
			var target = Path.Combine(folder, Path.GetFileName(source));
			File.Copy(source, target);
			File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source).AddDays(-2));
		}
		var moved = Path.Combine(folder, Path.GetFileName(package));
		using var restored = ResultDeltaLog.Open(moved);
		Assert.Equal(saved.Generation, restored.Generation);
		restored.Verify(default);
		restored.Retire();
		var segment = Assert.Single(restored.Paths);
		var content = File.ReadAllBytes(segment);
		content[41] ^= 1;
		File.WriteAllBytes(segment, content);
		File.SetLastWriteTimeUtc(segment, DateTime.UtcNow.AddDays(-1));
		Assert.Throws<InvalidDataException>(() => ResultDeltaLog.Open(moved));
	}

	[Fact]
	public void MissingSegmentCorruptHeadAndSilentBitFlipCannotPassVerification() {
		using var initial = ResultDeltaLog.Open(package);
		using var first = initial.Commit(stage, Apply, default);
		using var saved = first.Commit(stage, Apply, default);
		var head = File.ReadAllBytes(Head);
		var edited = head.ToArray();
		edited[10] ^= 1;
		File.WriteAllBytes(Head, edited);
		Assert.Throws<InvalidDataException>(() => ResultDeltaLog.Open(package));
		File.WriteAllBytes(Head, head);
		string path = saved.Paths[1];
		var stamp = File.GetLastWriteTimeUtc(path);
		var bytes = File.ReadAllBytes(path);
		bytes[40] ^= 1;
		File.WriteAllBytes(path, bytes);
		File.SetLastWriteTimeUtc(path, stamp);
		Assert.Throws<InvalidDataException>(() => saved.Verify(default));
		File.Delete(path);
		Assert.Throws<FileNotFoundException>(() => ResultDeltaLog.Open(package));
		Assert.Throws<FileNotFoundException>(() => saved.Commit(stage, Apply, default));
	}

	[Fact]
	public void RejectsTraversalBeforePublishingOrTouchingExistingFiles() {
		using var initial = ResultDeltaLog.Open(package);
		Write(stage, "bad", name: "../bad");
		Assert.Throws<InvalidDataException>(() => initial.Commit(stage, Apply, default));
		Assert.Throws<InvalidDataException>(() => initial.Commit(Path.Combine(root, "..", "foreign.zip"), Apply, default));
		Assert.Throws<InvalidDataException>(() => initial.Commit(package, Apply, default));
		Assert.False(File.Exists(Head));
		Assert.Equal("base", Read(package));
	}

	public void Dispose() => Directory.Delete(root, recursive: true);
}
