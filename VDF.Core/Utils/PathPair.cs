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

namespace VDF.Core.Utils {
	/// <summary>An unordered pair of media paths used by the pair-level "not a match" list.</summary>
	public readonly struct PathPair : IEquatable<PathPair> {
		public PathPair(string first, string second) {
			First = first ?? throw new ArgumentNullException(nameof(first));
			Second = second ?? throw new ArgumentNullException(nameof(second));
		}

		public string First { get; }
		public string Second { get; }

		public bool Equals(PathPair other) {
			var comparer = PathComparer.ForCurrentPlatform;
			return comparer.Equals(First, other.First) && comparer.Equals(Second, other.Second) ||
				comparer.Equals(First, other.Second) && comparer.Equals(Second, other.First);
		}

		public override bool Equals(object? obj) => obj is PathPair other && Equals(other);

		public override int GetHashCode() {
			var comparer = PathComparer.ForCurrentPlatform;
			return comparer.GetHashCode(First) ^ comparer.GetHashCode(Second);
		}

		public static bool operator ==(PathPair left, PathPair right) => left.Equals(right);
		public static bool operator !=(PathPair left, PathPair right) => !left.Equals(right);
	}
}
