using System.Buffers;
using System.Text.RegularExpressions;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

public static partial class RuntimeToolInputFailure
{
    private const string Boundary = "tool-input";
    private const string ToolOrigin = "tool:";
    private static readonly SearchValues<char> ToolNameCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_.");

    public static DataContractFailure Create(string code, string toolName, string? path) =>
        new(Boundary, IsToolName(toolName) ? ToolOrigin + toolName : "tool",
            IsSafePath(path) ? path! : "$", code, "value matching the Tool input schema", "invalid", Code: code);

    public static DataContractFailure? FromAssignmentFailure(string? code, string? details)
    {
        if (code is not ("tool_argument_unknown" or "tool_argument_required" or "tool_argument_type_invalid"
            or "tool_argument_enum_invalid" or "tool_argument_pattern_invalid" or "tool_argument_pattern_timeout"
            or "tool_argument_format_invalid" or "tool_argument_minimum" or "tool_argument_maximum"
            or "tool_argument_minimum_length" or "tool_argument_maximum_length"
            or "tool_arguments_too_large" or "tool_arguments_object_required" or "tool_schema_too_deep" or "tool_input_schema_invalid"))
            return null;
        return DataContracts.ParseFailure(details) is { Boundary: Boundary } failure && failure.Code == code
            && (GetToolName(failure) is not null || failure.Origin == "tool")
            ? Create(code, GetToolName(failure) ?? "", failure.Path)
            : null;
    }

    public static string? GetToolName(DataContractFailure failure) =>
        failure.Boundary == Boundary && failure.Origin.StartsWith(ToolOrigin, StringComparison.Ordinal)
            && IsToolName(failure.Origin.AsSpan(ToolOrigin.Length)) ? failure.Origin[ToolOrigin.Length..] : null;

    private static bool IsToolName(ReadOnlySpan<char> name) =>
        name.Length is > 0 and <= 256 && name.IndexOfAnyExcept(ToolNameCharacters) == -1;

    // Only simple property paths and numeric array indexes are reported. Complex or oversized
    // model-generated member names and sensitive inputs are represented by the root.
    private static bool IsSafePath(string? path) => path is { Length: > 0 and <= 256 } && SimplePath().IsMatch(path);

    [GeneratedRegex(@"\A\$(?:\.[a-zA-Z0-9_$-]+|\[[0-9]+\])*\z")]
    private static partial Regex SimplePath();
}
