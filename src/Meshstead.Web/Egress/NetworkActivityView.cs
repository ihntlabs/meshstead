using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Web.Egress;

/// <summary>
/// What one command's connections to one host and port did, as the page shows it. <paramref name="Host"/> is the name, or
/// <see cref="EgressRow.HiddenHost"/> for a name that carried a key (the stored row never has it). <paramref name="Refused"/> is the
/// refusal's own sentence (<see cref="EgressWire.Says"/>, as the model's Network line writes it), null for an allowed connection;
/// <paramref name="Cut"/> the note of a connection cut while it was relayed, null for none.
/// </summary>
public sealed record NetworkActivityRow(string Host, int Port, int Count, long Up, long Down, string? Refused, string? Cut);

/// <summary>
/// What one command's credentialed Git use did, as the page shows it: the provider <paramref name="Kind"/>, the
/// <paramref name="Account"/> login, the <paramref name="Operation"/> ("fetch", "push", "API read", "API write" or "GraphQL") and the
/// <paramref name="Repository"/> the attempt named (empty when it named none), with the request count. An entry is the broker's attempt, never a Git
/// outcome.
/// </summary>
public sealed record NetworkActivityGitUse(string Kind, string Account, string Repository, string Operation, int Requests);

/// <summary>
/// One command window. Ids only: <paramref name="RoomId"/> and <paramref name="ThreadId"/> let the page say which room (from the rooms
/// the page already holds) and open the chat; the answer carries no title and no name. <paramref name="Private"/> is true when the
/// command ran in the person's own workspace. <paramref name="Refused"/> counts the refused connections; <paramref name="More"/> the
/// rows left out after those shown, and <paramref name="MoreUp"/> and <paramref name="MoreDown"/> the bytes of those (the totals less
/// the rows shown). <paramref name="GitUses"/> are the command's credentialed Git attempts, under the same visibility as the block
/// itself; <paramref name="MoreGitUses"/> counts the unique entries left out after those.
/// </summary>
public sealed record NetworkActivityBlock(Guid Id, DateTimeOffset ClosedAt, string Agent, bool Private, Guid RoomId, Guid ThreadId, int Refused,
    IReadOnlyList<NetworkActivityRow> Rows, int More, long MoreUp, long MoreDown,
    IReadOnlyList<NetworkActivityGitUse> GitUses, int MoreGitUses);

/// <summary>The blocks the person may read, newest first; <paramref name="Capped"/> says more of them exist beyond these (the page then reads "Showing the newest 200").</summary>
public sealed record NetworkActivity(IReadOnlyList<NetworkActivityBlock> Blocks, bool Capped);

public static class NetworkActivityView
{
    public static NetworkActivity Of(NetworkUsePage page) => new([.. page.Rows.Select(Of)], page.Capped);

    private static NetworkActivityBlock Of(NetworkUse use)
    {
        var rows = use.Rows.Select(Of).ToList();
        return new NetworkActivityBlock(use.Id, use.ClosedAt, use.Agent, Private: Scope.TryParse(use.Scope, out var s) && s.Kind == ScopeKind.Person,
            use.RoomId, use.ThreadId, use.Refused, rows, use.More,
            MoreUp: Math.Max(0, use.Up - use.Rows.Sum(r => r.Up)), MoreDown: Math.Max(0, use.Down - use.Rows.Sum(r => r.Down)),
            GitUses: [.. use.GitUses.Select(g => new NetworkActivityGitUse(g.Kind, g.Account, g.Repository, Operation(g.Operation), g.Requests))],
            MoreGitUses: use.MoreGitUses);
    }

    /// <summary>The operation as the page writes it.</summary>
    private static string Operation(GitOperation operation) => operation switch
    {
        GitOperation.ApiRead => "API read",
        GitOperation.ApiWrite => "API write",
        GitOperation.GraphQl => "GraphQL",
        _ => operation.ToString().ToLowerInvariant(),
    };

    private static NetworkActivityRow Of(NetworkUseRow row) =>
        new(Host: HostHidden(row) ? EgressRow.HiddenHost : row.Host!, row.Port, row.Count, row.Up, row.Down, Refusal(row), Cut(row));

    /// <summary>
    /// The rule of <see cref="EgressRow.HostHidden"/>, on the stored names: the verdict's, not only a missing host, so a row stored with a
    /// host on a name that carried a key still never shows it. A refusal this build does not know (a row written by a later build) hides it
    /// too: it could be that one, and failing closed costs a host name on a row that is refused anyway.
    /// </summary>
    private static bool HostHidden(NetworkUseRow row) =>
        row.Host is null || row.Refusal == nameof(EgressRefusal.CarriesKey) || (row.Refusal is not null && !KnownRefusal(row.Refusal, out _));

    private static bool KnownRefusal(string name, out EgressRefusal why) => Enum.TryParse(name, out why) && Enum.IsDefined(why);

    /// <summary>
    /// The sentence for a stored refusal; "refused" for a name this build does not know or a figure that does not fit it (a stored row
    /// never has either, and one bad row must not fail a person's whole page).
    /// </summary>
    private static string? Refusal(NetworkUseRow row)
    {
        if (row.Refusal is null) return null;
        if (!KnownRefusal(row.Refusal, out var why)) return "refused";
        try { return EgressWire.Says(why, row.Figure ?? 0); }
        catch (ArgumentOutOfRangeException) { return "refused"; }
    }

    private static string? Cut(NetworkUseRow row) =>
        Enum.TryParse<EgressEnd>(row.Cut, out var end) && Enum.IsDefined(end) ? end.Note() : null;
}
