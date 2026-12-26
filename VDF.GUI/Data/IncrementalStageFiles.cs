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
using System.IO;
using System.Text;
using System.Threading;

namespace VDF.GUI.Data {
	internal sealed class IncrementalStageFiles : IDisposable {
		readonly string directory;
		readonly string destination;
		FileStream? owner;
		internal string PackagePath => Path.Combine(directory, "result.zip");
		internal string IndexPath => Path.Combine(directory, "browse.sqlite");

		IncrementalStageFiles(string directory, FileStream owner, string destination) {
			this.directory = directory;
			this.owner = owner;
			this.destination = destination;
		}

		internal void RecordCommitIntent(ResultPackageRevision oldRevision, ResultPackageRevision newRevision) {
			using var record = new FileStream(Path.Combine(directory, "commit.intent"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
			record.Write(Encoding.UTF8.GetBytes(RevisionText(oldRevision) + "\n" + RevisionText(newRevision)));
			record.Flush(true);
		}

		static string RevisionText(ResultPackageRevision r) =>
			FormattableString.Invariant($"{r.Bytes},{r.ModifiedUtc},{r.ScanCrc},{r.ScanBytes},{r.PreviewCrc},{r.DirectoryCrc}");

		static string Prefix(string destination) => "." + Path.GetFileName(destination) + ".vdf-incremental-";
		static byte[] Marker(string directory) =>
			Encoding.UTF8.GetBytes("VideoDuplicateFinder.IncrementalStage/1\n" + Path.GetFileName(directory));

		internal static IncrementalStageFiles Create(string destination, CancellationToken token) {
			destination = Path.GetFullPath(destination);
			using var registration = DiskResultIndex.AcquireBuildLease(destination + ".browse.sqlite", token);
			token.ThrowIfCancellationRequested();
			string directory = Path.Combine(Path.GetDirectoryName(destination)!, Prefix(destination) + Guid.NewGuid().ToString("N"));
			if (Directory.Exists(directory) || File.Exists(directory))
				throw new IOException("The proposed result staging directory already exists.");
			Directory.CreateDirectory(directory);
			var owner = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
			try {
				owner.Write(Marker(directory));
				owner.Flush(true);
				return new IncrementalStageFiles(directory, owner, destination);
			}
			catch {
				owner.Dispose();
				File.Delete(Path.Combine(directory, "owner.lock"));
				Directory.Delete(directory, recursive: false);
				throw;
			}
		}

		// The caller holds the destination's browse-index build lease.
		internal static void CleanAbandoned(string destination) {
			destination = Path.GetFullPath(destination);
			string parent = Path.GetDirectoryName(destination)!;
			string prefix = Prefix(destination);
			foreach (var directory in Directory.EnumerateDirectories(parent)) {
				string name = Path.GetFileName(directory);
				if (name.StartsWith(prefix, StringComparison.Ordinal) &&
					name.Length == prefix.Length + 32 && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _))
					TryClean(directory, destination);
			}
		}

		static void TryClean(string directory, string destination) {
			try {
				if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
				string lockPath = Path.Combine(directory, "owner.lock");
				if ((File.GetAttributes(lockPath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return;
				using (var lease = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None)) {
					var expected = Marker(directory);
					if (lease.Length != expected.Length) return;
					var bytes = new byte[expected.Length];
					lease.ReadExactly(bytes);
					if (!bytes.AsSpan().SequenceEqual(expected)) return;
					var entries = Directory.GetFileSystemEntries(directory);
					foreach (string entry in entries) {
						if ((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
							Path.GetFileName(entry) is not ("owner.lock" or "commit.intent" or "result.zip.previous" or "result.zip" or "browse.sqlite" or
							"browse.sqlite-journal" or "browse.sqlite-wal" or "browse.sqlite-shm")) return;
					}
					var previous = Path.Combine(directory, "result.zip.previous");
					if (File.Exists(previous)) {
						var intent = new FileInfo(Path.Combine(directory, "commit.intent"));
						if (!intent.Exists || intent.Length > 512 || !File.Exists(destination) ||
							File.ReadAllText(intent.FullName) != RevisionText(ResultPackageRevision.Read(previous)) + "\n" +
								RevisionText(ResultPackageRevision.Read(destination))) return;
					}
					foreach (string entry in entries)
						if (!string.Equals(entry, lockPath, StringComparison.Ordinal)) File.Delete(entry);
				}
				File.Delete(lockPath);
				Directory.Delete(directory, recursive: false);
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
			catch (InvalidDataException) { }
		}

		public void Dispose() {
			var lease = Interlocked.Exchange(ref owner, null);
			if (lease == null) return;
			lease.Dispose();
			TryClean(directory, destination);
		}
	}
}
