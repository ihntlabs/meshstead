using Marten;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace Meshstead;

/// <summary>
/// Holds an async DI scope and its enrolled <see cref="IMartenOutbox"/> across a manual Marten
/// session commit so the scope is never disposed before <c>SaveChangesAsync</c> completes.
/// </summary>
public readonly struct EnrolledOutbox : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;

    internal EnrolledOutbox(AsyncServiceScope scope, IMartenOutbox outbox)
    {
        _scope = scope;
        Outbox = outbox;
    }

    public IMartenOutbox Outbox { get; }

    public ValueTask DisposeAsync() => _scope.DisposeAsync();
}

/// <summary>
/// Shared helper for manual Marten sessions opened outside Wolverine's transaction middleware.
/// Requires <see cref="IMartenOutbox"/> unconditionally (zero fallback to non-transactional publishing)
/// so documents and outgoing messages commit atomically in a single transaction.
/// </summary>
public static class MartenOutboxCommit
{
    /// <summary>
    /// Creates an async DI scope, resolves the required <see cref="IMartenOutbox"/>, and enrolls it
    /// on <paramref name="session"/>. The caller must dispose the returned handle after <c>SaveChangesAsync</c>.
    /// </summary>
    public static EnrolledOutbox Enroll(IServiceScopeFactory scopes, IDocumentSession session)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(session);

        var scope = scopes.CreateAsyncScope();
        try
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IMartenOutbox>();
            outbox.Enroll(session);
            return new EnrolledOutbox(scope, outbox);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Enrolls a required <see cref="IMartenOutbox"/> on <paramref name="session"/>, invokes
    /// <paramref name="enqueue"/>, and commits <paramref name="session"/> atomically.
    /// </summary>
    public static async Task CommitWithMessagesAsync(
        IServiceScopeFactory scopes,
        IDocumentSession session,
        Func<IMartenOutbox, ValueTask> enqueue,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enqueue);
        await using var enrolled = Enroll(scopes, session);
        await enqueue(enrolled.Outbox);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Enrolls a required <see cref="IMartenOutbox"/> resolved via <paramref name="services"/>'s
    /// <see cref="IServiceScopeFactory"/>, invokes <paramref name="enqueue"/>, and commits atomically.
    /// </summary>
    public static Task CommitWithMessagesAsync(
        IServiceProvider services,
        IDocumentSession session,
        Func<IMartenOutbox, ValueTask> enqueue,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        return CommitWithMessagesAsync(services.GetRequiredService<IServiceScopeFactory>(), session, enqueue, ct);
    }

    /// <summary>
    /// Enrolls a required <see cref="IMartenOutbox"/> on <paramref name="session"/>, publishes every
    /// message in <paramref name="messages"/>, and commits <paramref name="session"/> atomically.
    /// </summary>
    public static Task CommitWithMessagesAsync(
        IServiceScopeFactory scopes,
        IDocumentSession session,
        IReadOnlyList<object> messages,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return CommitWithMessagesAsync(scopes, session, async outbox =>
        {
            foreach (var message in messages)
                await outbox.PublishAsync(message);
        }, ct);
    }

    /// <summary>
    /// Enrolls a required <see cref="IMartenOutbox"/> resolved via <paramref name="services"/>, publishes
    /// every message in <paramref name="messages"/>, and commits <paramref name="session"/> atomically.
    /// </summary>
    public static Task CommitWithMessagesAsync(
        IServiceProvider services,
        IDocumentSession session,
        IReadOnlyList<object> messages,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        return CommitWithMessagesAsync(services.GetRequiredService<IServiceScopeFactory>(), session, messages, ct);
    }

    /// <summary>
    /// Enrolls a required <see cref="IMartenOutbox"/> on <paramref name="session"/>, publishes
    /// <paramref name="message"/>, and commits <paramref name="session"/> atomically.
    /// </summary>
    public static Task CommitWithMessageAsync(
        IServiceScopeFactory scopes,
        IDocumentSession session,
        object message,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        return CommitWithMessagesAsync(scopes, session, outbox => outbox.PublishAsync(message), ct);
    }

    /// <summary>
    /// Enrolls a required <see cref="IMartenOutbox"/> resolved via <paramref name="services"/>, publishes
    /// <paramref name="message"/>, and commits <paramref name="session"/> atomically.
    /// </summary>
    public static Task CommitWithMessageAsync(
        IServiceProvider services,
        IDocumentSession session,
        object message,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        return CommitWithMessageAsync(services.GetRequiredService<IServiceScopeFactory>(), session, message, ct);
    }
}
