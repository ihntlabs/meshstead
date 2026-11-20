using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Handler.Abstractions;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The real engine, with every call the service makes on it written down in the order it was made: each sub-client is a
/// <see cref="Recorded{T}"/> proxy, so a call the code adds, drops or moves (a read as much as a write) changes the record.
/// The record is <see cref="CallLog.Text"/>, compared byte for byte with a golden file by <c>ClientCallGoldenTests</c>.
/// </summary>
public sealed class RecordingDockerClient : IDockerClient
{
    private readonly IDockerClient _inner;

    public RecordingDockerClient(IDockerClient inner, CallLog log)
    {
        _inner = inner;
        Log = log;
        Containers = Recorded<IContainerOperations>.Wrap(inner.Containers, log, "containers");
        Exec = Recorded<IExecOperations>.Wrap(inner.Exec, log, "exec");
        Images = Recorded<IImageOperations>.Wrap(inner.Images, log, "images");
        Networks = Recorded<INetworkOperations>.Wrap(inner.Networks, log, "networks");
        Volumes = Recorded<IVolumeOperations>.Wrap(inner.Volumes, log, "volumes");
        Secrets = Recorded<ISecretsOperations>.Wrap(inner.Secrets, log, "secrets");
        Swarm = Recorded<ISwarmOperations>.Wrap(inner.Swarm, log, "swarm");
        Tasks = Recorded<ITasksOperations>.Wrap(inner.Tasks, log, "tasks");
        System = Recorded<ISystemOperations>.Wrap(inner.System, log, "system");
        Plugin = Recorded<IPluginOperations>.Wrap(inner.Plugin, log, "plugin");
        Configs = Recorded<IConfigOperations>.Wrap(inner.Configs, log, "configs");
        Distribution = Recorded<IDistributionOperations>.Wrap(inner.Distribution, log, "distribution");
    }

    public CallLog Log { get; }

    public ResolvedClientOptions Options => _inner.Options;
    public IContainerOperations Containers { get; }
    public IExecOperations Exec { get; }
    public IImageOperations Images { get; }
    public INetworkOperations Networks { get; }
    public IVolumeOperations Volumes { get; }
    public ISecretsOperations Secrets { get; }
    public ISwarmOperations Swarm { get; }
    public ITasksOperations Tasks { get; }
    public ISystemOperations System { get; }
    public IPluginOperations Plugin { get; }
    public IConfigOperations Configs { get; }
    public IDistributionOperations Distribution { get; }

    /// <summary>The fixture owns the inner client.</summary>
    public void Dispose() { }
}

/// <summary>
/// Passes every call on to the real sub-client and writes it down: the line is taken when the call is made (so the record is in
/// call order whatever order the calls end in), and its outcome is filled in when it ends, before the caller sees the answer.
/// </summary>
public class Recorded<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private CallLog _log = null!;
    private string _area = "";

    public static T Wrap(T inner, CallLog log, string area)
    {
        var proxy = Create<T, Recorded<T>>();
        var self = (Recorded<T>)(object)proxy;
        self._inner = inner;
        self._log = log;
        self._area = area;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var entry = _log.Begin(_area, method!, args ?? []);
        object? result;
        try
        {
            result = method!.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            _log.End(entry, null, e.InnerException);
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
        if (result is Task task)
            // Synchronously, as the task completes: registered before the caller's own await, so it runs first.
            task.ContinueWith(t => _log.End(entry, ResultOf(t), t.Exception?.InnerException ?? (t.IsCanceled ? new OperationCanceledException() : null)),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else
            _log.End(entry, result, null);
        return result;
    }

    private static object? ResultOf(Task t)
    {
        if (t.Status != global::System.Threading.Tasks.TaskStatus.RanToCompletion) return null;
        var type = t.GetType();
        return type.IsGenericType ? type.GetProperty(nameof(Task<int>.Result))!.GetValue(t) : null;
    }
}

/// <summary>
/// The calls of one test, one line each: <c>area.Method(arguments) -&gt; outcome</c>, with every name a run makes up normalised so the
/// text is the same on every run and every machine. What is normalised:
/// <list type="bullet">
/// <item>the test's prefix (<c>mstest-...</c>) is <c>&lt;prefix&gt;</c>; the image the fixture built is <c>&lt;image&gt;</c>; the egress folder is
/// <c>&lt;egress&gt;</c>; the folder the seccomp profile is written to (the engine socket's) is <c>&lt;shared&gt;</c>;</item>
/// <item>a workspace key is the alias the test gave it (<see cref="Alias"/>), else <c>&lt;p1&gt;</c>, <c>&lt;r1&gt;</c>, <c>&lt;s1&gt;</c> by first sight;</item>
/// <item>a helper's random suffix is <c>&lt;guid&gt;</c>; a container id is <c>@</c> and the name it was learned with (create, inspect or list),
/// with <c>#n</c> for the n-th container of that name; an exec id is <c>x1</c>, <c>x2</c> ... in the order they were made;</item>
/// <item>a time handed to <c>timeout</c> under a minute (<c>29.981s</c>, what is left of a scenario's 60 s request) is <c>&lt;t&lt;60&gt;s</c>; any other
/// time is written as it is, so a command handed the request's whole timeout in place of what is left of it shows; a string longer than 100
/// characters is <c>&lt;text #&lt;8 hex of its SHA-256&gt;&gt;</c>;</item>
/// <item>a call's cancellation token is <c>~</c> when it can be cancelled (a bound, or the request's) and <c>-</c> when it cannot
/// (<see cref="CancellationToken.None"/>, or none passed): an engine call that loses its bound shows;</item>
/// <item>a container create shows its key fields (its CPU limit among them, which the host's cgroup delegation decides), whether its network
/// socket's folder (the bind at <c>/run/meshstead</c>) already holds the socket when the create is asked (<c>socket=yes|no</c>, <c>-</c> without
/// that bind), and <c>#</c> 8 hex of the SHA-256 of all of its normalised parameters;</item>
/// <item>an exec inspect that answered <c>running</c> and is asked again at once is a poll: the repeat is folded into its line.</item>
/// </list>
/// What is never logged: process lists, stats values and stream contents, which change from run to run.
/// </summary>
public sealed partial class CallLog
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly List<(string Value, string Alias)> _literals = [];
    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _generations = new(StringComparer.Ordinal);
    private int _execs;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    /// <summary>The record is read by people: <c>&lt;</c> and <c>&gt;</c> as they are, not escaped.</summary>
    private static readonly JsonSerializerOptions Written = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Replaces the exact text <paramref name="value"/> wherever it appears (an image name, a folder).</summary>
    public CallLog Literal(string value, string alias)
    {
        lock (_gate) _literals.Add((value, alias));
        return this;
    }

    /// <summary>Gives a workspace key its name in the record, so a scenario with several keys reads the same whatever their random ids.</summary>
    public CallLog Alias(string key, string alias)
    {
        lock (_gate) _keys[key] = alias;
        return this;
    }

    /// <summary>A heading in the record, between the calls of one step of a scenario and the next.</summary>
    public void Section(string title)
    {
        lock (_gate) _entries.Add(new Entry("== " + title) { IsSection = true });
    }

    public string Text()
    {
        lock (_gate)
        {
            var text = new StringBuilder();
            foreach (var e in _entries)
                text.Append(e.Call).Append(e.IsSection ? "" : " -> " + (e.Outcome ?? "(no answer yet)")).Append('\n');
            return text.ToString();
        }
    }

    internal Entry Begin(string area, MethodInfo method, object?[] args)
    {
        lock (_gate)
        {
            var call = $"{area}.{method.Name}({string.Join(", ", args.Where(Shown).Select(Argument))})";
            // A poll: the same exec inspect again, right after one that answered running.
            if (method.Name == nameof(IExecOperations.InspectContainerExecAsync) && _entries.Count > 0
                && _entries[^1] is { Outcome: "running" } last && last.Call == call)
                return last;
            var entry = new Entry(call) { Creates = args.OfType<CreateContainerParameters>().FirstOrDefault()?.Name };
            _entries.Add(entry);
            return entry;
        }
    }

    internal void End(Entry entry, object? result, Exception? error)
    {
        lock (_gate)
        {
            // A create's id is learned with the name it was asked for.
            if (error is null && result is CreateContainerResponse created) Learn(created.ID, entry.Creates);
            entry.Outcome = error is not null ? Failure(error) : Outcome(result);
        }
    }

    private static bool Shown(object? arg) => arg is not (IProgress<ContainerStatsResponse> or IProgress<JSONMessage>);

    private static string Failure(Exception e) => e switch
    {
        DockerContainerNotFoundException or DockerImageNotFoundException => "not found",
        DockerApiException { StatusCode: global::System.Net.HttpStatusCode.NotFound } => "not found",
        DockerApiException api => $"error {(int)api.StatusCode}",
        OperationCanceledException => "cancelled",
        _ => e.GetType().Name,
    };

    private string Outcome(object? result)
    {
        switch (result)
        {
            case null:
                return "ok";
            case ContainerInspectResponse inspect:
                Learn(inspect.ID, inspect.Name);
                return inspect.State?.Status ?? "no state";
            case CreateContainerResponse created:
                return _ids.GetValueOrDefault(created.ID ?? "", "<unknown id>");
            case IEnumerable<ContainerListResponse> listed:
                var rows = new List<string>();
                foreach (var c in listed)
                {
                    var name = c.Names?.FirstOrDefault() ?? "";
                    Learn(c.ID, name);
                    rows.Add($"{Text(name.TrimStart('/'))}:{c.State}");
                }
                rows.Sort(StringComparer.Ordinal);
                return "[" + string.Join(", ", rows) + "]";
            case ContainerExecCreateResponse exec:
                _ids[exec.ID] = "x" + ++_execs;
                return _ids[exec.ID];
            case ContainerExecInspectResponse execInspect:
                return execInspect.Running ? "running" : $"exit {execInspect.ExitCode}";
            case ContainerWaitResponse waited:
                return $"exit {waited.StatusCode}";
            case VolumesListResponse volumes:
                var names = (volumes.Volumes ?? []).Select(v => Text(v.Name)).ToList();
                names.Sort(StringComparer.Ordinal);
                return "[" + string.Join(", ", names) + "]";
            case MultiplexedStream:
                return "stream";
            default:
                return "ok";
        }
    }

    private void Learn(string? id, string? name)
    {
        if (string.IsNullOrEmpty(id) || _ids.ContainsKey(id)) return;
        var normal = Text((name ?? "").TrimStart('/'));
        var generation = _generations[normal] = _generations.GetValueOrDefault(normal) + 1;
        _ids[id] = "@" + normal + (generation == 1 ? "" : "#" + generation);
    }

    private string Argument(object? arg) => arg switch
    {
        null => "null",
        string s => Text(s),
        bool or int or long => Convert.ToString(arg, global::System.Globalization.CultureInfo.InvariantCulture)!,
        CancellationToken token => token.CanBeCanceled ? "~" : "-",
        CreateContainerParameters create => Create(create),
        _ => Node(arg),
    };

    /// <summary>A container create: its key fields, then a hash of everything it asked for.</summary>
    private string Create(CreateContainerParameters p)
    {
        var host = p.HostConfig;
        var mounts = string.Join(" ", (host?.Mounts ?? []).Select(m => $"{m.Type}:{Text(m.Source ?? "")}:{m.Target}:{(m.ReadOnly == true ? "ro" : "rw")}"));
        var labels = p.Labels ?? new Dictionary<string, string>();
        var fields = new[]
        {
            Text(p.Name ?? ""),
            "image=" + Text(p.Image ?? ""),
            "role=" + (labels.TryGetValue(SealFlags.RoleLabel, out var role) ? role : "-"),
            "user=" + (p.User ?? "-"),
            "cmd=" + string.Join(" ", (p.Cmd ?? []).Select(Text)),
            "ro=" + (host?.ReadonlyRootfs.ToString() ?? "-"),
            "net=" + (host?.NetworkMode ?? "-"),
            "cpus=" + (host?.NanoCPUs.ToString(global::System.Globalization.CultureInfo.InvariantCulture) ?? "-"),
            "mounts=[" + mounts + "]",
            "socket=" + SocketThere(host?.Mounts),
            "#" + Hash(Node(p)),
        };
        return string.Join(" ", fields);
    }

    /// <summary>Where the network socket's folder is bound in a machine (<c>SealFlags.EgressPath</c>).</summary>
    private const string EgressTarget = "/run/meshstead";

    /// <summary>
    /// Whether the folder bound at <see cref="EgressTarget"/> holds anything as the create is asked: the folder holds the key's socket only,
    /// and is made with it. <c>-</c> for a container without that bind (a scratch machine, a helper).
    /// </summary>
    private static string SocketThere(IEnumerable<Mount>? mounts)
    {
        var folder = mounts?.FirstOrDefault(m => m.Target == EgressTarget)?.Source;
        if (folder is null) return "-";
        return Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any() ? "yes" : "no";
    }

    /// <summary>An argument object as compact JSON, with every string in it normalised.</summary>
    private string Node(object arg)
    {
        var node = JsonSerializer.SerializeToNode(arg, arg.GetType(), Json);
        return node is null ? "null" : Normalise(node)?.ToJsonString(Written) ?? "null";
    }

    private JsonNode? Normalise(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (name, value) in o) copy[Text(name)] = value is null ? null : Normalise(value);
                return copy;
            case JsonArray a:
                var items = new JsonArray();
                foreach (var value in a) items.Add(value is null ? null : Normalise(value));
                return items;
            case JsonValue v when v.TryGetValue<string>(out var s):
                return JsonValue.Create(Text(s));
            default:
                return node.DeepClone();
        }
    }

    [GeneratedRegex(@"^[0-9a-f]{64}\z")]
    private static partial Regex Id();
    [GeneratedRegex(@"mstest-[0-9a-f]{8}")]
    private static partial Regex Prefix();
    [GeneratedRegex(@"/tmp/mseg-[0-9a-f]{12}")]
    private static partial Regex EgressFolder();
    [GeneratedRegex(@"(-helper-(?:p-[0-9a-f]{32}-[a-z][a-z0-9-]*?|r-[0-9a-f]{32}|s-[0-9a-f]{32}))-[0-9a-f]{32}(?![0-9a-f])")]
    private static partial Regex HelperSuffix();
    [GeneratedRegex(@"(?<![0-9a-z])(p-[0-9a-f]{32}-[a-z](?:[a-z0-9]|-(?=[a-z0-9]))*|r-[0-9a-f]{32}|s-[0-9a-f]{32})(?![0-9a-f])")]
    private static partial Regex Key();
    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?s\z")]
    private static partial Regex Seconds();

    /// <summary>One string, normalised (see the class).</summary>
    private string Text(string s)
    {
        if (Id().IsMatch(s)) return _ids.GetValueOrDefault(s, "<unknown id>");
        if (Seconds().IsMatch(s))
            return double.Parse(s[..^1], global::System.Globalization.CultureInfo.InvariantCulture) is > 0 and < 60 ? "<t<60>s" : s;
        foreach (var (value, alias) in _literals) s = s.Replace(value, alias, StringComparison.Ordinal);
        s = Prefix().Replace(s, "<prefix>");
        s = EgressFolder().Replace(s, "<egress>");
        s = HelperSuffix().Replace(s, "$1-<guid>");
        s = Key().Replace(s, m => KeyAlias(m.Value));
        return s.Length > 100 ? $"<text #{Hash(s)}>" : s;
    }

    private string KeyAlias(string key)
    {
        if (_keys.TryGetValue(key, out var alias)) return alias;
        var kind = key[0];
        var n = _keys.Values.Count(a => a.Length > 1 && a[1] == kind && a.EndsWith('>') && int.TryParse(a[2..^1], out _)) + 1;
        return _keys[key] = $"<{kind}{n}>";
    }

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..8];

    public sealed class Entry(string call)
    {
        public string Call { get; } = call;
        public string? Outcome { get; set; }
        /// <summary>For a container create: the name it asked for, which its id is learned with.</summary>
        public string? Creates { get; init; }
        public bool IsSection { get; init; }
    }
}
