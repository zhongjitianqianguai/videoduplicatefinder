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

using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.Web.Components.Pages;
using VDF.Web.Services;

namespace VDF.IntegrationTests.ApplicationFlows;

[Collection("Application flows")]
public sealed class WebResultsPerformanceTests : IDisposable {
	const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	readonly string previousFolder = CoreUtils.CurrentFolder;
	readonly Results page = new();
	readonly ScanService service;
	readonly ScanEngine engine;

	public WebResultsPerformanceTests() {
		CoreUtils.CurrentFolder = AppContext.BaseDirectory;
		var settings = new WebSettingsService();
		service = new ScanService(settings);
		engine = (ScanEngine)typeof(ScanService).GetField("_engine", Members)!.GetValue(service)!;
		typeof(Results).GetProperty("Scan", Members)!.SetValue(page, service);
		typeof(Results).GetProperty("WebSettings", Members)!.SetValue(page, settings);
	}

	public void Dispose() {
		page.Dispose();
		service.Dispose();
		CoreUtils.CurrentFolder = previousFolder;
	}

	static Guid Id(int n) => new(n, 0, 0, new byte[8]);

	DuplicateItem Add(int group, string path, long size, float similarity = 100f) {
		var row = new DuplicateItem {
			GroupId = Id(group), Path = path, SizeLong = size, Similarity = similarity,
			FrameSizeInt = 1920, IsBestFrameSize = true
		};
		Assert.True(engine.Duplicates.Add(row));
		return row;
	}

	void Populate(int count) {
		for (int i = count; i > 0; i--) {
			Add(i, $"small-{i:D3}.mp4", 10);
			Add(i, $"large-{i:D3}.mp4", 100, 96f);
		}
	}

	object? Call(string name, params object[] args) =>
		typeof(Results).GetMethod(name, Members)!.Invoke(page, args);

	T Read<T>(string name) => (T)typeof(Results).GetField(name, Members)!.GetValue(page)!;

	IList Groups() => (IList)Call("GetFilteredGroups")!;
	HashSet<DuplicateItem> Selected => Read<HashSet<DuplicateItem>>("_selected");
	static object? Cards(object group) => group.GetType().GetField("Cards", Members)!.GetValue(group);

	void Key(string key) => Call("OnKeyDown", new KeyboardEventArgs { Key = key });

	void Filter(string query) => typeof(Results).GetField("_search", Members)!.SetValue(page, query);

	void Auto(string mode) {
		var type = typeof(Results).GetMethod("AutoSelect", Members)!.GetParameters()[0].ParameterType;
		Call("AutoSelect", Enum.Parse(type, mode));
	}

	// Exercise the generated Razor render path without a browser, JS or any file operation.
	void Render() {
		using var builder = new RenderTreeBuilder();
		Call("BuildRenderTree", builder);
	}

	[Fact]
	public void Render_SortsOnlyExpandedPageAndReusesGroupsAndCardMetrics() {
		Populate(53);
		Call("ToggleCollapse", Id(3));
		Render();
		var groups = Groups();
		Assert.Equal(53, groups.Count);
		Assert.Equal(106, Read<int>("_totalFiles"));
		Assert.Equal(5830, Read<long>("_totalSize"));
		Assert.Equal(530, Read<long>("_potentialSavings"));
		var sorted = Cards(groups[0]!);
		Assert.NotNull(sorted);
		Assert.Null(Cards(groups[2]!));
		Assert.NotNull(Cards(groups[24]!));
		Assert.Null(Cards(groups[25]!));
		Call("SetHoveredMetric", Id(1), "resolution");
		Render();
		Assert.Same(groups, Groups());
		Assert.Same(sorted, Cards(groups[0]!));
		Call("SetGroupSort", Id(1), "size");
		Render();
		Assert.NotSame(sorted, Cards(groups[0]!));
		Call("ChangePage", 2);
		Render();
		Assert.NotNull(Cards(groups[52]!));
		Assert.Null(Cards(groups[25]!));
		Call("ChangePage", 0);
		Assert.Contains(Id(3), Read<HashSet<Guid>>("_collapsedGroups"));
	}

	[Fact]
	public void Keyboard_CrossesPagesAndUsesVisibleSortOrder_FilterRetainsWholeGroupAndSelection() {
		Populate(26);
		for (int i = 0; i < 26; i++) Key("j");
		Assert.Equal(25, Read<int>("_focusedGroup"));
		Assert.Equal(1, Read<int>("_pageIndex"));
		Call("SetGroupSort", Id(26), "size");
		Key("1");
		Assert.Equal("large-026.mp4", Assert.Single(Selected).Path);
		Assert.Equal(100, Read<long>("_selectedSize"));
		Key("k");
		Assert.Equal(0, Read<int>("_pageIndex"));
		Assert.Equal(24, Read<int>("_focusedGroup"));
		Filter("SMALL-02?.mp4");
		Assert.Equal(7, Groups().Count);
		Assert.Equal(14, Read<int>("_totalFiles"));
		Assert.Equal(5, Read<int>("_focusedGroup"));
		Filter("large-026");
		Assert.Single(Groups().Cast<object>());
		Assert.Equal(110, Read<long>("_totalSize"));
		Assert.Equal(-1, Read<int>("_focusedGroup"));
		Key("j");
		Call("HideItem", "large-026.mp4");
		Key("1");
		Assert.Equal(2, Selected.Count);
		Assert.Equal(110, Read<long>("_selectedSize"));
		Call("ClearSelection");
		Assert.Empty(Selected);
		Assert.Equal(0, Read<long>("_selectedSize"));
	}

	[Fact]
	public void AutoSelection_UsesAllPagesAndProtectsSharedKeeperPaths() {
		Populate(26);
		var sharedKeeper = Add(27, "same.mp4", 300);
		var disposable = Add(27, "other.mp4", 100);
		var sharedCopy = Add(28, "same.mp4", 300);
		var keeper = Add(28, "largest.mp4", 400);
		Filter("small-001");
		Call("ToggleItem", sharedKeeper);
		Call("ToggleItem", keeper);
		Auto("SmallestFile");
		Assert.Equal(27, Selected.Count);
		Assert.Contains(disposable, Selected);
		Assert.DoesNotContain(sharedKeeper, Selected);
		Assert.DoesNotContain(sharedCopy, Selected);
		Assert.DoesNotContain(keeper, Selected);
		Assert.Equal(360, Read<long>("_selectedSize"));
		Call("ClearSelection");
		Auto("HundredPercentEqual");
		Assert.Equal(2, Selected.Count);
		Assert.Contains(disposable, Selected);
		Assert.Contains(keeper, Selected);
	}

	[Fact]
	public void PublishedMutation_DropsStaleSelectionsAndClampsLastPage() {
		Populate(26);
		var prior = Groups();
		Call("ChangePage", 1);
		var item = service.Duplicates.First(d => d.GroupId == Id(26));
		Call("ToggleItem", item);
		long version = service.ResultsVersion;
		service.RemoveFromResults([item]);
		Assert.True(service.ResultsVersion > version);
		var current = Groups();
		Assert.NotSame(prior, current);
		Assert.Equal(25, current.Count);
		Assert.Empty(Selected);
		Assert.Equal(0, Read<long>("_selectedSize"));
		Assert.Equal(0, Read<int>("_pageIndex"));
		Assert.Equal(-1, Read<int>("_focusedGroup"));
	}
}
