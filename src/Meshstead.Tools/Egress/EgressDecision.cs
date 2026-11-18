using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// One connection as the gate decides it: the workspace key of the socket it arrived on, what it asked for, whether its name carries
/// something shaped like a key or a held secret (<see cref="KeyShapes.Carries"/>), whether the workspace is over its attempt rate, and how
/// many of the workspace's connections are already dialling or open. Its printed form leaves <see cref="Host"/> out, as
/// <see cref="EgressPreamble"/>'s does: the host may carry a secret.
/// </summary>
public sealed record EgressAsk(string Key, EgressKind Kind, string Host, int Port, bool CarriesKey, bool OverRate, int OpenNow)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Key = ").Append(Key).Append(", Kind = ").Append(Kind).Append(", Port = ").Append(Port)
            .Append(", CarriesKey = ").Append(CarriesKey).Append(", OverRate = ").Append(OverRate).Append(", OpenNow = ").Append(OpenNow);
        return true;
    }
}

/// <summary>The gate's one decision, made before any name is looked up or anything is read (the egress design, section 4).</summary>
public static class EgressDecision
{
    /// <summary>The only port open in milestone 1.</summary>
    public const int HttpsPort = 443;

    /// <summary>
    /// Null when <paramref name="ask"/> passes every rule, and the connector then checks the addresses; otherwise the refusal. Pure: it
    /// reads nothing. <paramref name="window"/> is the connection's policy (<see cref="EgressConnection.Policy"/>), null when no command of
    /// the workspace is running. The rules, in order:
    /// <list type="number">
    /// <item>no window: <see cref="EgressRefusal.NoCommand"/>;</item>
    /// <item>a name carrying a key: <see cref="EgressRefusal.CarriesKey"/>, before every rule that would keep the host on a record, so a
    /// name carrying a key is never written down under any other verdict;</item>
    /// <item>over the attempt rate: <see cref="EgressRefusal.TooFast"/>;</item>
    /// <item>the org's switch off, or a key that is not a person's or a room's (a scratch run's): <see cref="EgressRefusal.Off"/>;</item>
    /// <item>not a private chat, or a room's workspace (shared in milestone 1, whatever its member count): <see cref="EgressRefusal.SharedRoom"/>;</item>
    /// <item>plain http: <see cref="EgressRefusal.HttpNotOpen"/>;</item>
    /// <item>a port other than 443: <see cref="EgressRefusal.Port"/>;</item>
    /// <item><paramref name="maxOpen"/> already dialling or open: <see cref="EgressRefusal.TooMany"/>.</item>
    /// </list>
    /// <paramref name="internalDestinations"/> is always empty in milestone 1. An exact listed host and port passes rules 6 and 7 and
    /// no other, and the connector's floor still holds for it.
    /// </summary>
    public static EgressAnswer? Decide(EgressAsk ask, EgressPolicy? window, int maxOpen, IReadOnlySet<(string Host, int Port)> internalDestinations)
    {
        ArgumentNullException.ThrowIfNull(ask);
        ArgumentNullException.ThrowIfNull(internalDestinations);
        if (window is null) return EgressAnswer.No(EgressRefusal.NoCommand);
        if (ask.CarriesKey) return EgressAnswer.No(EgressRefusal.CarriesKey);
        if (ask.OverRate) return EgressAnswer.No(EgressRefusal.TooFast);
        // Allow-listed by prefix: a person's workspace, and (refused as shared below until rooms have a switch) a room's.
        var person = ask.Key.StartsWith("p-", StringComparison.Ordinal);
        var room = ask.Key.StartsWith("r-", StringComparison.Ordinal);
        if (!window.OrgOn || !(person || room)) return EgressAnswer.No(EgressRefusal.Off);
        // The room's kind, read when the window opened, not the key: a person's workspace also serves a shared room with one person.
        if (!window.PrivateRoom || room) return EgressAnswer.No(EgressRefusal.SharedRoom);
        var listed = internalDestinations.Contains((ask.Host, ask.Port));
        if (ask.Kind != EgressKind.Connect && !listed) return EgressAnswer.No(EgressRefusal.HttpNotOpen);
        if (ask.Port != HttpsPort && !listed) return EgressAnswer.No(EgressRefusal.Port, ask.Port);
        if (ask.OpenNow >= maxOpen) return EgressAnswer.No(EgressRefusal.TooMany, maxOpen);
        return null;
    }
}
