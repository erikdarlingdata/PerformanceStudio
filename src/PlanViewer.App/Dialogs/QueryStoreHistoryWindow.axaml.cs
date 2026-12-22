using System;
using Avalonia.Controls;
using PlanViewer.App.Controls;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Dialogs;

public partial class QueryStoreHistoryWindow : Window
{
	public QueryStoreHistoryControl? HistoryControlInstance { get; private set; }

	/// <summary>
	/// Designer-only constructor.
	/// </summary>
	public QueryStoreHistoryWindow()
	{
		InitializeComponent();
	}

	public QueryStoreHistoryWindow(string connectionString, string queryHash,
		string queryText, string database, ServerUtcOffset serverOffset,
		string? initialMetricTag = null,
		DateTime? slicerStartUtc = null, DateTime? slicerEndUtc = null,
		int? slicerDaysBack = null)
	{
		InitializeComponent();

		var settings = AppSettingsService.Load();
		var metricTag = initialMetricTag ?? "AvgCpuMs";
		var daysBack = slicerDaysBack ?? settings.QueryStoreSlicerDays;

		var control = new QueryStoreHistoryControl(
			connectionString, queryHash, queryText, database, serverOffset,
			metricTag, slicerStartUtc, slicerEndUtc, daysBack);
		control.ShowCloseButton(true);
		Content = control;
		HistoryControlInstance = control;
		KeyDown += control.OnWindowKeyDown;
		FocusReturn.TakeOnOpen(this, control);

		Title = control.HeadingText;
	}

	/// <summary>
	/// Maps a grid orderBy tag (e.g. "cpu", "avg-duration") to the history metric tag.
	/// </summary>
	public static string MapOrderByToMetricTag(string orderBy)
		=> QueryStoreHistoryControl.MapOrderByToMetricTag(orderBy);

	protected override void OnClosed(EventArgs e)
	{
		HistoryControlInstance?.CancelFetch();
		base.OnClosed(e);
	}
}
