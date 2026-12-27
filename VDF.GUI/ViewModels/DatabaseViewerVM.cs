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

using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reactive;
using Avalonia.Collections;
using Avalonia.Controls;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.GUI.ViewModels {
	internal class DatabaseViewerVM : ReactiveObject {
		// Mirror the grid's public FileEntry properties. Only Path is writable.
		// Keep the original row until the user actually edits that path.
		internal sealed class Row(FileEntry source) {
			internal FileEntry Entry { get; private set; } = source;
			public string Path {
				get => Entry.Path;
				set => Entry = Entry.WithPath(value);
			}
			public bool IsManuallyExcluded => Entry.IsManuallyExcluded;
			public bool HasMetadataError => Entry.HasMetadataError;
			public bool HasThubmanilError => Entry.HasThubmanilError;
			public bool IsTooDark => Entry.IsTooDark;
		}
		readonly DatabaseUtils.EditSession session = new();
		readonly ObservableCollection<Row> DatabaseFiles;
		public DataGridCollectionView DatabaseFilesView { get; }
		readonly DataGrid GetDataGrid;

		[DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Row))]
		public DatabaseViewerVM(DataGrid dataGrid) {
			GetDataGrid = dataGrid;
			DatabaseFiles = new ObservableCollection<Row>(session.Rows.Select(entry => new Row(entry)));
			DatabaseFilesView = new DataGridCollectionView(DatabaseFiles);
			DatabaseFilesView.Filter += TextFilter;
			GetDataGrid.BeginningEdit += GetDataGrid_BeginningEdit;
			GetDataGrid.CellEditEnded += GetDataGrid_CellEditEnded;
			GetDataGrid.RowEditEnded += GetDataGrid_RowEditEnded;
		}

		private void GetDataGrid_RowEditEnded(object? sender, DataGridRowEditEndedEventArgs e) => canDeleteRows = true;

		private void GetDataGrid_CellEditEnded(object? sender, DataGridCellEditEndedEventArgs e) => canDeleteRows = true;

		private void GetDataGrid_BeginningEdit(object? sender, DataGridBeginningEditEventArgs e) => canDeleteRows = false;

		bool canDeleteRows = true;

		bool TextFilter(object obj) {
			if (obj is not Row data) return false;
			bool success = true;
			if (!string.IsNullOrEmpty(SearchText)) {
				success = data.Path.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
			}
			return success;
		}

		string _SearchText = string.Empty;
		public string SearchText {
			get => _SearchText;
			set {
				if (value == _SearchText) return;
				_SearchText = value;
				this.RaisePropertyChanged(nameof(SearchText));
				DatabaseFilesView?.Refresh();
			}
		}
		public void Save() {
			if (DatabaseFiles.Count == session.Rows.Length &&
				!DatabaseFiles.Where((row, index) => !ReferenceEquals(row.Entry, session.Rows[index])).Any()) return;
			session.Commit(DatabaseFiles.Select(row => row.Entry));
		}
		public ReactiveCommand<Unit, Unit> DeleteSelectedEntries => ReactiveCommand.Create(() => {
			if (!canDeleteRows) return;
			foreach (var item in GetDataGrid.SelectedItems.OfType<Row>().ToList()) {
				DatabaseFiles.Remove(item);
			}
		});
	}
}
