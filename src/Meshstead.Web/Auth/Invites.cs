using Marten;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

/// <summary>
/// An invite that can still be used, and the person it was issued for. A record, not a bare <see cref="Person"/>: the routes that
/// take it are anonymous, and no anonymous route takes a <see cref="Person"/> (that is the caller middleware's, and an anonymous
/// route has no caller to load).
/// </summary>
public sealed record UsableInvite(Invite Invite, Person Person);

internal static class Invites
{
    /// <summary>The title of the 403 for an invite code that cannot be used. It does not say why: missing, used, expired or orphaned.</summary>
    public const string InvalidTitle = "This invite link isn't valid any more.";

    /// <summary>The invite and its person, or null when the code is missing, used, expired or orphaned.</summary>
    private static async Task<UsableInvite?> LoadUsableAsync(IQuerySession session, string? code, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var invite = await session.LoadAsync<Invite>(Invite.HashCode(code), ct);
        if (invite is null || !invite.IsUsableAt(now)) return null;
        var person = await session.LoadAsync<Person>(invite.PersonId, ct);
        return person is null || person.DisabledAt is not null || person.ErasedAt is not null ? null : new UsableInvite(invite, person);
    }

    /// <summary>
    /// The gate a registration route's <c>LoadAsync</c> returns: a continue with the usable invite, or the 403
    /// <see cref="InvalidInvite"/> with none, so Wolverine stops the request before any ceremony (skill wolverine-http-return-types,
    /// decision table row 1).
    /// </summary>
    public static async Task<(ProblemDetails, UsableInvite?)> GateAsync(IQuerySession session, string? code, DateTimeOffset now, CancellationToken ct) =>
        await LoadUsableAsync(session, code, now, ct) is { } usable ? (WolverineContinue.NoProblems, usable) : (InvalidInvite(), null);

    /// <summary>
    /// Marks the invite used, in its own committed write: one conditional UPDATE that changes the row only while it exists, is unused
    /// and has not expired at <paramref name="now"/>, and answers whether it changed one. False when another claim got there first, the
    /// admin withdrew the invite since the gate read it, or it expired since. Committed before any Identity write, so a lost claim
    /// writes nothing.
    /// </summary>
    // Idiom deviation: SQL on the invite table, not Marten's versioned Store. In Marten 9.59 a versioned Store (and
    // UpdateExpectedVersion) is an upsert, so a claim on an invite the admin withdrew put it back; Marten's patch API does not say
    // whether it matched a row. The new version keeps every other version-checked writer (the unclaim) honest; the table name is
    // Marten's default for the document (Marten makes it), as the other raw-SQL readers name theirs.
    public static async Task<bool> ClaimAsync(IDocumentStore store, Invite invite, DateTimeOffset now, CancellationToken ct)
    {
        await using var claim = store.LightweightSession();
        var command = new NpgsqlCommand($$"""
            update {{store.Options.DatabaseSchemaName}}.mt_doc_invite
            set data = jsonb_set(data, '{UsedAt}', @used::jsonb), mt_version = @version, mt_last_modified = now()
            where id = @id and data->>'UsedAt' is null and (data->>'ExpiresAt')::timestamptz > @now
            """);
        command.Parameters.AddWithValue("used", store.Options.Serializer().ToJson(now));
        command.Parameters.AddWithValue("version", Guid.NewGuid());
        command.Parameters.AddWithValue("id", invite.Id);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        if (await claim.ExecuteAsync(command, ct) != 1) return false;
        invite.UsedAt = now;
        return true;
    }

    /// <summary>
    /// Gives a claimed invite back after the write it was claimed for failed, so the link can be used again. Not cancelled with the
    /// request: a caller who gave up must not leave the link used up.
    /// </summary>
    public static async Task UnclaimAsync(IDocumentStore store, string inviteId)
    {
        await using var undo = store.LightweightSession();
        if (await undo.LoadAsync<Invite>(inviteId) is not { } invite) return;
        invite.UsedAt = null;
        undo.Store(invite);
        await undo.SaveChangesAsync();
    }

    /// <summary>The 403 for an invite that cannot be used: a new instance each time, with its status set (see <see cref="Refusals"/>).</summary>
    public static ProblemDetails InvalidInvite() => new() { Status = StatusCodes.Status403Forbidden, Title = InvalidTitle };
}
