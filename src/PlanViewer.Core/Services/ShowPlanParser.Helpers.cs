using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class ShowPlanParser
{
    /// <summary>
    /// Strips the internal padding and hex session suffix from temp table names.
    /// SQL Server internally pads #temp names with underscores to 116 chars, then appends a hex suffix.
    /// e.g. "#comment_sil_vous_plait_______________________________0000000000A86" → "#comment_sil_vous_plait"
    /// A global ##temp table gets neither, so its name is left as it is.
    /// </summary>
    internal static string CleanTempTableName(string name)
    {
        if (name.Length == 0 || name[0] != '#' || name.StartsWith("##", StringComparison.Ordinal)) return name;

        // Find the end of the real name: trim trailing hex suffix, then trailing underscores
        // The hex suffix is 8-16 hex chars at the end; the padding is consecutive underscores before it
        var i = name.Length - 1;

        // Skip trailing hex digits (0-9, A-F, a-f)
        while (i > 0 && IsHexDigit(name[i])) i--;

        // Real SQL-internal #temp names always carry underscore padding between the visible
        // name and the hex suffix. If there is no underscore right after the hex run, this is
        // not that pattern (e.g. a user name that is itself all hex, like "#deadbeef1", or a
        // table variable's internal name, like "#A1B2C3D4") — leave it untouched rather than
        // stripping it down to "#". Ported from PerformanceMonitor b31e5d18.
        if (i == 0 || name[i] != '_') return name;

        // Skip trailing underscores (the padding)
        while (i > 0 && name[i] == '_') i--;

        // Only clean if we removed a meaningful amount (at least 8 chars of padding+hex) and a
        // real name still remains — never collapse to just "#".
        if (i > 0 && name.Length - i > 8)
            return name[..(i + 1)];

        return name;
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');

    internal static IEnumerable<XElement> ScopedDescendants(XElement element, XName name)
    {
        /* #589: a loop with its own stack, in document order. The recursive iterator this replaces
           used stack for every level of nesting, and no depth guard counts these elements, so deep
           nesting inside one operator overflowed even the parser thread's stack. */
        var pending = new Stack<XElement>();
        foreach (var child in element.Elements().Reverse())
            pending.Push(child);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current.Name == Ns + "RelOp") continue;
            if (current.Name == name) yield return current;
            foreach (var child in current.Elements().Reverse())
                pending.Push(child);
        }
    }

    private static string? ParseColumnList(XElement parent, string elementName)
    {
        var el = parent.Element(Ns + elementName);
        if (el == null) return null;
        var cols = el.Elements(Ns + "ColumnReference")
            .Select(c => FormatColumnRef(c))
            .Where(s => !string.IsNullOrEmpty(s));
        var result = string.Join(", ", cols);
        return string.IsNullOrEmpty(result) ? null : result;
    }

    private static string FormatColumnRef(XElement colRef)
    {
        var col = UnbracketName(colRef.Attribute("Column")?.Value);
        var tbl = UnbracketName(colRef.Attribute("Table")?.Value);
        return string.IsNullOrEmpty(tbl) ? col : $"{tbl}.{col}";
    }

    /// <summary>
    /// A showplan name part without its brackets: "[a]]b]" is the name a]b. A value with a bracket
    /// at one end only, or in double quotes, is returned as it is.
    /// </summary>
    internal static string UnbracketName(string? value)
    {
        if (value == null) return "";
        return value.Length >= 2 && value[0] == '[' && value[^1] == ']'
            ? value[1..^1].Replace("]]", "]")
            : value;
    }

    /// <summary>
    /// The table's name from the <c>schema.table</c> text the parser builds. The schema is cut off
    /// the front by its length, because either part can have a dot in it.
    /// </summary>
    internal static string BareTableName(string? schemaName, string objectName) =>
        !string.IsNullOrEmpty(schemaName)
        && objectName.Length > schemaName.Length + 1
        && objectName.StartsWith(schemaName + ".", StringComparison.Ordinal)
            ? objectName[(schemaName.Length + 1)..]
            : objectName;

    /// <summary><see cref="UnbracketName"/> for an optional attribute: null when the plan leaves it out.</summary>
    private static string? UnbracketOptional(string? value) =>
        value == null ? null : UnbracketName(value);

    private static readonly Regex BracketedPartRegex = new(
        @"\[(?:[^\]]|\]\])*\]",
        RegexOptions.NonBacktracking);

    /// <summary>Unquotes each part of a several-part name on its own: "[db].[dbo].[f]" is db.dbo.f.</summary>
    private static string UnbracketMultiPart(string value) =>
        BracketedPartRegex.Replace(value, part => UnbracketName(part.Value));

    private static string BracketName(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>
    /// A generated name no longer than an identifier may be, 128 characters. A longer one is cut,
    /// never inside a surrogate pair, and ends in a number made from the whole name, so that two long
    /// names which start alike stay two names.
    /// </summary>
    internal static string FitIdentifier(string name)
    {
        const int max = 128, suffix = 9;
        if (name.Length <= max)
            return name;

        // FNV-1a: string.GetHashCode differs from one run to the next
        var hash = 2166136261u;
        foreach (var c in name)
            hash = unchecked((hash ^ c) * 16777619u);

        var cut = max - suffix;
        if (char.IsHighSurrogate(name[cut - 1]))
            cut--;
        return string.Create(CultureInfo.InvariantCulture, $"{name[..cut]}_{hash:x8}");
    }

    /// <summary>The table reference that an Object or a ColumnReference element names.</summary>
    private static (string Database, string Schema, string Table, string Alias) TableIdentity(XElement el) =>
        (UnbracketName(el.Attribute("Database")?.Value),
         UnbracketName(el.Attribute("Schema")?.Value),
         CleanTempTableName(UnbracketName(el.Attribute("Table")?.Value)),
         UnbracketName(el.Attribute("Alias")?.Value));

    // NaN, Infinity and a number too large for a double read as 0, like any other value that is not
    // a number. They upset every ranking and total, and JSON cannot write them.
    private static double ParseDouble(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        return double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var result) && double.IsFinite(result) ? result : 0;
    }

    /// <summary>
    /// A number worked out from parsed ones. The difference, sum, product or quotient of two finite
    /// numbers can be infinite, which JSON cannot write, so it stops at the largest number there is:
    /// the biggest cost stays first in a ranking.
    /// </summary>
    internal static double ClampFinite(double value) => Math.Clamp(value, double.MinValue, double.MaxValue);

    private static long ParseLong(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        return long.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : 0;
    }
}
