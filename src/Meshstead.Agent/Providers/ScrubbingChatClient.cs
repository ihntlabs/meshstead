using System.ClientModel;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Meshstead.Providers;

/// <summary>
/// Wraps a provider's chat client so that no error it raises can carry the key. Every exception the inner
/// client throws, whether a call starts, while a stream is read, or when it is closed, is replaced by a
/// <see cref="ProviderException"/> whose message has <paramref name="secret"/> scrubbed out and whose
/// decision is taken from the original error. Cancellation passes through as it is, so the caller can still
/// tell which token fired.
/// </summary>
public sealed class ScrubbingChatClient(IChatClient inner, string? secret) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Scrubbed(e);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IAsyncEnumerator<ChatResponseUpdate> updates;
        try
        {
            updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Scrubbed(e);
        }

        try
        {
            while (true)
            {
                ChatResponseUpdate update;
                try
                {
                    if (!await updates.MoveNextAsync()) yield break;
                    update = updates.Current;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    throw Scrubbed(e);
                }
                yield return update;
            }
        }
        finally
        {
            try
            {
                await updates.DisposeAsync();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw Scrubbed(e);
            }
        }
    }

    /// <summary>The scrubbed stand-in for <paramref name="e"/>. Built from it, but never holding it; its marks travel on.</summary>
    private ProviderException Scrubbed(Exception e) =>
        new(ProviderErrors.Scrub(ProviderErrors.Describe(e), secret), ErrorDecisions.Decide(e), Status(e),
            (e as ProviderException)?.UsageLimit ?? false, (e as ProviderException)?.NotSent ?? false, RetryAfterOf(e));

    private static TimeSpan? RetryAfterOf(Exception e)
    {
        if (e is ProviderException p) return p.RetryAfter;
        if (e is ClientResultException c && c.GetRawResponse()?.Headers.TryGetValue("Retry-After", out var raw) == true)
            return RetryAfterParser.Parse(raw, DateTimeOffset.UtcNow);
        return null;
    }

    private static int? Status(Exception e) => e switch
    {
        ProviderException p => p.Status,
        ClientResultException { Status: > 0 } c => c.Status,
        _ => null,
    };
}
