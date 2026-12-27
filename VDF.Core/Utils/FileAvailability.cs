// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or (at your
//     option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Security;
using System.Linq;
using System.IO.Enumeration;

namespace VDF.Core.Utils {
	internal static class FileAvailability {
		// A comparison gets its own post-sampling view. Only a positive exact
		// match from a regular file can replace a path probe. Never infer absence
		// from a directory listing, even when enumeration completed successfully.
		internal static HashSet<string>? ReadComparisonDirectory(string folder, List<FileEntry> group,
			PauseTokenSource pause, CancellationToken token, Func<string, IEnumerable<string?>>? enumerate = null) {
			token.ThrowIfCancellationRequested();
			if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)) return null;
			var remaining = new HashSet<string>(StringComparer.Ordinal);
			for (int i = 0; i < group.Count; i++) {
				if ((i & 255) == 0) {
					token.ThrowIfCancellationRequested();
					pause.WaitWhilePaused(token);
				}
				var row = group[i];
				if (!row.Flags.Any(EntryFlags.ReparsePoint | EntryFlags.MissingAtLastScan))
					remaining.Add(row.Path);
			}
			return ReadRegularMatches(folder, remaining, pause, token, enumerate);
		}

		// The caller supplies a disposable set of exact spellings. On a failed
		// enumeration discard the entire result, including any partial matches.
		internal static HashSet<string>? ReadRegularMatches(string folder, HashSet<string> remaining, PauseTokenSource pause,
			CancellationToken token, Func<string, IEnumerable<string?>>? enumerate = null) {
			if (remaining.Count < 4) return null;
			var present = new HashSet<string>(StringComparer.Ordinal);
			try {
				var listing = (enumerate ?? EnumerateRegularFiles)(folder);
				// Don't walk an enormous unrelated folder for a handful of old paths.
				long limit = Math.Max(4096, (long)remaining.Count * 8);
				foreach (var path in listing) {
					token.ThrowIfCancellationRequested();
					pause.WaitWhilePaused(token);
					if (path != null && remaining.TryGetValue(path, out var original)) {
						present.Add(original);
						remaining.Remove(original);
					}
					if (remaining.Count == 0 || --limit == 0) break;
				}
				return present;
			}
			catch (Exception ex) when (IsUnavailableException(ex)) { return null; }
		}

		static IEnumerable<string?> EnumerateRegularFiles(string folder) {
			const FileAttributes special = FileAttributes.Directory | FileAttributes.ReparsePoint |
				FileAttributes.Offline | FileAttributes.Device;
			return new FileSystemEnumerable<string?>(folder,
				(ref FileSystemEntry e) => (e.Attributes & special) == 0 ? e.ToFullPath() : null,
				new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, BufferSize = 64 * 1024 });
		}

		internal static bool? Probe(string fullPath) => Probe(fullPath, null);

		// Scan exclusions can leave many existing files (e.g. generated frames)
		// out of the discovery pass. Only resolve positive, exact matches here.
		// All other paths still go through the full missing/unknown proof below.
		internal static Dictionary<string, bool?> ProbeRemovals(HashSet<string> paths, int parallelism,
			PauseTokenSource pause, CancellationToken token, out int confirmed) {
			confirmed = 0;
			if (!OperatingSystem.IsWindows() || paths.Count < 4) return ProbeBatch(paths, token);
			var folders = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
			foreach (var path in paths) {
				token.ThrowIfCancellationRequested();
				if (Path.GetDirectoryName(path) is not { Length: > 0 } folder || !Path.IsPathFullyQualified(folder)) continue;
				if (!folders.TryGetValue(folder, out var names)) folders[folder] = names = new(StringComparer.Ordinal);
				names.Add(path);
			}
			var found = new HashSet<string>(StringComparer.Ordinal);
			Parallel.ForEach(folders, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token }, pair => {
				pause.WaitWhilePaused(token);
				var present = ReadRegularMatches(pair.Key, pair.Value, pause, token);
				if (present != null) lock (found) found.UnionWith(present);
			});
			confirmed = found.Count;
			var results = ProbeBatch(paths.Where(path => !found.Contains(path)), token, pause: pause);
			foreach (var path in found) results[path] = true;
			return results;
		}

		// Keep only requested names. Even when the directory contains millions
		// of entries it is scanned at most once per batch. Never commit partial
		// listings or infer absence from an inaccessible parent.
		internal static Dictionary<string, bool?> ProbeBatch(IEnumerable<string> paths, CancellationToken token,
			Func<string, IEnumerable<string>>? enumerate = null, PauseTokenSource? pause = null) {
			enumerate ??= Directory.EnumerateFileSystemEntries;
			var comparer = PathComparer.ForCurrentPlatform;
			var results = new Dictionary<string, bool?>(comparer);
			var pending = new Dictionary<string, List<(string Path, string Child)>>(comparer);
			foreach (string path in paths) {
				token.ThrowIfCancellationRequested();
				pause?.WaitWhilePaused(token);
				if (!results.TryAdd(path, null)) continue;
				try {
					_ = File.GetAttributes(path);
					results[path] = true;
					continue;
				}
				catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
				catch (Exception ex) when (IsUnavailableException(ex)) { continue; }
				string? child = path;
				while (Path.GetDirectoryName(child) is { Length: > 0 } parent) {
					token.ThrowIfCancellationRequested();
					try {
						if ((File.GetAttributes(parent) & FileAttributes.Directory) == 0) {
							results[path] = false;
							break;
						}
						if (!pending.TryGetValue(parent, out var requests))
							pending.Add(parent, requests = []);
						requests.Add((path, child));
						break;
					}
					catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { child = parent; }
					catch (Exception ex) when (IsUnavailableException(ex)) { break; }
				}
			}
			foreach (var (directory, requests) in pending) {
				token.ThrowIfCancellationRequested();
				var absent = requests.Select(r => r.Child).ToHashSet(comparer);
				try {
					foreach (var item in enumerate(directory)) {
						token.ThrowIfCancellationRequested();
						pause?.WaitWhilePaused(token);
						absent.Remove(item);
					}
				}
				catch (Exception ex) when (IsUnavailableException(ex)) { continue; }
				foreach (var (path, child) in requests) {
					token.ThrowIfCancellationRequested();
					if (!absent.Contains(child)) {
						if (comparer.Equals(path, child)) results[path] = true;
						continue;
					}
					// A file could have reappeared during a long enumeration.
					try {
						_ = File.GetAttributes(path);
						results[path] = true;
					}
					catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { results[path] = false; }
					catch (Exception ex) when (IsUnavailableException(ex)) { }
				}
			}
			return results;
		}

		internal static bool? Probe(string fullPath, Dictionary<string, HashSet<string>>? directoryListings) {
			try {
				_ = File.GetAttributes(fullPath);
				return true;
			}
			catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
			catch (Exception ex) when (IsUnavailableException(ex)) {
				return null;
			}

			string? root = Path.GetPathRoot(fullPath);
			string? current = Path.GetDirectoryName(fullPath);
			if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(current))
				return null;

			var remainingComponents = new Stack<string>();
			string targetName = Path.GetFileName(fullPath);
			if (string.IsNullOrEmpty(targetName)) return null;
			remainingComponents.Push(targetName);

			while (true) {
				FileAttributes attributes;
				try {
					attributes = File.GetAttributes(current);
				}
				catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
					if (PathComparer.ForCurrentPlatform.Equals(current, root))
						return null;

					string? parent = Path.GetDirectoryName(current);
					string component = Path.GetFileName(current);
					if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(component))
						return null;
					remainingComponents.Push(component);
					current = parent;
					continue;
				}
				catch (Exception ex) when (IsUnavailableException(ex)) {
					return null;
				}

				if ((attributes & FileAttributes.Directory) == 0)
					return false;

				string nextPath = Path.Combine(current, remainingComponents.Pop());
				try {
					if (!ContainsChild(current, nextPath, directoryListings)) return false;
				}
				catch (Exception ex) when (IsUnavailableException(ex)) {
					return null;
				}

				// The child is listed, but we already failed to stat it while ascending.
				// A stale directory listing or a rename cannot prove a deeper path missing.
				return remainingComponents.Count == 0 ? true : null;
			}
		}

		static bool ContainsChild(string directory, string child, Dictionary<string, HashSet<string>>? listings) {
			if (listings != null && listings.TryGetValue(directory, out var cached)) return cached.Contains(child);
			// Cache only complete small directories. An interrupted enumeration cannot prove absence.
			HashSet<string>? entries = listings is { Count: < 16 } ? new(PathComparer.ForCurrentPlatform) : null;
			bool found = false;
			foreach (string path in Directory.EnumerateFileSystemEntries(directory)) {
				if (entries is { Count: >= 8192 }) entries = null;
				entries?.Add(path);
				found |= PathComparer.ForCurrentPlatform.Equals(path, child);
				if (found && entries == null) return true;
			}
			if (entries != null) listings!.Add(directory, entries);
			return found;
		}

		internal static bool IsUnavailableException(Exception exception) =>
			exception is IOException or UnauthorizedAccessException or ArgumentException or
				NotSupportedException or SecurityException;
	}
}
