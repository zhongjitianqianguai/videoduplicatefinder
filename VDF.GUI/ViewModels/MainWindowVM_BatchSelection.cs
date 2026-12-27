// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using System.Threading;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM : ReactiveObject {
		CancellationTokenSource? selectionCancellation;
		internal sealed class UndoStep {
			List<SelectionChange>? direct;
			byte[]? packed;
			int count;

			internal UndoStep(List<SelectionChange> changes) => Store(changes);

			void Store(List<SelectionChange> changes) {
				count = changes.Count;
				if (count < 1024 || changes.Any(change => change.Item != null)) {
					direct = changes;
					packed = null;
					return;
				}
				using var buffer = new MemoryStream();
				using (var compressed = new System.IO.Compression.DeflateStream(buffer,
					System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
				using (var output = new BinaryWriter(compressed)) {
					long previous = 0;
					foreach (var change in changes) {
						long delta = unchecked(change.Id - previous);
						output.Write7BitEncodedInt64((delta << 1) ^ (delta >> 63));
						output.Write7BitEncodedInt64(change.Bytes);
						output.Write(change.OriginalChecked);
						output.Write(change.OldChecked);
						previous = change.Id;
					}
				}
				packed = buffer.ToArray();
				direct = null;
			}

			internal List<SelectionChange> Read() {
				if (direct != null) return direct;
				using var buffer = new MemoryStream(packed!, writable: false);
				using var stream = new System.IO.Compression.DeflateStream(buffer, System.IO.Compression.CompressionMode.Decompress);
				using var input = new BinaryReader(stream);
				var result = new List<SelectionChange>(count);
				long id = 0;
				for (int i = 0; i < count; i++) {
					long code = input.Read7BitEncodedInt64();
					id = unchecked(id + ((code >>> 1) ^ -(code & 1)));
					result.Add(new(null, id, input.Read7BitEncodedInt64(), input.ReadBoolean(), input.ReadBoolean()));
				}
				return result;
			}

			internal bool Prune(IReadOnlySet<long> removed) {
				var step = Read();
				if (step.RemoveAll(change => removed.Contains(change.Id)) != 0) Store(step);
				return count == 0;
			}

			internal void Rebase(IReadOnlyDictionary<long, bool> checks) {
				var step = Read();
				bool changed = false;
				for (int i = 0; i < step.Count; i++)
					if (checks.TryGetValue(step[i].Id, out bool value)) {
						step[i] = step[i] with { OriginalChecked = value };
						changed = true;
					}
				if (changed) Store(step);
			}
		}
		internal enum SelectionRule { Identical, Smallest, Oldest, Newest, Quality, Clear, Invert, Missing, Preview }

		// Undo for a paged view must not pin the deserialized rows or their thumbnails.
		internal readonly record struct SelectionChange(DuplicateItemVM? Item, long Id, long Bytes, bool OriginalChecked, bool OldChecked) {
			internal static SelectionChange Capture(DuplicateItemVM row, bool indexed) =>
				new(indexed ? null : row, row.IndexedResultId, CheckedSizeOf(row), row.IndexedOriginalChecked, row.Checked);

			internal void Apply(Dictionary<long, bool> checks, Dictionary<long, DiskResultRowEdit> edits, bool undo) {
				bool value = undo ? OldChecked : !OldChecked;
				edits.TryGetValue(Id, out var edit);
				if (value == OriginalChecked) checks.Remove(Id);
				else checks[Id] = value;
				if (value != OriginalChecked || edit.Ai != null || edit.Thumbnail != null)
					edits[Id] = edit with { Bytes = Bytes };
				else edits.Remove(Id);
			}
		}

		internal static IEnumerable<List<DuplicateItemVM>> SelectionGroups(DiskResultIndex index, DiskResultQuery query,
			IReadOnlyDictionary<long, DiskResultRowEdit> edits, IReadOnlyDictionary<long, bool> checks, CancellationToken token, bool onlyChecked = false) {
			foreach (var group in index.ReadSelectionGroups(token, onlyChecked ? checks : null)) {
				foreach (var row in group) ApplyIndexedEdits(row, edits, checks);
				bool show = (!query.OnlyCheckedGroups || group.Any(row => row.Checked)) &&
					(query.PathNeedle.Length == 0 || group.Any(row => PathMatchesFilter(row.ItemInfo.Path, query.PathNeedle)));
				foreach (var row in group)
					row.IsVisibleInFilter = show &&
						(query.FileType == FileTypeFilter.All || row.ItemInfo.IsImage == (query.FileType == FileTypeFilter.Images)) &&
						(query.MinSimilarity == null || row.ItemInfo.Similarity >= query.MinSimilarity.Value) &&
						(query.MaxSimilarity == null || row.ItemInfo.Similarity <= query.MaxSimilarity.Value);
				yield return group;
			}
		}

		internal static HashSet<string> ConfirmMissing(IEnumerable<string> paths, CancellationToken token,
			Func<string, bool>? accessible = null, Func<string, bool?>? probe = null) {
			using var listings = new ThreadLocal<Dictionary<string, HashSet<string>>>(() => new(PathComparer.ForCurrentPlatform));
			try {
				token.ThrowIfCancellationRequested();
				var result = ImportResultFilter.FindMissingPathsByRoot(paths, root => {
					token.ThrowIfCancellationRequested();
					return (accessible ?? Directory.Exists)(root);
				}, path => {
					token.ThrowIfCancellationRequested();
					return (probe != null ? probe(path) : FileAvailability.Probe(path, listings.Value)) != false;
				});
				token.ThrowIfCancellationRequested();
				return result.MissingPaths;
			}
			catch (AggregateException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
		}

		// One pass over the groups. Keep the original tie order: the first row follows
		// its peers for size/date sorts, and precedes them for quality comparisons.
		internal static List<SelectionChange> PlanSelection(IEnumerable<List<DuplicateItemVM>> groups,
			SelectionRule rule, bool indexed, IReadOnlyList<DuplicateItemVM> highlighted,
			IReadOnlyList<string> qualityOrder, CancellationToken token, CleanupDryRunReport? preview = null, string reason = "") {
			var changes = new List<SelectionChange>();
			var candidates = new List<(string Path, SelectionChange Change)>();
			var paths = new HashSet<string>(PathComparer.ForCurrentPlatform);
			string SharedPath(string path) {
				if (!indexed) return path;
				if (paths.TryGetValue(path, out var canonical)) return canonical;
				paths.Add(path);
				return path;
			}
			var keptPaths = new HashSet<string>(PathComparer.ForCurrentPlatform);
			var previewPaths = new HashSet<string>(PathComparer.ForCurrentPlatform);
			var criteria = ResolveCriteria(qualityOrder).ToArray();
			bool automatic = rule is SelectionRule.Identical or SelectionRule.Smallest or SelectionRule.Oldest
				or SelectionRule.Newest or SelectionRule.Quality;
			Dictionary<long, int>? selectedIds = null;
			Dictionary<DuplicateItemVM, int>? selectedItems = null;
			if (highlighted.Count > 1) {
				if (indexed) selectedIds = highlighted.Select((row, i) => (row.IndexedResultId, i)).ToDictionary(x => x.IndexedResultId, x => x.i);
				else {
					selectedItems = new(ReferenceEqualityComparer.Instance);
					for (int i = 0; i < highlighted.Count; i++) selectedItems[highlighted[i]] = i;
				}
			}

			foreach (var group in groups) {
				token.ThrowIfCancellationRequested();
				var scope = selectedIds != null ? group.Where(row => selectedIds.ContainsKey(row.IndexedResultId))
						.OrderBy(row => selectedIds[row.IndexedResultId]).ToList()
					: selectedItems != null ? group.Where(selectedItems.ContainsKey).OrderBy(row => selectedItems[row]).ToList()
					: group;
				if (!automatic) {
					if (rule == SelectionRule.Preview) {
						var remove = scope.Where(row => row.Checked && row.IsVisibleInFilter).ToList();
						AppendPreview(preview!, group, remove, reason, previewPaths);
						continue;
					}
					foreach (var row in scope) {
						if (!row.IsVisibleInFilter) continue;
						if (rule == SelectionRule.Missing) {
							if (!row.Checked) candidates.Add((SharedPath(row.ItemInfo.Path), SelectionChange.Capture(row, indexed)));
						}
						else if (rule == SelectionRule.Invert || row.Checked)
							changes.Add(SelectionChange.Capture(row, indexed));
					}
					continue;
				}
				var desired = PreferredChecks(scope, rule, criteria);
				foreach (var row in group) {
					var change = SelectionChange.Capture(row, indexed);
					bool check = desired.TryGetValue(row, out bool value) ? value : row.Checked;
					if (check) candidates.Add((SharedPath(row.ItemInfo.Path), change));
					else {
						keptPaths.Add(row.ItemInfo.Path);
						if (row.Checked) changes.Add(change);
					}
				}
			}
			if (rule == SelectionRule.Preview) {
				// An unselected occurrence in another group disappears too when
				// its physical path is deleted. Keep all affected rows in the report.
				foreach (var group in preview!.Groups) {
					token.ThrowIfCancellationRequested();
					group.KeepItems.RemoveAll(item => {
						if (!previewPaths.Contains(item.Path)) return false;
						group.RemoveItems.Add(item);
						return true;
					});
				}
				preview.Groups.RemoveAll(group => group.RemoveItems.Count == 0);
			}
			else if (rule == SelectionRule.Missing) {
				var missing = ConfirmMissing(candidates.Select(candidate => candidate.Path), token);
				foreach (var (path, change) in candidates)
					if (missing.Contains(path)) changes.Add(change);
			}
			else foreach (var (path, change) in candidates)
				if (keptPaths.Contains(path) == change.OldChecked) changes.Add(change);
			return changes;
		}

		static Dictionary<DuplicateItemVM, bool> PreferredChecks(List<DuplicateItemVM> scope, SelectionRule rule,
			QualityRanker.Criterion<DuplicateItemVM>[] criteria) {
			var desired = new Dictionary<DuplicateItemVM, bool>(ReferenceEqualityComparer.Instance);
			// Equality includes GroupId. Partitioning here also avoids a quadratic
			// unsuccessful "identical" search inside one heterogeneous group.
			static object Identity(DuplicateItemVM row) {
				var item = row.ItemInfo;
				return (item.SizeLong, item.GroupId, item.Duration, item.FrameSizeInt, item.Format, item.AudioFormat,
					item.AudioChannel, item.AudioSampleRate, item.BitRateKbs, item.Fps);
			}
			var visible = scope.Where(row => row.IsVisibleInFilter).ToList();
			if (visible.Count == 0) return desired;
			var identical = rule == SelectionRule.Identical ? visible.ToLookup(Identity) : null;
			foreach (var first in scope) {
				var peers = identical == null ? visible : identical[Identity(first)];
				var others = peers.Where(row => row.ItemInfo.Path != first.ItemInfo.Path).ToList();
				if (others.Count == 0) continue;
				DuplicateItemVM keep;
				if (rule is SelectionRule.Quality or SelectionRule.Identical) {
					others.Insert(0, first);
					keep = rule == SelectionRule.Identical ? first : QualityRanker.PickKeeper(others, criteria, row => row.ItemInfo.IsImage);
				}
				else {
					others.Add(first);
					keep = rule switch {
						SelectionRule.Oldest => others.MaxBy(row => row.ItemInfo.DateCreated)!,
						SelectionRule.Newest => others.MinBy(row => row.ItemInfo.DateCreated)!,
						_ => others.MinBy(row => row.ItemInfo.SizeLong)!
					};
				}
				desired[keep] = false;
				foreach (var row in others)
					if (!ReferenceEquals(row, keep) && (rule != SelectionRule.Quality || row.ItemInfo.Path != keep.ItemInfo.Path))
						desired[row] = true;
				break;
			}
			return desired;
		}

		void ApplyIndexedChecks(IndexedResultsSession session, List<SelectionChange> changes, bool undo) {
			if (changes.Count == 0) return;
			var visible = Duplicates.ToDictionary(row => row.IndexedResultId);
			bool suppressed = suppressSelectionUndoRecording;
			suppressSelectionUndoRecording = true;
			publishingIndexedWindow = true;
			try {
				for (int i = 0; i < changes.Count; i++) {
					var change = changes[undo ? changes.Count - 1 - i : i];
					change.Apply(session.CheckedEdits, session.EditedRows, undo);
					if (visible.TryGetValue(change.Id, out var row))
						row.Checked = undo ? change.OldChecked : !change.OldChecked;
				}
				checkedStateVersion++;
				ApplyIndexedTotals(session);
				if (!undo) PushSelectionUndoStep(changes);
			}
			finally {
				publishingIndexedWindow = false;
				suppressSelectionUndoRecording = suppressed;
			}
			if ((IsFilterEnabled && FilterGroupsWithCheckedItems) || CaptureIndexedQuery().Sort == DiskResultSort.CheckedGroups)
				RefreshIndexedQuery();
		}

		async Task<CleanupDryRunReport?> RunSelectionAsync(SelectionRule rule) {
			if (selectionCancellation != null) return null;
			var session = indexedResults;
			bool refresh = session?.PendingQuery is { IsCancellationRequested: false };
			using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session?.Lifetime.Token ?? CancellationToken.None);
			selectionCancellation = cancellation;
			var token = cancellation.Token;
			IsBusy = true;
			IsBusyOverlayText = string.Format(App.Lang["Busy.PreparingImportedResults"], TotalDuplicates);
			BeginResultWork(token, IsBusyOverlayText);
			try {
				var highlighted = GetSelectedDuplicates();
				var order = QualityCriteriaOrder.ToArray();
				var preview = rule == SelectionRule.Preview ? new CleanupDryRunReport { CreatedAt = DateTime.UtcNow } : null;
				string reason = preview == null ? "" : App.Lang["CleanupDryRun.Reason.Manual"];
				var query = CaptureIndexedQuery();
				int version = duplicatesCollectionVersion, checksVersion = checkedStateVersion;
				List<SelectionChange> changes;
				if (session != null) {
					session.PendingQuery?.Cancel();
					session.PathScan?.Cancel();
					await CancelAutomaticAiUpscaleDetection();
					var edits = new Dictionary<long, DiskResultRowEdit>(session.EditedRows);
					var checks = new Dictionary<long, bool>(session.CheckedEdits);
					await session.Remote.WaitAsync(token);
					try {
						changes = await RunIndexedAsync(session, token, () => PlanSelection(
							SelectionGroups(session.Index, query, edits, checks, token), rule, true, highlighted, order, token, preview, reason));
					}
					finally { session.Remote.Release(); }
				}
				else {
					var rows = Duplicates.ToArray();
					changes = await Task.Run(() => PlanSelection(rows.GroupBy(row => row.ItemInfo.GroupId).Select(group => group.ToList()),
						rule, false, highlighted, order, token, preview, reason), token);
				}
				token.ThrowIfCancellationRequested();
				if (version != duplicatesCollectionVersion || checksVersion != checkedStateVersion ||
					session != indexedResults || query != CaptureIndexedQuery() || !highlighted.SequenceEqual(GetSelectedDuplicates())) {
					await MessageBoxService.Show("The result list or selection changed. Please retry.");
					return null;
				}
				if (session != null) ApplyIndexedChecks(session, changes, undo: false);
				else {
					using var undoBatch = BeginSelectionUndoBatch();
					foreach (var change in changes) change.Item!.Checked = !change.OldChecked;
				}
				return preview;
			}
			catch (Exception) when (token.IsCancellationRequested) { return null; }
			catch (Exception ex) {
				Logger.Instance.Info($"Selection failed: {ex}");
				await MessageBoxService.Show(ex.Message);
				return null;
			}
			finally {
				selectionCancellation = null;
				IsBusy = false;
				FinishResultWork(token);
				if (session != null && session == indexedResults) {
					if (refresh && session.PendingQuery == null) RefreshIndexedQuery();
					else StartIndexedPathsIfIdle(session);
				}
			}
		}
	}
}
