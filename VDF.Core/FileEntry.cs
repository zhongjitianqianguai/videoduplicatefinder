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

using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using MemoryPack;
using VDF.Core.Utils;

namespace VDF.Core {

	[MemoryPackable(GenerateType.VersionTolerant)]
	[DebuggerDisplay("{" + nameof(_Path) + ",nq}")]
	public partial class FileEntry {
#pragma warning disable CS8618 // Non-nullable field is uninitialized.
		[MemoryPackConstructor]
		public FileEntry() { }
#pragma warning restore CS8618 // Non-nullable field is uninitialized.
		public FileEntry(string file) : this(new FileInfo(file)) { }
		public FileEntry(FileInfo fileInfo) {
			_Path = fileInfo.FullName;
			Folder = ReuseFolder(fileInfo.Directory?.FullName ?? string.Empty);
			var extension = fileInfo.Extension;
			IsImage = FileUtils.ImageExtensions.Any(x => extension.EndsWith(x, StringComparison.OrdinalIgnoreCase));			
			DateTime fileCreationTimeUtc = fileInfo.CreationTimeUtc;
			FileCreationTimeUtc = fileCreationTimeUtc;
			DateCreated = fileCreationTimeUtc;
			DateModified = fileInfo.LastWriteTimeUtc;
			FileSize = fileInfo.Length;
			// Attributes are already populated on enumerated FileInfos, so stamping the
			// reparse flag here is free and spares the scan a per-file syscall later.
			FileAttributes attributes = fileInfo.Attributes;
			if (attributes != (FileAttributes)(-1)) {
				Flags.Set(EntryFlags.ReparsePoint, (attributes & FileAttributes.ReparsePoint) != 0);
				Flags.Set(EntryFlags.ReparsePointChecked);
			}
		}

		[MemoryPackInclude, MemoryPackOrder(0)]
		internal string _Path;
		[MemoryPackIgnore]
		public string Path {
			get => _Path;
			set {
				FileInfo fileInfo = new(value);
				_Path = fileInfo.FullName;
				Folder = fileInfo.Directory?.FullName ?? string.Empty;
			}
		 }
		[MemoryPackOrder(1)]
		public string Folder;
		// Directory walks and saved records generally contain long runs of siblings.
		// Avoid a global intern table (which would retain every directory forever).
		[ThreadStatic]
		static string? lastFolder;
		static string ReuseFolder(string folder) =>
			lastFolder != null && lastFolder == folder ? lastFolder : lastFolder = folder;
		[MemoryPackOnDeserialized]
		void ReuseSerializedFolder() => Folder = ReuseFolder(Folder);
		// Keep empty caches allocation-free on rows without any successful samples.
		// The shared empty values are only ever read by the generated writer.
		static readonly Dictionary<double, byte[]?> EmptyFrames = new();
		static readonly Dictionary<double, ulong?> EmptyHashes = new();
		Dictionary<double, byte[]?>? frames;
		Dictionary<double, ulong?>? hashes;
		[MemoryPackIgnore, JsonIgnore]
		public Dictionary<double, byte[]?> grayBytes {
			get => frames ??= new();
			set => frames = value;
		}
		[MemoryPackInclude, MemoryPackOrder(2), JsonInclude, JsonPropertyName(nameof(grayBytes))]
		internal Dictionary<double, byte[]?> StoredFrames {
			get => frames ?? EmptyFrames;
			set => frames = value is { Count: > 0 } ? value : null;
		}
		[MemoryPackIgnore]
		internal int FrameCount => frames?.Count ?? 0;
		[MemoryPackIgnore]
		internal int HashCount => hashes?.Count ?? 0;

		// A change in sampling settings can grow both dictionaries past their
		// doubling threshold. Retain every old position for offline/quick scans.
		internal void TrimSamplingCapacity() {
			frames?.TrimExcess();
			hashes?.TrimExcess();
		}
		[MemoryPackOrder(3)]
		public MediaInfo? mediaInfo;
		[MemoryPackOrder(4)]
		public EntryFlags Flags;
		[MemoryPackOrder(5)]
		public DateTime DateCreated;
		[MemoryPackOrder(6)]
		public DateTime DateModified;
		[MemoryPackOrder(7)]
		public long FileSize;
		[MemoryPackIgnore, JsonIgnore]
		public Dictionary<double, ulong?> PHashes {
			get => hashes ??= new();
			set => hashes = value;
		}
		[MemoryPackInclude, MemoryPackOrder(8), JsonInclude, JsonPropertyName(nameof(PHashes))]
		internal Dictionary<double, ulong?> StoredHashes {
			get => hashes ?? EmptyHashes;
			set => hashes = value is { Count: > 0 } ? value : null;
		}
		// Deserialize(ref existing) reuses collection instances. Keep its writes
		// away from the read-only empty sentinels used during serialization.
		[MemoryPackOnDeserializing]
		void PrepareOverwrite() {
			frames ??= new();
			hashes ??= new();
		}
		/// <summary>
		/// Aggregated audio fingerprint: one <c>uint</c> per second of audio.
		/// <c>null</c> = not yet extracted; empty array = file has no audio track.
		/// </summary>
		[MemoryPackOrder(9)]
		public uint[]? AudioFingerprint;
		/// <summary>The filesystem creation time, kept separate from DateCreated's display/capture date.</summary>
		[MemoryPackOrder(10)]
		public DateTime? FileCreationTimeUtc;

		[MemoryPackIgnore]
		internal bool invalid = true;

		// Transient compare-phase snapshot, built by ScanEngine.ScanForDuplicates and
		// cleared when the phase ends. compareGray holds the gray-byte arrays aligned
		// with the scan's thumbnail position order, comparePHashes holds the hashes for
		// those positions, and compareIndex is the entry's position in the scan list. The per-pair
		// hot path reads these instead of probing Dictionary<double,...> with computed
		// keys and hashing the full path string for every candidate pair.
		[MemoryPackIgnore]
		internal byte[]?[]? compareGray;
		[MemoryPackIgnore]
		internal ulong?[]? comparePHashes;
		[MemoryPackIgnore]
		internal int compareIndex;

		[MemoryPackIgnore]
		internal bool IsImage {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.IsImage);
			set => Flags.Set(EntryFlags.IsImage, value);
		}
		[MemoryPackIgnore]
		public bool IsManuallyExcluded {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.ManuallyExcluded);
			protected set => Flags.Set(EntryFlags.ManuallyExcluded, value);
		}
		[MemoryPackIgnore]
		public bool HasMetadataError {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.MetadataError);
			protected set => Flags.Set(EntryFlags.MetadataError, value);
		}
		[MemoryPackIgnore]
		public bool HasThubmanilError {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.ThumbnailError);
			protected set => Flags.Set(EntryFlags.ThumbnailError, value);
		}
		[MemoryPackIgnore]
		public bool IsTooDark {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.TooDark);
			protected set => Flags.Set(EntryFlags.TooDark, value);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public double GetGrayBytesIndex(float position) => GetGrayBytesIndex(position, null);
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public double GetGrayBytesIndex(float position, double? maxSamplingDurationSeconds) {
			double durationSeconds = mediaInfo!.Duration.TotalSeconds;
			if (maxSamplingDurationSeconds.HasValue && maxSamplingDurationSeconds.Value > 0d && durationSeconds > maxSamplingDurationSeconds.Value)
				durationSeconds = maxSamplingDurationSeconds.Value;
			if (mediaInfo.Duration.TotalSeconds is > 0 and < 1) {
				var video = mediaInfo.Streams?.Where(s => s.CodecType == "video").MaxBy(s => (long)s.Width * s.Height);
				return MediaInfo.SampleSeconds(durationSeconds, position, video?.FrameRate ?? 0);
			}
			return durationSeconds * position;
		}
		public override bool Equals(object? obj) =>
			obj is FileEntry entry &&
			Path.Equals(entry.Path, CoreUtils.IsWindows ?
				StringComparison.OrdinalIgnoreCase :
				StringComparison.Ordinal);

		public override int GetHashCode() => CoreUtils.IsWindows ?
			StringComparer.OrdinalIgnoreCase.GetHashCode(Path) :
			HashCode.Combine(Path);

		// Dialog edits are path-only. Never mutate the key of an entry that is
		// still in the live HashSet, or copy its potentially large frame data.
		internal FileEntry WithPath(string path) {
			if (StringComparer.Ordinal.Equals(Path, path)) return this;
			var copy = (FileEntry)MemberwiseClone();
			copy.Path = path;
			return copy;
		}
	}
}
