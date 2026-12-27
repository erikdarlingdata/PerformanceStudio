using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PlanViewer.App.Controls;

public partial class ColumnFilterPopup : UserControl
{
    public event EventHandler<FilterAppliedEventArgs>? FilterApplied;
    public event EventHandler? FilterCleared;
    public event EventHandler<FilterAppliedEventArgs>? SearchServerRequested;

    private string _currentColumnName = "";
    private ColumnFilterKind _kind = ColumnFilterKind.Text;
    /// <summary>The operators the current column offers, in the order the box lists them.</summary>
    private (string Display, FilterOperator Op)[] _offered = [];

    private static readonly (string Display, FilterOperator Op)[] Operators =
    [
        ("Contains",           FilterOperator.Contains),
        ("Equals (=)",         FilterOperator.Equals),
        ("Not Equals (!=)",    FilterOperator.NotEquals),
        ("Starts With",        FilterOperator.StartsWith),
        ("Ends With",          FilterOperator.EndsWith),
        ("Greater Than (>)",   FilterOperator.GreaterThan),
        ("Greater or Equal (>=)", FilterOperator.GreaterThanOrEqual),
        ("Less Than (<)",      FilterOperator.LessThan),
        ("Less or Equal (<=)", FilterOperator.LessThanOrEqual),
        ("Is Empty",           FilterOperator.IsEmpty),
        ("Is Not Empty",       FilterOperator.IsNotEmpty),
    ];

    public ColumnFilterPopup()
    {
        InitializeComponent();
        OfferOperators(ColumnFilterKind.Text);
    }

    /// <summary>Lists what a column of this kind can do: text has no greater or less than, and a
    /// number or a date is never empty.</summary>
    private void OfferOperators(ColumnFilterKind kind)
    {
        _kind = kind;
        _offered = Array.FindAll(Operators, o => kind == ColumnFilterKind.Text
            ? o.Op is not (FilterOperator.GreaterThan or FilterOperator.GreaterThanOrEqual
                or FilterOperator.LessThan or FilterOperator.LessThanOrEqual)
            : o.Op is not (FilterOperator.IsEmpty or FilterOperator.IsNotEmpty));
        OperatorComboBox.Items.Clear();
        foreach (var (display, _) in _offered)
            OperatorComboBox.Items.Add(display);
        OperatorComboBox.SelectedIndex = 0;
        ToolTip.SetTip(ValueTextBox, kind == ColumnFilterKind.Number
            ? "Equals, Not Equals and the text matches use the number as the cell shows it."
            : null);
    }

    private FilterOperator SelectedOperator =>
        OperatorComboBox.SelectedIndex is var idx && idx >= 0 && idx < _offered.Length
            ? _offered[idx].Op
            : FilterOperator.Contains;

    /// <summary>
    /// Prepares the popup for one column. <paramref name="columnName"/> is the internal column id
    /// the filter is keyed and evaluated by; <paramref name="displayName"/> is the grid header the
    /// user actually sees, and is all that is shown in the popup.
    /// </summary>
    public void Initialize(string columnName, string displayName, ColumnFilterState? existingFilter, bool canSearchServer)
    {
        _currentColumnName = columnName;
        HeaderText.Text = $"Filter: {(string.IsNullOrEmpty(displayName) ? columnName : displayName)}";
        SearchServerButton.IsVisible = canSearchServer;
        OfferOperators(QueryStoreGridControl.KindOfColumn(columnName));

        if (existingFilter?.IsActive == true)
        {
            var idx = Array.FindIndex(_offered, o => o.Op == existingFilter.Operator);
            OperatorComboBox.SelectedIndex = idx >= 0 ? idx : 0;
            ValueTextBox.Text = existingFilter.Value;
        }
        else
        {
            OperatorComboBox.SelectedIndex = 0;
            ValueTextBox.Text = "";
        }

        UpdateValueVisibility();
        ValueError.IsVisible = false;
    }

    /// <summary>
    /// Puts the caret in the value box. Only works once the popup is open: before that this
    /// control has no visual root and Focus() is a silent no-op, which is why Initialize
    /// cannot do it — the caller focuses after opening the popup.
    /// </summary>
    internal void FocusValueBox() => ValueTextBox.Focus();

    private void UpdateValueVisibility()
    {
        var op = SelectedOperator;
        var showValue = op != FilterOperator.IsEmpty && op != FilterOperator.IsNotEmpty;
        ValueLabel.IsVisible = showValue;
        ValueTextBox.IsVisible = showValue;
    }

    private void OperatorComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateValueVisibility();
        ValueError.IsVisible = false;
    }

    private void ValueTextBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        // Raised after the text is set, so a refusal shown for this very text stays.
        if (ValueError.IsVisible && ColumnFilterValue.Refusal(_kind, SelectedOperator, ValueTextBox.Text) is null)
            ValueError.IsVisible = false;
    }

    private FilterAppliedEventArgs? BuildFilterArgs()
    {
        var idx = OperatorComboBox.SelectedIndex;
        if (idx < 0 || idx >= _offered.Length) return null;

        // A value the column cannot read is refused: applied, it would do nothing under a lit filter button.
        var refusal = ColumnFilterValue.Refusal(_kind, _offered[idx].Op, ValueTextBox.Text);
        ValueError.Text = refusal;
        ValueError.IsVisible = refusal is not null;
        if (refusal is not null) return null;

        return new FilterAppliedEventArgs
        {
            FilterState = new ColumnFilterState
            {
                ColumnName = _currentColumnName,
                Operator   = _offered[idx].Op,
                Value      = ValueTextBox.Text ?? "",
            }
        };
    }

    private void ApplyFilter()
    {
        if (BuildFilterArgs() is { } args)
            FilterApplied?.Invoke(this, args);
    }

    private void ApplyButton_Click(object? sender, RoutedEventArgs e) => ApplyFilter();

    private void SearchServerButton_Click(object? sender, RoutedEventArgs e)
    {
        if (BuildFilterArgs() is { } args)
            SearchServerRequested?.Invoke(this, args);
    }

    private void ClearButton_Click(object? sender, RoutedEventArgs e)
    {
        FilterApplied?.Invoke(this, new FilterAppliedEventArgs
        {
            FilterState = new ColumnFilterState { ColumnName = _currentColumnName }
        });
        FilterCleared?.Invoke(this, EventArgs.Empty);
    }

    private void ValueTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyFilter();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FilterCleared?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }
}
