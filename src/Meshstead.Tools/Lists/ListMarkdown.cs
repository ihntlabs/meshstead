using System.Text;

namespace Meshstead.Tools;

/// <summary>A list as the Markdown file a download holds.</summary>
public static class ListMarkdown
{
    /// <summary>
    /// <c># {name}</c>, then one <c>- [ ]</c> or <c>- [x]</c> line per item, each ending in a line break. A line break inside a name or an
    /// item is a space, so one line is one item and an item can't make another.
    /// </summary>
    public static string Render(SharedList list)
    {
        var text = new StringBuilder().Append("# ").Append(OneLine(list.Name)).Append('\n');
        foreach (var item in list.Items) text.Append(item.Done ? "- [x] " : "- [ ] ").Append(OneLine(item.Text)).Append('\n');
        return text.ToString();
    }

    private static string OneLine(string text) =>
        string.Concat(text.Select(c => c is '\r' or '\n' or (char)0x85 or (char)0x2028 or (char)0x2029 ? ' ' : c)).Trim();
}
