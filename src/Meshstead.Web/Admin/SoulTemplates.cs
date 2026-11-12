using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;
using Meshstead.Web.Auth;

namespace Meshstead.Web.Admin;

/// <summary>A starter soul template: its identity and picker lines, and the soul text it fills into the persona field.</summary>
public sealed record SoulTemplate(string Id, string Title, string Summary, IReadOnlyList<string> SuggestedTools, string Soul);

/// <summary>The starter soul templates, loaded once from <c>templates/souls</c> next to the app and served read-only by admins.</summary>
public static class SoulTemplates
{
    private static readonly object Gate = new();
    private static IReadOnlyList<SoulTemplate>? _templates;

    /// <summary>Every starter soul template, by id, loaded once from the app's templates/souls folder.</summary>
    public static IReadOnlyList<SoulTemplate> All()
    {
        if (_templates is not null) return _templates;
        lock (Gate)
        {
            if (_templates is null)
            {
                var dir = Path.Combine(AppContext.BaseDirectory, "templates", "souls");
                _templates = Directory.Exists(dir)
                    ? Directory.EnumerateFiles(dir, "*.md")
                        .Select(file => Parse(Path.GetFileName(file), File.ReadAllText(file)))
                        .Where(template => template is not null)
                        .Cast<SoulTemplate>()
                        .OrderBy(template => template.Id, StringComparer.Ordinal)
                        .ToList()
                    : [];
            }
        }
        return _templates;
    }

    /// <summary>
    /// One template file: front matter of <c>title</c>, <c>summary</c> and <c>suggested_tools: [a, b]</c> between two <c>---</c> lines,
    /// the soul as the body. Null when the front matter is missing or has no <c>title</c>; such files are skipped, not fatal.
    /// </summary>
    public static SoulTemplate? Parse(string fileName, string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 2 || lines[0].Trim() != "---") return null;

        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---") { end = i; break; }
        }

        if (end < 0) return null;

        string? title = null;
        var summary = string.Empty;
        var tools = new List<string>();
        for (var i = 1; i < end; i++)
        {
            var line = lines[i];
            var cut = line.IndexOf(':');
            if (cut <= 0) continue;
            switch (line[..cut].Trim())
            {
                case "title": title = line[(cut + 1)..].Trim(); break;
                case "summary": summary = line[(cut + 1)..].Trim(); break;
                case "suggested_tools":
                    tools = line[(cut + 1)..].Trim().Trim('[', ']')
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(title)) return null;

        var body = string.Join('\n', lines[(end + 1)..]).Trim();
        return new SoulTemplate(Path.GetFileNameWithoutExtension(fileName), title, summary, tools.ToList(), body);
    }
}

public static class SoulTemplatesEndpoint
{
    /// <summary>Every starter soul template, so the agent editor can offer its souls as starting points for a persona.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/soul-templates")]
    public static IReadOnlyList<SoulTemplate> Get() => SoulTemplates.All();
}
