// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using VDF.Core.Utils;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;

namespace VDF.GUI.Data {
	// A fresh scan or manual import has no persistent row IDs. Bind the
	// comparison to the published backup and provider, never to a different
	// review which happens to have the same number of groups.
	internal sealed class InMemoryResultSnapshot(string package, ResultPackageRevision revision, ThumbPack? provider) {
		Dictionary<Guid, byte[]>? signatures;
		internal bool Matches(string path, ThumbPack? current) =>
			PathComparer.ForCurrentPlatform.Equals(path, package) && ReferenceEquals(current, provider);

		static Dictionary<Guid, byte[]> Summarize(IEnumerable<(Guid Group, byte[] Row)> rows, CancellationToken token) {
			var result = new Dictionary<Guid, byte[]>();
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			foreach (var (group, row) in rows) {
				token.ThrowIfCancellationRequested();
				if (!result.TryGetValue(group, out var digest)) result[group] = digest = new byte[32];
				hash.AppendData(digest);
				hash.AppendData(row);
				hash.GetHashAndReset(digest);
			}
			return result;
		}

		Dictionary<Guid, byte[]> ReadPublished(ResultDeltaLog log, CancellationToken token) {
			using var zip = ZipFile.OpenRead(package);
			return Summarize(ResultDeltaReplay.ReadRows(zip, log, token).Select(row =>
				(ResultDeltaReplay.Group(row.Payload) ?? throw new InvalidDataException("Missing group in backup."), row.Payload)), token);
		}

		internal InMemoryResultSnapshot Append(IReadOnlyList<DuplicateItemVM> items, Action<Action> publish, CancellationToken token) {
			using var log = ResultDeltaLog.Open(package);
			if (ResultPackageRevision.Read(package) != revision || log.Generation != revision.Generation)
				throw new IOException("The result backup was replaced. Reopen it before merging.");
			signatures ??= ReadPublished(log, token);
			var next = Summarize(items.Select(row => (row.ItemInfo.GroupId,
				JsonSerializer.SerializeToUtf8Bytes(row, GuiJsonFieldsContext.Default.DuplicateItemVM))), token);
			var dirty = new HashSet<Guid>();
			foreach (var (id, digest) in next)
				if (!signatures.TryGetValue(id, out var previous) || !previous.AsSpan().SequenceEqual(digest)) dirty.Add(id);
			IEnumerable<(Guid?, IEnumerable<DuplicateItemVM>)> Changes() {
				foreach (var id in signatures.Keys)
					if (!next.ContainsKey(id)) yield return (id, []);
				foreach (var group in items.Where(row => dirty.Contains(row.ItemInfo.GroupId)).GroupBy(row => row.ItemInfo.GroupId))
					yield return (signatures.ContainsKey(group.Key) ? group.Key : null, group);
			}
			using var files = IncrementalStageFiles.Create(package, token);
			long previewBoundary = provider?.CaptureDeltaBoundary() ?? 0;
			DiskResultIndex.WriteGroupPatch(files.PackagePath, Changes(), zip => provider?.WriteDeltaEntries(zip, token), token);
			using var lease = DiskResultIndex.AcquireBuildLease(package + ".browse.sqlite", token);
			if (ResultPackageRevision.Read(package) != revision) throw new IOException("The backup changed while saving.");
			using var committed = log.Commit(files.PackagePath, publish, token);
			provider?.MarkDeltaBoundary(previewBoundary);
			return new InMemoryResultSnapshot(package, revision with { Generation = committed.Generation }, provider) { signatures = next };
		}
	}
}
