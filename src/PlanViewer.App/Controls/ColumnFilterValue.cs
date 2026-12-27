using System;
using System.Globalization;
using System.Linq;
using Avalonia.Data.Converters;
using PlanViewer.Core.Models;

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

    /// <summary>
    /// A number as the current culture writes it. Group separators count only where the culture puts
    /// them: double.TryParse takes them anywhere, so "1.5" under de-DE would read as 15.
    /// </summary>
    public static bool TryReadNumber(string? value, out double number)
    {
        var text = CultureGroups(value?.Trim() ?? "");
        return double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out number)
            && double.IsFinite(number)
            && GroupsAreInPlace(text, CultureInfo.CurrentCulture.NumberFormat);
    }

    private static bool GroupsAreInPlace(string text, NumberFormatInfo format)
    {
        var separator = format.NumberGroupSeparator;
        if (separator.Length == 0 || !text.Contains(separator, StringComparison.Ordinal))
            return true;

        var point = text.IndexOf(format.NumberDecimalSeparator, StringComparison.Ordinal);
        if (point < 0)
            point = text.IndexOf('e', StringComparison.OrdinalIgnoreCase);
        var whole = point < 0 ? text : text[..point];
        if (point >= 0 && text[point..].Contains(separator, StringComparison.Ordinal))
            return false;

        var groups = whole.Split(separator);
        // The last size repeats, and a size of 0 takes all the digits that are left.
        var sizes = format.NumberGroupSizes;
        for (var i = 0; i < groups.Length; i++)
        {
            var size = sizes.Length == 0 ? 0 : sizes[Math.Min(i, sizes.Length - 1)];
            var digits = groups[^(i + 1)].Count(char.IsAsciiDigit);
            var first = i == groups.Length - 1;
            if (digits == 0 || (first ? size > 0 && digits > size : digits != size))
                return false;
        }
        return true;
    }

    /// <summary>The text without the culture's group separators: "1,000" is "1000".</summary>
    public static string WithoutGroups(string text)
    {
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator;
        return separator.Length == 0 ? text : CultureGroups(text).Replace(separator, "", StringComparison.Ordinal);
    }

    /// <summary>
    /// The text with the look-alikes of the culture's group separator turned into it: any space where
    /// it is a no-break space, and an apostrophe where it is a curly one.
    /// </summary>
    public static string CultureGroups(string text)
    {
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator;
        if (separator.Length != 1 || LookAlikes.FirstOrDefault(set => set.Contains(separator[0])) is not { } same)
            return text;
        foreach (var other in same)
            text = text.Replace(other, separator[0]);
        return text;
    }

    private static readonly string[] LookAlikes = [" \u00A0\u202F", "'\u2019"];

    /// <summary>
    /// The numbers a comparison keeps, for the server. Equals and Not Equals are about the number as
    /// the cell shows it, so they become the range of values that <paramref name="shown"/> writes as
    /// that number. A number no cell can show gives a range with nothing in it. Null when the
    /// operator does not compare.
    /// </summary>
    public static QueryStoreNumberFilter? ToServerFilter(
        FilterOperator op, double value, Func<double, string> shown)
    {
        var text = value.ToString(CultureInfo.CurrentCulture);
        // SQL Server's float has no subnormals. No row holds one, so the nearest normal number says the same.
        var end = double.IsSubnormal(value) ? Math.CopySign(SmallestNormal, value) : value;
        return op switch
        {
            FilterOperator.GreaterThan => new($"> {text}", end, true, null, false),
            FilterOperator.GreaterThanOrEqual => new($">= {text}", end, false, null, false),
            FilterOperator.LessThan => new($"< {text}", null, false, end, true),
            FilterOperator.LessThanOrEqual => new($"<= {text}", null, false, end, false),
            FilterOperator.Equals => ShownAs($"= {text}", false),
            FilterOperator.NotEquals => ShownAs($"!= {text}", true),
            _ => null,
        };

        QueryStoreNumberFilter ShownAs(string label, bool outside)
        {
            var low = FirstAtLeast(n => n >= value);
            var next = FirstAtLeast(n => n > value);
            return Shown(low) == value
                ? new(label, low, false, next, true, outside)
                : new(label, end, true, end, true, outside);
        }

        double Shown(double candidate) => double.Parse(shown(candidate), CultureInfo.CurrentCulture);

        // The shown number never goes down as the value goes up, and positive doubles are in the order
        // of their bits, so halving the bits finds the exact first value. The numbers are 0 and the normal ones.
        double FirstAtLeast(Func<double, bool> reached)
        {
            if (reached(Shown(0)))
                return 0;
            long from = BitConverter.DoubleToInt64Bits(SmallestNormal), to = BitConverter.DoubleToInt64Bits(1e18);
            while (from < to)
            {
                var middle = from + (to - from) / 2;
                if (reached(Shown(BitConverter.Int64BitsToDouble(middle))))
                    to = middle;
                else
                    from = middle + 1;
            }
            return BitConverter.Int64BitsToDouble(from);
        }
    }

    private const double SmallestNormal = 2.2250738585072014E-308;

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
            ColumnFilterKind.Number when !TryReadNumber(value, out _) =>
                "Type a number.",
            ColumnFilterKind.Date when !TryReadDate(value, out _, out _) =>
                "Type a date as yyyy-MM-dd, or a date and time as yyyy-MM-dd HH:mm.",
            _ => null,
        };
    }
}

/// <summary>
/// Reads the text of a whole number box as a column filter's value is read, and writes the number as
/// the box's "0" format does. The box keeps its last number when this throws.
/// </summary>
public sealed class NumberBoxConverter : IValueConverter
{
    public static readonly NumberBoxConverter Instance = new(whole: false);

    /// <summary>For a box that takes no fraction.</summary>
    public static readonly NumberBoxConverter Whole = new(whole: true);

    private readonly bool _whole;

    private NumberBoxConverter(bool whole) => _whole = whole;

    public bool TryRead(string? text, out double number) =>
        ColumnFilterValue.TryReadNumber(text, out number) && (!_whole || number == Math.Floor(number));

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        TryRead(value as string, out var number)
            ? (decimal)number
            : throw new FormatException();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value as decimal?)?.ToString("0", culture);
}
