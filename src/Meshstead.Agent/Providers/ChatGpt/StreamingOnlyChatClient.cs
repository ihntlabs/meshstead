using Microsoft.Extensions.AI;

namespace Meshstead.Providers.ChatGpt;

/// <summary>
/// The Codex endpoint refuses a request that is not streamed ("Stream must be set to true"), so a whole-response call
/// is made as a stream and assembled.
/// </summary>
public sealed class StreamingOnlyChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        await base.GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);
}
