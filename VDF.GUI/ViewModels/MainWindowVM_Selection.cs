// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GPLv3 as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU General Public License for more details.
//     You should have received a copy of the GNU General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using System.Reactive;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DynamicExpresso;
using DynamicExpresso.Exceptions;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM : ReactiveObject {

		public List<string> QualityCriteriaOrder {
			get => SettingsFile.Instance.QualityCriteriaOrder;
			set => SettingsFile.Instance.QualityCriteriaOrder = value;
		}

		// When more than one row is highlighted in the grid, scope Selection-menu
		// and checked-items commands (delete/remove/blacklist/symlink/dry-run) to
		// those rows; otherwise fall back to the full list.
		List<DuplicateItemVM> ScopedDuplicates() {
			var selected = GetSelectedDuplicates();
			return selected.Count > 1 ? selected : Duplicates.ToList();
		}

		// Automatic selectors must keep a physical file if any overlapping row
		// retains it. Manual checkbox/full-group selection remains unchanged.
		void PreserveAutomaticKeepers() => PreserveAutomaticKeepers(Duplicates);

		internal static void PreserveAutomaticKeepers(IEnumerable<DuplicateItemVM> source) {
			var rows = source.ToList();
			var keptPaths = rows.Where(row => !row.Checked)
				.Select(row => row.ItemInfo.Path).ToHashSet(PathComparer.ForCurrentPlatform);
			foreach (var row in rows)
				if (keptPaths.Contains(row.ItemInfo.Path)) row.Checked = false;
		}

		public ReactiveCommand<Unit, Unit> OpenCustomSelectionCommand => ReactiveCommand.Create(() => {
			CustomSelectionView dlg = new(string.Empty);
			dlg.Show(ApplicationHelpers.MainWindow);
		});

		public ReactiveCommand<Unit, Unit> CheckCustomCommand => ReactiveCommand.CreateFromTask(async () => {
			ExpressionBuilder dlg = new();
			((ExpressionBuilderVM)dlg.DataContext!).ExpressionText = SettingsFile.Instance.LastCustomSelectExpression;
			bool res = await dlg.ShowDialog<bool>(ApplicationHelpers.MainWindow);
			if (!res) return;

			var expression = ((ExpressionBuilderVM)dlg.DataContext).ExpressionText;
			SettingsFile.Instance.LastCustomSelectExpression = expression;
			UpdateExpressionHistory(expression);

			HashSet<Guid> blackListGroupID = new();
			bool skipIfAllMatches = false;
			bool userAsked = false;

			const string shortIdentifier = "item";

			Func<DuplicateItem, bool> interpreter;
			try {
				// Use PrimitiveTypes only — avoids registering types like Convert, Activator, etc.
				// that could be abused if a malicious expression is loaded from a crafted settings file.
				// Assignments are disabled: "item.IsBestSize = true" (a typo for ==) would otherwise
				// WRITE the property on every item and match everything; now it's a parse error.
				interpreter = new Interpreter(InterpreterOptions.PrimitiveTypes | InterpreterOptions.SystemKeywords)
					.EnableAssignment(AssignmentOperators.None)
					.Reference(typeof(TimeSpan))
					.Reference(typeof(Math))
					.Reference(typeof(Regex))
					.ParseAsDelegate<Func<DuplicateItem, bool>>(SettingsFile.Instance.LastCustomSelectExpression, shortIdentifier);
			}
			catch (Exception ex) {
				await MessageBoxService.Show($"Expression error: {ex.Message}");
				return;
			}

			if (indexedResults is { } session) {
				var highlighted = GetSelectedDuplicates();
				var selected = highlighted.Count > 1 ? highlighted.Select(row => row.IndexedResultId).ToHashSet() : null;
				try {
					var matches = new List<SelectionChange>();
					var all = new List<SelectionChange>();
					string? example = await ReadIndexedOperationAsync(session, (groups, token) => {
						string? sample = null;
						foreach (var group in groups) {
							var visible = group.Where(r => r.IsVisibleInFilter && (selected == null || selected.Contains(r.IndexedResultId))).ToList();
							if (visible.Count == 0) continue;
							var hit = visible.Where(row => interpreter(row.ItemInfo)).ToList();
							if (hit.Count == visible.Count) sample ??= visible[0].ItemInfo.Path;
							foreach (var row in hit.Where(row => !row.Checked))
								(hit.Count == visible.Count ? all : matches).Add(SelectionChange.Capture(row, true));
						}
						return sample;
					});
					if (example != null && await MessageBoxService.Show(
						$"There are groups where all items match your expression, for example '{example}'.{Environment.NewLine}{Environment.NewLine}Do you want to have all items checked (Yes)? Or do you want to have NO items in these groups checked (No)?",
						MessageBoxButtons.Yes | MessageBoxButtons.No) == MessageBoxButtons.Yes)
						matches.AddRange(all);
					if (session == indexedResults) ApplyIndexedChecks(session, matches, undo: false);
				}
				catch (Exception ex) { await MessageBoxService.Show(ex.Message); }
				return;
			}
			var groups = ScopedDuplicates()
							.Where(d => d.IsVisibleInFilter)
							.GroupBy(d => d.ItemInfo.GroupId)
							.ToList();

			var matchResults = groups
								.AsParallel()
								.Select(group => new {
									GroupId = group.Key,
									Items = group.ToList(),
									Matches = group.Where(item => interpreter(item.ItemInfo)).ToList()
								})
								.ToList();

			using var undoBatch = BeginSelectionUndoBatch();
			foreach (var result in matchResults) {
				if (result.Matches.Count == 0)
					continue;

				if (result.Matches.Count == result.Items.Count) {
					if (!userAsked) {
						var examplePath = result.Items.First().ItemInfo.Path;
						var message = $"There are groups where all items match your expression, for example '{examplePath}'.{Environment.NewLine}{Environment.NewLine}Do you want to have all items checked (Yes)? Or do you want to have NO items in these groups checked (No)?";

						var dialogResult = await MessageBoxService.Show(message, MessageBoxButtons.Yes | MessageBoxButtons.No);
						skipIfAllMatches = dialogResult == MessageBoxButtons.No;
						userAsked = true;
					}

					if (skipIfAllMatches)
						continue;
				}

				foreach (var dup in result.Matches)
					dup.Checked = true;
			}
		});

		public ReactiveCommand<Unit, Unit> CheckWhenIdenticalCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Identical);
		});

		public ReactiveCommand<Unit, Unit> CheckWhenIdenticalButSizeCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Smallest);
		});

		public ReactiveCommand<Unit, Unit> CheckOldestCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Oldest);
		});

		public ReactiveCommand<Unit, Unit> CheckNewestCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Newest);
		});

		public ReactiveCommand<Unit, Unit> CheckMissingFilesCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Missing);
		});

		public ReactiveCommand<Unit, Unit> ClearCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Clear);
		});

		public ReactiveCommand<Unit, Unit> InvertCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			await RunSelectionAsync(SelectionRule.Invert);
		});

		public ReactiveCommand<Unit, Unit> CheckLowestQualityCommand => ReactiveCommand.CreateFromTask(async () => {
			var result = await new QualityOrderDialog().ShowDialog<List<string>>(ApplicationHelpers.MainWindow);
			if (result == null || result.Count == 0) return;
			QualityCriteriaOrder = result;
			await RunSelectionAsync(SelectionRule.Quality);
		});

		public ReactiveCommand<DuplicateItemVM, Unit> RemoveSingleItemCommand => ReactiveCommand.CreateFromTask<DuplicateItemVM>(async item => {
			if (item == null) return;
			if (indexedResults is { } session) {
				await RemoveIndexedRowsAsync(session, [item]);
				return;
			}
			Duplicates.Remove(item);
			view?.Refresh();
			RefreshGroupStats();
		});

		public ReactiveCommand<Unit, Unit> DeleteHighlightedCommand => ReactiveCommand.CreateFromTask(async () => {
			var selected = GetSelectedDuplicates();
			if (selected.Count == 0) return;
			if (indexedResults is { } session) {
				await RemoveIndexedRowsAsync(session, selected);
				return;
			}
			foreach (var item in selected) Duplicates.Remove(item);
			RefreshGroupStats();
			view?.Refresh();
		});

		async Task RemoveIndexedRowsAsync(IndexedResultsSession session, IReadOnlyList<DuplicateItemVM> rows) {
			var removed = new HashSet<long>(session.RemovedRows);
			foreach (var row in rows)
				if (row.IndexedResultId > 0 && activeDuplicateItems.Contains(row)) removed.Add(row.IndexedResultId);
			if (removed.Count == session.RemovedRows.Count) return;
			IsBusy = true;
			try { await QueryIndexedResultsAsync(session, false, session.Lifetime.Token, removed); }
			finally { IsBusy = false; StartIndexedPathsIfIdle(session); }
		}

		public ReactiveCommand<Unit, Unit> DeleteCheckedItemsWithPromptCommand => ReactiveCommand.CreateFromTask(async () => {
			var origin = indexedResults;
			var doDelete = await ReadCheckedItemsAsync(forDeletion: true);
			if (doDelete.Count == 0) {
				await MessageBoxService.Show(App.Lang["Message.NoMatchingDuplicates"]);
				return;
			}
			MessageBoxButtons? dlgResult = await MessageBoxService.Show(App.Lang["Message.DeleteFromDiskPrompt"],
				MessageBoxButtons.Yes | MessageBoxButtons.No | MessageBoxButtons.Cancel,
				defaultButton: MessageBoxButtons.Cancel);
			if (origin == indexedResults && dlgResult is MessageBoxButtons.Yes or MessageBoxButtons.No)
				await DeleteInternal(fromDisk: dlgResult == MessageBoxButtons.Yes, toDelete: doDelete);
		});

		public ReactiveCommand<Unit, Unit> DeleteCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: true);
		});

		public ReactiveCommand<Unit, Unit> DeleteCheckedItemsPermanentlyCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: true, permanently: true);
		});

		public ReactiveCommand<Unit, Unit> RemoveCheckedItemsFromListCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: false);
		});

		public ReactiveCommand<Unit, Unit> RemoveCheckedItemsFromListAndBlacklistCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: false, blackList: true);
		});

		public ReactiveCommand<Unit, Unit> CreateSymbolLinksForCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: false, createSymbolLinksInstead: true);
		});

		public ReactiveCommand<Unit, Unit> CreateSymbolLinksForCheckedItemsAndBlacklistCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: false, blackList: true, createSymbolLinksInstead: true);
		});

		public ReactiveCommand<Unit, Unit> CreateHardLinksForCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: false, createHardLinksInstead: true);
		});

		public ReactiveCommand<Unit, Unit> CreateHardLinksForCheckedItemsAndBlacklistCommand => ReactiveCommand.CreateFromTask(async () => {
			await DeleteInternal(fromDisk: false, blackList: true, createHardLinksInstead: true);
		});

		public ReactiveCommand<Unit, Unit> ExportCheckedItemsCleanupDryRunReportCommand => ReactiveCommand.CreateFromTask(async () => {
			var report = await RunSelectionAsync(SelectionRule.Preview);
			if (report == null) return;
			if (report.Groups.Count == 0) {
				await MessageBoxService.Show(App.Lang["Message.NoMatchingDuplicates"]);
				return;
			}
			var result = await Utils.PickerDialogUtils.SaveFilePicker(new FilePickerSaveOptions {
				DefaultExtension = ".json",
				FileTypeChoices = new FilePickerFileType[] {
					new FilePickerFileType(App.Lang["CleanupDryRun.FileType"]) { Patterns = new[] { "*.json" } }
				}
			});
			if (string.IsNullOrEmpty(result)) return;
			await Task.Run(() => {
				using var file = File.Create(result);
				JsonSerializer.Serialize(file, report, GuiJsonPrettyContext.Default.CleanupDryRunReport);
			});
			await MessageBoxService.Show(App.Lang["Message.CleanupDryRunSaved"]);
		});

		public ReactiveCommand<Unit, Unit> CopyCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			var origin = indexedResults;
			var result = await Utils.PickerDialogUtils.OpenDialogPicker(
				new FolderPickerOpenOptions() {
					Title = App.Lang["Dialog.SelectFolder"]
				});

			if (result == null || result.Count == 0) return;

			if (origin != indexedResults || origin?.RefreshRequired == true || pendingDeletion != null) return;
			var completion = pendingDeletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
			IsBusy = true;
			try {
				int errors = 0;
				void Report(int done, int total) => Dispatcher.UIThread.Post(() =>
					IsBusyOverlayText = string.Format(App.Lang["Busy.Copying"], done, total));
				if (origin != null) {
					var ids = await ReadIndexedOperationAsync(origin, (groups, _) => {
						var selected = groups.SelectMany(g => g).Where(r => r.Checked).Select(r => r.IndexedResultId).ToList();
						selected.Sort();
						return selected;
					}, onlyChecked: true);
					if (ids.Count == 0) return;
					Report(0, ids.Count);
					await EditIndexedRowsAsync(origin, copies: CopyIndexedRows(() => origin.Index, ids, result[0], Report, n => errors += n));
				}
				else {
					var items = Duplicates.Where(s => s.Checked).ToList();
					if (items.Count == 0) return;
					Report(0, items.Count);
					var renames = new List<(DuplicateItemVM Item, string NewPath)>();
					errors = await Task.Run(() => Utils.FileUtils.CopyFile(items, result[0], true, false, renames, Report));
					foreach (var (item, name) in renames) item.ItemInfo.Path = name;
				}
				if (errors > 0) await MessageBoxService.Show(App.Lang["Message.CopyFailed"]);
			}
			catch (Exception ex) { await MessageBoxService.Show(ex.Message); }
			finally {
				pendingDeletion = null;
				completion.TrySetResult();
				IsBusy = false;
				if (origin != null) StartIndexedPathsIfIdle(origin);
			}
		});

		// Enumerated exactly once under the index worker lock. Preserve per-row
		// copy semantics and original collision suffix order without retaining
		// every copied VM, source path and destination path at the same time.
		internal static IEnumerable<(long Id, string Path)> CopyIndexedRows(Func<DiskResultIndex> index, List<long> ids,
			string destination, Action<int, int> report, Action<int> failed) {
			int done = 0;
			using var read = index().Connection.CreateCommand();
			read.CommandText = "SELECT path FROM rows WHERE id=$id";
			var key = read.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer);
			foreach (var batch in ids.Chunk(256)) {
				var items = new List<DuplicateItemVM>(batch.Length);
				foreach (long id in batch) {
					key.Value = id;
					var path = read.ExecuteScalar() as string ?? throw new IOException("Copy source no longer exists in the result list.");
					items.Add(new DuplicateItemVM(new DuplicateItem { Path = path }) { IndexedResultId = id });
				}
				var renames = new List<(DuplicateItemVM Item, string NewPath)>();
				failed(Utils.FileUtils.CopyFile(items, destination, true, false, renames));
				done += batch.Length;
				report(done, ids.Count);
				foreach (var pair in renames) yield return (pair.Item.IndexedResultId, pair.NewPath);
			}
		}

		public ReactiveCommand<Unit, Unit> MoveCheckedItemsCommand => ReactiveCommand.CreateFromTask(async () => {
			var origin = indexedResults;
			if (!await EnsureConfiguredDatabase()) return;
			var result = await Utils.PickerDialogUtils.OpenDialogPicker(
				new FolderPickerOpenOptions() {
					Title = App.Lang["Dialog.SelectFolder"]
				});

			if (result == null || result.Count == 0) return;

			var selectedItems = await ReadCheckedItemsAsync(forDeletion: false, uniquePaths: true);
			if (selectedItems.Count == 0 || origin != indexedResults || origin?.RefreshRequired == true || pendingDeletion != null) return;
			var completion = pendingDeletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
			IsBusy = true;
			IsBusyOverlayText = string.Format(App.Lang["Busy.Moving"], 0, selectedItems.Count);
			int errorCounter;
			var renames = new List<(DuplicateItemVM Item, string NewPath)>();
			try {
				if (origin != null) await EnsurePrivateIndexAsync(origin);
				if (origin != indexedResults) return;
				errorCounter = await Task.Run(() => {
					// Database entries must be resolved by the OLD path, before the move.
					var dbEntries = new Dictionary<DuplicateItemVM, FileEntry>(ReferenceEqualityComparer<DuplicateItemVM>.Instance);
					foreach (var item in selectedItems) {
						if (ScanEngine.GetFromDatabase(item.ItemInfo.Path, out var dbEntry))
							dbEntries[item] = dbEntry!;
					}
					int errors = Utils.FileUtils.CopyFile(selectedItems, result[0], true, true, renames,
						(done, total) => Dispatcher.UIThread.Post(() =>
							IsBusyOverlayText = string.Format(App.Lang["Busy.Moving"], done, total)));
					foreach (var (item, newPath) in renames)
						if (dbEntries.TryGetValue(item, out var entry))
							ScanEngine.UpdateFilePathInDatabase(newPath, entry);
					ScanEngine.SaveDatabase();
					return errors;
				});
			}
			catch (Exception ex) {
				errorCounter = 1;
				await MessageBoxService.Show(ex.Message);
			}
			finally {
				try {
					if (origin == indexedResults && renames.Count != 0) {
						var moves = renames.ToDictionary(pair => pair.Item.ItemInfo.Path, pair => pair.NewPath, PathComparer.ForCurrentPlatform);
						if (origin != null) await EditIndexedRowsAsync(origin, moves: moves);
						else foreach (var row in Duplicates)
							if (moves.TryGetValue(row.ItemInfo.Path, out var path)) row.ItemInfo.Path = path;
					}
				}
				catch (Exception ex) { await MessageBoxService.Show(ex.Message); }
				finally { pendingDeletion = null; completion.TrySetResult(); IsBusy = false; if (origin != null) StartIndexedPathsIfIdle(origin); }
			}
			if (errorCounter > 0)
				await MessageBoxService.Show(App.Lang["Message.MoveFailed"]);
		});

		internal async Task RunCustomSelectionAsync(CustomSelectionData data) {
			if (indexedResults is { } session) {
				var highlighted = GetSelectedDuplicates();
				var copy = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(data, GuiJsonContext.Default.CustomSelectionData),
					GuiJsonContext.Default.CustomSelectionData)!;
				try {
					var changes = await ReadIndexedOperationAsync(session, (groups, token) => PlanCustomChecks(groups, copy, highlighted));
					ApplyIndexedChecks(session, changes, undo: false);
				}
				catch (Exception ex) { await MessageBoxService.Show(ex.Message); }
				return;
			}
			using var undoBatch = BeginSelectionUndoBatch();
			ApplyCustomSelection(ScopedDuplicates(), data);
			PreserveAutomaticKeepers();
		}

		static IEnumerable<DuplicateItemVM> EligibleCustomRows(IEnumerable<DuplicateItemVM> source, CustomSelectionData data) {
			IEnumerable<DuplicateItemVM> dups = source.Where(x => x.IsVisibleInFilter);
			if (data.IgnoreGroupsWithCheckedItems) {
				HashSet<Guid> blackList = new();
				foreach (var first in dups.Where(x => x.Checked)) {
					if (blackList.Contains(first.ItemInfo.GroupId)) continue;
					blackList.Add(first.ItemInfo.GroupId);
				}
				dups = dups.Where(x => !blackList.Contains(x.ItemInfo.GroupId));
			}

			dups = dups.Where(x => {
				if (data.FileTypeSelection == 1 && x.ItemInfo.IsImage)
					return false;
				if (data.FileTypeSelection == 2 && !x.ItemInfo.IsImage)
					return false;
				long megaBytes = x.ItemInfo.SizeLong.BytesToMegaBytes();
				if (megaBytes < data.MinimumFileSize)
					return false;
				if (megaBytes > data.MaximumFileSize)
					return false;
				foreach (var item in data.PathContains) {
					if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(item, x.ItemInfo.Path))
						return false;
				}
				foreach (var item in data.PathNotContains) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(item, x.ItemInfo.Path))
						return false;
				}
				if (x.ItemInfo.Similarity < data.SimilarityFrom)
					return false;
				if (x.ItemInfo.Similarity > data.SimilarityTo)
					return false;

				return true;
			});

			return dups;
		}

		internal static void ApplyCustomSelection(IEnumerable<DuplicateItemVM> source, CustomSelectionData data) {
			var dups = EligibleCustomRows(source, data);
			// Same-path overlap can span distinct groups. Retain original order
			// when merging those candidates and keep the cross-group exception.
			var eligible = dups.Select((row, index) => (row, index)).ToArray();
			var byPath = eligible.ToLookup(pair => pair.row.ItemInfo.Path, StringComparer.Ordinal);
			var groups = eligible.GroupBy(pair => pair.row.ItemInfo.GroupId);
			// The non-identical rule writes every row outside the current group.
			// Only the last two passes can affect the final checked values.
			if (data.IdenticalSelection == 3) groups = groups.TakeLast(2);
			foreach (var group in groups) {
				var first = group.First().row;
				var peers = data.IdenticalSelection == 3 ? eligible.AsEnumerable()
					: group.Concat(byPath[first.ItemInfo.Path].Where(pair => pair.row.ItemInfo.GroupId != group.Key))
						.OrderBy(pair => pair.index);
				var l = peers.Select(pair => pair.row).Where(d => {
					if (d.ItemInfo.Path.Equals(first.ItemInfo.Path))
						return true;
					switch (data.IdenticalSelection) {
					case 1:
						return d.EqualsFull(first);
					case 2:
						return d.EqualsButSize(first);
					case 3:
						return !d.EqualsFull(first) || !d.EqualsButSize(first);
					default:
						return d.ItemInfo.GroupId == first.ItemInfo.GroupId;
					}
				});

				var dupMods = l as List<DuplicateItemVM> ?? l.ToList();
				if (dupMods.Count == 0) continue;
				switch (data.DateTimeSelection) {
				case 1:
					dupMods = dupMods.OrderBy(s => s.ItemInfo.DateCreated).ToList();
					break;
				case 2:
					dupMods = dupMods.OrderByDescending(s => s.ItemInfo.DateCreated).ToList();
					break;
				}
				dupMods[0].Checked = false;
				for (int i = 1; i < dupMods.Count; i++) {
					dupMods[i].Checked = true;
				}
			}
		}

		static void AppendPreview(CleanupDryRunReport report, List<DuplicateItemVM> all, List<DuplicateItemVM> remove,
			string reason, HashSet<string> previewPaths) {
			if (all.Count == 0) return;
			static CleanupDryRunItem Describe(DuplicateItemVM row) => new() {
				Path = row.ItemInfo.Path,
				SizeBytes = row.ItemInfo.SizeLong,
				Resolution = row.ItemInfo.FrameSize ?? string.Empty,
				DateCreated = row.ItemInfo.DateCreated
			};
			// Match DeleteInternal: one physical deletion per selected path,
			// counted against the first group selecting it.
			long savings = remove.Where(item => previewPaths.Add(item.ItemInfo.Path)).Sum(CheckedSizeOf);
			report.Groups.Add(new CleanupDryRunGroup {
				GroupId = all[0].ItemInfo.GroupId,
				EstimatedSavingsBytes = savings,
				Reason = reason,
				RemoveItems = remove.Select(Describe).ToList(),
				KeepItems = (remove.Count == 0 ? all : all.Except(remove)).Select(Describe).ToList()
			});
			report.EstimatedTotalSavingsBytes = checked(report.EstimatedTotalSavingsBytes + savings);
		}

		static void UpdateExpressionHistory(string expression) {
			if (string.IsNullOrWhiteSpace(expression))
				return;
			var history = SettingsFile.Instance.ExpressionHistory;
			if (history.Contains(expression))
				history.Remove(expression);
			history.Insert(0, expression);
		}

	}

	// Top-level (not nested in MainWindowVM) so the source-generated JSON context
	// can reference them.
	internal sealed class CleanupDryRunReport {
		public DateTime CreatedAt { get; set; }
		public long EstimatedTotalSavingsBytes { get; set; }
		public List<CleanupDryRunGroup> Groups { get; set; } = new();
	}

	internal sealed class CleanupDryRunGroup {
		public Guid GroupId { get; set; }
		public long EstimatedSavingsBytes { get; set; }
		public string Reason { get; set; } = string.Empty;
		public List<CleanupDryRunItem> RemoveItems { get; set; } = new();
		public List<CleanupDryRunItem> KeepItems { get; set; } = new();
	}

	internal sealed class CleanupDryRunItem {
		public string Path { get; set; } = string.Empty;
		public long SizeBytes { get; set; }
		public string Resolution { get; set; } = string.Empty;
		public DateTime DateCreated { get; set; }
	}
}
