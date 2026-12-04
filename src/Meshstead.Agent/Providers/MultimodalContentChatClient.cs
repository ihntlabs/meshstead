using System.Runtime.CompilerServices;
using System.Text;
using Meshstead.Artifacts;
using Meshstead.Turns;
using Microsoft.Extensions.AI;

namespace Meshstead.Providers;

/// <summary>
/// Adapts <see cref="DataContent"/> prompt parts for OpenAI-compatible and ChatGPT endpoints:
/// keeps supported image/audio/PDF <see cref="DataContent"/> (ensuring <see cref="DataContent.Data"/> and filename are
/// populated), decodes text-based <see cref="DataContent"/> into <see cref="TextContent"/>, and replaces unsupported binary
/// media types (e.g. non-mp3/wav audio when <paramref name="supportsAudio"/> is true, or any audio when false) with a
/// clear text placeholder instead of failing the model call.
/// </summary>
public sealed class MultimodalContentChatClient(IChatClient inner, bool supportsAudio = true) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Adapt(messages), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(Adapt(messages), options, cancellationToken);

    private List<ChatMessage> Adapt(IEnumerable<ChatMessage> messages)
    {
        var adapted = new List<ChatMessage>();
        foreach (var msg in messages)
        {
            if (!msg.Contents.OfType<DataContent>().Any())
            {
                adapted.Add(msg);
                continue;
            }

            var contents = new List<AIContent>(msg.Contents.Count);
            foreach (var c in msg.Contents)
            {
                if (c is DataContent data)
                    contents.Add(AdaptData(data));
                else
                    contents.Add(c);
            }
            var clone = msg.Clone();
            clone.Contents = contents;
            adapted.Add(clone);
        }
        return adapted;
    }

    private AIContent AdaptData(DataContent data)
    {
        var media = ChatAttachmentPolicy.NormalizeDeclaredMime(data.MediaType);
        var bytes = MaterializeBytes(data);

        if (media is not null && (media.StartsWith("text/", StringComparison.Ordinal) || media is "application/json" or "application/xml"))
        {
            if (bytes.IsEmpty)
                return new TextContent($"[Attachment: {data.Name ?? "file"} ({media}) — empty]");
            var text = PromptAttachmentLoader.DecodeText(bytes);
            return new TextContent($"[Attachment: {data.Name ?? "file"} ({media})]\n{text}");
        }

        if (media is not null && ChatAttachmentPolicy.IsImage(media))
        {
            if (!bytes.IsEmpty)
                return new DataContent(bytes, media) { Name = data.Name };
            if (!string.IsNullOrWhiteSpace(data.Uri))
                return data;
        }

        if (media == "application/pdf" && !bytes.IsEmpty)
            return new DataContent(bytes, "application/pdf") { Name = string.IsNullOrWhiteSpace(data.Name) ? "document.pdf" : data.Name };

        if (media is not null && ChatAttachmentPolicy.IsAudio(media))
        {
            if (supportsAudio && media is "audio/mpeg" or "audio/wav" && !bytes.IsEmpty)
                return new DataContent(bytes, media) { Name = data.Name };
            return new TextContent($"[Attachment: {data.Name ?? "audio"} ({media}) — audio format not supported by this provider]");
        }

        if (!string.IsNullOrWhiteSpace(data.Uri) && (data.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || data.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            return data;

        return new TextContent($"[Attachment: {data.Name ?? "file"} ({media ?? "unknown"}) — not supported by this provider]");
    }

    private static ReadOnlyMemory<byte> MaterializeBytes(DataContent data)
    {
        if (!data.Data.IsEmpty) return data.Data;
        if (!data.Base64Data.IsEmpty)
        {
            try
            {
                return Convert.FromBase64String(new string(data.Base64Data.Span));
            }
            catch (FormatException)
            {
                return ReadOnlyMemory<byte>.Empty;
            }
        }
        return ReadOnlyMemory<byte>.Empty;
    }
}
