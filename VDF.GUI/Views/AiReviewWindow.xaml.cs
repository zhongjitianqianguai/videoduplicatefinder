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

using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using VDF.GUI.Data;

namespace VDF.GUI.Views;

public partial class AiReviewWindow : Window {
	readonly IReadOnlyList<AiReview> records;
	readonly TextBox search;
	readonly ComboBox verdicts;
	readonly DataGrid grid;
	readonly string[] kinds = ["All", "Identical", "SameVideo", "Strong", "Related", "Uncertain", "Unrelated"];
	CancellationTokenSource? check;

	public AiReviewWindow() : this([], null) { }

	internal AiReviewWindow(IReadOnlyList<AiReview> records, string? error) {
		AvaloniaXamlLoader.Load(this);
		this.records = records;
		search = this.FindControl<TextBox>("Search")!;
		verdicts = this.FindControl<ComboBox>("Verdicts")!;
		grid = this.FindControl<DataGrid>("Pairs")!;
		verdicts.ItemsSource = kinds.Select(key => App.Lang["AiReview." + key]).ToList();
		verdicts.SelectedIndex = 0;
		grid.SelectionChanged += (_, _) => ShowSelection();
		Closed += (_, _) => { check?.Cancel(); check?.Dispose(); };
		search.TextChanged += (_, _) => Filter();
		verdicts.SelectionChanged += (_, _) => Filter();
		Filter();
		if (records.Count == 0) {
			this.FindControl<TextBlock>("Identity")!.Text = error ?? App.Lang["AiReview.Empty"];
			search.IsEnabled = verdicts.IsEnabled = false;
		}
	}

	void Filter() {
		string query = search.Text?.Trim() ?? "";
		string kind = kinds[Math.Max(0, verdicts.SelectedIndex)];
		bool numeric = int.TryParse(query.TrimStart('#'), out int id);
		var matches = records.Where(r => (kind == "All" || r.Verdict == kind) &&
			(numeric ? r.Id == id : r.PathA.Contains(query, StringComparison.OrdinalIgnoreCase) ||
				r.PathB.Contains(query, StringComparison.OrdinalIgnoreCase) ||
				r.Reason.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
		grid.ItemsSource = matches;
		this.FindControl<TextBlock>("Count")!.Text = $"{matches.Count:N0} / {records.Count:N0}";
		grid.SelectedIndex = matches.Count > 0 ? 0 : -1;
		ShowSelection();
	}

	async void ShowSelection() {
		check?.Cancel();
		check?.Dispose();
		check = null;
		var pair = grid.SelectedItem as AiReview;
		this.FindControl<SelectableTextBlock>("Conclusion")!.Text = pair == null ? "" : $"#{pair.Id}  ·  {pair.Label}";
		this.FindControl<SelectableTextBlock>("Explanation")!.Text = pair?.Reason;
		this.FindControl<SelectableTextBlock>("Paths")!.Text = pair == null ? "" : $"A   {pair.PathA}\nB   {pair.PathB}";
		var identity = this.FindControl<TextBlock>("Identity")!;
		identity.Text = "";
		if (pair == null) return;
		check = new();
		var token = check.Token;
		try {
			bool current = await AiReviewCatalog.CheckAsync(pair, token);
			if (!token.IsCancellationRequested)
				identity.Text = App.Lang[current ? "AiReview.Current" : "AiReview.Stale"];
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
	}

	void Close_Click(object? sender, RoutedEventArgs args) => Close();
}
