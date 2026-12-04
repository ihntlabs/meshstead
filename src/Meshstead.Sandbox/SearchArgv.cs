using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// Builds safe positional-argument commands for <c>search_files</c> and parses bounded results.
/// Prefers <c>rg</c> (ripgrep) and falls back to <c>grep</c>/<c>find</c> when <c>rg</c> is unavailable.
/// </summary>
internal static class SearchArgv
{
    public const int Missing = 44;
    public const int InvalidQuery = 45;
    public const int MaxAllowedResults = 500;
    public const int MaxLineChars = 400;
    public const int MaxSearchOutputBytes = 256 * 1024;
    private const string EnginePrefix = "__MESHSTEAD_SEARCH_ENGINE__:";

    private const string SearchScript = """
        target="$1"
        mode="$2"
        pattern="$3"
        glob="$4"
        case_flag="$5"
        literal_flag="$6"
        max_lines="$7"

        [ -e "$target" ] || exit 44

        if command -v rg >/dev/null 2>&1; then
          printf '%srg\n' "__ENGINE_PREFIX__"
          if [ "$mode" = "files" ]; then
            if [ -n "$glob" ]; then
              rg --files --color=never -g "$glob" -- "$target" 2>&1 | head -n "$max_lines"
            else
              rg --files --color=never -- "$target" 2>&1 | head -n "$max_lines"
            fi
            rc="${PIPESTATUS[0]}"
            [ "$rc" -eq 0 ] || [ "$rc" -eq 1 ] || [ "$rc" -eq 141 ] && exit 0
            [ "$rc" -eq 2 ] && exit 45
            exit "$rc"
          fi

          args=(--no-heading --line-number --color=never --with-filename --max-columns=400 --max-columns-preview)
          [ "$case_flag" = "i" ] && args+=(--ignore-case)
          [ "$literal_flag" = "1" ] && args+=(--fixed-strings)
          [ -n "$glob" ] && args+=(-g "$glob")
          rg "${args[@]}" -e "$pattern" -- "$target" 2>&1 | head -n "$max_lines"
          rc="${PIPESTATUS[0]}"
          [ "$rc" -eq 0 ] || [ "$rc" -eq 1 ] || [ "$rc" -eq 141 ] && exit 0
          [ "$rc" -eq 2 ] && exit 45
          exit "$rc"
        fi

        printf '%sgrep\n' "__ENGINE_PREFIX__"
        if [ "$mode" = "files" ]; then
          if [ -n "$glob" ]; then
            find "$target" -not -path '*/.git/*' -type f -name "$glob" 2>&1 | sort | head -n "$max_lines"
          else
            find "$target" -not -path '*/.git/*' -type f 2>&1 | sort | head -n "$max_lines"
          fi
          rc="${PIPESTATUS[0]}"
          [ "$rc" -eq 0 ] || [ "$rc" -eq 141 ] && exit 0
          exit "$rc"
        fi

        args=(-rnIH --color=never --exclude-dir=.git)
        [ "$case_flag" = "i" ] && args+=(-i)
        [ "$literal_flag" = "1" ] && args+=(-F)
        [ -n "$glob" ] && args+=(--include="$glob")
        grep "${args[@]}" -e "$pattern" -- "$target" 2>&1 | head -n "$max_lines"
        rc="${PIPESTATUS[0]}"
        [ "$rc" -eq 0 ] || [ "$rc" -eq 1 ] || [ "$rc" -eq 141 ] && exit 0
        [ "$rc" -eq 2 ] && exit 45
        exit "$rc"
        """;

    public static IReadOnlyList<string> For(string normalizedPath, SearchFilesRequest request)
    {
        var maxResults = Math.Clamp(request.MaxResults, 1, MaxAllowedResults);
        var mode = string.IsNullOrEmpty(request.Pattern) ? "files" : "content";
        var script = SearchScript.Replace("__ENGINE_PREFIX__", EnginePrefix, StringComparison.Ordinal);
        return
        [
            "/bin/bash", "--noprofile", "--norc", "-c", script, "bash",
            Element(normalizedPath),
            mode,
            request.Pattern ?? "",
            request.Glob ?? "",
            request.CaseSensitive ? "s" : "i",
            request.Literal ? "1" : "0",
            (maxResults + 1).ToString(CultureInfo.InvariantCulture),
        ];
    }

    public static SearchFilesResult Parse(RunResult result, SearchFilesRequest request)
    {
        var maxResults = Math.Clamp(request.MaxResults, 1, MaxAllowedResults);
        var filesOnly = string.IsNullOrEmpty(request.Pattern);
        var engine = "rg";
        var matches = new List<SearchFilesMatch>();
        var truncated = result.OutputCut;

        var lines = (result.Stdout ?? "").Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (line.Length == 0) continue;
            if (line.StartsWith(EnginePrefix, StringComparison.Ordinal))
            {
                engine = line[EnginePrefix.Length..];
                continue;
            }
            if (matches.Count >= maxResults)
            {
                truncated = true;
                break;
            }

            if (filesOnly)
            {
                matches.Add(new SearchFilesMatch(CleanPath(line), null, null));
                continue;
            }

            var parsed = ParseContentLine(line);
            if (parsed is not null)
                matches.Add(parsed);
        }

        return new SearchFilesResult(matches, truncated, engine);
    }

    private static SearchFilesMatch? ParseContentLine(string line)
    {
        var firstColon = line.IndexOf(':', StringComparison.Ordinal);
        if (firstColon <= 0) return null;
        var secondColon = line.IndexOf(':', firstColon + 1);
        if (secondColon <= firstColon + 1) return null;
        if (!int.TryParse(line.AsSpan(firstColon + 1, secondColon - firstColon - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var lineNum))
            return null;

        var path = CleanPath(line[..firstColon]);
        var text = line[(secondColon + 1)..];
        if (text.Length > MaxLineChars) text = text[..MaxLineChars] + "...";
        return new SearchFilesMatch(path, lineNum, text);
    }

    private static string CleanPath(string path) =>
        path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;

    private static string Element(string path)
    {
        if (path.Length == 0 || path[0] == '/' || path.Contains('\0') || path.Split('/').Contains(".."))
            throw new ArgumentException("The path was not normalized.", nameof(path));
        return path == "." ? "." : "./" + path;
    }
}
