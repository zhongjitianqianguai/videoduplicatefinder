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

using VDF.Core.Utils;

namespace VDF.CLI.Output {
	internal enum QueueSourceAvailability {
		Present,
		ConfirmedMissing,
		Unavailable
	}

	/// <summary>
	/// Checks source paths conservatively for queue maintenance. A missing path is
	/// confirmed only after an accessible ancestor has been fully enumerated and the
	/// next path component is absent.
	/// </summary>
	internal sealed class QueueSourceAvailabilityCache {
		readonly Dictionary<string, QueueSourceAvailability> _cache =
			new(PathComparer.ForCurrentPlatform);
		readonly Func<string, QueueSourceAvailability>? _probe;

		internal QueueSourceAvailabilityCache(Func<string, QueueSourceAvailability>? probe = null) =>
			_probe = probe;

		internal QueueSourceAvailability Get(string path) {
			if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
				return QueueSourceAvailability.Unavailable;

			string fullPath;
			try {
				fullPath = Path.GetFullPath(path);
			}
			catch (Exception ex) when (IsUnavailableException(ex)) {
				return QueueSourceAvailability.Unavailable;
			}

			if (_cache.TryGetValue(fullPath, out QueueSourceAvailability availability))
				return availability;

			try {
				availability = _probe == null ? Probe(fullPath) : _probe(fullPath);
			}
			catch (Exception ex) when (IsUnavailableException(ex)) {
				availability = QueueSourceAvailability.Unavailable;
			}
			_cache.Add(fullPath, availability);
			return availability;
		}

		static QueueSourceAvailability Probe(string fullPath) => FileAvailability.Probe(fullPath) switch {
			true => QueueSourceAvailability.Present,
			false => QueueSourceAvailability.ConfirmedMissing,
			null => QueueSourceAvailability.Unavailable
		};

		static bool IsUnavailableException(Exception exception) =>
			FileAvailability.IsUnavailableException(exception);
	}
}
