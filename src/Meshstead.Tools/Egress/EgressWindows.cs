using System.Collections.Frozen;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools.CodeMode;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Tools;

/// <summary>
/// The core's network windows, one singleton: a workspace's connections are accepted only while a command of that workspace runs.
/// <list type="bullet">
/// <item><see cref="OpenAsync"/> opens a command's window and reads the policy, and the secrets this install holds, once. The window is
/// registered before that read, refusing until the policy arrives, so a <see cref="CutOrg"/> during the read applies: the window stays
/// <see cref="EgressPolicy.Off"/> though the read then answers on. Disposing the window closes it, and a connection is cut
/// (<see cref="EgressEnd.CommandEnded"/>) when the last of the windows it counts for closes: a tunnel never outlives the commands it was
/// decided under, even while another command of its workspace runs.</item>
/// <item><see cref="Register"/> attaches a new connection to every window of its workspace open now, before it is decided.</item>
/// <item><see cref="CutOrg"/> turns every window of the org off and cuts every live connection whose key has a window of the org, dialling
/// ones included (<see cref="EgressEnd.SwitchedOff"/>), whichever windows they were registered with. A connection whose windows have all
/// closed was already cut by that close.</item>
/// </list>
/// Every check after the window opened is in memory: a refused connection costs no lookup and no database read. A name carrying a key is
/// judged against the secrets the newest window read (<see cref="KeyShapes.Carries"/>), and is never kept on a record or written to the
/// log. When a window closes, its record is logged, one line per host, port and verdict; refusals made with no window open are counted
/// and logged at most once a minute per workspace. One core process holds the windows (egress Decided 17).
/// </summary>
public sealed class EgressWindows(IEgressPolicySource policies, IEnumerable<IKnownSecrets>? secrets = null, ILogger<EgressWindows>? logger = null,
    TimeProvider? time = null, GitProviderCatalog? git = null)
{
    private static readonly FrozenSet<(string Host, int Port)> NoInternalDestinations = FrozenSet<(string Host, int Port)>.Empty;
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Dictionary<string, KeyState> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Unlogged> _unlogged = new(StringComparer.Ordinal);
    private readonly IKnownSecrets[] _secretSources = [.. secrets ?? []];
    private readonly HashSet<Guid> _revoked = [];
    private readonly ILogger _log = logger ?? NullLogger<EgressWindows>.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile IReadOnlyList<string> _secrets = [];
    private DateTimeOffset? _unloggedSwept;

    /// <summary>
    /// A window for one command in workspace <paramref name="key"/>, run for <paramref name="org"/> in <paramref name="room"/>. It is
    /// registered before the policy is read, so a <see cref="CutOrg"/> for <paramref name="org"/> during the read applies and the window
    /// stays <see cref="EgressPolicy.Off"/>. When the policy or the held secrets cannot be read, the window is closed at once and returned
    /// closed, so the command runs with no network (fail closed); a cancelled read closes it and throws.
    /// </summary>
    public Task<EgressWindow> OpenAsync(string key, OrgId org, RoomId room, CancellationToken ct) =>
        OpenAsync(key, org, room, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), sshAgent: null, ct);

    public Task<EgressWindow> OpenAsync(string key, OrgId org, RoomId room,
        Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> resolveGit, SshAgentLease? sshAgent, CancellationToken ct,
        bool unattendedGuarded = false, SecretInjectionLease? secretInjection = null, CodeModeLease? codeMode = null)
    {
        ArgumentNullException.ThrowIfNull(resolveGit);
        return OpenCoreAsync(key, org, () => policies.ReadAsync(org, room, key, ct), resolveGit, sshAgent, secretInjection, codeMode, unattendedGuarded, ct);
    }

    /// <summary>Opens a workspace egress window governed by org-wide network settings (used by org-level sandboxed MCP runners).</summary>
    public Task<EgressWindow> OpenForOrgAsync(string key, OrgId org, CancellationToken ct) =>
        OpenCoreAsync(key, org, () => policies.ReadForOrgAsync(org, ct),
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), sshAgent: null, secretInjection: null, codeMode: null, unattendedGuarded: false, ct);

    /// <summary>
    /// A window for a command that resolves its Git transports: registered <em>pending</em> before the first await, so a connection
    /// arriving while the resolution is in flight is refused as ambiguous rather than mistaken for a window with no descriptor; the
    /// resolution lands under the gate, where a revocation that arrived during it disposes the late lease at once. The policy and held
    /// secrets are read as in the plain overload; a resolver that fails closes the window, as an unreadable policy does.
    /// </summary>
    public Task<EgressWindow> OpenAsync(string key, OrgId org, RoomId room,
        Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> resolveGit, CancellationToken ct) =>
        OpenAsync(key, org, room, resolveGit, sshAgent: null, ct);

    /// <summary>
    /// Opens a window with both resolved Git transports and an optional in-memory <see cref="SshAgentLease"/> for out-of-VM SSH signing.
    /// The window takes ownership of <paramref name="sshAgent"/> and <paramref name="secretInjection"/> and disposes them when closed, turned off, or on open failure.
    /// </summary>
    private async Task<EgressWindow> OpenCoreAsync(string key, OrgId org, Func<Task<EgressPolicy>> readPolicy,
        Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> resolveGit, SshAgentLease? sshAgent, SecretInjectionLease? secretInjection,
        CodeModeLease? codeMode, bool unattendedGuarded, CancellationToken ct)
    {
        if (!WorkspaceKey.IsValid(key))
        {
            sshAgent?.Dispose();
            secretInjection?.Dispose();
            codeMode?.Dispose();
            throw new ArgumentException("Not a workspace key.", nameof(key));
        }
        var window = new EgressWindow(this, key, org, unattendedGuarded);
        lock (_gate)
        {
            StateOf(key).Windows.Add(window);
            window.ArriveSshAgentLocked(sshAgent);
            window.ArriveSecretInjectionLocked(secretInjection);
            window.ArriveCodeModeLocked(codeMode);
        }
        try
        {
            var policy = await readPolicy();
            var held = await ReadSecretsAsync(ct);
            // The policy lands before the Git resolution starts: while that runs, the window is the policy it read with its Git
            // transports still pending, so a connection arriving mid-resolution is refused as ambiguous, not as off (a window
            // whose policy has not arrived is off, as it has always been).
            lock (_gate)
            {
                _secrets = held;
                window.ArriveLocked(policy);
            }
            var options = await resolveGit(ct);
            lock (_gate) ArriveGitLocked(window, options);
            return window;
        }
        catch (Exception e)
        {
            window.Dispose();
            if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
            // The type only: the read goes through every held secret's source, and what a source said is never logged.
            _log.LogWarning("Egress {Workspace}: the network policy could not be read ({Error}), so this command has no network", key, e.GetType().Name);
            return window;
        }
    }

    /// <summary>A connection arriving on workspace <paramref name="key"/>'s socket, attached to the windows of that key open now.</summary>
    public EgressConnection Register(string key)
    {
        lock (_gate)
        {
            var state = StateOf(key);
            var connection = new EgressConnection(this, key, [.. state.Windows]);
            state.Live.Add(connection);
            return connection;
        }
    }

    /// <summary>
    /// A further connection of <paramref name="parent"/>'s workspace, for a redirect the broker follows on its behalf: it counts for the
    /// windows its parent counts for that are still open, and for no other, so a command that opened since is neither charged for it nor
    /// lends it a credential; and it is refused at every step once its parent is cut (<see cref="IsCut"/>).
    /// </summary>
    internal EgressConnection RegisterHop(EgressConnection parent)
    {
        lock (_gate)
        {
            var hop = new EgressConnection(this, parent.Key, [.. OpenWindowsOf(parent)]) { Parent = parent };
            StateOf(parent.Key).Live.Add(hop);
            return hop;
        }
    }

    /// <summary>
    /// Turns every window of <paramref name="org"/> off, those still reading their policy included, and cuts every live connection whose
    /// key has a window of <paramref name="org"/>, whichever windows it was registered with. Idempotent.
    /// </summary>
    public void CutOrg(OrgId org)
    {
        var cancel = new List<CancellationTokenSource>();
        lock (_gate)
        {
            foreach (var state in _keys.Values)
            {
                if (!state.Windows.Any(w => w.Org == org)) continue;
                foreach (var window in state.Windows.Where(w => w.Org == org)) window.TurnOffLocked();
                foreach (var connection in state.Live) CutLocked(connection, EgressEnd.SwitchedOff, cancel);
            }
        }
        CancelAll(cancel);
    }

    /// <summary>
    /// Revokes one Git connection id (its credential was replaced or removed, and the store commit landed): tombstones the id, so a
    /// lease whose resolution is still in flight is disposed when it arrives and can never sign; disposes its leases on every window
    /// open now; and cuts every live connection admitted for it, dialling ones included (<see cref="EgressEnd.ConnectionRevoked"/>),
    /// so nothing of the old credential keeps flowing. Ids only; idempotent; the tombstone stands until the process restarts, and a
    /// redelivered revocation for an id no window holds cuts nothing.
    /// </summary>
    public void CutConnection(Guid id)
    {
        var cancel = new List<CancellationTokenSource>();
        lock (_gate)
        {
            _revoked.Add(id);
            var affected = new List<EgressConnection>();
            foreach (var state in _keys.Values)
            {
                foreach (var window in state.Windows) window.RevokeGitLocked(id);
                foreach (var connection in state.Live)
                    if (connection.Git?.ConnectionId == id) affected.Add(connection);
            }
            // Captured before their options drop the lease references; the cut itself marks the connection and cancels its dial.
            foreach (var connection in affected)
            {
                connection.ClearGitLocked();
                CutLocked(connection, EgressEnd.ConnectionRevoked, cancel);
            }
        }
        CancelAll(cancel);
    }

    /// <summary>
    /// Cuts any live connection of <paramref name="org"/> targeting <paramref name="host"/>:<paramref name="port"/> when an admin
    /// removes that destination from the org's allow-list, and strips it from any open command window of <paramref name="org"/>.
    /// </summary>
    public void CutDestination(OrgId org, string host, int port)
    {
        var normal = GuardedConnector.NormaliseHost(host) ?? host.Trim().ToLowerInvariant();
        var cancel = new List<CancellationTokenSource>();
        lock (_gate)
        {
            foreach (var state in _keys.Values)
            {
                var hasOrgWindow = false;
                foreach (var window in state.Windows)
                {
                    if (window.ClosedLocked || window.Org != org) continue;
                    hasOrgWindow = true;
                    window.RemoveDestinationLocked(normal, port);
                }
                if (!hasOrgWindow) continue;
                foreach (var connection in state.Live)
                {
                    if (connection.Ask is not { } ask || ask.Port != port) continue;
                    var askHost = GuardedConnector.NormaliseHost(ask.Host) ?? ask.Host.ToLowerInvariant();
                    if (!string.Equals(askHost, normal, StringComparison.Ordinal)) continue;
                    if (!connection.Windows.Any(w => !w.ClosedLocked && w.Org == org)) continue;
                    CutLocked(connection, EgressEnd.SwitchedOff, cancel);
                }
            }
        }
        CancelAll(cancel);
    }

    /// <summary>The window's Git transports, exposed for the run request: what resolved, nothing while it resolves.</summary>
    internal IReadOnlyList<GitTransport> GitTransportsOf(EgressWindow window) { lock (_gate) return window.GitTransportsLocked(); }

    /// <summary>
    /// Lands a window's resolved Git options under the gate: a lease whose id was revoked while it resolved is disposed here and
    /// arrives unavailable, so a cut that landed during the read still applies; a window that closed while it resolved drops every
    /// lease at once.
    /// </summary>
    private void ArriveGitLocked(EgressWindow window, IReadOnlyList<GitTransportOption> options)
    {
        // A window the switch turned off while the resolution ran already dropped its (never set) leases; a closed window
        // likewise holds nothing. Either way the arriving leases are disposed, never kept.
        if (window.ClosedLocked || window.OffLocked)
        {
            foreach (var option in options) option.Lease?.Dispose();
            return;
        }
        List<GitTransportOption>? arrived = null;
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            if (option.Lease is { } lease && _revoked.Contains(lease.ConnectionId))
            {
                lease.Dispose();
                arrived ??= [.. options];
                arrived[i] = option with { Lease = null };
            }
        }
        window.ArriveGitLocked(arrived ?? options);
    }

    private async Task<IReadOnlyList<string>> ReadSecretsAsync(CancellationToken ct)
    {
        var all = new List<string>();
        foreach (var source in _secretSources)
            all.AddRange(await source.ListAsync(ct));
        return all;
    }

    private KeyState StateOf(string key)
    {
        if (!_keys.TryGetValue(key, out var state)) _keys[key] = state = new KeyState();
        return state;
    }

    private void PruneLocked(string key)
    {
        if (_keys.TryGetValue(key, out var state) && state.Windows.Count == 0 && state.Live.Count == 0) _keys.Remove(key);
    }

    /// <summary>The AND of the connection's windows still open, on only when every one is on; null when none is open.</summary>
    private static EgressPolicy? PolicyOfLocked(EgressConnection c)
    {
        EgressPolicy? and = null;
        foreach (var w in c.Windows)
        {
            if (w.ClosedLocked) continue;
            var p = w.PolicyLocked;
            and = and is null ? p : EgressPolicy.Intersect(and, p);
        }
        return and;
    }

    private static IEnumerable<EgressWindow> OpenWindowsOf(EgressConnection c) => c.Windows.Where(w => !w.ClosedLocked);

    /// <summary>Whether <paramref name="c"/> was cut, or the connection it is a hop of was.</summary>
    private static bool IsCut(EgressConnection c) => c.CutLocked || c.Parent is { CutLocked: true };

    private static EgressAnswer CutAnswer(EgressConnection c) =>
        EgressAnswer.No((c.EndLocked ?? c.Parent?.EndLocked) switch
        {
            EgressEnd.SwitchedOff => EgressRefusal.Off,
            // A cut by revocation is the credential's own refusal: reconnecting is the sentence, never "no command".
            EgressEnd.ConnectionRevoked => EgressRefusal.GitUnavailable,
            _ => EgressRefusal.NoCommand,
        });

    /// <summary>The registered Git provider whose Git host or API host <paramref name="host"/> is, on its TLS port; else null.</summary>
    internal bool IsUnattendedGuarded(EgressConnection c)
    {
        lock (_gate)
        {
            if (c.Git?.Guardrail == Meshstead.Tools.Git.GitBrokerGuardrail.UnattendedGuard) return true;
            if (OpenWindowsOf(c).Any(w => w.UnattendedGuarded || w.AnyGuardedGitLocked)) return true;
            if (_keys.TryGetValue(c.Key, out var state))
            {
                foreach (var w in state.Windows)
                {
                    if (!w.ClosedLocked && (w.UnattendedGuarded || w.AnyGuardedGitLocked)) return true;
                }
            }
            return false;
        }
    }

    private IGitConnectionKind? GitProviderFor(string host, int port) =>
        git is null || port != EgressDecision.HttpsPort ? null
            : host.ToLowerInvariant() is var name ? git.ForHost(name) ?? git.ForApiHost(name) : null;

    /// <summary>
    /// The Git intersection (<see cref="EgressDecision.GitAdmission"/>) for a connection whose plain-http request named a Git
    /// provider's host: null (and the connection takes the admitted option) only when every open window carries a live lease for
    /// the same connection id; otherwise the fixed refusal. Every window with no descriptor at all keeps today's HttpNotOpen. For an
    /// API host, a window whose connection does not sign that host counts as one whose connection is unavailable.
    /// </summary>
    private EgressAnswer? GitAdmitLocked(EgressConnection c, IGitConnectionKind provider, string host)
    {
        var name = host.ToLowerInvariant();
        var api = !provider.GitHost.Equals(name, StringComparison.Ordinal);
        var windows = OpenWindowsOf(c).ToList();
        var admission = new List<GitWindowAdmission>(windows.Count);
        foreach (var w in windows)
        {
            var option = w.GitOptionForLocked(provider);
            if (api && option is not null && !option.SignedHosts.Contains(name, StringComparer.Ordinal)) option = option with { Lease = null };
            admission.Add(new(w.GitPendingLocked, option));
        }
        var verdict = EgressDecision.GitAdmission(admission, out var admitted);
        if (verdict is null) (c.Git, c.AdmittedHost, c.AdmittedForApi) = (admitted, name, api);
        return verdict;
    }

    /// <summary>
    /// Attaches the admitted Git credential to the broker's upstream request, atomically with respect to revocation: under the same
    /// gate as <see cref="CutConnection"/>, the connection must be open, uncut, admitted for a non-tombstoned connection id that every
    /// one of its open windows still leases live - and the secret is taken from any one of those windows' live leases, never by lease
    /// object identity, so one same-id window closing while another stays open cannot break a signature in flight. The request's own
    /// target says which scheme: Basic for the provider's Git host, on a connection admitted for that host; Bearer for an API host every
    /// open window's option signs, on a connection admitted for an API host. Any other target - another host, scheme or port, userinfo,
    /// none, or a <c>Host</c> header of its own - is refused. False means the fixed <see cref="EgressRefusal.GitUnavailable"/>: no header
    /// and no upstream send.
    /// </summary>
    internal bool Sign(EgressConnection c, HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (c.Stage != Stage.Open || IsCut(c)) return false;
            if (c.Git is not { ConnectionId: { } id } admitted || _revoked.Contains(id)) return false;
            if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.Scheme != Uri.UriSchemeHttps || uri.Port != EgressDecision.HttpsPort
                || uri.UserInfo.Length > 0 || request.Headers.Host is not null) return false;
            var host = uri.Host;
            var git = host.Equals(admitted.Provider.GitHost, StringComparison.Ordinal);
            // A Git host is Git only, and Git's connection reaches nothing else.
            if (git != admitted.Provider.GitHost.Equals(c.AdmittedHost, StringComparison.Ordinal)) return false;
            if (!git && !admitted.Provider.ApiHosts.Contains(host, StringComparer.Ordinal)) return false;
            GitConnectionLease? signer = null;
            foreach (var w in OpenWindowsOf(c))
            {
                if (w.LiveGitOptionLocked(id) is not { Lease: { } lease } option) return false;
                if (!git && !option.SignedHosts.Contains(host, StringComparer.Ordinal)) return false;
                signer ??= lease;
            }
            if (signer is null) return false;
            return git ? signer.SignBasic(request) : signer.SignBearer(request);
        }
    }

    /// <summary>
    /// Records one brokered credentialed attempt for <paramref name="repository"/> and <paramref name="operation"/>, after
    /// <see cref="Open"/> and the atomic <see cref="Sign"/> and immediately before the one upstream send: under the gate, the
    /// connection must still be open and uncut and every one of its open windows must still lease a live credential for the
    /// connection it was admitted for, so an attempt is never recorded for a request signing could not send. Every open window
    /// takes the entry, as it takes the bytes. It is an attempt, never a Git outcome.
    /// </summary>
    internal void GitUsed(EgressConnection c, string? repository, GitOperation operation)
    {
        lock (_gate)
        {
            if (c.Stage != Stage.Open || IsCut(c)) return;
            if (c.Git is not { ConnectionId: { } id } admitted) return;
            foreach (var w in OpenWindowsOf(c))
            {
                if (w.LiveGitOptionLocked(id) is not { Lease: { } lease }) continue;
                w.GitUseLocked(admitted.Provider.Id, id, lease.Account, repository ?? "", operation);
            }
        }
    }

    internal EgressAnswer? Admit(EgressConnection c, EgressKind kind, string host, int port, bool overRate, int maxOpen)
    {
        ArgumentNullException.ThrowIfNull(host);
        // Pure CPU over what the newest window read; never a lookup. Only a connection with a window could keep its host on a record.
        var carries = c.Windows.Length > 0 && KeyShapes.Carries(host, _secrets);
        lock (_gate)
        {
            if (c.Stage != Stage.Registered) throw new InvalidOperationException("A connection is decided once.");
            c.Ask = new EgressAsk(c.Key, kind, host, port, carries, overRate, OpenNowLocked(c.Key));
            c.RowHost = carries ? null : host.ToLowerInvariant();
            var policy = PolicyOfLocked(c);
            if (host.Equals(CodeModeLimits.VirtualHost, StringComparison.OrdinalIgnoreCase))
            {
                var cmVerdict = IsCut(c) ? CutAnswer(c) : DecideCodeModeLocked(c, kind, port, maxOpen);
                if (cmVerdict is not null)
                {
                    // Code Mode is internal loopback RPC; never pollute external NetworkLine / NetworkUse / approval cards.
                    c.Stage = Stage.Refused;
                    return cmVerdict;
                }
                c.CodeModeAdmitted = true;
                c.Stage = Stage.Dialling;
                return null;
            }
            if (kind == EgressKind.Connect && port == SshAgentBroker.VirtualPort && SshAgentBroker.TryParseLeaseHost(host, out var leaseId))
            {
                EgressWindow? matchedWindow = null;
                var sshVerdict = IsCut(c) ? CutAnswer(c) : DecideSshAgentLocked(c, policy, leaseId, maxOpen, out matchedWindow);
                if (sshVerdict is not null)
                {
                    RefuseLocked(c, sshVerdict);
                    return sshVerdict;
                }
                c.SshAgentLeaseId = leaseId;
                c.SshAgentWindow = matchedWindow;
                c.Stage = Stage.Dialling;
                return null;
            }
            var destinations = policy?.DestinationKeys ?? NoInternalDestinations;
            var verdict = IsCut(c) ? CutAnswer(c) : EgressDecision.Decide(c.Ask, policy, maxOpen, destinations);
            // A plain-http request to a registered Git provider's host is judged by the window intersection instead of the
            // plain-http rule; every window with no descriptor for the provider keeps that refusal.
            if (verdict?.Refused == EgressRefusal.HttpNotOpen && GitProviderFor(host, port) is { } provider)
            {
                verdict = GitAdmitLocked(c, provider, host);
                // The intersection replaced the plain-http refusal, which is where the workspace's open limit sat for plain
                // http (the limit is the last rule, after the plain-http rule): reapply it, so an admitted Git request keeps
                // the same bound an ordinary request counts against. TooFast, Off, NoCommand, CarriesKey and Port all still
                // answer before this, unchanged.
                if (verdict is null && c.Ask!.OpenNow >= maxOpen) verdict = EgressAnswer.No(EgressRefusal.TooMany, maxOpen);
            }
            if (verdict?.Refused == EgressRefusal.HttpNotOpen && port == EgressDecision.HttpsPort)
            {
                verdict = SecretInjectionAdmitLocked(c, host);
                if (verdict is null && c.Ask!.OpenNow >= maxOpen) verdict = EgressAnswer.No(EgressRefusal.TooMany, maxOpen);
            }
            if (verdict is null)
            {
                ApprovedDestination? pinned = null;
                var listed = policy is not null && policy.TryGetApprovedDestination(host, port, out pinned);
                c.IsListedDestination = listed;
                c.ApprovedDestination = listed ? pinned : null;
                c.Stage = Stage.Dialling;
                return null;
            }
            RefuseLocked(c, verdict);
            return verdict;
        }
    }

    internal EgressAnswer Open(EgressConnection c)
    {
        lock (_gate)
        {
            if (c.Stage != Stage.Dialling) throw new InvalidOperationException("Only a connection that was let through is opened.");
            if (c.CodeModeAdmitted)
            {
                var cmVerdict = IsCut(c) ? CutAnswer(c) : OpenCodeModeLocked(c);
                if (cmVerdict is not null)
                {
                    c.Stage = Stage.Refused;
                    return cmVerdict;
                }
                c.Stage = Stage.Open;
                return EgressAnswer.Ok;
            }
            if (c.SshAgentLeaseId is { } leaseId)
            {
                var sshPolicy = PolicyOfLocked(c);
                var sshVerdict = IsCut(c) ? CutAnswer(c) : DecideSshAgentOpenLocked(c, sshPolicy, leaseId);
                if (sshVerdict is not null)
                {
                    RefuseLocked(c, sshVerdict);
                    return sshVerdict;
                }
                c.Stage = Stage.Open;
                return EgressAnswer.Ok;
            }
            // Checked again after the dial: a cut, or its windows closing or turning off, while it dialled is never relayed.
            var policy = PolicyOfLocked(c);
            var destinations = policy?.DestinationKeys ?? NoInternalDestinations;
            var verdict = IsCut(c) ? CutAnswer(c) : EgressDecision.Decide(c.Ask! with { OpenNow = 0 }, policy, 1, destinations);
            // The lease intersection too: a lease revoked or a window changed while the connection dialled is refused here.
            if (verdict?.Refused == EgressRefusal.HttpNotOpen && GitProviderFor(c.Ask!.Host, c.Ask.Port) is { } provider)
                verdict = GitAdmitLocked(c, provider, c.Ask.Host);
            if (verdict?.Refused == EgressRefusal.HttpNotOpen && c.Ask!.Port == EgressDecision.HttpsPort)
                verdict = SecretInjectionAdmitLocked(c, c.Ask.Host);
            if (verdict is not null)
            {
                RefuseLocked(c, verdict);
                return verdict;
            }
            c.Stage = Stage.Open;
            foreach (var w in OpenWindowsOf(c)) w.AddLocked(c.RowHost, c.Ask!.Port, EgressAnswer.Ok, allowed: true);
            return EgressAnswer.Ok;
        }
    }

    internal EgressAnswer Refuse(EgressConnection c, EgressAnswer refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        if (refusal.Refused is null) throw new ArgumentException("Not a refusal.", nameof(refusal));
        lock (_gate)
        {
            if (c.Stage != Stage.Dialling) throw new InvalidOperationException("Only a connection that was let through is refused after its dial.");
            var verdict = IsCut(c) ? CutAnswer(c) : refusal;
            if (c.CodeModeAdmitted)
            {
                c.Stage = Stage.Refused;
                return verdict;
            }
            RefuseLocked(c, verdict);
            return verdict;
        }
    }

    private void RefuseLocked(EgressConnection c, EgressAnswer verdict)
    {
        c.Stage = Stage.Refused;
        var windows = OpenWindowsOf(c).ToList();
        foreach (var w in windows) w.AddLocked(c.RowHost, c.Ask!.Port, verdict, allowed: false);
        if (windows.Count == 0) CountUnwindowedLocked(c.Key, verdict.Refused!.Value);
    }

    internal void Moved(EgressConnection c, long up, long down)
    {
        lock (_gate)
        {
            if (c.Stage != Stage.Open || c.CodeModeAdmitted) return;
            foreach (var w in OpenWindowsOf(c)) w.MovedLocked(c.RowHost, c.Ask!.Port, up, down);
        }
    }

    internal void Ended(EgressConnection c, EgressEnd end)
    {
        lock (_gate)
        {
            c.EndLocked ??= end;
            if (c.Stage is not Stage.Refused) c.Stage = Stage.Ended;
        }
    }

    internal void Detach(EgressConnection c)
    {
        lock (_gate)
        {
            if (c.Stage is not (Stage.Refused or Stage.Ended)) c.Stage = Stage.Ended;
            c.ClearGitLocked();
            c.ClearSshAgentLocked();
            c.ClearSecretInjectionLocked();
            c.ClearCodeModeLocked();
            if (_keys.TryGetValue(c.Key, out var state)) state.Live.Remove(c);
            PruneLocked(c.Key);
        }
    }

    internal void Close(EgressWindow window)
    {
        var cancel = new List<CancellationTokenSource>();
        EgressRecord record;
        lock (_gate)
        {
            if (window.ClosedLocked) return;
            if (_keys.TryGetValue(window.Key, out var state))
            {
                state.Windows.Remove(window);
                // A connection whose windows are now all closed (or whose bound SSH agent / secret injection lease window closed) is cut.
                foreach (var connection in state.Live)
                {
                    var secretLeaseLost = connection.SecretInjectionAdmitted
                        && connection.SecretInjectionHost is { } secretHost
                        && !connection.Windows.Any(w => w != window && !w.ClosedLocked && w.SecretInjectionLocked is { Live: true } lease && lease.AllowsAnyHost(secretHost));
                    if (connection.SshAgentWindow == window || connection.CodeModeWindow == window || secretLeaseLost || connection.Windows.All(w => w == window || w.ClosedLocked))
                        CutLocked(connection, EgressEnd.CommandEnded, cancel);
                }
            }
            record = window.CloseLocked();
            window.DropGitLocked();
            window.DropSshAgentLocked();
            window.DropSecretInjectionLocked();
            window.DropCodeModeLocked();
            PruneLocked(window.Key);
        }
        CancelAll(cancel);
        LogRecord(window.Key, record);
    }

    private static EgressAnswer? DecideCodeModeLocked(EgressConnection c, EgressKind kind, int port, int maxOpen)
    {
        var key = c.Key;
        if (string.IsNullOrEmpty(key) || key[0] is not ('p' or 'r') || WorkspaceKey.IsScratch(key) || WorkspaceKey.IsMcp(key))
            return EgressAnswer.No(EgressRefusal.Off);
        if (c.Ask!.CarriesKey) return EgressAnswer.No(EgressRefusal.CarriesKey);
        if (c.Ask.OverRate) return EgressAnswer.No(EgressRefusal.TooFast);
        if (!((kind == EgressKind.Http && (port == CodeModeLimits.VirtualPort || port == EgressDecision.HttpsPort))
                || (kind == EgressKind.Connect && port == CodeModeLimits.VirtualPort)))
            return EgressAnswer.No(EgressRefusal.Port, port);
        if (c.Ask.OpenNow >= maxOpen) return EgressAnswer.No(EgressRefusal.TooMany, maxOpen);
        // Works even when policy.OrgOn == false (local in-process core RPC, never external egress).
        return OpenWindowsOf(c).Any(w => w.CodeModeLocked is { IsLive: true })
            ? null
            : EgressAnswer.No(EgressRefusal.NoCommand);
    }

    private static EgressAnswer? OpenCodeModeLocked(EgressConnection c) =>
        OpenWindowsOf(c).Any(w => w.CodeModeLocked is { IsLive: true })
            ? null
            : EgressAnswer.No(EgressRefusal.NoCommand);

    internal bool TryResolveCodeMode(EgressConnection c, string bearerToken, out CodeModeLease? lease)
    {
        lock (_gate)
        {
            lease = null;
            if (c.Stage != Stage.Open || IsCut(c) || !c.CodeModeAdmitted)
                return false;
            foreach (var w in OpenWindowsOf(c))
            {
                if (w.CodeModeLocked is { } candidate && candidate.MatchesToken(bearerToken))
                {
                    c.CodeModeWindow = w;
                    lease = candidate;
                    return true;
                }
            }
            return false;
        }
    }

    private static EgressAnswer? DecideSshAgentLocked(EgressConnection c, EgressPolicy? policy, Guid leaseId, int maxOpen, out EgressWindow? matchedWindow)
    {
        matchedWindow = null;
        if (policy is null) return EgressAnswer.No(EgressRefusal.NoCommand);
        if (c.Ask!.CarriesKey) return EgressAnswer.No(EgressRefusal.CarriesKey);
        if (c.Ask.OverRate) return EgressAnswer.No(EgressRefusal.TooFast);
        var person = c.Key.StartsWith("p-", StringComparison.Ordinal);
        var room = c.Key.StartsWith("r-", StringComparison.Ordinal);
        var mcp = c.Key.StartsWith("m-", StringComparison.Ordinal);
        if (!policy.OrgOn || !(person || room || mcp)) return EgressAnswer.No(EgressRefusal.Off);
        if (c.Ask.OpenNow >= maxOpen) return EgressAnswer.No(EgressRefusal.TooMany, maxOpen);
        matchedWindow = OpenWindowsOf(c).FirstOrDefault(w => w.SshAgentLocked is { Live: true } lease && lease.LeaseId == leaseId);
        return matchedWindow is null ? EgressAnswer.No(EgressRefusal.NotAllowed) : null;
    }

    private static EgressAnswer? DecideSshAgentOpenLocked(EgressConnection c, EgressPolicy? policy, Guid leaseId)
    {
        if (policy is null) return EgressAnswer.No(EgressRefusal.NoCommand);
        if (!policy.OrgOn) return EgressAnswer.No(EgressRefusal.Off);
        if (c.SshAgentWindow is not { ClosedLocked: false, OffLocked: false, SshAgentLocked: { Live: true } lease }
            || lease.LeaseId != leaseId)
        {
            return EgressAnswer.No(EgressRefusal.NotAllowed);
        }
        return null;
    }

    internal IReadOnlyList<(byte[] PublicKeyBlob, string Comment)>? ListSshIdentities(EgressConnection c)
    {
        lock (_gate)
        {
            if (c.Stage != Stage.Open || IsCut(c)) return null;
            if (c.SshAgentLeaseId is not { } leaseId
                || c.SshAgentWindow is not { ClosedLocked: false, OffLocked: false, SshAgentLocked: { Live: true } lease }
                || lease.LeaseId != leaseId)
            {
                return null;
            }
            return lease.ListIdentities();
        }
    }

    internal byte[]? SignSsh(EgressConnection c, ReadOnlySpan<byte> keyBlob, ReadOnlySpan<byte> data, uint flags)
    {
        lock (_gate)
        {
            if (c.Stage != Stage.Open || IsCut(c)) return null;
            if (c.SshAgentLeaseId is not { } leaseId
                || c.SshAgentWindow is not { ClosedLocked: false, OffLocked: false, SshAgentLocked: { Live: true } lease }
                || lease.LeaseId != leaseId)
            {
                return null;
            }
            return lease.Sign(keyBlob, data, flags);
        }
    }

    private static EgressAnswer? SecretInjectionAdmitLocked(EgressConnection c, string host)
    {
        var normal = GuardedConnector.NormaliseHost(host) ?? host.ToLowerInvariant();
        foreach (var w in OpenWindowsOf(c))
        {
            if (w.SecretInjectionLocked is { Live: true } lease && lease.AllowsAnyHost(normal))
            {
                c.SecretInjectionAdmitted = true;
                c.SecretInjectionHost = normal;
                return null;
            }
        }
        return EgressAnswer.No(EgressRefusal.HttpNotOpen);
    }

    internal SecretPlaceholderCheckResult ValidateSecretPlaceholders(
        EgressConnection c,
        string admittedHost,
        string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? bodyText)
    {
        lock (_gate)
        {
            if (IsCut(c)) return SecretPlaceholderCheckResult.NoLease;
            var entries = CollectSecretEntriesLocked(c);
            return SecretPlaceholderSubstitution.ValidateAll(admittedHost, pathAndQuery, headers, bodyText, entries);
        }
    }

    internal IReadOnlyList<SecretInjectionEntry> MatchedEphemeralSecretEntries(
        EgressConnection c,
        string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? bodyText)
    {
        lock (_gate)
        {
            if (IsCut(c)) return [];
            var entries = CollectSecretEntriesLocked(c);
            return SecretPlaceholderSubstitution.FindMatchedEphemeralEntries(pathAndQuery, headers, bodyText, entries);
        }
    }

    internal bool TryBuildSubstitutedSecretRequest(
        EgressConnection c,
        string admittedHost,
        ParsedSecretRequestHead parsed,
        byte[]? bufferedBodyBytes,
        string? bufferedBodyText,
        Stream bodyStream,
        ReadOnlyMemory<byte> trailingBytes,
        out HttpRequestMessage? request,
        out Uri? upstreamUri,
        out SecretPlaceholderCheckResult failure,
        out SecretResponseScrubber? responseScrubber,
        IReadOnlyDictionary<string, string>? resolvedSecrets = null)
    {
        lock (_gate)
        {
            request = null;
            upstreamUri = null;
            failure = SecretPlaceholderCheckResult.Ok;
            responseScrubber = null;
            if (c.Stage != Stage.Open || IsCut(c)) return false;
            var entries = CollectSecretEntriesLocked(c);
            if (entries.Count == 0) return false;
            return SecretPlaceholderSubstitution.TryBuildUpstreamRequest(
                admittedHost, parsed, bufferedBodyBytes, bufferedBodyText, bodyStream, trailingBytes,
                entries, out request, out upstreamUri, out failure, out responseScrubber, resolvedSecrets);
        }
    }

    private static List<SecretInjectionEntry> CollectSecretEntriesLocked(EgressConnection c)
    {
        var entries = new List<SecretInjectionEntry>();
        foreach (var w in OpenWindowsOf(c))
        {
            if (w.SecretInjectionLocked is { Live: true } lease)
                entries.AddRange(lease.EntriesSnapshot());
        }
        return entries;
    }

    internal EgressPolicy PolicyOf(EgressWindow window) { lock (_gate) return window.PolicyLocked; }

    internal EgressRecord RecordOf(EgressWindow window) { lock (_gate) return window.RecordLocked(); }

    internal EgressPolicy? PolicyOf(EgressConnection c) { lock (_gate) return PolicyOfLocked(c); }

    internal EgressEnd? EndOf(EgressConnection c) { lock (_gate) return c.EndLocked; }

    private int OpenNowLocked(string key) =>
        _keys.TryGetValue(key, out var state) ? state.Live.Count(c => c.Stage is Stage.Dialling or Stage.Open) : 0;

    private static void CutLocked(EgressConnection c, EgressEnd end, List<CancellationTokenSource> cancel)
    {
        if (c.CutLocked || c.Stage is Stage.Refused or Stage.Ended) return;
        c.CutLocked = true;
        c.EndLocked = end;
        // Only a relayed connection has a row of its own to mark; a dialling one is refused when its dial returns.
        if (c.Stage == Stage.Open && !c.CodeModeAdmitted)
            foreach (var w in OpenWindowsOf(c)) w.MarkCutLocked(c.RowHost, c.Ask!.Port, end);
        cancel.Add(c.CutSource);
    }

    /// <summary>
    /// Cancelled outside the lock: a cancellation runs its callbacks inline, and none may run under the gate's lock. Every source is
    /// cancelled whatever a callback throws, so a cut never stops part-way (the cut message's handler is not retried on a throw). A token
    /// is cancelled before its callbacks run, and the connections were marked cut under the lock, so a dial returning later is refused.
    /// </summary>
    private void CancelAll(List<CancellationTokenSource> cancel)
    {
        foreach (var source in cancel)
        {
            try
            {
                source.Cancel();
            }
            catch (AggregateException e)
            {
                _log.LogWarning("Egress: a cut connection's cancellation failed: {Error}", e.InnerException?.GetType().Name);
            }
        }
    }

    /// <summary>Workspaces whose refusals were logged in the last minute, or counted since the last sweep (for the tests of the sweep).</summary>
    internal int UnloggedKeys
    {
        get { lock (_gate) return _unlogged.Count; }
    }

    private void CountUnwindowedLocked(string key, EgressRefusal why)
    {
        var now = _time.GetUtcNow();
        SweepUnloggedLocked(now);
        if (!_unlogged.TryGetValue(key, out var u)) _unlogged[key] = u = new Unlogged();
        u.Counts[why] = u.Counts.GetValueOrDefault(why) + 1;
        if (u.LoggedAt is { } at && now - at < LogEvery) return;
        LogUnwindowedLocked(key, u, now);
    }

    private void LogUnwindowedLocked(string key, Unlogged u, DateTimeOffset now)
    {
        var total = u.Counts.Values.Sum();
        var verdicts = string.Join(", ", u.Counts.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}"));
        u.Counts.Clear();
        u.LoggedAt = now;
        _log.LogInformation("Egress {Workspace} refused {Count} connections with no command running: {Verdicts}", key, total, verdicts);
    }

    /// <summary>
    /// At most once a minute, drops the workspaces whose last line was logged a minute or more ago, logging first any count still waiting:
    /// such an entry limits nothing any more (its next refusal is logged at once either way), and a scratch run's key is new for every run.
    /// </summary>
    private void SweepUnloggedLocked(DateTimeOffset now)
    {
        if (_unloggedSwept is { } at && now - at < LogEvery) return;
        _unloggedSwept = now;
        foreach (var (key, u) in _unlogged.ToList())
        {
            if (u.LoggedAt is { } logged && now - logged < LogEvery) continue;
            // A count still waiting is logged now, so a workspace that never comes back is not kept for it, and its tail is not lost.
            if (u.Counts.Count > 0) LogUnwindowedLocked(key, u, now);
            _unlogged.Remove(key);
        }
    }

    private void LogRecord(string key, EgressRecord record)
    {
        foreach (var row in record.Rows)
        {
            var host = row.HostHidden ? EgressRow.HiddenHost : row.Host;
            _log.LogInformation("Egress {Workspace} {Host}:{Port} {Verdict} x{Count} up {Up} down {Down}",
                key, host, row.Port, row.Verdict.Refused?.ToString() ?? "OK", row.Count, row.Up, row.Down);
        }
        if (record.More > 0) _log.LogInformation("Egress {Workspace} and {More} more hosts", key, record.More);
    }

    private sealed class KeyState
    {
        public List<EgressWindow> Windows { get; } = [];
        public HashSet<EgressConnection> Live { get; } = [];
    }

    private sealed class Unlogged
    {
        public Dictionary<EgressRefusal, int> Counts { get; } = [];
        public DateTimeOffset? LoggedAt { get; set; }
    }

    internal enum Stage { Registered, Dialling, Open, Refused, Ended }
}

/// <summary>
/// One command's network window. <see cref="Policy"/> is what it read when it opened, until a cut turns it to
/// <see cref="EgressPolicy.Off"/> (and <see cref="EgressPolicy.Off"/> while it is still reading); <see cref="Record"/> is what its
/// connections did. Dispose it however the command ends.
/// </summary>
public sealed class EgressWindow : IDisposable
{
    private readonly EgressWindows _owner;
    private readonly Dictionary<(string? Host, int Port, EgressAnswer Verdict), Row> _rows = [];
    private readonly List<Row> _order = [];
    private readonly HashSet<(string? Host, int Port, EgressAnswer Verdict)> _leftOut = [];
    private readonly Dictionary<(string Kind, Guid ConnectionId, string Repository, GitOperation Operation), int> _gitAt = [];
    private readonly List<GitUse> _gitUses = [];
    private readonly HashSet<(string Kind, Guid ConnectionId, string Repository, GitOperation Operation)> _gitLeftOut = [];
    private List<GitTransportOption>? _git; // null while the command's Git transports resolve
    private SshAgentLease? _sshAgent;
    private SecretInjectionLease? _secretInjection;
    private CodeModeLease? _codeMode;
    private EgressPolicy? _read;
    private bool _off;
    private int _allowed, _refused;
    private long _up, _down;
    private EgressRecord? _final;

    internal bool UnattendedGuarded { get; }

    internal EgressWindow(EgressWindows owner, string key, OrgId org, bool unattendedGuarded = false)
    {
        _owner = owner;
        Key = key;
        Org = org;
        UnattendedGuarded = unattendedGuarded;
    }

    public string Key { get; }

    internal OrgId Org { get; }

    public EgressPolicy Policy => _owner.PolicyOf(this);

    /// <summary>The command's non-secret Git transport descriptors, for the run request; empty until they resolve, and empty
    /// once the window closes (its leases are disposed then).</summary>
    public IReadOnlyList<GitTransport> GitTransports => _owner.GitTransportsOf(this);

    /// <summary>What the window's connections did so far; final once it is disposed.</summary>
    public EgressRecord Record => _owner.RecordOf(this);

    /// <summary>Closes the window. Idempotent.</summary>
    public void Dispose() => _owner.Close(this);

    internal bool ClosedLocked => _final is not null;

    internal EgressPolicy PolicyLocked => _off || _read is null ? EgressPolicy.Off : _read;

    /// <summary>The policy read; a cut that landed during the read keeps the window off.</summary>
    internal void ArriveLocked(EgressPolicy policy)
    {
        if (!_off && _final is null) _read = policy;
    }

    internal void TurnOffLocked()
    {
        _off = true;
        // Off refuses before the Git rule is reached, so the leases can hold nothing now; they go with the cut.
        DropGitLocked();
        DropSshAgentLocked();
        DropSecretInjectionLocked();
        DropCodeModeLocked();
    }

    internal void RemoveDestinationLocked(string host, int port)
    {
        if (_read is not null) _read = _read.WithoutDestination(host, port);
    }

    internal bool GitPendingLocked => _git is null;

    internal bool OffLocked => _off;

    internal bool AnyGuardedGitLocked =>
        _git?.Any(o => o.Guardrail == Meshstead.Tools.Git.GitBrokerGuardrail.UnattendedGuard) == true;

    internal GitTransportOption? GitOptionForLocked(IGitConnectionKind provider) =>
        _git?.FirstOrDefault(o => string.Equals(o.Provider.Id, provider.Id, StringComparison.Ordinal));

    /// <summary>The option whose still-live lease is for <paramref name="id"/>, or null: the lease the window holds for that connection,
    /// exactly what signing may take the secret from while the window is open, and the hosts it signs.</summary>
    internal GitTransportOption? LiveGitOptionLocked(Guid id) =>
        _git?.FirstOrDefault(o => o.ConnectionId == id && o.Lease is { Live: true });

    /// <summary>Lands the resolved options (the owner already disposed late revoked leases and a closed window's leases).</summary>
    internal void ArriveGitLocked(IReadOnlyList<GitTransportOption> options) => _git ??= [.. options];

    /// <summary>Disposes every lease the window holds and drops the options: window close, the switch's cut, and a late arrival
    /// on a closed window all end here, under the owner's gate, so disposal cannot race a signature.</summary>
    internal void DropGitLocked()
    {
        if (_git is null) return;
        foreach (var option in _git) option.Lease?.Dispose();
        _git = [];
    }

    internal SshAgentLease? SshAgentLocked => _sshAgent;

    internal void ArriveSshAgentLocked(SshAgentLease? lease)
    {
        if (lease is null) return;
        if (_off || _final is not null)
        {
            lease.Dispose();
            return;
        }
        _sshAgent = lease;
    }

    internal void DropSshAgentLocked()
    {
        _sshAgent?.Dispose();
        _sshAgent = null;
    }

    internal SecretInjectionLease? SecretInjectionLocked => _secretInjection;

    internal void ArriveSecretInjectionLocked(SecretInjectionLease? lease)
    {
        if (lease is null) return;
        if (_off || _final is not null)
        {
            lease.Dispose();
            return;
        }
        _secretInjection = lease;
    }

    internal void DropSecretInjectionLocked()
    {
        _secretInjection?.Dispose();
        _secretInjection = null;
    }

    internal CodeModeLease? CodeModeLocked => _codeMode;

    internal void ArriveCodeModeLocked(CodeModeLease? lease)
    {
        if (lease is null) return;
        if (_off || _final is not null)
        {
            lease.Dispose();
            return;
        }
        _codeMode = lease;
    }

    internal void DropCodeModeLocked()
    {
        _codeMode?.Revoke();
        _codeMode = null;
    }

    /// <summary>A revocation: the window's option for <paramref name="id"/> loses its lease and fails closed, under the gate.</summary>
    internal void RevokeGitLocked(Guid id)
    {
        if (_git is null) return;
        for (var i = 0; i < _git.Count; i++)
        {
            if (_git[i].ConnectionId == id && _git[i].Lease is { } lease)
            {
                lease.Dispose();
                _git[i] = _git[i] with { Lease = null };
            }
        }
    }

    /// <summary>
    /// One brokered credentialed attempt, counted for this window: aggregated by kind, connection, repository and operation, at
    /// most <see cref="EgressRecord.MaxRows"/> unique entries kept, each further unique entry counted in the overflow, as the host
    /// rows are. Called by the owner under the gate, only for a connection that is open and was signed.
    /// </summary>
    internal void GitUseLocked(string kind, Guid connectionId, string account, string repository, GitOperation operation)
    {
        var key = (kind, connectionId, repository, operation);
        if (_gitAt.TryGetValue(key, out var at))
        {
            _gitUses[at] = _gitUses[at] with { Requests = _gitUses[at].Requests + 1 };
            return;
        }
        if (_gitUses.Count >= EgressRecord.MaxRows)
        {
            _gitLeftOut.Add(key);
            return;
        }
        _gitAt[key] = _gitUses.Count;
        _gitUses.Add(new GitUse(kind, connectionId, account, repository, operation, Requests: 1));
    }

    internal IReadOnlyList<GitTransport> GitTransportsLocked() => _git is { } options ? [.. options.Select(o => o.Transport)] : [];

    internal void AddLocked(string? host, int port, EgressAnswer verdict, bool allowed)
    {
        if (allowed) _allowed++;
        else _refused++;
        if (RowLocked(host, port, verdict) is { } row) row.Count++;
    }

    internal void MovedLocked(string? host, int port, long up, long down)
    {
        _up += up;
        _down += down;
        if (RowLocked(host, port, EgressAnswer.Ok) is { } row)
        {
            row.Up += up;
            row.Down += down;
        }
    }

    internal void MarkCutLocked(string? host, int port, EgressEnd end)
    {
        if (RowLocked(host, port, EgressAnswer.Ok) is { } row) row.Cut = end;
    }

    private Row? RowLocked(string? host, int port, EgressAnswer verdict)
    {
        var key = (host, port, verdict);
        if (_rows.TryGetValue(key, out var row)) return row;
        if (_order.Count >= EgressRecord.MaxRows)
        {
            _leftOut.Add(key);
            return null;
        }
        _rows[key] = row = new Row(host, port, verdict);
        _order.Add(row);
        return row;
    }

    internal EgressRecord RecordLocked() => _final ?? new EgressRecord(_allowed, _refused, _up, _down,
        [.. _order.Select(r => new EgressRow(r.Host, r.Port, r.Verdict, r.Count, r.Up, r.Down, r.Cut))], _leftOut.Count,
        [.. _gitUses], _gitLeftOut.Count);

    internal EgressRecord CloseLocked() => _final = RecordLocked();

    private sealed class Row(string? host, int port, EgressAnswer verdict)
    {
        public string? Host { get; } = host;
        public int Port { get; } = port;
        public EgressAnswer Verdict { get; } = verdict;
        public int Count { get; set; }
        public long Up { get; set; }
        public long Down { get; set; }
        public EgressEnd? Cut { get; set; }
    }
}

/// <summary>
/// One connection from a workspace, from before its decision until it ends. <see cref="Policy"/> is the policy of the windows it counts
/// for that are still open, each field true only when it is true in every one of them, and null when none is open: the gate decides
/// on it, and checks it again after the dial. <see cref="Cut"/> fires when the connection is cut, and <see cref="End"/> then says why.
/// It is cut when the last of the windows it was registered with closes, whatever other windows of its key are open, and a
/// <see cref="EgressWindows.CutOrg"/> for its key's org cuts it too. The gate's own steps (<see cref="Admit"/>, <see cref="Open"/>
/// or <see cref="Refuse"/>, <see cref="Moved"/>, <see cref="Ended"/>) are called by <see cref="EgressListener"/>, in that order; dispose it
/// when the connection is gone.
/// </summary>
public sealed class EgressConnection : IDisposable
{
    private readonly EgressWindows _owner;

    internal EgressConnection(EgressWindows owner, string key, EgressWindow[] windows) => (_owner, Key, Windows) = (owner, key, windows);

    public string Key { get; }

    /// <summary>The windows open when it was registered: the commands it counts for.</summary>
    internal EgressWindow[] Windows { get; }

    /// <summary>Never disposed: a cut may cancel it after the connection is gone, and a source with no timer holds nothing to free.</summary>
    internal CancellationTokenSource CutSource { get; } = new();

    /// <summary>The connection this one is a redirect's hop of; null for a workspace's own.</summary>
    internal EgressConnection? Parent { get; init; }

    internal EgressWindows.Stage Stage { get; set; }

    internal EgressAsk? Ask { get; set; }

    /// <summary>The host as its record rows keep it: lower case, or null for a name carrying a key, which is never kept.</summary>
    internal string? RowHost { get; set; }

    internal bool CutLocked { get; set; }

    internal EgressEnd? EndLocked { get; set; }

    /// <summary>
    /// The Git transport the gate admitted this connection for; null for an ordinary connection. Set when the lease intersection
    /// admits it, cleared when the connection goes or its id is revoked: an admitted connection's credential use is this option.
    /// </summary>
    internal GitTransportOption? Git { get; set; }

    /// <summary>
    /// The host the gate admitted this connection for, in lower case: a Git provider's Git host or one of its API hosts. Null unless it was
    /// admitted for one. It is a fact of the admission, not a credential, so a revocation leaves it.
    /// </summary>
    internal string? AdmittedHost { get; set; }

    /// <summary>Whether <see cref="AdmittedHost"/> is an API host rather than the Git host; a fact of the admission, as that is.</summary>
    internal bool AdmittedForApi { get; set; }

    /// <summary>Pinned LAN destination selected during <see cref="Admit"/>, or null for public destinations.</summary>
    internal ApprovedDestination? ApprovedDestination { get; set; }

    /// <summary>True when this connection matched an org-allowlisted <see cref="InternalDestination"/> (pinned LAN or public).</summary>
    internal bool IsListedDestination { get; set; }

    internal Guid? SshAgentLeaseId { get; set; }
    internal EgressWindow? SshAgentWindow { get; set; }
    internal bool SshAgentAdmitted => SshAgentLeaseId.HasValue;
    internal bool SecretInjectionAdmitted { get; set; }
    internal string? SecretInjectionHost { get; set; }
    internal bool CodeModeAdmitted { get; set; }
    internal EgressWindow? CodeModeWindow { get; set; }

    internal void ClearGitLocked() => Git = null;

    internal void ClearSshAgentLocked()
    {
        SshAgentLeaseId = null;
        SshAgentWindow = null;
    }

    internal void ClearSecretInjectionLocked()
    {
        SecretInjectionAdmitted = false;
        SecretInjectionHost = null;
    }

    internal void ClearCodeModeLocked()
    {
        CodeModeAdmitted = false;
        CodeModeWindow = null;
    }

    internal bool TryResolveCodeMode(string bearerToken, out CodeModeLease? lease) =>
        _owner.TryResolveCodeMode(this, bearerToken, out lease);

    internal SecretPlaceholderCheckResult ValidateSecretPlaceholders(
        string admittedHost,
        string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? bodyText) =>
        _owner.ValidateSecretPlaceholders(this, admittedHost, pathAndQuery, headers, bodyText);

    internal IReadOnlyList<SecretInjectionEntry> MatchedEphemeralSecretEntries(
        string pathAndQuery,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? bodyText) =>
        _owner.MatchedEphemeralSecretEntries(this, pathAndQuery, headers, bodyText);

    internal bool TryBuildSubstitutedSecretRequest(
        string admittedHost,
        ParsedSecretRequestHead parsed,
        byte[]? bufferedBodyBytes,
        string? bufferedBodyText,
        Stream bodyStream,
        ReadOnlyMemory<byte> trailingBytes,
        out HttpRequestMessage? request,
        out Uri? upstreamUri,
        out SecretPlaceholderCheckResult failure,
        out SecretResponseScrubber? responseScrubber,
        IReadOnlyDictionary<string, string>? resolvedSecrets = null) =>
        _owner.TryBuildSubstitutedSecretRequest(
            this, admittedHost, parsed, bufferedBodyBytes, bufferedBodyText, bodyStream, trailingBytes,
            out request, out upstreamUri, out failure, out responseScrubber, resolvedSecrets);

    internal bool IsUnattendedGuarded() => _owner.IsUnattendedGuarded(this);

    internal IReadOnlyList<(byte[] PublicKeyBlob, string Comment)>? ListSshIdentities() => _owner.ListSshIdentities(this);

    internal byte[]? SignSsh(ReadOnlySpan<byte> keyBlob, ReadOnlySpan<byte> data, uint flags) => _owner.SignSsh(this, keyBlob, data, flags);

    public EgressPolicy? Policy => _owner.PolicyOf(this);

    public CancellationToken Cut => CutSource.Token;

    public EgressEnd? End => _owner.EndOf(this);

    /// <summary>
    /// Decides the connection (<see cref="EgressDecision.Decide"/>, with the workspace's open count taken in the same step): null when it
    /// may be dialled, or the refusal, which is recorded. Once per connection.
    /// </summary>
    public EgressAnswer? Admit(EgressKind kind, string host, int port, bool overRate, int maxOpen) =>
        _owner.Admit(this, kind, host, port, overRate, maxOpen);

    /// <summary>
    /// After the dial: <see cref="EgressAnswer.Ok"/>, counted as allowed, when the connection was not cut and its windows still allow it;
    /// otherwise the refusal (<see cref="EgressRefusal.Off"/> when the switch went off, <see cref="EgressRefusal.NoCommand"/> when the last
    /// window closed, or the rule that now refuses it), recorded, and the upstream is not relayed.
    /// </summary>
    public EgressAnswer Open() => _owner.Open(this);

    /// <summary>The dial failed with <paramref name="refusal"/>: recorded, unless the connection was cut meanwhile, which is then the answer.</summary>
    public EgressAnswer Refuse(EgressAnswer refusal) => _owner.Refuse(this, refusal);

    /// <summary>Bytes relayed: <paramref name="up"/> from the workspace, <paramref name="down"/> to it, counted for its open windows.</summary>
    public void Moved(long up, long down) => _owner.Moved(this, up, down);

    /// <summary>The relay ended so, unless a cut already said why.</summary>
    public void Ended(EgressEnd end) => _owner.Ended(this, end);

    /// <summary>
    /// Attaches this connection's Git credential to the broker's upstream request; only for a connection the lease intersection
    /// admitted, and only while it is open and uncut (<see cref="EgressWindows.Sign"/> runs under the gate, atomically with
    /// respect to revocation). False means the fixed GitUnavailable refusal: the caller sends nothing.
    /// </summary>
    internal bool Sign(HttpRequestMessage request) => _owner.Sign(this, request);

    /// <summary>
    /// Records one brokered credentialed attempt for <paramref name="repository"/> (null for a request that names none) and <paramref name="operation"/>, immediately
    /// before the one upstream send (<see cref="EgressWindows.GitUsed"/> re-checks the open windows and their live leases under
    /// the gate, so a request signing could not send records nothing). Called only after <see cref="Open"/> and a true
    /// <see cref="Sign"/>.
    /// </summary>
    internal void GitUsed(string? repository, GitOperation operation) => _owner.GitUsed(this, repository, operation);

    /// <summary>A further connection, for a redirect the broker follows on this one's behalf (<see cref="EgressWindows.RegisterHop"/>).</summary>
    internal EgressConnection RegisterHop() => _owner.RegisterHop(this);

    public void Dispose() => _owner.Detach(this);
}

/// <summary>
/// What one command's connections did: how many were allowed and refused, the bytes each way, and one row per host, port and verdict,
/// at most <see cref="MaxRows"/> of them; <see cref="More"/> counts the rows left out after those. <see cref="GitUses"/> holds the
/// command's credentialed Git attempts, at most <see cref="MaxRows"/> unique entries; <see cref="MoreGitUses"/> counts the entries
/// left out after those. Both default to empty: a record from a build predating them, and a command with none, read the same.
/// </summary>
public sealed record EgressRecord(int Allowed, int Refused, long Up, long Down, IReadOnlyList<EgressRow> Rows, int More,
    IReadOnlyList<GitUse> GitUses = null!, int MoreGitUses = 0)
{
    public const int MaxRows = 32;

    /// <summary>No connection.</summary>
    public static EgressRecord Empty { get; } = new(0, 0, 0, 0, [], 0);

    /// <summary>Never null once built: the caller's list, or an empty one (a default record, and one from a build before these fields).</summary>
    public IReadOnlyList<GitUse> GitUses { get; init; } = GitUses ?? [];

    /// <summary>Whether no connection was made, allowed or refused: such a command leaves no <see cref="NetworkUse"/>.</summary>
    public bool IsEmpty => Allowed + Refused == 0;
}

/// <summary>
/// The connections of a command to one host and port with one verdict (<see cref="EgressAnswer.Ok"/> when allowed): how many, the bytes
/// each way, and <see cref="Cut"/> when one of them was cut while it was relayed (<see cref="EgressEnd.CommandEnded"/> or
/// <see cref="EgressEnd.SwitchedOff"/>). <see cref="Host"/> is in lower case, and null exactly when the verdict is
/// <see cref="EgressRefusal.CarriesKey"/>: that host is never kept.
/// </summary>
public sealed record EgressRow(string? Host, int Port, EgressAnswer Verdict, int Count, long Up, long Down, EgressEnd? Cut)
{
    /// <summary>What the log and the Network line write in place of a name that carries a key.</summary>
    public const string HiddenHost = "(a name carrying a key)";

    /// <summary>
    /// Whether the host must not be written (<see cref="HiddenHost"/> instead): on the verdict, not only on a missing host, so a row built
    /// wrong still never prints a name that carries a key. The one rule for the log and the Network line.
    /// </summary>
    public bool HostHidden => Verdict.Refused == EgressRefusal.CarriesKey || Host is null;
}
