using System;
using System.Globalization;

namespace PlanViewer.App.Controls;

/// <summary>What a grid column holds, which says which filter operators mean something on it.</summary>
internal enum ColumnFilterKind
{
    Text,
    Number,
    Date,
    /// <summary>A query or plan id: compared as a number, and only a whole one means anything.</summary>
    Id,
}

/// <summary>
/// Reads a column filter's value. The popup refuses what this cannot read and the grid compares
/// with what it can, so the two agree on what a value means.
/// </summary>
internal static class ColumnFilterValue
{
    private static readonly string[] DayFormats = ["yyyy-M-d"];
    private static readonly string[] MinuteFormats = ["yyyy-M-d H:mm", "yyyy-M-d'T'H:mm"];

    /// <summary>Whether the operator compares values, rather than matching the cell's text.</summary>
    public static bool IsComparison(FilterOperator op) => op is
        FilterOperator.Equals or FilterOperator.NotEquals or
        FilterOperator.GreaterThan or FilterOperator.GreaterThanOrEqual or
        FilterOperator.LessThan or FilterOperator.LessThanOrEqual;

    /// <summary>A date, or a date and time, as the Last Executed column writes them.
    /// <paramref name="precision"/> is how finely it was typed: a day or a minute.</summary>
    public static bool TryReadDate(string? value, out DateTime date, out TimeSpan precision)
    {
        var text = value?.Trim();
        precision = TimeSpan.FromDays(1);
        if (Parse(text, DayFormats, out date))
            return true;

        precision = TimeSpan.FromMinutes(1);
        return Parse(text, MinuteFormats, out date);
    }

    // The column is written with ':', and a user may type their culture's separator, so that is read too.
    private static bool Parse(string? text, string[] formats, out DateTime date) =>
        DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
        || DateTime.TryParseExact(text, formats, CultureInfo.CurrentCulture, DateTimeStyles.None, out date);

    /// <summary>Why this value cannot be used with this operator on this kind of column, or null
    /// when it can. An empty value is not refused: it takes the filter off.</summary>
    public static string? Refusal(ColumnFilterKind kind, FilterOperator op, string? value)
    {
        if (string.IsNullOrEmpty(value) || !IsComparison(op))
            return null;

        return kind switch
        {
            ColumnFilterKind.Id when !long.TryParse(value, out _) =>
                "Type a whole number.",
            ColumnFilterKind.Number when !(double.TryParse(value, out var n) && double.IsFinite(n)) =>
                "Type a number.",
            ColumnFilterKind.Date when !TryReadDate(value, out _, out _) =>
                "Type a date as yyyy-MM-dd, or a date and time as yyyy-MM-dd HH:mm.",
            _ => null,
        };
    }
}
