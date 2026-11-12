using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Rooms;

/// <summary>
/// A person said "always allow" on an approval card (Task 19): from now on, their calls with the card's tool, target and
/// standing key run without asking. One stream per rule (<see cref="StandingApprovals.IdFor"/>). Tool, target, key and
/// label come from the card, never from the request. <see cref="FromThread"/>, <see cref="FromTurn"/> and
/// <see cref="FromCallId"/> name the card it was made from. <see cref="Handle"/> is a random name for the rule as made this
/// time, which is all an admin is shown of its identity: the rule's id is derived from its owner, tool, target and key, so
/// shown to someone who may not see the key it would let them confirm a guess at it. Null on an event written before it
/// existed.
/// </summary>
public sealed record StandingApprovalCreated(Guid RuleId, Guid CircleId, Guid Owner, string Tool, string Target, string Key, string Label,
    Guid FromThread, Guid FromTurn, string FromCallId, DateTimeOffset At, Guid? Handle = null);

/// <summary>A standing rule was taken back, by its owner or an admin. The next matching call asks again.</summary>
public sealed record StandingApprovalRevoked(Guid RuleId, Guid By, DateTimeOffset At);

/// <summary>
/// A standing rule as it stands: an inline snapshot of its stream, found by id (<see cref="StandingApprovals.IdFor"/>) and
/// listed by <see cref="Owner"/>. A rule made again after it was revoked is active again, from the new date.
/// <para>
/// What a rule matches is its whole identity: owner, tool, target and key. A later dimension (the box a sandbox call runs in,
/// say) is one more part of that identity, added to <see cref="StandingApprovals.IdFor"/> only when it is set, so every rule
/// made before it keeps its id and needs no migration.
/// </para>
/// <para>
/// A host rule (web_fetch's <c>composed-urls:host:</c> key) covers that host only, on any port or scheme: what a person means
/// by "always allow this site" (Jeff, 2026-11-12). Its key is the host alone, and a redirect off that host is not followed.
/// </para>
/// </summary>
public sealed class StandingApprovalRule
{
    public Guid Id { get; set; }
    /// <summary>
    /// The rule's random name for those who may not see its key (<see cref="StandingApprovalCreated.Handle"/>): new each time
    /// the rule is made, so a handle seen before a revoke names nothing after it is made again. A rule made before handles
    /// existed (none was ever stored) falls back to its id.
    /// </summary>
    public Guid Handle { get; set; }
    public Guid CircleId { get; set; }
    public Guid Owner { get; set; }
    public string Tool { get; set; } = "";
    public string Target { get; set; } = "";
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? RevokedBy { get; set; }

    public bool Active => RevokedAt is null;

    public static StandingApprovalRule Create(StandingApprovalCreated e) => new()
    {
        Id = e.RuleId,
        Handle = e.Handle ?? e.RuleId,
        CircleId = e.CircleId,
        Owner = e.Owner,
        Tool = e.Tool,
        Target = e.Target,
        Key = e.Key,
        Label = e.Label,
        CreatedAt = e.At,
    };

    /// <summary>Made again after a revoke: active again, with the new date, label and handle.</summary>
    public void Apply(StandingApprovalCreated e)
    {
        Handle = e.Handle ?? Handle;
        Label = e.Label;
        CreatedAt = e.At;
        RevokedAt = null;
        RevokedBy = null;
    }

    public void Apply(StandingApprovalRevoked e)
    {
        RevokedAt = e.At;
        RevokedBy = e.By;
    }

    /// <summary>Whether this rule, active, covers a call by <paramref name="owner"/> with this tool, target and key.</summary>
    public bool Covers(Guid owner, string tool, string target, string key) =>
        Active && Owner == owner && Tool == tool && Target == target && Key == key;
}

public static class StandingApprovals
{
    /// <summary>
    /// The id of the one rule an owner can have for a tool, target and key: derived from them, so two presses of "always"
    /// for the same thing name the same stream, and the rule is found with one load, never a query. It is SHA-256 of
    /// <c>meshstead:standing:</c> and then each part as <c>{length}:{part}</c>, so no two sets of parts spell the same string,
    /// whatever they hold (a target and a key both contain ':'). A later part (a box, say) is appended the same way only when
    /// it is set, so the ids of rules made before it do not change.
    /// </summary>
    public static Guid IdFor(Guid owner, string tool, string target, string key)
    {
        static string Part(string p) => $"{p.Length}:{p}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("meshstead:standing:" + Part(owner.ToString("N")) + Part(tool) + Part(target) + Part(key)));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
