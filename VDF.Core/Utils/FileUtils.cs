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

using System.Collections.Frozen;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;

namespace VDF.Core.Utils {
	internal static class FileUtils {
		internal static readonly string[] ImageExtensions = {
			".jpg",
			".jpeg",
			".png",
			".gif",
			".bmp",
			".tiff",
			".webp",
			".heic",
			".heif"};
		static readonly string[] VideoExtensions = {
			".mp4",
			".wmv",
			".avi",
			".mkv",
			".flv",
			".mov",
			".mpg",
			".mpeg",
			".m4v",
			".asf",
			".f4v",
			".webm",
			".divx",
			".m2t",
			".m2ts",
			".vob",
			".ts",
			".rmvb",
			".rm"
		};
		static readonly FrozenSet<string> VideoExtensionSet = VideoExtensions.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
		static readonly FrozenSet<string> AllExtensionSet = VideoExtensions.Concat(ImageExtensions).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
		internal static bool IsVideoExtension(string extension) => VideoExtensionSet.Contains(extension);
		internal static bool IsMediaExtension(string extension) => AllExtensionSet.Contains(extension);
		internal static List<FileInfo> GetFilesRecursive(string initial, bool ignoreReadonly, bool ignoreReparsePoints, bool recursive, bool includeImages, List<string> excludeFolders, CancellationToken cancellationToken, bool excludeGeneratedFrames = true, Func<string, bool>? newlyExcluded = null) =>
			EnumerateFilesRecursive(initial, ignoreReadonly, ignoreReparsePoints, recursive, includeImages,
				excludeFolders, cancellationToken, excludeGeneratedFrames, newlyExcluded).ToList();

		internal static IEnumerable<FileInfo> EnumerateFilesRecursive(string initial, bool ignoreReadonly, bool ignoreReparsePoints, bool recursive, bool includeImages, List<string> excludeFolders, CancellationToken cancellationToken, bool excludeGeneratedFrames = true, Func<string, bool>? newlyExcluded = null,
			int directoryParallelism = 1, PauseTokenSource? pause = null) {
			EnumerationOptions enumerationOptions = new() {
				IgnoreInaccessible = true,
				BufferSize = OperatingSystem.IsWindows() ? 64 * 1024 : 0,
				AttributesToSkip = FileAttributes.System
			};

			if (ignoreReadonly)
				enumerationOptions.AttributesToSkip |= FileAttributes.ReadOnly;
			if (ignoreReparsePoints)
				enumerationOptions.AttributesToSkip |= FileAttributes.ReparsePoint;

			// Span-based extension probe: non-matching files are rejected before any
			// FileInfo (or even file-name string) is allocated.
			var extensionLookup = (includeImages ? AllExtensionSet : VideoExtensionSet)
				.GetAlternateLookup<ReadOnlySpan<char>>();

			var root = new DirectoryInfo(initial);
			var subFolders = new Queue<(DirectoryInfo Folder, DirectoryBranch? Ancestry)>();
			subFolders.Enqueue((root, null));
			bool reportedUnknown = false;

			(List<FileInfo> Files, List<DirectoryInfo> Children) ReadFolder(DirectoryInfo currentFolder) {
				string folder = currentFolder.FullName;
				if (newlyExcluded?.Invoke(folder) == true) return ([], []);
				var files = new List<FileInfo>();
				var children = new List<DirectoryInfo>();
				try {
					foreach (var item in new FileSystemEnumerable<FileSystemInfo>(folder,
						(ref FileSystemEntry entry) => entry.ToFileSystemInfo(),
						enumerationOptions) {
						ShouldIncludePredicate = (ref FileSystemEntry entry) =>
							entry.IsDirectory ? recursive : extensionLookup.Contains(Path.GetExtension(entry.FileName)) &&
							(!excludeGeneratedFrames || !GeneratedFramesFilter.IsGeneratedFramesVideo(entry.FileName))
					}) {
						if (cancellationToken.IsCancellationRequested) break;
						if (pause?.IsPaused == true) pause.WaitWhilePaused(cancellationToken);
						if (item is DirectoryInfo child) children.Add(child);
						else {
							if (newlyExcluded?.Invoke(folder) == true) break;
							files.Add((FileInfo)item);
						}
					}
				}
				catch (DirectoryNotFoundException) { }
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ([], []); }
				catch (Exception e) {
					Logger.Instance.TryInfo($"Failed to enumerate '{folder}' because of: {e}");
				}
				return (files, children);
			}

			// Overlap independent directory reads only. Resolve aliases, enqueue
			// children and publish files in the original breadth-first order.
			int width = Math.Clamp(directoryParallelism, 1, 6);
			var batchFolders = new (DirectoryInfo Folder, DirectoryBranch? Ancestry)[width];
			var results = new (List<FileInfo> Files, List<DirectoryInfo> Children)[width];
			var options = new ParallelOptions { MaxDegreeOfParallelism = width };
			while (subFolders.Count > 0 && !cancellationToken.IsCancellationRequested) {
				pause?.WaitWhilePaused(cancellationToken);
				int count = Math.Min(width, subFolders.Count);
				for (int i = 0; i < count; i++) batchFolders[i] = subFolders.Dequeue();
				if (count == 1) results[0] = ReadFolder(batchFolders[0].Folder);
				else Parallel.For(0, count, options, i => {
					if (!cancellationToken.IsCancellationRequested) results[i] = ReadFolder(batchFolders[i].Folder);
				});
				for (int i = 0; i < count; i++) {
					if (cancellationToken.IsCancellationRequested) yield break;
					var (currentFolder, ancestry) = batchFolders[i];
					var batch = results[i];
					results[i] = default;
					var parentBranch = ancestry;
					string folder = currentFolder.FullName;
					if (width > 1 && newlyExcluded?.Invoke(folder) == true) continue;
					try {
						foreach (DirectoryInfo subFolder in batch.Children
							.Where(d => !excludeFolders.Any(x => {
								if (x.IndexOfAny(['*', '?']) < 0)
									return d.FullName.Equals(x, StringComparison.OrdinalIgnoreCase);
								bool hasSeparator = x.Contains(Path.DirectorySeparatorChar) || x.Contains(Path.AltDirectorySeparatorChar);
								return hasSeparator
									? System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(x, d.FullName)
									: System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(x, d.Name);
							}))) {
							if (cancellationToken.IsCancellationRequested)
								break;
							if (newlyExcluded?.Invoke(folder) == true) break;
							// Ordinary trees never need a physical identity lookup. Once a
							// link has left the tree, even an ordinary child can lead back
							// into it, so keep checking that branch until traversal ends.
							if (ancestry == null && (subFolder.Attributes & FileAttributes.ReparsePoint) == 0) {
								subFolders.Enqueue((subFolder, null));
								continue;
							}
							parentBranch ??= DirectoryBranch.FromParents(currentFolder, root);
							var childBranch = parentBranch.Child(subFolder);
							bool? loop = childBranch.ReturnsToAncestor();
							if (loop == true) {
								Logger.Instance.TryInfo($"Skipping recursive directory path '{subFolder.FullName}'.");
								continue;
							}
							if (loop == null && !reportedUnknown) {
								Logger.Instance.TryInfo($"Cannot verify all directory identities under '{root.FullName}'. " +
									$"Continuing with unresolved paths, first seen at '{subFolder.FullName}'.");
								reportedUnknown = true;
							}
							subFolders.Enqueue((subFolder, childBranch));
						}
					}
					catch (DirectoryNotFoundException) { }
					catch (Exception e) {
						Logger.Instance.TryInfo($"Failed to enumerate '{currentFolder.FullName}' because of: {e}");
					}
					foreach (var file in batch.Files) {
						if (cancellationToken.IsCancellationRequested) yield break;
						if (width > 1 && newlyExcluded?.Invoke(folder) == true) break;
						yield return file;
					}
				}
			}
		}

		internal static bool LinksToAncestor(DirectoryInfo link, DirectoryInfo parent, DirectoryInfo root) =>
			DirectoryBranch.FromParents(parent, root).Child(link).ReturnsToAncestor() == true;

		// Siblings share their immutable chain, never a global visited set.
		// st_dev/inode and volume/file index are local to their own filesystem.
		internal sealed class DirectoryBranch(DirectoryInfo directory, DirectoryBranch? previous, HardLinkUtils.DirectoryIdentity? id) {
			readonly DirectoryInfo folder = directory;
			readonly DirectoryBranch? parent = previous;
			readonly HardLinkUtils.DirectoryIdentity? identity = id;
			bool triedResolve;
			string? resolvedPath;

			internal static DirectoryBranch FromParents(DirectoryInfo parent, DirectoryInfo root) {
				var folders = new Stack<DirectoryInfo>();
				for (DirectoryInfo? current = parent; current != null; current = current.Parent) {
					folders.Push(current);
					if (PathComparer.ForCurrentPlatform.Equals(current.FullName, root.FullName)) break;
				}
				DirectoryBranch? branch = null;
				foreach (var item in folders)
					branch = new DirectoryBranch(item, branch, HardLinkUtils.TryGetDirectoryIdentity(item.FullName));
				return branch!;
			}

			internal DirectoryBranch Child(DirectoryInfo child) =>
				new(child, this, HardLinkUtils.TryGetDirectoryIdentity(child.FullName));

			internal bool? ReturnsToAncestor() {
				bool? result = false;
				for (var ancestor = parent; ancestor != null; ancestor = ancestor.parent) {
					if (identity != null && ancestor.identity != null) {
						if (identity == ancestor.identity) return true;
						continue;
					}
					// Only an exact resolved path can prove a cycle without IDs.
					// Different spellings may be aliases. Keep them and report uncertainty.
					if (folder.FullName == ancestor.folder.FullName ||
						ResolvePath() is { } path && (path == ancestor.folder.FullName || path == ancestor.ResolvePath())) return true;
					result = null;
				}
				return result;
			}

			string? ResolvePath() {
				if (triedResolve) return resolvedPath;
				triedResolve = true;
				try {
					if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) {
						var target = folder.ResolveLinkTarget(returnFinalTarget: true);
						if (target != null) resolvedPath = Path.TrimEndingDirectorySeparator(target.FullName);
					}
					else if (parent == null) resolvedPath = Path.TrimEndingDirectorySeparator(folder.FullName);
					else if (parent.ResolvePath() is { } path) resolvedPath = Path.Combine(path, folder.Name);
				}
				catch (Exception ex) when (FileAvailability.IsUnavailableException(ex)) { }
				return resolvedPath;
			}
		}

		/// <summary>
		/// Get safe path on all systems ignoring slashes
		/// </summary>
		/// <param name="path1"></param>
		/// <param name="path2"></param>
		/// <returns></returns>
		internal static string SafePathCombine(string path1, string path2) {
			if (!Path.IsPathRooted(path2))
				return Path.Combine(path1, path2);

			path2 = path2.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return Path.Combine(path1, path2);
		}

		// NTFS allows arbitrary UTF-16 in filenames, including lone surrogates
		// (e.g. files dropped from a browser/messenger that mangled an emoji into a
		// half-pair). FFmpeg expects a UTF-8 path, but lone surrogates have no UTF-8
		// encoding — .NET's default UTF-8 encoder silently substitutes '?', and the
		// path FFmpeg receives no longer matches the file on disk. We reject those
		// up front so the native binding never sees an unrepresentable string.
		internal static bool IsPathFFmpegSafe(string path) {
			if (string.IsNullOrEmpty(path))
				return true;
			try {
				_ = strictUtf8.GetByteCount(path);
				return true;
			}
			catch (System.Text.EncoderFallbackException) {
				return false;
			}
		}

		static readonly System.Text.UTF8Encoding strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

		/// <summary>
		/// Possible flags for the SHFileOperation method.
		/// </summary>
		[Flags]
		internal enum FileOperationFlags : ushort {
			/// <summary>
			/// Do not show a dialog during the process
			/// </summary>
			FOF_SILENT = 0x0004,
			/// <summary>
			/// Do not ask the user to confirm selection
			/// </summary>
			FOF_NOCONFIRMATION = 0x0010,
			/// <summary>
			/// Delete the file to the recycle bin.  (Required flag to send a file to the bin
			/// </summary>
			FOF_ALLOWUNDO = 0x0040,
			/// <summary>
			/// Do not show the names of the files or folders that are being recycled.
			/// </summary>
			FOF_SIMPLEPROGRESS = 0x0100,
			/// <summary>
			/// Surpress errors, if any occur during the process.
			/// </summary>
			FOF_NOERRORUI = 0x0400,
			/// <summary>
			/// Warn if files are too big to fit in the recycle bin and will need
			/// to be deleted completely.
			/// </summary>
			FOF_WANTNUKEWARNING = 0x4000,
		}

		/// <summary>
		/// File Operation Function Type for SHFileOperation
		/// </summary>
		internal enum FileOperationType : uint {
			/// <summary>
			/// Move the objects
			/// </summary>
			FO_MOVE = 0x0001,
			/// <summary>
			/// Copy the objects
			/// </summary>
			FO_COPY = 0x0002,
			/// <summary>
			/// Delete (or recycle) the objects
			/// </summary>
			FO_DELETE = 0x0003,
			/// <summary>
			/// Rename the object(s)
			/// </summary>
			FO_RENAME = 0x0004,
		}

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
		internal struct SHFILEOPSTRUCT {

			public IntPtr hwnd;
			[MarshalAs(UnmanagedType.U4)]
			public FileOperationType wFunc;
			public string pFrom;
			public string pTo;
			public FileOperationFlags fFlags;
			[MarshalAs(UnmanagedType.Bool)]
			public bool fAnyOperationsAborted;
			public IntPtr hNameMappings;
			public string lpszProgressTitle;
		}

		[DllImport("shell32.dll", CharSet = CharSet.Auto)]
		internal static extern int SHFileOperation(ref SHFILEOPSTRUCT FileOp);

		/// <summary>
		/// Moves a file to the system trash/recycle bin on Linux and macOS.
		/// Returns true if the file was successfully moved to trash, false if trash is unavailable
		/// (the caller must retain the file and report failure).
		/// Not intended for Windows — use SHFileOperation there.
		/// </summary>
		internal static bool MoveToTrash(string filePath) {
			if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
				return MoveToTrashMacOS(filePath);
			if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
				return MoveToTrashLinux(filePath);
			return false;
		}

		static bool MoveToTrashLinux(string filePath) {
			// Freedesktop.org Trash specification: https://specifications.freedesktop.org/trash-spec/
			string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME")
				?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
			string filesDir = Path.Combine(dataHome, "Trash", "files");
			string infoDir = Path.Combine(dataHome, "Trash", "info");

			try {
				Directory.CreateDirectory(filesDir);
				Directory.CreateDirectory(infoDir);
			}
			catch {
				return false;
			}

			// If the file is on a different filesystem (e.g. network share), skip trash
			// to avoid downloading the entire file to the local trash directory.
			if (!IsOnSameFileSystem(filePath, filesDir))
				return false;

			string fileName = Path.GetFileName(filePath);
			string destPath = Path.Combine(filesDir, fileName);
			string infoPath = Path.Combine(infoDir, fileName + ".trashinfo");

			// Resolve name conflicts
			int counter = 1;
			while (File.Exists(destPath) || File.Exists(infoPath)) {
				string newName = $"{Path.GetFileNameWithoutExtension(fileName)}_{counter++}{Path.GetExtension(fileName)}";
				destPath = Path.Combine(filesDir, newName);
				infoPath = Path.Combine(infoDir, newName + ".trashinfo");
			}

			string trashInfo = $"[Trash Info]\nPath={filePath}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n";
			try {
				File.WriteAllText(infoPath, trashInfo);
				File.Move(filePath, destPath);
				return true;
			}
			catch {
				try { File.Delete(infoPath); } catch { /* ignore */ }
				return false;
			}
		}

		/// <summary>
		/// Checks whether two paths reside on the same mounted filesystem by comparing
		/// their mount points from <see cref="DriveInfo.GetDrives"/>.
		/// </summary>
		internal static bool IsOnSameFileSystem(string path1, string path2) {
			try {
				string fullPath1 = Path.GetFullPath(path1);
				string fullPath2 = Path.GetFullPath(path2);
				var drives = DriveInfo.GetDrives();
				return GetMountPoint(fullPath1, drives) == GetMountPoint(fullPath2, drives);
			}
			catch {
				return true; // assume same filesystem on error — let File.Move decide
			}
		}

		static string GetMountPoint(string fullPath, DriveInfo[] drives) {
			string bestMatch = "/";
			foreach (var drive in drives) {
				if (fullPath.StartsWith(drive.Name, StringComparison.Ordinal) && drive.Name.Length > bestMatch.Length)
					bestMatch = drive.Name;
			}
			return bestMatch;
		}

		static bool MoveToTrashMacOS(string filePath) {
			// ~/.Trash is the standard macOS trash for the home volume.
			// For files on other volumes, macOS uses <volume>/.Trashes/<uid>/ — but that
			// requires a volume-specific trash implementation. Retain the file if unavailable.
			string trashDir = Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");

			try {
				Directory.CreateDirectory(trashDir);
			}
			catch {
				return false;
			}

			// If the file is on a different volume, skip trash to avoid cross-volume copy.
			if (!IsOnSameFileSystem(filePath, trashDir))
				return false;

			string fileName = Path.GetFileName(filePath);
			string destPath = Path.Combine(trashDir, fileName);

			// Resolve name conflicts
			int counter = 1;
			while (File.Exists(destPath)) {
				destPath = Path.Combine(trashDir,
					$"{Path.GetFileNameWithoutExtension(fileName)}_{counter++}{Path.GetExtension(fileName)}");
			}

			try {
				File.Move(filePath, destPath);
				return true;
			}
			catch {
				return false;
			}
		}
	}
}
