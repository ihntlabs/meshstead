using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Meshstead.Tools;

/// <summary>
/// Every tool the app has, by name. Built once at startup from the registered tools; a tool with a bad
/// definition stops startup with a message naming it, rather than reaching a model.
/// </summary>
public sealed partial class ToolRegistry : IToolCatalog
{
    public const int MaxDescriptionChars = 1_024;

    /// <summary>
    /// The longest a tool may declare. A tool over <see cref="ToolLimits.Ordinary"/> (75 s) is a long tool, run for its
    /// call's budget; the handler's own limit (660 s) sits above it.
    /// </summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(630);

    /// <summary>
    /// The budget of a long tool's call that arrives without one (a message from before budgets existed): the default
    /// command time plus its overhead, never the tool's full timeout.
    /// </summary>
    public static readonly TimeSpan DefaultLongBudget =
        TimeSpan.FromSeconds(ToolLimits.DefaultCommandSeconds + ToolLimits.CallOverheadSeconds);

    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);

    public ToolRegistry(IEnumerable<ITool> tools)
    {
        foreach (var tool in tools)
        {
            var d = tool.Definition;
            if (d.Name is null || !ValidName().IsMatch(d.Name))
                throw Bad(d.Name, "its name must be 2 to 64 characters: a lower-case letter, then lower-case letters, digits or underscores");
            if (string.IsNullOrWhiteSpace(d.Description))
                throw Bad(d.Name, "it has no description");
            if (d.Description.Length > MaxDescriptionChars)
                throw Bad(d.Name, $"its description is over {MaxDescriptionChars:N0} characters");
            if (!IsObjectSchema(d.ParametersSchema))
                throw Bad(d.Name, "its parameters schema is not a JSON object with \"type\": \"object\"");
            if (d.Timeout <= TimeSpan.Zero)
                throw Bad(d.Name, "its timeout is not positive");
            if (d.Timeout > MaxTimeout)
                throw Bad(d.Name, $"its timeout is over {MaxTimeout.TotalSeconds:0} seconds");
            if (!_tools.TryAdd(d.Name, tool))
                throw Bad(d.Name, "another tool already has that name");
        }

        All = [.. _tools.Values.Select(t => t.Definition).OrderBy(d => d.Name, StringComparer.Ordinal)];
    }

    public IReadOnlyList<ToolDefinition> All { get; }

    /// <summary>
    /// Tools offered to every agent whether or not it was given them: <c>artifact_read</c>, which only reads, and only what
    /// the turn's whole audience may see. A cut result names an artifact, so every agent that can get one can read it.
    /// </summary>
    public IReadOnlyList<string> AlwaysOffered { get; } = [ArtifactReadTool.Name, ReactToMessageTool.Name];

    public IReadOnlyList<ToolDefinition> For(IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(d => wanted.Contains(d.Name))];
    }

    public bool TryGet(string name, [MaybeNullWhen(false)] out ITool tool) => _tools.TryGetValue(name, out tool);

    private static InvalidOperationException Bad(string? name, string why) => new($"The tool '{name}' can't be registered: {why}.");

    private static bool IsObjectSchema(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema)) return false;
        try
        {
            using var doc = JsonDocument.Parse(schema);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "object";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // \z, not $: $ also matches before a trailing newline.
    [GeneratedRegex(@"^[a-z][a-z0-9_]{1,63}\z")]
    private static partial Regex ValidName();
}
