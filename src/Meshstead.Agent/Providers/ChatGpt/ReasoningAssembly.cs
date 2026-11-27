using Microsoft.Extensions.AI;
using Meshstead.Rooms;

namespace Meshstead.Providers.ChatGpt;

/// <summary>
/// A step's encrypted reasoning, item by item. The adapter marks every fragment with its item's id
/// (<c>AdditionalProperties["reasoningItemId"]</c>); fragments are grouped by it before anything else can merge neighbouring
/// fragments of different items (MEAI's response assembly coalesces adjacent reasoning).
/// </summary>
public static class ReasoningAssembly
{
    public const string ItemId = "reasoningItemId";

    /// <summary>One item per id, in the order first seen: its summary text joined, its blob the last one given. An item with no blob is dropped.</summary>
    public static List<ReasoningItem> Items(IEnumerable<AIContent> contents)
    {
        var order = new List<string>();
        var summaries = new Dictionary<string, System.Text.StringBuilder>(StringComparer.Ordinal);
        var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in contents.OfType<TextReasoningContent>())
        {
            var key = Id(r) ?? "";
            if (!summaries.TryGetValue(key, out var summary))
            {
                summaries[key] = summary = new System.Text.StringBuilder();
                order.Add(key);
            }
            summary.Append(r.Text);
            if (!string.IsNullOrEmpty(r.ProtectedData)) blobs[key] = r.ProtectedData;
        }
        return [.. order.Where(blobs.ContainsKey).Select(k => new ReasoningItem(k.Length == 0 ? null : k, Summary(summaries[k]), blobs[k]))];
    }

    /// <summary>The items as the prompt carries them back: one reasoning content each, with its blob and id.</summary>
    public static IEnumerable<TextReasoningContent> Contents(IEnumerable<ReasoningItem> items) => items.Select(i => new TextReasoningContent(i.Summary ?? "")
    {
        ProtectedData = i.Encrypted,
        AdditionalProperties = i.Id is null ? null : new AdditionalPropertiesDictionary { [ItemId] = i.Id },
    });

    private static string? Id(TextReasoningContent r) => r.AdditionalProperties?.TryGetValue(ItemId, out var id) == true ? id as string : null;

    private static string? Summary(System.Text.StringBuilder s) => s.Length == 0 ? null : s.ToString();
}
