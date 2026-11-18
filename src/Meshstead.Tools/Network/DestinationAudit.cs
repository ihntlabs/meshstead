namespace Meshstead.Tools;

/// <summary>What was done to an internal destination. Members are only ever appended: the kind is stored as a number.</summary>
public enum DestinationAuditKind { Allowed, Removed }

/// <summary>
/// One admin act on the org's internal destinations, for admins to read: a <see cref="InternalDestination"/> allowed or removed, who
/// did it and when, and which host and port. Its own record, not an <see cref="Meshstead.Orgs.OrgAudit"/> row, by that record's rule:
/// a kind that needs other ids gets its own. A host and port are configuration, not a secret. Kept after the entry and the person go.
/// </summary>
public sealed class DestinationAudit
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public DestinationAuditKind Kind { get; set; }
    public Guid Actor { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public DateTimeOffset At { get; set; }

    /// <summary>One audit record, built and not stored, with a fresh id (as <see cref="Meshstead.Orgs.OrgAudit.Of"/> builds one).</summary>
    public static DestinationAudit Of(Guid orgId, DestinationAuditKind kind, Guid actor, string host, int port, DateTimeOffset at) =>
        new() { Id = Guid.NewGuid(), OrgId = orgId, Kind = kind, Actor = actor, Host = host, Port = port, At = at };
}
