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

		menu.Opening += (_, _) =>
		{
			var hasSelection = GetSelectedPlanHash(fromChart) != null;
			foreach (var item in menu.Items.OfType<MenuItem>())
				item.IsEnabled = hasSelection;
		};

		return menu;
	}

	private void BuildContextMenu()
	{
		HistoryDataGrid.ContextMenu = CreatePlanContextMenu(fromChart: false);
		HistoryChart.ContextMenu = CreatePlanContextMenu(fromChart: true);
	}

	private async void LoadPlanFromSelection(bool oldest, bool fromChart)
	{
		if (_isLoadingPlan) return;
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
				StatusText.Text = "Plan not found";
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
