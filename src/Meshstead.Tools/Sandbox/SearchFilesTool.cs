using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>search_files</c>: fast code and file search in the turn's workspace (<c>rg</c> / <c>grep</c> / <c>find</c>)
/// with line numbers and bounded output. Read-only.
/// </summary>
public sealed class SearchFilesTool : ITool
{
    public const string Name = "search_files";
    private const string PatternProperty = "pattern";
    private const string GlobProperty = "glob";
    private const string CaseSensitiveProperty = "case_sensitive";
    private const string LiteralProperty = "literal";
    private const string MaxResultsProperty = "max_results";
    private const int DefaultMaxResults = 100;
    private const int MostResults = 500;
    private const int MaxPatternBytes = 2_000;
    private const int MaxGlobBytes = 500;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Searches files in this conversation's workspace using ripgrep/grep/glob with line numbers and bounded output. "
        + "Provide \"pattern\" to search file contents (regex by default, or \"literal\": true for fixed text), "
        + "or \"glob\" (such as \"*.cs\") without \"pattern\" to list matching file paths. "
        + "Optionally scope to a subfolder or file with \"path\".",
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Text or regex pattern to search for in file contents."},"path":{"type":"string","description":"Folder or file path to search in, relative to the workspace root. Defaults to '.'."},"glob":{"type":"string","description":"File glob filter, such as '*.cs' or 'src/**/*.ts'."},"case_sensitive":{"type":"boolean","description":"Whether content search is case-sensitive. Defaults to true."},"literal":{"type":"boolean","description":"Treat pattern as literal fixed text instead of regex. Defaults to false."},"max_results":{"type":"integer","minimum":1,"maximum":500,"description":"Maximum matches to return. Defaults to 100."}}}""",
        ToolEffect.Read,
        FileRun.Timeout,
        Group: ToolGroups.Workspace);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, out var req, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var workspace = Workspaces.For(ctx);
        var visibility = Visibility.Of(workspace.Scope);
        var scopedReq = req with { Path = Workspaces.ResolvePath(ctx, req.Path) };
        SearchFilesResult result;
        try
        {
            result = await services.GetRequiredService<ISandboxClient>().SearchFilesAsync(workspace.Key, scopedReq, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }

        if (result.Matches.Count == 0)
            return ToolResult.Ok("No matches found.", visibility);

        var sb = new StringBuilder();
        foreach (var match in result.Matches)
        {
            if (sb.Length > 0) sb.Append('\n');
            if (match.Line is { } line)
                sb.Append(match.Path).Append(':').Append(line.ToString(CultureInfo.InvariantCulture)).Append(':').Append(match.Text ?? "");
            else
                sb.Append(match.Path);
        }
        if (result.Truncated)
        {
            sb.Append("\n[showing first ")
              .Append(result.Matches.Count.ToString(CultureInfo.InvariantCulture))
              .Append(result.Matches.Count == 1 ? " match" : " matches")
              .Append("; narrow \"path\", \"glob\", or \"pattern\" to see more]");
        }
        return ToolResult.Ok(sb.ToString(), visibility);
    }

    private static bool TryRead(ToolCall call, out SearchFilesRequest req, out string error)
    {
        req = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (!FileRun.TryPath(root, required: false, out var path, out error)) return false;

        string? pattern = null;
        if (root.TryGetProperty(PatternProperty, out var patEl) && patEl.ValueKind != JsonValueKind.Null)
        {
            if (patEl.ValueKind != JsonValueKind.String)
            {
                error = $"\"{PatternProperty}\" must be text.";
                return false;
            }
            pattern = patEl.GetString();
            if (string.IsNullOrEmpty(pattern)) pattern = null;
        }

        string? glob = null;
        if (root.TryGetProperty(GlobProperty, out var globEl) && globEl.ValueKind != JsonValueKind.Null)
        {
            if (globEl.ValueKind != JsonValueKind.String)
            {
                error = $"\"{GlobProperty}\" must be text.";
                return false;
            }
            glob = globEl.GetString();
            if (string.IsNullOrWhiteSpace(glob)) glob = null;
        }

        if (pattern is null && glob is null)
        {
            error = $"Give a search \"{PatternProperty}\" or a file \"{GlobProperty}\" (or both).";
            return false;
        }

        if (pattern is not null && (pattern.Contains('\0', StringComparison.Ordinal) || CommandRun.OverBytes(pattern, MaxPatternBytes)))
        {
            error = $"\"{PatternProperty}\" is invalid or over {CommandRun.Bytes(MaxPatternBytes)} bytes.";
            return false;
        }

        if (glob is not null && (glob.Contains('\0', StringComparison.Ordinal) || CommandRun.OverBytes(glob, MaxGlobBytes)))
        {
            error = $"\"{GlobProperty}\" is invalid or over {CommandRun.Bytes(MaxGlobBytes)} bytes.";
            return false;
        }

        if (!TryBool(root, CaseSensitiveProperty, true, out var caseSensitive, out error)) return false;
        if (!TryBool(root, LiteralProperty, false, out var literal, out error)) return false;
        if (!FileRun.TryWholeNumber(root, MaxResultsProperty, 1, MostResults, DefaultMaxResults, out var maxResults))
        {
            error = $"\"{MaxResultsProperty}\" must be from 1 to {CommandRun.Bytes(MostResults)}.";
            return false;
        }

        req = new SearchFilesRequest(path, pattern, glob, caseSensitive, literal, maxResults);
        return true;
    }

    private static bool TryBool(JsonElement root, string name, bool fallback, out bool value, out string error)
    {
        value = fallback;
        error = "";
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }
        error = $"\"{name}\" must be true or false.";
        return false;
    }
}
