using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.Git;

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
    /// <item>the org's switch off, or a key that is not a person's, a room's, or an MCP sandbox's (a scratch run's): <see cref="EgressRefusal.Off"/>. The
    /// switch governs a private chat's commands, a shared room's, and org MCP sandboxes (<c>m-</c>) alike: a room's workspace (<c>r-</c>), a person's workspace serving a
    /// shared room, and an MCP sandbox workspace (<c>m-</c>) pass this rule when the org network is on;</item>
    /// <item>plain http: <see cref="EgressRefusal.HttpNotOpen"/>;</item>
    /// <item>a port other than 443: <see cref="EgressRefusal.Port"/>;</item>
    /// <item><paramref name="maxOpen"/> already dialling or open: <see cref="EgressRefusal.TooMany"/>.</item>
    /// </list>
    /// <paramref name="internalDestinations"/> is always empty in milestone 1. An exact listed host and port passes rules 5 and 6 and
    /// no other, and the connector's floor still holds for it.
    /// </summary>
    public static EgressAnswer? Decide(EgressAsk ask, EgressPolicy? window, int maxOpen, IReadOnlySet<(string Host, int Port)> internalDestinations)
    {
        ArgumentNullException.ThrowIfNull(ask);
        ArgumentNullException.ThrowIfNull(internalDestinations);
        if (window is null) return EgressAnswer.No(EgressRefusal.NoCommand);
        if (ask.CarriesKey) return EgressAnswer.No(EgressRefusal.CarriesKey);
        if (ask.OverRate) return EgressAnswer.No(EgressRefusal.TooFast);
        // Allow-listed by prefix: a person's workspace, a room's, or an org MCP sandbox; a scratch run's never has network.
        var person = ask.Key.StartsWith("p-", StringComparison.Ordinal);
        var room = ask.Key.StartsWith("r-", StringComparison.Ordinal);
        var mcp = ask.Key.StartsWith("m-", StringComparison.Ordinal);
        if (!window.OrgOn || !(person || room || mcp)) return EgressAnswer.No(EgressRefusal.Off);
        var normalHost = GuardedConnector.NormaliseHost(ask.Host) ?? ask.Host.ToLowerInvariant();
        var listed = internalDestinations.Contains((normalHost, ask.Port));
        if (window.IsRestricted && !listed && !window.AllowsHost(ask.Host)) return EgressAnswer.No(EgressRefusal.NotAllowed);
        if (ask.Kind != EgressKind.Connect && !listed) return EgressAnswer.No(EgressRefusal.HttpNotOpen);
        if (ask.Port != HttpsPort && !listed) return EgressAnswer.No(EgressRefusal.Port, ask.Port);
        if (ask.OpenNow >= maxOpen) return EgressAnswer.No(EgressRefusal.TooMany, maxOpen);
        return null;
    }

    /// <summary>
    /// The Git intersection rule (pure; it reads nothing): a broker (plain-http) request to a registered Git provider's host is
    /// admitted only when <em>every</em> open window of the connection carries a live lease for the same connection id. There is
    /// no newest-window selection: a credential two commands disagree about is refused, and retried when the other command ends.
    /// The verdicts:
    /// <list type="bullet">
    /// <item>every window resolved with no descriptor for the provider: <see cref="EgressRefusal.HttpNotOpen"/>, today's ordinary
    /// plain-http refusal, so a workspace with no connection keeps anonymous Git's behavior;</item>
    /// <item>any window still resolving: <see cref="EgressRefusal.GitAmbiguous"/>;</item>
    /// <item>every descriptor present but none usable: <see cref="EgressRefusal.GitUnavailable"/>;</item>
    /// <item>anything mixed - a missing descriptor next to a present one, an unavailable one next to a live one, or two different
    /// connection ids: <see cref="EgressRefusal.GitAmbiguous"/>;</item>
    /// <item>every descriptor a live lease for the same connection id: null (admitted), with <paramref name="admitted"/> set to
    /// one of the window's options.</item>
    /// </list>
    /// </summary>
    public static EgressAnswer? GitAdmission(IReadOnlyList<GitWindowAdmission> windows, out GitTransportOption? admitted)
    {
        ArgumentNullException.ThrowIfNull(windows);
        admitted = null;
        if (windows.Count == 0) return EgressAnswer.No(EgressRefusal.HttpNotOpen);
        if (windows.Any(w => w.Pending)) return EgressAnswer.No(EgressRefusal.GitAmbiguous);

        var sawMissing = false;
        var sawUnavailable = false;
        var anyGuarded = false;
        Guid? shared = null;
        foreach (var window in windows)
        {
            if (window.Option is not { } option) { sawMissing = true; continue; }
            if (option.Guardrail == GitBrokerGuardrail.UnattendedGuard) anyGuarded = true;
            if (option.Lease is not { Live: true }) { sawUnavailable = true; continue; }
            if (shared is null)
            {
                shared = option.Lease.ConnectionId;
                admitted = option;
            }
            else if (option.Lease.ConnectionId != shared.Value)
            {
                admitted = null;
                return EgressAnswer.No(EgressRefusal.GitAmbiguous);
            }
        }
        if (admitted is not null && anyGuarded && admitted.Guardrail != GitBrokerGuardrail.UnattendedGuard)
            admitted = admitted with { Guardrail = GitBrokerGuardrail.UnattendedGuard };

        return (sawMissing, sawUnavailable, shared) switch
        {
            // Every window resolved with no descriptor for the provider: today's ordinary plain-http refusal.
            (true, false, null) or (false, false, null) => EgressAnswer.No(EgressRefusal.HttpNotOpen),
            (false, true, null) => EgressAnswer.No(EgressRefusal.GitUnavailable),
            (false, false, not null) => null,
            _ => EgressAnswer.No(EgressRefusal.GitAmbiguous),
        };
    }
}

/// <summary>
/// One open window's Git state, as <see cref="EgressDecision.GitAdmission"/> reads it: whether the window's Git transports are
/// still resolving, and its descriptor for the provider the request named (null when the window resolved with none, so anonymous
/// Git stays available).
/// </summary>
public readonly record struct GitWindowAdmission(bool Pending, GitTransportOption? Option);
