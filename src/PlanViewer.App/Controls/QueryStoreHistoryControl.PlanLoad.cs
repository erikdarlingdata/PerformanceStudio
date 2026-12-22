using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;
using ScottPlot;

namespace PlanViewer.App.Controls;

public partial class QueryStoreHistoryControl : UserControl
{
	/// <summary>
	/// Returns the plan hash of the selection on one surface, or null if that surface has none.
	/// History has two selections, the grid's and the chart's, and they are not kept in step: a chart
	/// click highlights grid rows but leaves the grid's own selected row alone. The menu therefore
	/// reads only the surface it was opened on, so the plan loaded is the one the user is pointing at.
	/// </summary>
	internal string? GetSelectedPlanHash(bool fromChart)
	{
		if (!fromChart)
			return (HistoryDataGrid.SelectedItem as QueryStoreHistoryRow)?.QueryPlanHash;

		if (_selectedRowIndices.Count > 0)
		{
			var idx = _selectedRowIndices.Min();
			if (idx >= 0 && idx < _historyData.Count)
				return _historyData[idx].QueryPlanHash;
		}

		return null;
	}

	private ContextMenu CreatePlanContextMenu(bool fromChart)
	{
		var loadFirstItem = new MenuItem { Header = "Load Oldest Plan for This Hash" };
		var loadLastItem = new MenuItem { Header = "Load Newest Plan for This Hash" };

		loadFirstItem.Click += (_, _) => LoadPlanFromSelection(oldest: true, fromChart);
		loadLastItem.Click += (_, _) => LoadPlanFromSelection(oldest: false, fromChart);

		var menu = new ContextMenu
		{
			Items = { loadFirstItem, loadLastItem }
		};

		void EnableLoadItems() => loadFirstItem.IsEnabled = loadLastItem.IsEnabled =
			_canLoadPlans && GetSelectedPlanHash(fromChart) != null;

		menu.Opening += (_, _) => EnableLoadItems();

		if (fromChart)
			UseAsChartMenu(menu, EnableLoadItems);

		return menu;
	}

	/// <summary>
	/// The plot library opens a menu of its own on a right-click and keeps the pointer from raising
	/// the control's context request, so a ContextMenu set on the chart never showed. This puts the
	/// library's items (Save Image, Copy, Autoscale) into <paramref name="menu"/> and has its
	/// right-click open that menu. A right-drag still zooms: the library asks for a menu only when
	/// the button did not move.
	/// </summary>
	private void UseAsChartMenu(ContextMenu menu, Action beforeOpen)
	{
		if (HistoryChart.Menu is not { } plotMenu)
			return;

		menu.Items.Add(new Separator());
		foreach (var own in plotMenu.ContextMenuItems)
		{
			if (own.IsSeparator)
			{
				menu.Items.Add(new Separator());
				continue;
			}

			var item = new MenuItem { Header = own.Label };
			item.Click += (_, _) => own.OnInvoke(HistoryChart.Plot);
			menu.Items.Add(item);
		}

		menu.Closed += (_, _) => menu.PlacementRect = null;

		HistoryChart.Menu = new ChartMenuHook(plotMenu, pixel =>
		{
			// Open() raises no Opening event, so the items are set here.
			beforeOpen();
			// The library passes the pointer's position in the chart's own units, whatever the display's scale.
			menu.PlacementRect = new Rect(pixel.X, pixel.Y, 1, 1);
			menu.Open(HistoryChart);
		});
	}

	/// <summary>The library's menu with its "show" replaced. The rest is passed through.</summary>
	private sealed class ChartMenuHook(IPlotMenu library, Action<Pixel> show) : IPlotMenu
	{
		public List<ContextMenuItem> ContextMenuItems => library.ContextMenuItems;
		public void Reset() => library.Reset();
		public void Clear() => library.Clear();
		public void Add(string Label, Action<Plot> action) => library.Add(Label, action);
		public void AddSeparator() => library.AddSeparator();
		public void ShowContextMenu(Pixel pixel) => show(pixel);
	}

	/// <summary>
	/// The query tab this History came from has closed, so there is no tab left to open a plan in.
	/// The Load Plan items are off from here on.
	/// </summary>
	internal void DisablePlanLoad() => _canLoadPlans = false;

	private void BuildContextMenu()
	{
		HistoryDataGrid.ContextMenu = CreatePlanContextMenu(fromChart: false);
		HistoryChart.ContextMenu = CreatePlanContextMenu(fromChart: true);
	}

	private async void LoadPlanFromSelection(bool oldest, bool fromChart)
	{
		if (_isLoadingPlan || !_canLoadPlans) return;
		var planHash = GetSelectedPlanHash(fromChart);
		if (string.IsNullOrEmpty(planHash)) return;

		_isLoadingPlan = true;
		StatusText.Text = "Loading plan…";
		try
		{
			var plan = PlanFetcher != null
				? await PlanFetcher(planHash, oldest)
				: await QueryStoreService.FetchPlanByHashAsync(
					_connectionString, planHash, oldest, queryHash: _queryHash);

			if (plan == null || string.IsNullOrEmpty(plan.PlanXml))
			{
				StatusText.Text = plan == null ? "Plan not found" : "No plan stored in Query Store";
				return;
			}

			StatusText.Text = _dataSummaryText;
			PlanLoadRequested?.Invoke(this, new HistoryPlanLoadEventArgs(plan));
		}
		catch (Exception ex)
		{
			StatusText.Text = $"Error loading plan: {ex.Message}";
		}
		finally
		{
			_isLoadingPlan = false;
		}
	}
}
