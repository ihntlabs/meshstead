using System.Collections.Frozen;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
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
public sealed class EgressWindows(IEgressPolicySource policies, IEnumerable<IKnownSecrets>? secrets = null, ILogger<EgressWindows>? logger = null, TimeProvider? time = null)
{
    private static readonly FrozenSet<(string Host, int Port)> NoInternalDestinations = FrozenSet<(string Host, int Port)>.Empty;
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Dictionary<string, KeyState> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Unlogged> _unlogged = new(StringComparer.Ordinal);
    private readonly IKnownSecrets[] _secretSources = [.. secrets ?? []];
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
    public async Task<EgressWindow> OpenAsync(string key, OrgId org, RoomId room, CancellationToken ct)
    {
        if (!WorkspaceKey.IsValid(key)) throw new ArgumentException("Not a workspace key.", nameof(key));
        var window = new EgressWindow(this, key, org);
        lock (_gate) StateOf(key).Windows.Add(window);
        EgressPolicy policy;
        IReadOnlyList<string> held;
        try
        {
            policy = await policies.ReadAsync(org, room, ct);
            held = await ReadSecretsAsync(ct);
        }
        catch (Exception e)
        {
            window.Dispose();
            if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
            // The type only: the read goes through every held secret's source, and what a source said is never logged.
            _log.LogWarning("Egress {Workspace}: the network policy could not be read ({Error}), so this command has no network", key, e.GetType().Name);
            return window;
        }
        lock (_gate)
        {
            _secrets = held;
            window.ArriveLocked(policy);
        }
        return window;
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
            and = and is null ? p : new EgressPolicy(and.OrgOn && p.OrgOn);
        }
        return and;
    }

    private static IEnumerable<EgressWindow> OpenWindowsOf(EgressConnection c) => c.Windows.Where(w => !w.ClosedLocked);

    private static EgressAnswer CutAnswer(EgressConnection c) =>
        EgressAnswer.No(c.EndLocked == EgressEnd.SwitchedOff ? EgressRefusal.Off : EgressRefusal.NoCommand);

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
            var verdict = c.CutLocked ? CutAnswer(c) : EgressDecision.Decide(c.Ask, PolicyOfLocked(c), maxOpen, NoInternalDestinations);
            if (verdict is null)
            {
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
            // Checked again after the dial: a cut, or its windows closing or turning off, while it dialled is never relayed.
            var verdict = c.CutLocked ? CutAnswer(c) : EgressDecision.Decide(c.Ask! with { OpenNow = 0 }, PolicyOfLocked(c), 1, NoInternalDestinations);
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
            var verdict = c.CutLocked ? CutAnswer(c) : refusal;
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
            if (c.Stage != Stage.Open) return;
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
                // A connection whose windows are now all closed is cut, while this window still counts it, so its record says so.
                foreach (var connection in state.Live)
                    if (connection.Windows.All(w => w == window || w.ClosedLocked)) CutLocked(connection, EgressEnd.CommandEnded, cancel);
            }
            record = window.CloseLocked();
            PruneLocked(window.Key);
        }
        CancelAll(cancel);
        LogRecord(window.Key, record);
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
        if (c.Stage == Stage.Open)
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
    private EgressPolicy? _read;
    private bool _off;
    private int _allowed, _refused;
    private long _up, _down;
    private EgressRecord? _final;

    internal EgressWindow(EgressWindows owner, string key, OrgId org) => (_owner, Key, Org) = (owner, key, org);

    public string Key { get; }

    internal OrgId Org { get; }

    public EgressPolicy Policy => _owner.PolicyOf(this);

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

    internal void TurnOffLocked() => _off = true;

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
        [.. _order.Select(r => new EgressRow(r.Host, r.Port, r.Verdict, r.Count, r.Up, r.Down, r.Cut))], _leftOut.Count);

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

    internal EgressWindows.Stage Stage { get; set; }

    internal EgressAsk? Ask { get; set; }

    /// <summary>The host as its record rows keep it: lower case, or null for a name carrying a key, which is never kept.</summary>
    internal string? RowHost { get; set; }

    internal bool CutLocked { get; set; }

    internal EgressEnd? EndLocked { get; set; }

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

    public void Dispose() => _owner.Detach(this);
}

/// <summary>
/// What one command's connections did: how many were allowed and refused, the bytes each way, and one row per host, port and verdict,
/// at most <see cref="MaxRows"/> of them; <see cref="More"/> counts the rows left out after those.
/// </summary>
public sealed record EgressRecord(int Allowed, int Refused, long Up, long Down, IReadOnlyList<EgressRow> Rows, int More)
{
    public const int MaxRows = 32;

    /// <summary>No connection.</summary>
    public static EgressRecord Empty { get; } = new(0, 0, 0, 0, [], 0);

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
