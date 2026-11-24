using Meshstead.Tools.Git;

namespace Meshstead.Tools;

/// <summary>
/// What one command's connections did, kept for 30 days (<see cref="NetworkUseStore.Retention"/>): one document per command window that
/// had at least one connection, allowed or refused, written once and never changed. It is the same <see cref="EgressRecord"/> the
/// model's Network line is made from, with the label the command's result got: <see cref="Scope"/> and <see cref="Tags"/> are that
/// result's <see cref="Visibility"/>, so whoever may read the result may read what it connected to, and no one else, except that a person
/// keeps the rows of their own person-scope commands after leaving the room the command ran in (egress design 3.2).
/// <para>
/// Never kept: a URL, path, query, header or body (the gate cannot see them under CONNECT), a chat's title, the workspace's key, any
/// of the command's text or output, and a host name that carries a key (<see cref="NetworkUseRow.Host"/> is null for one). A Git-use
/// entry keeps the provider kind, connection id, account login and owner/repository the request named - never the credential or any
/// part of it, and never in a console log, span or message. Read and written only by <see cref="NetworkUseStore"/>; deleted with its
/// chat (<c>ThreadId</c>) or room (<c>RoomId</c>) and by the prune.
/// </para>
/// </summary>
public sealed class NetworkUse
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    /// <summary>The agent that ran the command.</summary>
    public string Agent { get; set; } = "";
    /// <summary>When the command's window closed: its time, its place in the list and what the 30 days count from.</summary>
    public DateTimeOffset ClosedAt { get; set; }
    /// <summary>The result's scope, as text (<see cref="Scope.ToString"/>): whose workspace the command ran in.</summary>
    public string Scope { get; set; } = "";
    /// <summary>The result's tags, in order: they narrow who may read the row, as they narrow the result.</summary>
    public List<string> Tags { get; set; } = [];
    public int Allowed { get; set; }
    public int Refused { get; set; }
    public long Up { get; set; }
    public long Down { get; set; }
    /// <summary>At most <see cref="EgressRecord.MaxRows"/>: one per host, port and verdict.</summary>
    public List<NetworkUseRow> Rows { get; set; } = [];
    /// <summary>How many rows the window left out after those (<see cref="EgressRecord.More"/>).</summary>
    public int More { get; set; }
    /// <summary>
    /// The command's credentialed Git attempts: one per unique provider kind, connection, repository and operation, at most
    /// <see cref="EgressRecord.MaxRows"/> of them; an entry is the broker's attempt, never a Git outcome. Kept under this row's
    /// own scope and tags, exactly like the host rows. A document written before the field existed reads with the default empty
    /// list.
    /// </summary>
    public List<GitUse> GitUses { get; set; } = [];
    /// <summary>How many unique Git-use entries the window left out after those (<see cref="EgressRecord.MoreGitUses"/>).</summary>
    public int MoreGitUses { get; set; }
}

/// <summary>
/// The connections of one command to one host and port with one verdict. <see cref="Refusal"/> and <see cref="Cut"/> are the names of
/// an <see cref="EgressRefusal"/> and an <see cref="EgressEnd"/> (names never change; the numbers of an enum are not what is stored here),
/// null for an allowed connection and for one that was not cut. <see cref="Figure"/> is a port, a limit or seconds, never text.
/// </summary>
public sealed class NetworkUseRow
{
    /// <summary>Lower case. Null exactly when the name carried a key: that name is never kept.</summary>
    public string? Host { get; set; }
    public int Port { get; set; }
    public string? Refusal { get; set; }
    public int? Figure { get; set; }
    public int Count { get; set; }
    public long Up { get; set; }
    public long Down { get; set; }
    public string? Cut { get; set; }
}
