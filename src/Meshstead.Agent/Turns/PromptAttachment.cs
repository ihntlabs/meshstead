using System.Text;
using Meshstead.Artifacts;
using Meshstead.Rooms;
using Microsoft.Extensions.AI;

namespace Meshstead.Turns;

/// <summary>Loaded attachment metadata and bytes ready to be wired into a prompt as <see cref="DataContent"/>.</summary>
public sealed record PromptAttachment(
    string AttachmentId,
    string FileName,
    string MediaType,
    AttachmentKind Kind,
    long Size,
    ReadOnlyMemory<byte> Bytes)
{
    public DataContent ToDataContent() => new(Bytes, MediaType) { Name = FileName };
}

/// <summary>Loads selected recent attachments from <see cref="IArtifactFileStore"/> within configured prompt byte bounds.</summary>
public static class PromptAttachmentLoader
{
    public static async Task<IReadOnlyDictionary<string, PromptAttachment>> LoadAsync(
        IReadOnlyList<MessageRecord> arranged,
        Guid threadId,
        IArtifactFileStore? files,
        ArtifactSettings settings,
        CancellationToken ct)
    {
        if (files is null || arranged.Count == 0)
            return new Dictionary<string, PromptAttachment>(StringComparer.Ordinal);

        var selected = PromptHistory.SelectInlineAttachments(arranged, settings.MaxPromptAttachments, settings.MaxPromptAttachmentBytes);
        if (selected.Count == 0)
            return new Dictionary<string, PromptAttachment>(StringComparer.Ordinal);

        var result = new Dictionary<string, PromptAttachment>(selected.Count, StringComparer.Ordinal);
        foreach (var msg in arranged)
        {
            if (msg.Attachments is not { Count: > 0 }) continue;
            foreach (var att in msg.Attachments)
            {
                if (!selected.Contains(att.AttachmentId) || result.ContainsKey(att.AttachmentId))
                    continue;
                if (!ArtifactIds.IsValid(att.AttachmentId) || att.Size <= 0 || att.Size > settings.MaxPromptAttachmentBytes)
                    continue;

                await using var stream = await files.OpenReadAsync(threadId, att.AttachmentId, ct);
                if (stream is null) continue;

                using var ms = new MemoryStream((int)Math.Min(att.Size, int.MaxValue));
                var buffer = new byte[Math.Min(81_920, (int)Math.Max(1, settings.MaxPromptAttachmentBytes))];
                long total = 0;
                int read;
                var overflow = false;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > settings.MaxPromptAttachmentBytes)
                    {
                        overflow = true;
                        break;
                    }
                    ms.Write(buffer, 0, read);
                }
                if (overflow || total == 0) continue;

                result[att.AttachmentId] = new PromptAttachment(
                    att.AttachmentId,
                    att.FileName,
                    att.MediaType,
                    att.Kind,
                    total,
                    ms.ToArray());
            }
        }
        return result;
    }

    internal static string DecodeText(ReadOnlyMemory<byte> bytes, int maxChars = 32_000)
    {
        var text = Encoding.UTF8.GetString(bytes.Span);
        if (text.Length <= maxChars) return text;
        var cut = Meshstead.Tools.TextCuts.End(text, maxChars);
        return text[..cut] + "\n[truncated]";
    }
}
