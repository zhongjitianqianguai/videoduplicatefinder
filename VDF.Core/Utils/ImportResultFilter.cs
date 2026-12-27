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

using System.Collections.Concurrent;
using System.Linq;

namespace VDF.Core.Utils {
	/// <summary>
	/// Filters restored result rows without treating an unavailable drive as a
	/// collection of deleted files. The callbacks keep filesystem access outside
	/// the helper so the decision can be tested without touching media.
	/// </summary>
	internal static class ImportResultFilter {
		internal sealed record BlacklistFilterResult<T>(
			List<T> Items,
			int IgnoredRows,
			int SingletonRowsRemoved);

		internal sealed record MissingPathResult(
			HashSet<string> MissingPaths,
			int PathsChecked,
			int RootCount,
			int UnavailableRoots);

		internal sealed record FilterResult<T>(
			List<T> Items,
			int IgnoredRows,
			int MissingRows,
			int MissingPaths,
			int UnavailableRoots,
			int SingletonRowsRemoved);

		internal static BlacklistFilterResult<T> FilterBlacklisted<T>(
			IReadOnlyList<T> source,
			IReadOnlyCollection<string> blacklist,
			Func<T, string> pathSelector,
			Func<T, Guid> groupSelector,
			Func<string, string, bool> blacklistMatch) {
			ArgumentNullException.ThrowIfNull(source);
			ArgumentNullException.ThrowIfNull(blacklist);
			ArgumentNullException.ThrowIfNull(pathSelector);
			ArgumentNullException.ThrowIfNull(groupSelector);
			ArgumentNullException.ThrowIfNull(blacklistMatch);

			var affectedGroups = new HashSet<Guid>();
			var retained = new List<T>(source.Count);
			int ignoredRows = 0;

			foreach (T item in source) {
				string path = pathSelector(item);
				string folder = GetFolder(path);
				if (blacklist.Any(entry => !string.IsNullOrWhiteSpace(entry) && blacklistMatch(folder, entry))) {
					affectedGroups.Add(groupSelector(item));
					ignoredRows++;
					continue;
				}
				retained.Add(item);
			}

			var singletonGroups = retained
				.GroupBy(groupSelector)
				.Where(group => group.Count() == 1 && affectedGroups.Contains(group.Key))
				.Select(group => group.Key)
				.ToHashSet();
			var result = retained
				.Where(item => !singletonGroups.Contains(groupSelector(item)))
				.ToList();

			return new BlacklistFilterResult<T>(result, ignoredRows, retained.Count - result.Count);
		}

		internal static List<(string Root, List<string> Paths)> GroupPathsByRoot(IEnumerable<string> sourcePaths) {
			var comparer = PathComparer.ForCurrentPlatform;
			return sourcePaths.Where(path => !string.IsNullOrWhiteSpace(path))
				.ToHashSet(comparer)
				.Select(path => (Path: path, Root: GetRoot(path)))
				.Where(item => !string.IsNullOrEmpty(item.Root))
				.GroupBy(item => item.Root!, comparer)
				.Select(group => (Root: group.Key, Paths: group.Select(item => item.Path).ToList()))
				.ToList();
		}

		internal static MissingPathResult FindMissingPathsByRoot(
			IEnumerable<string> sourcePaths,
			Func<string, bool> rootAccessible,
			Func<string, bool> fileExists,
			Action<string, int, int>? progress = null) {
			ArgumentNullException.ThrowIfNull(sourcePaths);
			ArgumentNullException.ThrowIfNull(rootAccessible);
			ArgumentNullException.ThrowIfNull(fileExists);

			var comparer = PathComparer.ForCurrentPlatform;
			var roots = GroupPathsByRoot(sourcePaths);
			var missing = new ConcurrentBag<string>();
			int checkedPaths = 0;
			int unavailableRoots = 0;
			int completedRoots = 0;

			// Parallelism is across storage roots only. Each root has exactly one
			// sequential worker, avoiding a burst of SMB requests to one share.
			Parallel.ForEach(roots, root => {
				if (!rootAccessible(root.Root)) {
					Interlocked.Increment(ref unavailableRoots);
				}
				else {
					foreach (string path in root.Paths) {
						Interlocked.Increment(ref checkedPaths);
						if (!fileExists(path))
							missing.Add(path);
					}
				}
				int completed = Interlocked.Increment(ref completedRoots);
				progress?.Invoke(root.Root, completed, roots.Count);
			});

			return new MissingPathResult(
				new HashSet<string>(missing, comparer),
				checkedPaths,
				roots.Count,
				unavailableRoots);
		}

		internal static FilterResult<T> Filter<T>(
			IReadOnlyList<T> source,
			IReadOnlyCollection<string> blacklist,
			Func<T, string> pathSelector,
			Func<T, Guid> groupSelector,
			Func<string, string, bool> blacklistMatch,
			Func<string, bool> rootAccessible,
			Func<string, bool> fileExists) {
			var blacklisted = FilterBlacklisted(source, blacklist, pathSelector, groupSelector, blacklistMatch);
			var missing = FindMissingPathsByRoot(
				blacklisted.Items.Select(pathSelector), rootAccessible, fileExists);
			var filtered = RemoveMissing(blacklisted.Items, missing.MissingPaths, pathSelector, groupSelector);
			return new FilterResult<T>(
				filtered.Items,
				blacklisted.IgnoredRows,
				filtered.MissingRows,
				missing.MissingPaths.Count,
				missing.UnavailableRoots,
				blacklisted.SingletonRowsRemoved + filtered.SingletonRowsRemoved);
		}

		internal static MissingRowsResult<T> RemoveMissing<T>(
			IReadOnlyList<T> source,
			IReadOnlySet<string> missingPaths,
			Func<T, string> pathSelector,
			Func<T, Guid> groupSelector) {
			ArgumentNullException.ThrowIfNull(source);
			ArgumentNullException.ThrowIfNull(missingPaths);
			ArgumentNullException.ThrowIfNull(pathSelector);
			ArgumentNullException.ThrowIfNull(groupSelector);

			var affectedGroups = new HashSet<Guid>();
			var retained = new List<T>(source.Count);
			int missingRows = 0;
			foreach (T item in source) {
				if (missingPaths.Contains(pathSelector(item))) {
					affectedGroups.Add(groupSelector(item));
					missingRows++;
					continue;
				}
				retained.Add(item);
			}

			var singletonGroups = retained
				.GroupBy(groupSelector)
				.Where(group => group.Count() == 1 && affectedGroups.Contains(group.Key))
				.Select(group => group.Key)
				.ToHashSet();
			var result = retained
				.Where(item => !singletonGroups.Contains(groupSelector(item)))
				.ToList();
			return new MissingRowsResult<T>(result, missingRows, retained.Count - result.Count);
		}

		internal sealed record MissingRowsResult<T>(List<T> Items, int MissingRows, int SingletonRowsRemoved);

		static string GetFolder(string path) {
			if (string.IsNullOrWhiteSpace(path)) return string.Empty;
			try {
				return Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty;
			}
			catch {
				try {
					return Path.GetDirectoryName(path) ?? string.Empty;
				}
				catch {
					return string.Empty;
				}
			}
		}

		static string? GetRoot(string path) {
			try {
				return Path.GetPathRoot(Path.GetFullPath(path));
			}
			catch {
				return null;
			}
		}
	}
}
