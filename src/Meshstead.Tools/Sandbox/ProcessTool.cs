using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JasperFx;
using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Tools;

/// <summary>
/// <c>process</c>: manages persistent background processes (dev servers, long builds, watchers) in the
/// turn's workspace. Supports <c>start</c>, <c>list</c>, <c>status</c>, <c>logs</c>, <c>send_input</c>,
/// <c>kill</c>, and <c>notify_on_complete</c>.
/// </summary>
public sealed partial class ProcessTool : ITool
{
    public const string Name = "process";
    private const string ActionProperty = "action";
    private const string CommandProperty = "command";
    private const string IdProperty = "id";
    private const string NameProperty = "name";
    private const string InputProperty = "input";
    private const string AppendNewlineProperty = "append_newline";
    private const string TailLinesProperty = "tail_lines";
    private const string NotifyOnCompleteProperty = "notify_on_complete";
    private const int DefaultTailLines = 100;
    private const int MaxTailLines = 1_000;

    [GeneratedRegex(@"^p-[0-9a-f]{12}\z")]
    private static partial Regex ValidIdRegex();

    public ToolDefinition Definition { get; } = new(
        Name,
        "Manages persistent background processes (dev servers, watchers, long builds) in this conversation's workspace. "
        + "Actions: \"start\" (runs \"command\" in the background and returns its id; set \"notify_on_complete\": true to be woken when it exits), "
        + "\"list\" (lists workspace processes), \"status\" / \"logs\" (checks status and recent stdout/stderr for \"id\"), "
        + "\"send_input\" (writes \"input\" to stdin of \"id\"), and \"kill\" (stops \"id\").",
        """{"type":"object","properties":{"action":{"type":"string","enum":["start","list","status","logs","send_input","kill"],"description":"Operation to perform."},"command":{"type":"string","description":"Bash command to run in the background (for action 'start')."},"name":{"type":"string","description":"Optional short label for the process (for action 'start')."},"id":{"type":"string","description":"Process id returned by 'start' or 'list' (for status, logs, send_input, kill)."},"input":{"type":"string","description":"Text to send to the process's stdin (for action 'send_input')."},"append_newline":{"type":"boolean","description":"Append a newline after 'input'. Defaults to true."},"tail_lines":{"type":"integer","minimum":1,"maximum":1000,"description":"Number of trailing log lines to return for status/logs. Defaults to 100."},"notify_on_complete":{"type":"boolean","description":"When true on 'start', automatically notify and wake you when the process finishes."},"secrets":{"type":"array","items":{"type":"string"},"description":"Optional saved secret names (for action 'start' in a private chat)."}},"required":["action"]}""",
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: ToolGroups.Workspace);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, out var ask, out var error)) return ApprovalNeed.Fails(error);
        if (ask.Action is "list" or "status" or "logs") return null;

        if (await Workspaces.GuardAsync(ctx, services, ct) is { } refused) return refused;
        if (ask.Action == "start")
            return await CommandRun.ApproveWithSecretsAsync(ctx, services, ask.Command!, DangerousCommands.Check(ask.Command!), ask.Secrets, "any command", ct);

        return null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, out var ask, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var workspace = Workspaces.For(ctx);
        var visibility = Visibility.Of(workspace.Scope);
        var sandbox = services.GetRequiredService<ISandboxClient>();

        return ask.Action switch
        {
            "start" => await StartAsync(ask, ctx, workspace, visibility, sandbox, services, ct),
            "list" => await ListAsync(workspace, visibility, sandbox, ct),
            "status" or "logs" => await StatusOrLogsAsync(ask, workspace, visibility, sandbox, services, ct),
            "send_input" => await SendInputAsync(ask, workspace, visibility, sandbox, ct),
            "kill" => await KillAsync(ask, workspace, visibility, sandbox, services, ct),
            _ => ToolResult.Fail($"Unknown action \"{ask.Action}\".", visibility),
        };
    }

    private static async Task<ToolResult> StartAsync(
        Asked ask,
        TurnContext ctx,
        Workspace workspace,
        Visibility visibility,
        ISandboxClient sandbox,
        IServiceProvider services,
        CancellationToken ct)
    {
        IReadOnlyDictionary<string, string>? secretEnv = null;
        IReadOnlyList<string> rawSecrets = [];
        IReadOnlyList<string> legacySshKeyVars = [];
        IReadOnlyList<BrokeredSshKey> brokeredSshKeys = [];
        SshAgentLease? sshAgentLease = null;
        SecretInjectionLease? secretInjectionLease = null;
        if (ask.Secrets.Count > 0)
        {
            var own = workspace.Scope.Kind == ScopeKind.Person && ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker);
            if (!own) return ToolResult.Fail(CommandRun.SharedRoomSecretsRefusal, visibility);
            var resolved = await services.GetRequiredService<UserSecretStore>()
                .ResolveCommandSecretsAsync(ctx.Org, ctx.Speaker, ask.Secrets, ct);
            if (resolved.MissingName is not null)
            {
                resolved.Dispose();
                return ToolResult.Fail($"Saved secret \"{resolved.MissingName}\" could not be read. Check Settings → Secrets.", visibility);
            }
            secretEnv = resolved.Env;
            rawSecrets = resolved.RawSecrets;
            legacySshKeyVars = resolved.LegacySshKeyEnvVars;
            brokeredSshKeys = resolved.BrokeredSshKeys;
            sshAgentLease = resolved.SshAgentLease;
            secretInjectionLease = resolved.SecretInjectionLease;
        }
        var sshConfig = await CommandRun.BuildSshConfigForCommandAsync(ctx, services, secretEnv, legacySshKeyVars, brokeredSshKeys, ct);
        var scopedCommand = CommandRun.ApplyWorkspaceSubdir(ask.Command!, ctx);
        var effectiveCommand = CommandRun.WrapWithSshKeys(scopedCommand, legacySshKeyVars, sshConfig, sshAgentLease?.VirtualHost, brokeredSshKeys);

        var firstChange = await Workspaces.NoteChangeAsync(ctx, workspace, services, ct);
        StartProcessResult? started = null;
        EgressWindow? window = null;
        try
        {
            var windows = services.GetRequiredService<EgressWindows>();
            var broker = services.GetRequiredService<Git.IGitBrokerAccess>();
            var ownedLease = sshAgentLease;
            sshAgentLease = null;
            var ownedSecretLease = secretInjectionLease;
            secretInjectionLease = null;
            window = await windows.OpenAsync(workspace.Key, ctx.Org, ctx.Room, ct2 => broker.ResolveAsync(ctx, ct2), ownedLease, ct, secretInjection: ownedSecretLease);
            var transports = window.GitTransports;
            started = await sandbox.StartProcessAsync(
                workspace.Key,
                new StartProcessRequest(
                    effectiveCommand,
                    ask.Name,
                    CheckpointId.ForTurn(ctx.Turn.Value),
                    GitTransports: transports.Count > 0 ? transports : null,
                    SecretEnvironment: secretEnv is { Count: > 0 } ? secretEnv : null),
                ct);
            if (started.Process.Status == BackgroundProcessStatuses.Running
                && services.GetService<BackgroundProcessEgressTracker>() is { } tracker)
            {
                tracker.Track(workspace.Key, started.Process.Id, window, ctx, workspace);
                window = null;
            }
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }
        finally
        {
            sshAgentLease?.Dispose();
            secretInjectionLease?.Dispose();
            window?.Dispose();
            await Workspaces.NoteCallEndedAsync(ctx, workspace, started?.Checkpoint, firstChange, services);
        }

        var proc = started.Process;
        if (ask.NotifyOnComplete)
        {
            var watchId = BackgroundProcessWatch.IdFor(workspace.Key, proc.Id);
            var clock = services.GetRequiredService<TimeProvider>();
            var watch = new BackgroundProcessWatch
            {
                Id = watchId,
                ProcessId = proc.Id,
                WorkspaceKey = workspace.Key,
                Name = proc.Name,
                CommandSummary = TruncateCommand(ScrubRaw(ask.Command!, rawSecrets)),
                OrgId = ctx.Org.Value,
                RoomId = ctx.Room.Value,
                ThreadId = ctx.Thread.Value,
                AgentId = ctx.Agent.Value,
                SpeakerId = ctx.Speaker.Value,
                StartedAt = proc.StartedAt ?? clock.GetUtcNow(),
                Status = BackgroundProcessWatchStatus.Watching,
            };
            var store = services.GetRequiredService<IDocumentStore>();
            var committed = false;
            if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
            {
                await using var outboxScope = scopeFactory.CreateAsyncScope();
                if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
                {
                    await using var session = store.LightweightSession();
                    outbox.Enroll(session);
                    session.Store(watch);
                    await outbox.ScheduleAsync(new CheckBackgroundProcess(watchId), TimeSpan.FromSeconds(3));
                    await session.SaveChangesAsync(ct);
                    committed = true;
                }
            }
            if (!committed)
            {
                await using var session = store.LightweightSession();
                session.Store(watch);
                await session.SaveChangesAsync(ct);
                var bus = services.GetRequiredService<IMessageBus>();
                await bus.ScheduleAsync(new CheckBackgroundProcess(watchId), TimeSpan.FromSeconds(3));
            }
            if (services.GetService<IThreadActivityNotifier>() is { } notifier)
                await notifier.ActivityChangedAsync(ctx.Thread.Value, ctx.Room.Value, ct);
        }

        var sb = new StringBuilder();
        sb.Append($"Started background process {proc.Id}");
        if (!string.IsNullOrWhiteSpace(proc.Name)) sb.Append($" ({proc.Name})");
        if (proc.Pid is { } pid) sb.Append($", pid {pid.ToString(CultureInfo.InvariantCulture)}");
        sb.Append($", status: {proc.Status}");
        if (proc.ExitCode is { } code) sb.Append($" (exit {code.ToString(CultureInfo.InvariantCulture)})");
        sb.Append('.');
        if (ask.NotifyOnComplete) sb.Append(" Completion notification is armed.");
        if (CommandRun.UndoNote(started.Checkpoint) is { } note) sb.Append('\n').Append(note);
        return ToolResult.Ok(sb.ToString(), visibility);
    }

    private static async Task<ToolResult> ListAsync(Workspace workspace, Visibility visibility, ISandboxClient sandbox, CancellationToken ct)
    {
        ProcessListResult listed;
        try
        {
            listed = await sandbox.ListProcessesAsync(workspace.Key, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }

        if (listed.Processes.Count == 0)
            return ToolResult.Ok("No background processes found in this workspace.", visibility);

        var sb = new StringBuilder();
        foreach (var p in listed.Processes)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(p.Id);
            if (!string.IsNullOrWhiteSpace(p.Name)) sb.Append(" (").Append(p.Name).Append(')');
            sb.Append("  status=").Append(p.Status);
            if (p.Pid is { } pid) sb.Append("  pid=").Append(pid.ToString(CultureInfo.InvariantCulture));
            if (p.ExitCode is { } exit) sb.Append("  exit=").Append(exit.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(p.Command)) sb.Append("  cmd=").Append(TruncateCommand(p.Command));
        }
        return ToolResult.Ok(sb.ToString(), visibility);
    }

    private static async Task<ToolResult> StatusOrLogsAsync(Asked ask, Workspace workspace, Visibility visibility, ISandboxClient sandbox, IServiceProvider services, CancellationToken ct)
    {
        ProcessLogsResult? logs;
        try
        {
            logs = await sandbox.GetProcessAsync(workspace.Key, ask.Id!, ask.TailLines, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }

        if (logs is null)
        {
            if (services.GetService<BackgroundProcessEgressTracker>() is { } tracker)
                await tracker.ReleaseAsync(workspace.Key, ask.Id!);
            return ToolResult.Fail($"There is no background process with id {ask.Id}.", visibility);
        }

        var p = logs.Process;
        if (p.Status != BackgroundProcessStatuses.Running
            && services.GetService<BackgroundProcessEgressTracker>() is { } doneTracker)
        {
            await doneTracker.ReleaseAsync(workspace.Key, ask.Id!);
        }

        var held = await LoadHeldSecretsAsync(services);
        var cleanCmd = string.IsNullOrWhiteSpace(p.Command) ? "" : CleanSecrets(TruncateCommand(p.Command), held);
        var cleanStdout = CleanSecrets(logs.Stdout, held);
        var cleanStderr = CleanSecrets(logs.Stderr, held);

        var sb = new StringBuilder();
        sb.Append(p.Id);
        if (!string.IsNullOrWhiteSpace(p.Name)) sb.Append(" (").Append(p.Name).Append(')');
        sb.Append("  status=").Append(p.Status);
        if (p.Pid is { } pid) sb.Append("  pid=").Append(pid.ToString(CultureInfo.InvariantCulture));
        if (p.ExitCode is { } exit) sb.Append("  exit=").Append(exit.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(cleanCmd)) sb.Append("\ncommand: ").Append(cleanCmd);
        if (!string.IsNullOrEmpty(cleanStdout)) sb.Append("\n[stdout]\n").Append(cleanStdout);
        if (!string.IsNullOrEmpty(cleanStderr)) sb.Append("\n[stderr]\n").Append(cleanStderr);
        if (string.IsNullOrEmpty(cleanStdout) && string.IsNullOrEmpty(cleanStderr)) sb.Append("\n(no output yet)");
        if (logs.Truncated) sb.Append("\n[log output truncated]");
        return ToolResult.Ok(sb.ToString(), visibility);
    }

    private static async Task<HeldSecrets?> LoadHeldSecretsAsync(IServiceProvider services)
    {
        try
        {
            var sources = services.GetServices<IKnownSecrets>();
            var listed = new List<string>();
            foreach (var source in sources)
                listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            return HeldSecrets.Of(listed);
        }
        catch
        {
            return null;
        }
    }

    private static string CleanSecrets(string? text, HeldSecrets? held)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (held is null) return SecretForms.Unchecked;
        return AnswerText.Clean(text, held, out _, out _);
    }

    private static async Task<ToolResult> SendInputAsync(Asked ask, Workspace workspace, Visibility visibility, ISandboxClient sandbox, CancellationToken ct)
    {
        var payload = ask.AppendNewline ? ask.Input! + "\n" : ask.Input!;
        bool sent;
        try
        {
            sent = await sandbox.SendProcessInputAsync(workspace.Key, ask.Id!, new ProcessInputRequest(payload), ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }

        return sent
            ? ToolResult.Ok($"Sent input to process {ask.Id}.", visibility)
            : ToolResult.Fail($"There is no background process with id {ask.Id}.", visibility);
    }

    private static async Task<ToolResult> KillAsync(
        Asked ask,
        Workspace workspace,
        Visibility visibility,
        ISandboxClient sandbox,
        IServiceProvider services,
        CancellationToken ct)
    {
        BackgroundProcessInfo? info;
        try
        {
            info = await sandbox.KillProcessAsync(workspace.Key, ask.Id!, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return ToolResult.Fail(e.Message, visibility);
        }

        if (info is null)
            return ToolResult.Fail($"There is no background process with id {ask.Id}.", visibility);

        if (services.GetService<BackgroundProcessEgressTracker>() is { } tracker)
            await tracker.ReleaseAsync(workspace.Key, ask.Id!);

        // Cancel any pending watch so an explicitly killed process does not later wake the agent.
        var cancelledWatch = false;
        Guid? watchThreadId = null;
        Guid? watchRoomId = null;
        if (services.GetService<IDocumentStore>() is { } store)
        {
            var watchId = BackgroundProcessWatch.IdFor(workspace.Key, ask.Id!);
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await using var session = store.LightweightSession();
                var watch = await session.LoadAsync<BackgroundProcessWatch>(watchId, ct);
                if (watch is not { Status: BackgroundProcessWatchStatus.Watching }) break;
                watch.Status = BackgroundProcessWatchStatus.Cancelled;
                watch.CompletedAt = now;
                session.Store(watch);
                try
                {
                    await session.SaveChangesAsync(ct);
                    cancelledWatch = true;
                    watchThreadId = watch.ThreadId;
                    watchRoomId = watch.RoomId;
                    break;
                }
                catch (ConcurrencyException) when (attempt < 2)
                {
                }
                catch (ConcurrencyException ex)
                {
                    services.GetService<ILogger<ProcessTool>>()?.LogWarning(ex,
                        "Could not cancel background process watch {WatchId} due to concurrent update after 3 attempts.", watchId);
                }
            }
        }
        if (cancelledWatch && watchThreadId is { } tid && watchRoomId is { } rid
            && services.GetService<IThreadActivityNotifier>() is { } notifier)
        {
            await notifier.ActivityChangedAsync(tid, rid, ct);
        }

        var exitNote = info.ExitCode is { } exit ? $" (exit {exit.ToString(CultureInfo.InvariantCulture)})" : "";
        return ToolResult.Ok($"Process {info.Id} is now {info.Status}{exitNote}.", visibility);
    }

    private static string TruncateCommand(string command)
    {
        var single = command.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= 200 ? single : single[..200] + "...";
    }

    private static string ScrubRaw(string text, IReadOnlyList<string> rawSecrets)
    {
        if (string.IsNullOrEmpty(text) || rawSecrets.Count == 0) return text;
        var scrubbed = text;
        foreach (var raw in rawSecrets)
        {
            if (raw.Length >= 4)
                scrubbed = scrubbed.Replace(raw, "[redacted]", StringComparison.Ordinal);
        }
        return scrubbed;
    }

    private sealed record Asked(
        string Action,
        string? Command,
        string? Name,
        string? Id,
        string? Input,
        bool AppendNewline,
        int TailLines,
        bool NotifyOnComplete,
        IReadOnlyList<string> Secrets);

    private static bool TryRead(ToolCall call, out Asked ask, out string error)
    {
        ask = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }

        var action = CommandRun.Text(root, ActionProperty);
        if (action is not ("start" or "list" or "status" or "logs" or "send_input" or "kill"))
        {
            error = $"\"{ActionProperty}\" must be one of start, list, status, logs, send_input, or kill.";
            return false;
        }

        string? command = null;
        string? name = null;
        string? id = null;
        string? input = null;
        var appendNewline = true;
        var tailLines = DefaultTailLines;
        var notifyOnComplete = false;
        IReadOnlyList<string> secrets = [];

        if (action == "start")
        {
            command = CommandRun.Text(root, CommandProperty);
            if (command is null)
            {
                error = $"Give the command to run in \"{CommandProperty}\".";
                return false;
            }
            if (WriteFileTool.HoldsHidden(command))
            {
                error = WriteFileTool.MaskedContent;
                return false;
            }
            if (CommandRun.OverBytes(command, SandboxLimits.MaxCommandBytes))
            {
                error = $"The command is over {CommandRun.Bytes(SandboxLimits.MaxCommandBytes)} bytes.";
                return false;
            }
            if (root.TryGetProperty(NameProperty, out var nameEl) && nameEl.ValueKind != JsonValueKind.Null)
            {
                if (nameEl.ValueKind != JsonValueKind.String)
                {
                    error = $"\"{NameProperty}\" must be text.";
                    return false;
                }
                name = nameEl.GetString()?.Trim();
                if (string.IsNullOrEmpty(name)) name = null;
                else if (name.Length > 100 || name.Contains('\0', StringComparison.Ordinal))
                {
                    error = $"\"{NameProperty}\" must be at most 100 characters.";
                    return false;
                }
            }
            if (!TryBool(root, NotifyOnCompleteProperty, false, out notifyOnComplete, out error)) return false;
            if (!CommandRun.TryReadSecrets(root, out secrets, out error)) return false;
        }
        else if (action is "status" or "logs" or "send_input" or "kill")
        {
            id = CommandRun.Text(root, IdProperty);
            if (id is null || !ValidIdRegex().IsMatch(id))
            {
                error = $"Give a valid process id in \"{IdProperty}\".";
                return false;
            }
            if (action is "status" or "logs"
                && !FileRun.TryWholeNumber(root, TailLinesProperty, 1, MaxTailLines, DefaultTailLines, out tailLines))
            {
                error = $"\"{TailLinesProperty}\" must be from 1 to {CommandRun.Bytes(MaxTailLines)}.";
                return false;
            }
            if (action == "send_input")
            {
                if (!root.TryGetProperty(InputProperty, out var inputEl) || inputEl.ValueKind != JsonValueKind.String)
                {
                    error = $"Give the input text in \"{InputProperty}\".";
                    return false;
                }
                input = inputEl.GetString()!;
                if (WriteFileTool.HoldsHidden(input))
                {
                    error = WriteFileTool.MaskedContent;
                    return false;
                }
                if (CommandRun.OverBytes(input, SandboxLimits.MaxStdinBytes))
                {
                    error = $"The input is over {CommandRun.Bytes(SandboxLimits.MaxStdinBytes)} bytes.";
                    return false;
                }
                if (!TryBool(root, AppendNewlineProperty, true, out appendNewline, out error)) return false;
            }
        }

        ask = new Asked(action, command, name, id, input, appendNewline, tailLines, notifyOnComplete, secrets);
        return true;
    }

    private static bool TryBool(JsonElement root, string name, bool fallback, out bool value, out string error)
    {
        value = fallback;
        error = "";
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }
        error = $"\"{name}\" must be true or false.";
        return false;
    }
}
