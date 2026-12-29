using System.Collections.Concurrent;
using System.Security.Cryptography;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.WebUtilities;

namespace Meshstead.Web.Preview;

public sealed record PreviewTicket(
    string Token,
    string Slug,
    PersonId Person,
    OrgId Org,
    RoomId Room,
    Guid ThreadId,
    string WorkspaceKey,
    Scope WorkspaceScope,
    int Port,
    DateTimeOffset ExpiresAt);

public sealed record PreviewSession(
    string Id,
    string Slug,
    PersonId Person,
    OrgId Org,
    RoomId Room,
    Guid ThreadId,
    string WorkspaceKey,
    Scope WorkspaceScope,
    int Port,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Holds short-lived single-use preview launch tickets, active preview proxy sessions (bound to the issuing host slug in
/// wildcard mode), and a brief live-membership authorization cache so removed callers lose preview access promptly.
/// </summary>
public sealed class PreviewSessionStore(TimeProvider clock)
{
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SlidingLifetime = TimeSpan.FromHours(4);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan AccessCacheTtl = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, PreviewTicket> _tickets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PreviewSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(Guid Org, Guid Person, string Workspace), (bool Allowed, DateTimeOffset Until)> _accessCache = new();
    private long _opCount;

    public PreviewTicket IssueTicket(PersonId person, OrgId org, RoomId room, Guid threadId, Workspace workspace, int port)
    {
        MaybeSweep();
        var now = clock.GetUtcNow();
        var token = RandomToken(32);
        var slug = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var ticket = new PreviewTicket(token, slug, person, org, room, threadId, workspace.Key, workspace.Scope, port, now + TicketLifetime);
        _tickets[token] = ticket;
        return ticket;
    }

    public PreviewSession? RedeemTicket(string? token, string? hostSlug)
    {
        if (string.IsNullOrWhiteSpace(token) || !_tickets.TryRemove(token, out var ticket)) return null;
        var now = clock.GetUtcNow();
        if (ticket.ExpiresAt <= now) return null;
        if (hostSlug is not null && !string.Equals(ticket.Slug, hostSlug, StringComparison.Ordinal)) return null;

        var sessionId = RandomToken(32);
        var session = new PreviewSession(
            sessionId,
            ticket.Slug,
            ticket.Person,
            ticket.Org,
            ticket.Room,
            ticket.ThreadId,
            ticket.WorkspaceKey,
            ticket.WorkspaceScope,
            ticket.Port,
            now,
            now + SlidingLifetime);
        _sessions[sessionId] = session;
        return session;
    }

    public PreviewSession? PeekSession(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var session)) return null;
        var now = clock.GetUtcNow();
        if (session.ExpiresAt <= now || session.CreatedAt + MaxLifetime <= now)
        {
            _sessions.TryRemove(sessionId, out _);
            return null;
        }
        return session;
    }

    public void RevokeSession(string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
            _sessions.TryRemove(sessionId, out _);
    }

    public PreviewSession? TryGetSession(string? sessionId, string? hostSlug)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var session)) return null;
        var now = clock.GetUtcNow();
        var hardEnd = session.CreatedAt + MaxLifetime;
        if (session.ExpiresAt <= now || hardEnd <= now)
        {
            _sessions.TryRemove(sessionId, out _);
            return null;
        }
        if (hostSlug is not null && !string.Equals(session.Slug, hostSlug, StringComparison.Ordinal)) return null;

        var renewedUntil = now + SlidingLifetime;
        if (renewedUntil > hardEnd) renewedUntil = hardEnd;
        var updated = session with { ExpiresAt = renewedUntil };
        _sessions.TryUpdate(sessionId, updated, session);
        return updated;
    }

    public async ValueTask<bool> CheckAccessAsync(PreviewSession session, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cacheKey = (session.Org.Value, session.Person.Value, session.WorkspaceKey);
        if (_accessCache.TryGetValue(cacheKey, out var cached) && cached.Until > now)
            return cached.Allowed;

        var org = await snapshots.GetAsync(session.Org, ct);
        var allowed = Workspaces.ViewerMayRead(new Workspace(session.WorkspaceKey, session.WorkspaceScope), session.Person, org);
        _accessCache[cacheKey] = (allowed, now + AccessCacheTtl);
        if (!allowed) _sessions.TryRemove(session.Id, out _);
        return allowed;
    }

    public void RevokeForPerson(Guid personId)
    {
        foreach (var (id, s) in _sessions)
            if (s.Person.Value == personId) _sessions.TryRemove(id, out _);
        foreach (var (token, t) in _tickets)
            if (t.Person.Value == personId) _tickets.TryRemove(token, out _);
        foreach (var key in _accessCache.Keys)
            if (key.Person == personId) _accessCache.TryRemove(key, out _);
    }

    public void RevokeForWorkspace(string workspaceKey)
    {
        foreach (var (id, s) in _sessions)
            if (string.Equals(s.WorkspaceKey, workspaceKey, StringComparison.Ordinal)) _sessions.TryRemove(id, out _);
        foreach (var (token, t) in _tickets)
            if (string.Equals(t.WorkspaceKey, workspaceKey, StringComparison.Ordinal)) _tickets.TryRemove(token, out _);
        foreach (var key in _accessCache.Keys)
            if (string.Equals(key.Workspace, workspaceKey, StringComparison.Ordinal)) _accessCache.TryRemove(key, out _);
    }

    public void RevokeForRoom(Guid roomId, IEnumerable<Guid> people)
    {
        var removed = people.ToHashSet();
        if (removed.Count == 0) return;
        foreach (var (id, s) in _sessions)
            if (s.Room.Value == roomId && removed.Contains(s.Person.Value)) _sessions.TryRemove(id, out _);
        foreach (var (token, t) in _tickets)
            if (t.Room.Value == roomId && removed.Contains(t.Person.Value)) _tickets.TryRemove(token, out _);
        foreach (var person in removed)
            foreach (var key in _accessCache.Keys)
                if (key.Person == person) _accessCache.TryRemove(key, out _);
    }

    public void Clear()
    {
        _tickets.Clear();
        _sessions.Clear();
        _accessCache.Clear();
    }

    private void MaybeSweep()
    {
        if (Interlocked.Increment(ref _opCount) % 64 != 0) return;
        var now = clock.GetUtcNow();
        foreach (var (token, t) in _tickets)
            if (t.ExpiresAt <= now) _tickets.TryRemove(token, out _);
        foreach (var (id, s) in _sessions)
            if (s.ExpiresAt <= now || s.CreatedAt + MaxLifetime <= now) _sessions.TryRemove(id, out _);
        foreach (var (key, entry) in _accessCache)
            if (entry.Until <= now) _accessCache.TryRemove(key, out _);
    }

    private static string RandomToken(int byteCount) =>
        WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(byteCount));
}
