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


using System.Threading;

namespace VDF.GUI.Data {
	internal sealed partial class DiskResultIndex {
		internal static FileStream AcquireBuildLease(string indexPath, CancellationToken token) {
			string lockPath = indexPath + ".build.lock";
			while (true) {
				token.ThrowIfCancellationRequested();
				try {
					return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
				}
				catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33) {
					token.WaitHandle.WaitOne(250);
				}
			}
		}

		// Only the builder holding the per-index lease can reap its abandoned work.
		static void CleanInterruptedBuilds(string indexPath) {
			var folder = Path.GetDirectoryName(indexPath)!;
			string prefix = Path.GetFileName(indexPath) + ".tmp-";
			var bases = new HashSet<string>();
			foreach (string file in Directory.EnumerateFiles(folder, prefix + "*")) {
				string suffix = Path.GetFileName(file)[prefix.Length..];
				if (suffix.Length < 32 || !Guid.TryParseExact(suffix.AsSpan(0, 32), "N", out _)) continue;
				if (suffix[32..] is not ("" or "-journal" or "-wal" or "-shm" or "-source" or
					"-source-journal" or "-source-wal" or "-source-shm")) continue;
				bases.Add(Path.Combine(folder, prefix + suffix[..32]));
			}
			foreach (string file in bases) {
				try {
					if (File.Exists(file)) using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }
					DeleteOwnedBuildFiles(file + StagingSuffix);
					DeleteOwnedBuildFiles(file);
				}
				catch (IOException) { }
				catch (UnauthorizedAccessException) { }
			}
		}
	}
}
