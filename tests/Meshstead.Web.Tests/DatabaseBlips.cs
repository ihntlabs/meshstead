using Meshstead.Orgs;
using Meshstead.Rooms;
using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: makes one of a turn's database reads fail, as a dropped connection or a timeout would, at two points a step
/// reaches before its model call: looking up the provider (<c>IAgentChatClientFactory.CreateAsync</c> for provider "fake",
/// which reads the stored key in production) and reading the prompt's history (<see cref="IConversationReader.ReadContextAsync"/>).
/// Each point counts every time it is reached, so a test can tell a step that ran again from one that did not. Disarmed
/// unless a test arms it; the fixture resets it in <c>ResetAsync</c>.
/// </summary>
public sealed class DatabaseBlips
{
    private readonly Lock _lock = new();
    private int _lookups;
    private int _reads;
    private (int Nth, Exception Fault)? _lookup;
    private (int Nth, Exception Fault)? _read;

    /// <summary>How many times a "fake" provider was looked up since the last reset.</summary>
    public int Lookups { get { lock (_lock) return _lookups; } }

    /// <summary>How many times a turn's prompt history was read since the last reset.</summary>
    public int Reads { get { lock (_lock) return _reads; } }

    /// <summary>The <paramref name="nth"/> provider lookup (1-based, counted from the last reset) throws <paramref name="fault"/>.</summary>
    public void FailLookup(int nth, Exception fault) { lock (_lock) _lookup = (nth, fault); }

    /// <summary>The <paramref name="nth"/> read of a prompt's history (1-based, counted from the last reset) throws <paramref name="fault"/>.</summary>
    public void FailRead(int nth, Exception fault) { lock (_lock) _read = (nth, fault); }

    public void Reset() { lock (_lock) { _lookups = 0; _reads = 0; _lookup = null; _read = null; } }

    internal void Lookup()
    {
        Exception? fault;
        lock (_lock) fault = ++_lookups == _lookup?.Nth ? _lookup.Value.Fault : null;
        if (fault is not null) throw fault;
    }

    internal void Read()
    {
        Exception? fault;
        lock (_lock) fault = ++_reads == _read?.Nth ? _read.Value.Fault : null;
        if (fault is not null) throw fault;
    }

    /// <summary>What Npgsql throws when a command times out or its connection drops: transient.</summary>
    public static NpgsqlException Transient() =>
        new("Test: exception while reading from stream", new TimeoutException("Test: timeout during reading attempt"));

    /// <summary>What Npgsql throws for a unique constraint the write broke: not transient.</summary>
    public static PostgresException UniqueViolation() =>
        new("Test: duplicate key value violates unique constraint", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);
}

/// <summary>
/// The host's conversation reader, with <see cref="DatabaseBlips"/> in front of the prompt read. Registered by type, not by a
/// lambda, so Wolverine's generated code can build it (it refuses to locate a lambda-registered scoped service).
/// </summary>
public sealed class BlippingConversationReader(MartenConversationReader inner, DatabaseBlips blips) : IConversationReader
{
    public Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, int last, CancellationToken ct,
        long? beforeVersion = null) =>
        inner.ReadAsync(thread, audience, org, last, ct, beforeVersion);

    public Task<ConversationContext> ReadContextAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct,
        TurnId? liveTurn = null)
    {
        blips.Read();
        return inner.ReadContextAsync(thread, audience, org, ct, liveTurn);
    }

    public Task<IReadOnlyList<MessageRecord>> ReadByIdsAsync(IReadOnlyCollection<Guid> messageIds, IReadOnlySet<PersonId> audience, OrgSnapshot org,
        CancellationToken ct) => inner.ReadByIdsAsync(messageIds, audience, org, ct);

    public Task<IReadOnlySet<Guid>> ExistingMessageIdsAsync(IReadOnlyCollection<Guid> messageIds, OrgId org, CancellationToken ct) =>
        inner.ExistingMessageIdsAsync(messageIds, org, ct);

    public Task<IReadOnlyList<MessageRecord>> ReadSinceAsync(ThreadId thread, IReadOnlySet<PersonId> audience, OrgSnapshot org,
        long afterVersion, int max, CancellationToken ct, long? upToVersion = null) => inner.ReadSinceAsync(thread, audience, org, afterVersion, max, ct, upToVersion);

    public Task<IReadOnlyList<ConversationSearchHit>> SearchAsync(ConversationSearchOptions options, IReadOnlySet<PersonId> audience,
        OrgSnapshot org, CancellationToken ct) => inner.SearchAsync(options, audience, org, ct);

    public Task<IReadOnlyList<MessageRecord>> ReadRegeneratedAttemptsAsync(ThreadId thread, IReadOnlyCollection<Guid> triggerMessageIds,
        IReadOnlySet<PersonId> audience, OrgSnapshot org, CancellationToken ct) =>
        inner.ReadRegeneratedAttemptsAsync(thread, triggerMessageIds, audience, org, ct);

    public Task<IReadOnlyList<TailMessageShape>> ReadTailShapeAsync(ThreadId thread, long afterVersion, CancellationToken ct) =>
        inner.ReadTailShapeAsync(thread, afterVersion, ct);

    public Task<IReadOnlyList<AttemptRetirementTarget>> ReadAttemptGroupForRetirementAsync(ThreadId thread, Guid triggerMessageId,
        string? onlyAgentAuthorId, CancellationToken ct) =>
        inner.ReadAttemptGroupForRetirementAsync(thread, triggerMessageId, onlyAgentAuthorId, ct);

    public Task<BranchHistorySlice> ReadBranchSliceAsync(ThreadId thread, RoomId room, long upToVersionInclusive,
        IReadOnlySet<PersonId> audience, OrgSnapshot org, int maxMessages, CancellationToken ct) =>
        inner.ReadBranchSliceAsync(thread, room, upToVersionInclusive, audience, org, maxMessages, ct);
}
