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

namespace VDF.Core.Utils {
	internal static class FileAvailability {
		internal static bool? Probe(string fullPath) => Probe(fullPath, null);

		// Keep only requested names. Even when the directory contains millions
		// of entries it is scanned at most once per batch. Never commit partial
		// listings or infer absence from an inaccessible parent.
		internal static Dictionary<string, bool?> ProbeBatch(IEnumerable<string> paths, CancellationToken token,
			Func<string, IEnumerable<string>>? enumerate = null) {
			enumerate ??= Directory.EnumerateFileSystemEntries;
			var comparer = PathComparer.ForCurrentPlatform;
			var results = new Dictionary<string, bool?>(comparer);
			var pending = new Dictionary<string, List<(string Path, string Child)>>(comparer);
			foreach (string path in paths) {
				token.ThrowIfCancellationRequested();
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
