using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace PlanViewer.App.Mcp;

// A call-tool filter that reads a call's arguments against the tool's own input schema before the
// tool runs. A missing or mistyped argument otherwise fails inside the SDK's binding, and the client
// is told only "An error occurred invoking 'x'." (#941). The answer names each argument and what it
// should be. It never repeats a value. An argument the tool does not have is left alone.
public static class ToolArgumentCheckFilter
{
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> Instance =>
        next => async (request, cancellationToken) =>
        {
            if (request.MatchedPrimitive is McpServerTool tool
                && Check(tool, request.Params?.Arguments) is { } problem)
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content = new List<ContentBlock> { new TextContentBlock { Text = problem } },
                };
            }

            return await next(request, cancellationToken);
        };

    private static string? Check(McpServerTool tool, IDictionary<string, JsonElement>? arguments)
    {
        var schema = tool.ProtocolTool.InputSchema;
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties))
            return null;

        var required = schema.TryGetProperty("required", out var names)
            ? names.EnumerateArray().Select(n => n.GetString()).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string?>(StringComparer.Ordinal);
        var parameters = tool.Metadata.OfType<MethodInfo>().FirstOrDefault()?.GetParameters();

        var problems = new List<string>();
        foreach (var property in properties.EnumerateObject())
        {
            var types = TypesOf(property.Value);
            var kind = types.FirstOrDefault(t => t != "null");
            if (kind == null)
                continue;

            var wanted = (kind is "integer" or "array" or "object" ? "an " : "a ") + kind;
            if (arguments == null || !arguments.TryGetValue(property.Name, out var value))
            {
                if (required.Contains(property.Name))
                    problems.Add($"'{property.Name}' is missing. It is required and must be {wanted}.");
                continue;
            }

            /* The schema calls both int and long "integer", and only the method says which. */
            var type = parameters?.FirstOrDefault(p => p.Name == property.Name)?.ParameterType;
            var is32Bit = type != null && (Nullable.GetUnderlyingType(type) ?? type) == typeof(int);

            if (!Fits(value, types, required.Contains(property.Name), is32Bit))
            {
                if (is32Bit && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _))
                    wanted = $"an integer from {int.MinValue} to {int.MaxValue}";
                problems.Add($"'{property.Name}' must be {wanted}.");
            }
        }

        return problems.Count == 0
            ? null
            : $"Invalid arguments for {tool.ProtocolTool.Name}: {string.Join(" ", problems)}";
    }

    private static List<string> TypesOf(JsonElement property)
    {
        if (property.ValueKind != JsonValueKind.Object || !property.TryGetProperty("type", out var type))
            return new List<string>();

        return type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(t => t.GetString() ?? "").ToList()
            : new List<string> { type.GetString() ?? "" };
    }

    /// <summary>
    /// Whether the SDK's binding takes this value. It reads a number from a string ("5") as well, and
    /// a null for a string argument, so both pass here as they did before.
    /// </summary>
    private static bool Fits(JsonElement value, List<string> types, bool required, bool is32Bit)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return types.Contains("null") || (!required && types.Contains("string"));
            case JsonValueKind.String:
                if (types.Contains("string"))
                    return true;
                var text = value.GetString();
                if (types.Contains("integer"))
                {
                    return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)
                        && (!is32Bit || whole is >= int.MinValue and <= int.MaxValue);
                }

                return types.Contains("number")
                    && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            case JsonValueKind.Number:
                if (types.Contains("number"))
                    return true;
                return types.Contains("integer")
                    && value.TryGetInt64(out var number)
                    && (!is32Bit || number is >= int.MinValue and <= int.MaxValue);
            case JsonValueKind.True:
            case JsonValueKind.False:
                return types.Contains("boolean");
            case JsonValueKind.Array:
                return types.Contains("array");
            case JsonValueKind.Object:
                return types.Contains("object");
            default:
                return false;
        }
    }
}
