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
    private Func<object, CancellationToken, Task<bool>>? _match;
    private Func<IUnitOfWork, bool>? _document;
    private Func<Exception>? _fault;
    private int _fired;

    /// <summary>How many commits it failed (1 once it has done its work).</summary>
    public int Fired { get { lock (_lock) return _fired; } }

    /// <summary>Fails the next commit that appends an event matching <paramref name="match"/>.</summary>
    public void Arm(Func<object, bool> match) => Arm((e, _) => Task.FromResult(match(e)));

    /// <summary>
    /// As <see cref="Arm(Func{object, bool})"/>, with a predicate that may itself use the store (awaited, never blocked on).
    /// Predicates run with no lock held, so one that saves a session (which comes back through this listener) can't deadlock.
    /// </summary>
    public void Arm(Func<object, CancellationToken, Task<bool>> match) { lock (_lock) { _match = match; _fault = null; _fired = 0; } }

    /// <summary>
    /// As <see cref="Arm(Func{object, bool})"/>, but the commit fails with <paramref name="fault"/> instead of a lost race (a
    /// database blip, say), still before anything is written.
    /// </summary>
    public void Arm(Func<object, bool> match, Func<Exception> fault)
    {
        Func<object, CancellationToken, Task<bool>> m = (e, _) => Task.FromResult(match(e));
        lock (_lock) { _match = m; _fault = fault; _fired = 0; }
    }

    /// <summary>Fails the next commit that stores a <typeparamref name="T"/> document.</summary>
    public void ArmDocuments<T>() => ArmDocuments<T>(times: 1);

    /// <summary>Fails the next <paramref name="times"/> commits that store a <typeparamref name="T"/> document, each once.</summary>
    public void ArmDocuments<T>(int times) { lock (_lock) { _document = u => u.AllChangedFor<T>().Any() || u.UpdatesFor<T>().Any(); _documentShots = times; _fired = 0; _fault = null; } }

    // How many more commits the armed document check fails before it disarms itself.
    private int _documentShots = 1;

    /// <summary>Fails the next commit that deletes a <typeparamref name="T"/> document (by id or by a where clause).</summary>
    public void ArmDeletions<T>() { lock (_lock) { _document = u => u.DeletionsFor<T>().Any(); _documentShots = 1; _fired = 0; _fault = null; } }

    /// <summary>
    /// Fails the next commit for which <paramref name="match"/> says so, once: a commit's pending changes are judged by a
    /// predicate of the test's own (one that counts, to fail the second such commit, say).
    /// </summary>
    public void ArmCommit(Func<IUnitOfWork, bool> match) { lock (_lock) { _document = match; _documentShots = 1; _fired = 0; _fault = null; } }

    /// <summary>
    /// As <see cref="ArmCommit(Func{IUnitOfWork, bool})"/>, but the commit fails with <paramref name="fault"/> (a database error, say)
    /// instead of a lost race, still before anything is written.
    /// </summary>
    public void ArmCommit(Func<IUnitOfWork, bool> match, Func<Exception> fault)
    {
        lock (_lock) { _document = match; _documentShots = 1; _fired = 0; _fault = fault; }
    }

    public void Disarm()
    {
        CommitHold? held;
        lock (_lock) { _match = null; _document = null; _documentShots = 1; _fault = null; _fired = 0; _insert = null; _update = null; held = _hold; _hold = null; }
        held?.Release();
    }

    private CommitHold? _hold;

    /// <summary>
    /// Holds the next commit whose pending changes <paramref name="match"/> says so, before it has written anything (so it holds
    /// no lock and no row), until <see cref="CommitHold.Release"/>: the handler that made it has read what it read, and the
    /// world moves on before it commits. The wait is bounded, so a hold nobody releases fails the test instead of hanging it.
    /// </summary>
    public CommitHold HoldNextCommit(Func<IUnitOfWork, bool> match)
    {
        var hold = new CommitHold(match);
        lock (_lock) _hold = hold;
        return hold;
    }

    private Func<object, bool>? _insert;

    /// <summary>
    /// Fails every commit that inserts a document matching <paramref name="match"/>, until disarmed, with an error that is
    /// not a lost race (the store being unusable, say): nothing is written.
    /// </summary>
    public void ArmInsert(Func<object, bool> match) { lock (_lock) _insert = match; }

    private Func<object, bool>? _update;

    /// <summary>As <see cref="ArmInsert"/>, for commits that update a matching document.</summary>
    public void ArmUpdate(Func<object, bool> match) { lock (_lock) _update = match; }

    /// <summary>
    /// Each armed check is copied under the lock, run with no lock held, and (for the one-shot ones) claimed under the lock
    /// again: only the commit that still finds its check armed fails, so two commits never both take one shot.
    /// </summary>
    public async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        Func<object, bool>? insert, update;
        Func<IUnitOfWork, bool>? document;
        Func<object, CancellationToken, Task<bool>>? match;
        Func<Exception>? fault;
        CommitHold? hold;
        lock (_lock) (insert, update, document, match, fault, hold) = (_insert, _update, _document, _match, _fault, _hold);

        if (hold is not null && hold.Matches(session.PendingChanges))
        {
            lock (_lock)
            {
                if (_hold != hold) hold = null;
                else _hold = null;
            }
            if (hold is not null) await hold.HoldAsync(token);
        }

        if (insert is not null && session.PendingChanges.Inserts().Any(insert))
            throw new InvalidOperationException("Test: the store refused this insert.");
        if (update is not null && session.PendingChanges.Updates().Any(update))
            throw new InvalidOperationException("Test: the store refused this update.");

        if (document is not null)
        {
            if (!document(session.PendingChanges)) return;
            lock (_lock)
            {
                if (_document != document) return;
                if (--_documentShots <= 0) _document = null;
                _fired++;
            }
        }
        else
        {
            if (match is null || !await AnyAsync(session.PendingChanges.Streams().SelectMany(s => s.Events).Select(e => e.Data).ToList(), match, token))
                return;
            lock (_lock)
            {
                if (_match != match) return;
                _match = null;
                _fired++;
            }
        }
        throw fault?.Invoke() ?? new ConcurrencyException("Test: this commit lost a race.", null);
    }

    private static async Task<bool> AnyAsync(IReadOnlyList<object> events, Func<object, CancellationToken, Task<bool>> match, CancellationToken token)
    {
        foreach (var e in events)
            if (await match(e, token)) return true;
        return false;
    }

    public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token) => Task.CompletedTask;
    public void DocumentLoaded(object id, object document) { }
    public void DocumentAddedForStorage(object id, object document) { }
}

/// <summary>A commit held by <see cref="CommitFailure.HoldNextCommit"/>.</summary>
public sealed class CommitHold(Func<IUnitOfWork, bool> match)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool Matches(IUnitOfWork pending) => match(pending);

    internal async Task HoldAsync(CancellationToken token)
    {
        _reached.TrySetResult();
        await _released.Task.WaitAsync(Wait, token);
    }

    /// <summary>Completes when the commit has arrived and is being held; fails if it does not within thirty seconds.</summary>
    public Task Reached => _reached.Task.WaitAsync(Wait);

    /// <summary>Lets the commit go on.</summary>
    public void Release() => _released.TrySetResult();
}
