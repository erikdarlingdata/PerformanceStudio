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
	private void BuildColorMap() =>
		BuildColorMap(Services.AppSettingsService.Load().QueryHistoryMaxPlans);

	/// <summary>
	/// Gives the busiest plans a palette colour each, one colour per plan: at most
	/// <paramref name="maxPlans"/>, and never more than the palette holds. Every other plan stays
	/// out of the map and is drawn in <see cref="OthersColor"/>.
	/// </summary>
	internal void BuildColorMap(int maxPlans)
	{
		_planHashColorMap.Clear();
		var hashes = _historyData
			.GroupBy(r => r.QueryPlanHash)
			.OrderByDescending(g => g.Sum(r => r.CountExecutions))
			.Take(Math.Min(maxPlans, PlanColors.Length))
			.Select(g => g.Key)
			.OrderBy(h => h)
			.ToList();
		for (int i = 0; i < hashes.Count; i++)
			_planHashColorMap[hashes[i]] = PlanColors[i];
	}

	private void ApplyColorIndicators()
	{
		HistoryDataGrid.LoadingRow -= OnDataGridLoadingRow;
		HistoryDataGrid.LoadingRow += OnDataGridLoadingRow;
	}

	private void OnDataGridLoadingRow(object? sender, DataGridRowEventArgs e)
	{
		/* Always written, mapped or not: rows are recycled, and a row that last showed a coloured
		   plan would otherwise keep that colour bar for a plan that has none. A plan outside the
		   colour map gets the shared grey, the same one the chart draws it in. */
		if (e.Row.DataContext is QueryStoreHistoryRow row)
		{
			var color = ColorForPlan(row.QueryPlanHash);
			var avColor = Avalonia.Media.Color.FromRgb(color.R, color.G, color.B);
			var brush = new SolidColorBrush(avColor);
			e.Row.Tag = brush;

			if (TryApplyColorIndicator(e.Row, brush))
				return;
		}
		else
		{
			e.Row.Tag = null;
		}

		e.Row.Loaded -= OnRowLoaded;
		e.Row.Loaded += OnRowLoaded;
	}

	private void OnRowLoaded(object? sender, RoutedEventArgs e)
	{
		if (sender is not DataGridRow dgRow) return;
		dgRow.Loaded -= OnRowLoaded;

		if (dgRow.Tag is SolidColorBrush brush)
			TryApplyColorIndicator(dgRow, brush);
	}

	private bool TryApplyColorIndicator(DataGridRow dgRow, SolidColorBrush brush)
	{
		var presenter = FindVisualChild<DataGridCellsPresenter>(dgRow);
		if (presenter == null) return false;

		var cell = presenter.Children.OfType<DataGridCell>().FirstOrDefault();
		if (cell == null) return false;

		var border = FindVisualChild<Border>(cell, "ColorIndicator");
		if (border == null) return false;

		border.Background = brush;
		return true;
	}

	private static T? FindVisualChild<T>(Avalonia.Visual parent, string? name = null) where T : Avalonia.Visual
	{
		if (parent is T t && (name == null || (t is Control c && c.Name == name)))
			return t;

		var children = parent.GetVisualChildren();
		foreach (var child in children)
		{
			if (child is Avalonia.Visual vc)
			{
				var found = FindVisualChild<T>(vc, name);
				if (found != null) return found;
			}
		}
		return null;
	}

	private void HighlightGridRows()
	{
		// Update row backgrounds directly without resetting ItemsSource
		// (which would wipe sort state and scroll position)
		SyncSelectedRows();
		RepaintGridRows();

		// Also keep the LoadingRow handler for rows that get virtualized in/out
		HistoryDataGrid.LoadingRow -= OnHighlightLoadingRow;
		HistoryDataGrid.LoadingRow += OnHighlightLoadingRow;

		// Scroll to first selected row
		if (_selectedRowIndices.Count > 0)
		{
			var firstIdx = _selectedRowIndices.Min();
			if (firstIdx < _historyData.Count)
				HistoryDataGrid.ScrollIntoView(_historyData[firstIdx], null);
		}
	}

	/// <summary>Paints every grid row that is on screen from <see cref="_selectedRows"/>, the one current selection.</summary>
	private void RepaintGridRows()
	{
		foreach (var row in HistoryDataGrid.GetVisualDescendants().OfType<DataGridRow>())
			row.Background = RowBackground(row);
	}

	private void OnHighlightLoadingRow(object? sender, DataGridRowEventArgs e)
	{
		e.Row.Background = RowBackground(e.Row);
	}

	/// <summary>
	/// The background of one grid row. Decided from the row's own data item, never DataGridRow.Index:
	/// that is the row's position in the sorted view, while the selection holds positions in the
	/// unsorted list, so after a header click the two disagree.
	/// </summary>
	private IBrush RowBackground(DataGridRow row) =>
		row.DataContext is QueryStoreHistoryRow item && _selectedRows.Contains(item)
			? new SolidColorBrush(Avalonia.Media.Color.FromArgb(60, 79, 195, 247))
			: Brushes.Transparent;

	/// <summary>Rebuilds <see cref="_selectedRows"/> from <see cref="_selectedRowIndices"/>.</summary>
	private void SyncSelectedRows()
	{
		_selectedRows.Clear();
		foreach (var idx in _selectedRowIndices)
			if (idx >= 0 && idx < _historyData.Count)
				_selectedRows.Add(_historyData[idx]);
	}

	// ── Grid row click → chart highlight ─────────────────────────────────

	private void HistoryDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		_selectedRowIndices.Clear();
		if (HistoryDataGrid.SelectedItems != null)
		{
			foreach (var item in HistoryDataGrid.SelectedItems)
			{
				if (item is QueryStoreHistoryRow row)
				{
					var idx = _historyData.IndexOf(row); // O(n) but list is small (<500 items)
					if (idx >= 0)
						_selectedRowIndices.Add(idx);
				}
			}
		}

		SyncSelectedRows();
		/* Rows an earlier chart selection painted are not in the new selection, and nothing else
		   repaints them: they stayed blue beside the row just clicked. */
		RepaintGridRows();
		HighlightDotsOnChart(_selectedRowIndices);
	}

}
