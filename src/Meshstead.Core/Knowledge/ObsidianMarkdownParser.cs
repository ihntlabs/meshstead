using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshstead.Knowledge;

/// <summary>Result of parsing Obsidian-flavored Markdown frontmatter, tags, aliases, and wikilinks.</summary>
public sealed record ParsedKnowledgeMarkdown(
    string? Title,
    List<string> Tags,
    List<string> Aliases,
    List<string> Links,
    string Body);

/// <summary>
/// Parses Obsidian-flavored Markdown: YAML frontmatter (<c>title</c>, <c>tags</c>, <c>aliases</c>),
/// inline <c>#tags</c> (ignoring code blocks and URLs), and <c>[[wikilinks]]</c> / <c>[[target|alias]]</c> / <c>![[embed]]</c>.
/// Falls back gracefully on malformed YAML.
/// </summary>
public static partial class ObsidianMarkdownParser
{
    [GeneratedRegex(@"^---\r?\n([\s\S]*?)\r?\n(?:---|\.\.\.)(?:\r?\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterRegex();

    [GeneratedRegex(@"```[\s\S]*?```|~~~[\s\S]*?~~~|`[^`\r\n]+`", RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?:^|(?<=\s))#([\p{L}_][\p{L}\p{N}_/-]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InlineTagRegex();

    [GeneratedRegex(@"!?\[\[([^\[\]\r\n]+?)\]\]", RegexOptions.CultureInvariant)]
    private static partial Regex WikilinkRegex();

    [GeneratedRegex(@"^#\s+(.+?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FirstH1Regex();

    public static ParsedKnowledgeMarkdown Parse(string markdown, string? fallbackTitle = null)
    {
        if (string.IsNullOrEmpty(markdown))
            return new ParsedKnowledgeMarkdown(fallbackTitle, [], [], [], "");

        var text = markdown.TrimStart('\uFEFF');
        string? title = null;
        var tags = new List<string>();
        var tagSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new List<string>();
        var aliasSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new List<string>();
        var linkSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var body = text;
        var fmMatch = FrontmatterRegex().Match(text);
        if (fmMatch.Success)
        {
            var yamlText = fmMatch.Groups[1].Value;
            if (TryParseFrontmatter(yamlText, out var fmTitle, out var fmTags, out var fmAliases))
            {
                title = fmTitle;
                foreach (var t in fmTags)
                {
                    if (tagSet.Add(t)) tags.Add(t);
                }
                foreach (var a in fmAliases)
                {
                    if (aliasSet.Add(a)) aliases.Add(a);
                }
                body = text[fmMatch.Length..];
            }
        }

        // Strip code blocks, inline code, and URLs before scanning inline #tags and [[wikilinks]].
        var scrubbed = CodeRegex().Replace(body, " ");
        var scrubbedNoUrls = UrlRegex().Replace(scrubbed, " ");

        foreach (Match m in InlineTagRegex().Matches(scrubbedNoUrls))
        {
            var tag = m.Groups[1].Value.TrimEnd('/');
            if (tag.Length > 0 && tagSet.Add(tag))
                tags.Add(tag);
        }

        foreach (Match m in WikilinkRegex().Matches(scrubbed))
        {
            var inner = m.Groups[1].Value;
            var pipeIdx = inner.IndexOf('|');
            if (pipeIdx >= 0) inner = inner[..pipeIdx];
            var hashIdx = inner.IndexOf('#');
            if (hashIdx >= 0) inner = inner[..hashIdx];
            var target = inner.Trim();
            if (target.Length > 0 && linkSet.Add(target))
                links.Add(target);
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            var h1 = FirstH1Regex().Match(scrubbed);
            if (h1.Success)
                title = h1.Groups[1].Value.Trim();
        }

        if (string.IsNullOrWhiteSpace(title))
            title = fallbackTitle;

        return new ParsedKnowledgeMarkdown(title, tags, aliases, links, body);
    }

    private static bool TryParseFrontmatter(string yamlText, out string? title, out List<string> tags, out List<string> aliases)
    {
        title = null;
        tags = [];
        aliases = [];
        if (string.IsNullOrWhiteSpace(yamlText)) return true;

        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(yamlText);
            stream.Load(reader);
            if (stream.Documents.Count == 0) return true;
            if (stream.Documents[0].RootNode is not YamlMappingNode root) return false;

            foreach (var entry in root.Children)
            {
                if (entry.Key is not YamlScalarNode keyNode || keyNode.Value is null) continue;
                var key = keyNode.Value.Trim().ToLowerInvariant();
                switch (key)
                {
                    case "title":
                        if (entry.Value is YamlScalarNode titleNode && !string.IsNullOrWhiteSpace(titleNode.Value))
                            title = titleNode.Value.Trim();
                        break;
                    case "tags" or "tag":
                        ReadStringList(entry.Value, tags, stripLeadingHash: true);
                        break;
                    case "aliases" or "alias":
                        ReadStringList(entry.Value, aliases, stripLeadingHash: false);
                        break;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void ReadStringList(YamlNode node, List<string> target, bool stripLeadingHash)
    {
        if (node is YamlSequenceNode seq)
        {
            foreach (var item in seq.Children)
            {
                if (item is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value))
                {
                    var val = s.Value.Trim();
                    if (stripLeadingHash) val = val.TrimStart('#');
                    if (val.Length > 0) target.Add(val);
                }
            }
        }
        else if (node is YamlScalarNode scalar && !string.IsNullOrWhiteSpace(scalar.Value))
        {
            var parts = scalar.Value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var p in parts)
            {
                var val = stripLeadingHash ? p.TrimStart('#') : p;
                if (val.Length > 0) target.Add(val);
            }
        }
    }
}
