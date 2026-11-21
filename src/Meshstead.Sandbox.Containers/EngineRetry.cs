namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The one retry a socket-activated engine needs. Podman's service exits after 5 s idle, and a request arriving as it exits is
/// dropped with no response, which Docker.DotNet reports as an <see cref="HttpRequestException"/> (it opens a fresh socket per
/// request, so this is not a reused connection). Such an error says nothing about the container, so the same call is asked once
/// more; an answer from the engine (its own exceptions, a not-found, a cancellation) is never retried. The second transport
/// error is the caller's, as the first was.
/// </summary>
internal static class EngineRetry
{
    /// <summary>The call, asked once more when the transport dropped it.</summary>
    public static async Task<T> Once<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (HttpRequestException)
        {
            return await call();
        }
    }

    /// <summary>The call, asked once more when the transport dropped it.</summary>
    public static async Task Once(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (HttpRequestException)
        {
            await call();
        }
    }
}
