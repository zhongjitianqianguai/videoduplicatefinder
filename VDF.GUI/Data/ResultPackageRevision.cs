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
using System.Threading;

namespace VDF.GUI.Data {
	internal readonly record struct ResultPackageRevision(long Bytes, long ModifiedUtc, uint ScanCrc, long ScanBytes,
		uint? PreviewCrc, uint? DirectoryCrc) {
		internal static ResultPackageRevision Read(string path) {
			using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			return Read(input);
		}

		static ResultPackageRevision Read(FileStream input) {
			input.Position = 0;
			using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
			var scan = zip.GetEntry("scan.json") ?? throw new InvalidDataException("Missing scan.json.");
			return new(input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks, scan.Crc32,
				scan.Length, zip.GetEntry("thumbs.pack")?.Crc32, zip.GetEntry("thumbs.idx")?.Crc32);
		}

		internal ResultPackageRevision CommitReview(string staged, string destination, Action? afterCommit = null,
			Action? beforeReplace = null, Action<Action>? commitOnUi = null, CancellationToken token = default) {
			using var lease = DiskResultIndex.AcquireBuildLease(destination + ".browse.sqlite", token);
			if (Read(destination) != this) throw new IOException("The saved results changed in another window. Export to a different file to keep this review.");
			var expected = Read(staged);
			beforeReplace?.Invoke();
			token.ThrowIfCancellationRequested();
			string displaced = staged + ".previous";
			void Replace() => File.Replace(staged, destination, displaced);
			if (commitOnUi == null) Replace();
			else commitOnUi(Replace);
			using var published = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (Read(published) != expected) {
				throw new IOException($"The results changed during the save. Export the open review to a different file. The previous package is in {displaced}.");
			}
			if (Read(displaced) != this) {
				published.Dispose();
				string review = staged + ".conflict.zip";
				File.Replace(displaced, destination, review);
				throw new IOException($"The results changed during the save. The previous package was restored and the displaced output was kept at {review}.");
			}
			afterCommit?.Invoke();
			File.Delete(displaced);
			return expected;
		}
	}
}
