using JasperFx;
using Marten;
using Marten.Services;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: makes the first commit whose pending events (or, armed with <see cref="ArmDocuments{T}"/>, documents) match fail once, as a lost lock race would. It throws
/// <see cref="ConcurrencyException"/> before anything is written, which <c>TurnWriter</c> retries with a fresh session and
/// outbox. Disarmed unless a test arms it; the fixture disarms it in <c>ResetAsync</c>.
/// </summary>
public sealed class CommitFailure : IDocumentSessionListener
{
    private readonly Lock _lock = new();
    private Func<object, bool>? _match;
    private Func<IUnitOfWork, bool>? _document;
    private int _fired;

    /// <summary>How many commits it failed (1 once it has done its work).</summary>
    public int Fired { get { lock (_lock) return _fired; } }

    /// <summary>Fails the next commit that appends an event matching <paramref name="match"/>.</summary>
    public void Arm(Func<object, bool> match) { lock (_lock) { _match = match; _fired = 0; } }

    /// <summary>Fails the next commit that stores a <typeparamref name="T"/> document.</summary>
    public void ArmDocuments<T>() { lock (_lock) { _document = u => u.AllChangedFor<T>().Any() || u.UpdatesFor<T>().Any(); _fired = 0; } }

    public void Disarm() { lock (_lock) { _match = null; _document = null; _fired = 0; _insert = null; _update = null; } }

    private Func<object, bool>? _insert;

    /// <summary>
    /// Fails every commit that inserts a document matching <paramref name="match"/>, until disarmed, with an error that is
    /// not a lost race (the store being unusable, say): nothing is written.
    /// </summary>
    public void ArmInsert(Func<object, bool> match) { lock (_lock) _insert = match; }

    private Func<object, bool>? _update;

    /// <summary>As <see cref="ArmInsert"/>, for commits that update a matching document.</summary>
    public void ArmUpdate(Func<object, bool> match) { lock (_lock) _update = match; }

    public Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        lock (_lock)
        {
            if (_insert is { } insert && session.PendingChanges.Inserts().Any(insert))
                throw new InvalidOperationException("Test: the store refused this insert.");
            if (_update is { } update && session.PendingChanges.Updates().Any(update))
                throw new InvalidOperationException("Test: the store refused this update.");
            if (_document is { } stores)
            {
                if (!stores(session.PendingChanges)) return Task.CompletedTask;
                _document = null;
            }
            else
            {
                if (_match is not { } match) return Task.CompletedTask;
                if (!session.PendingChanges.Streams().SelectMany(s => s.Events).Any(e => match(e.Data))) return Task.CompletedTask;
                _match = null;
            }
            _fired++;
        }
        throw new ConcurrencyException("Test: this commit lost a race.", null);
    }

    public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token) => Task.CompletedTask;
    public void DocumentLoaded(object id, object document) { }
    public void DocumentAddedForStorage(object id, object document) { }
}
