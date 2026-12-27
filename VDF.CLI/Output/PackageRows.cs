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

using System.IO.Compression;
using System.Text.Json;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;

namespace VDF.CLI.Output {
	// Keep the source open during both passes. A stored ZIP can be indexed in
	// place. Only compressed sources need a seekable scratch copy for regrouping.
	internal sealed class PackageRows : IDisposable {
		readonly FileStream source;
		readonly ZipArchive archive;
		readonly ZipArchiveEntry json;
		readonly CancellationToken token;
		readonly ResultDeltaLog snapshot;
		internal long Generation => snapshot.Generation;
		readonly record struct Location(long Offset, int Length);
		readonly Dictionary<Guid, List<Location>> groups = new();
		readonly List<Location> other = new();
		FileStream? scratch;

		internal int Version { get; private set; }
		internal bool HasThumbnails => HasThumbnailIndex || ThumbnailBytes > 0;
		internal IEnumerable<Guid> GroupIds => groups.Keys;
		internal int GroupCount => groups.Count;
		internal int Count { get; private set; }
		internal long JsonSize => json.Length;
		internal long ThumbnailBytes { get; }
		internal bool HasThumbnailIndex { get; }

		// Reports can overwrite existing files, but must never overwrite their
		// own input, a committed patch, or the manifest that joins those files.
		internal static void CheckDestination(FileInfo input, string destination) {
			string path = Path.GetFullPath(destination);
			var comparer = PathComparer.ForCurrentPlatform;
			if (comparer.Equals(path, input.FullName) || comparer.Equals(path, input.FullName + ".delta.head"))
				throw new IOException("Output would overwrite the input package or its delta manifest.");
			if (File.Exists(path)) {
				using var snapshot = ResultDeltaLog.Open(input.FullName);
				if (snapshot.Paths.Contains(path, comparer))
					throw new IOException("Output would overwrite a result delta.");
			}
		}

		internal PackageRows(FileInfo input, CancellationToken token) {
			this.token = token;
			source = input.OpenRead();
			try {
				archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
				json = archive.GetEntry("scan.json") ?? throw new InvalidDataException("The package does not contain scan.json.");
				snapshot = ResultDeltaLog.Open(input.FullName);
				ThumbnailBytes = archive.GetEntry("thumbs.pack")?.Length ?? 0;
				HasThumbnailIndex = archive.GetEntry("thumbs.idx") != null;
				foreach (string segment in snapshot.Paths) {
					token.ThrowIfCancellationRequested();
					using var delta = ZipFile.OpenRead(segment);
					ThumbnailBytes = checked(ThumbnailBytes + (delta.GetEntry("thumbs.pack")?.Length ?? 0));
					HasThumbnailIndex |= delta.GetEntry("thumbs.idx") != null;
				}
			}
			catch {
				snapshot?.Dispose();
				archive?.Dispose();
				source.Dispose();
				throw;
			}
		}

		IEnumerable<ScanResultRow> Payloads() =>
			ResultDeltaReplay.ReadRows(archive, snapshot, token, version => Version = version);

		static GuiScanResultItem Decode(byte[] payload) =>
			JsonSerializer.Deserialize(payload, CliJsonContext.Default.GuiScanResultItem)
			?? throw new JsonException("Empty result row.");

		internal IEnumerable<GuiScanResultItem> ReadRows() {
			foreach (var row in Payloads()) yield return Decode(row.Payload);
		}

		// Preserve first occurrence group order even if a mixed group's first
		// video follows another group's first video. Images cannot form video pairs.
		internal (int TotalGroups, List<GuiScanResultItem> Videos) ReadVideos(HashSet<string>? imagePaths = null,
			List<DuplicateItem>? inSourceOrder = null) {
			var order = new Dictionary<Guid, List<GuiScanResultItem>?>();
			foreach (var row in ReadRows()) {
				if (row.ItemInfo is not { } item) continue;
				order.TryAdd(item.GroupId, null);
				if (item.IsImage) {
					imagePaths?.Add(item.Path);
					continue;
				}
				inSourceOrder?.Add(item);
				(order[item.GroupId] ??= []).Add(row);
			}
			var videos = new List<GuiScanResultItem>();
			foreach (var group in order.Values)
				if (group != null) videos.AddRange(group);
			return (order.Count, videos);
		}

		internal void Index(Func<GuiScanResultItem, bool>? include = null) {
			bool stored = ZipStoredEntryLocator.TryFindStoredEntry(source, "scan.json", out var location)
				&& location.Length == json.Length && location.Crc32 == json.Crc32;
			foreach (var row in Payloads()) {
				var item = Decode(row.Payload);
				if (include != null && !include(item)) continue;
				long offset;
				if (stored && row.Offset >= 0) offset = checked(location.DataOffset + row.Offset);
				else {
					scratch ??= new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
						FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.DeleteOnClose);
					offset = ~scratch.Position;
					scratch.Write(row.Payload);
				}
				var address = new Location(offset, row.Payload.Length);
				if (item.ItemInfo is not { } info) {
					other.Add(address);
					continue;
				}
				Count++;
				if (!groups.TryGetValue(info.GroupId, out var group))
					groups.Add(info.GroupId, group = []);
				group.Add(address);
			}
			scratch?.Flush();
		}

		internal IEnumerable<GuiScanResultItem> Ungrouped() => Read(other);
		internal IEnumerable<GuiScanResultItem> Group(Guid groupId) => Read(groups[groupId]);

		IEnumerable<GuiScanResultItem> Read(List<Location> entries) {
			foreach (var entry in entries) {
				token.ThrowIfCancellationRequested();
				var file = entry.Offset < 0 ? scratch! : source;
				file.Position = entry.Offset < 0 ? ~entry.Offset : entry.Offset;
				var payload = new byte[entry.Length];
				file.ReadExactly(payload);
				yield return Decode(payload);
			}
		}

		public void Dispose() {
			snapshot.Dispose();
			scratch?.Dispose();
			archive.Dispose();
			source.Dispose();
		}
	}
}
