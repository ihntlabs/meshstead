using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Egress;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools.CodeMode;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Tools;

/// <summary>
/// What <c>terminal</c> and <c>execute_code</c> share: the command's time, the danger check and its card, the run in
/// the turn's workspace, and the words the result is given in. Nothing here logs; a command, its code and its output
/// are never written anywhere but the result.
/// </summary>
internal static class CommandRun
{
    /// <summary>
    /// Both tools are long tools (<see cref="ToolLimits.IsLong"/>): each call runs for its budget, which the handler puts in
    /// <see cref="ToolCallScope.Budget"/>.
    /// </summary>
    public static readonly TimeSpan Timeout = ToolRegistry.MaxTimeout;

    /// <summary>
    /// What the request is given beyond the command's own time: its one deadline covers the wait and the checkpoint too.
    /// The command itself is held to its own time (<see cref="RunRequest.CommandSeconds"/>), never given the margin.
    /// </summary>
    public const int RequestMarginSeconds = 20;

    public const string TimeoutProperty = "timeout_seconds";
    public const string SecretsProperty = "secrets";
    public const string SharedRoomSecretsRefusal = "Saved secrets can only be used in a private chat or scheduled job, never in a shared room.";

    /// <summary>Reads optional <c>secrets</c> array of secret names, normalized and deduplicated.</summary>
    public static bool TryReadSecrets(JsonElement root, out IReadOnlyList<string> secrets, out string error)
    {
        secrets = [];
        error = "";
        if (!root.TryGetProperty(SecretsProperty, out var value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Array)
        {
            error = $"\"{SecretsProperty}\" must be a list of saved secret names.";
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            string? nameError = null;
            if (item.ValueKind != JsonValueKind.String || !UserSecretRules.TryNormalizeName(item.GetString(), out var name, out nameError))
            {
                error = nameError ?? $"Every entry in \"{SecretsProperty}\" must be a secret name string.";
                return false;
            }
            if (!seen.Add(name)) continue;
            if (list.Count >= UserSecretRules.MaxPerCommand)
            {
                error = $"At most {UserSecretRules.MaxPerCommand.ToString(CultureInfo.InvariantCulture)} secrets can be requested in one command.";
                return false;
            }
            list.Add(name);
        }
        secrets = list;
        return true;
    }

    /// <summary>The longest a command of this call may run: its budget less the call's overhead (180 s for an agent that sets none).</summary>
    public static int MaxSeconds(IServiceProvider services)
    {
        var budget = services.GetRequiredService<ToolCallScope>().Budget;
        if (budget <= TimeSpan.Zero) budget = ToolRegistry.DefaultLongBudget;
        var seconds = (int)budget.TotalSeconds - ToolLimits.CallOverheadSeconds;
        return Math.Clamp(seconds, 1, SandboxLimits.MaxTimeoutSeconds - RequestMarginSeconds);
    }

    /// <summary>The arguments as a JSON object, or false. The handler has already refused anything that is not one.</summary>
    public static bool TryParse(string json, out JsonElement root)
    {
        root = default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A text argument that is present and not blank, or null.</summary>
    public static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    /// <summary>
    /// <c>timeout_seconds</c>: a whole number from 1 to <paramref name="max"/>, and <paramref name="max"/> when it is left
    /// out. Anything else is refused with a message naming the limit.
    /// </summary>
    public static bool TryReadSeconds(JsonElement root, int max, out int seconds, out string error)
    {
        seconds = max;
        error = "";
        if (!root.TryGetProperty(TimeoutProperty, out var value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var asked) && asked >= 1 && asked <= max)
        {
            seconds = asked;
            return true;
        }
        error = $"\"{TimeoutProperty}\" must be from 1 to {max.ToString(CultureInfo.InvariantCulture)}.";
        return false;
    }

    public static bool OverBytes(string text, int max) => Encoding.UTF8.GetByteCount(text) > max;

    public static string Bytes(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    /// Why <paramref name="shown"/> must wait for a person, or null when no danger rule matches it. The reason names every
    /// danger, each on its own line, then a blank line and the whole of what will run: a person must never approve a
    /// danger the card does not name, or a part of the command it does not show. The target is the workspace's scope, so
    /// in a person's workspace only that person approves; in a room's, the asker or an admin in that room.
    /// With exactly one danger the need may be widened to that one rule: for the turn, and (only in a person's own
    /// workspace) always. With two or more it is widened to those rules together in a person's own workspace unless one is
    /// <see cref="NeverTogether"/> (<see cref="TogetherNeed"/>), and otherwise can only be approved once. The caller bounds <paramref name="shown"/>:
    /// <c>terminal</c> refuses a command over 32,000 bytes, and <c>execute_code</c> refuses dangerous code over that.
    /// </summary>
    public static ApprovalNeed? Danger(TurnContext ctx, string shown) => Need(ctx, DangerousCommands.Check(shown), shown);

    /// <summary>
    /// What "allow for this turn" covers on a card for <paramref name="finding"/>: that one danger, in <paramref name="what"/>
    /// the rest of the turn runs, not only what the card shows.
    /// </summary>
    public static string TurnLabelFor(DangerFinding finding, string what = "any command") =>
        $"{DangerousCommands.ActionOf(finding.Id)}, for {what} in the rest of this reply";

    /// <summary>
    /// The card for <paramref name="findings"/> (null when there are none), as <see cref="Danger"/> makes it: what a
    /// change to the workspace shows, and whatever else is checked by name (a path, say), go through the same words and keys.
    /// </summary>
    /// <paramref name="what"/> names what the turn would cover, in the card's words ("any command").
    public static ApprovalNeed? Need(TurnContext ctx, IReadOnlyList<DangerFinding> findings, string shown, string what = "any command")
    {
        var workspace = Workspaces.For(ctx);
        var own = workspace.Scope.Kind == ScopeKind.Person;
        if (findings.Count == 0) return null;
        var reason = string.Join("\n", findings.Select(f => f.Reason)) + "\n\n" + shown;
        if (findings.Count > 1) return TogetherNeed(findings, reason, workspace.Scope, own, what);

        var only = findings[0];
        var key = "danger:" + only.Id;
        return new ApprovalNeed(reason, workspace.Scope)
        {
            TurnKey = key,
            TurnLabel = TurnLabelFor(only, what),
            StandingKey = own ? key : null,
            StandingLabel = own ? DangerousCommands.ActionOf(only.Id) + " (in your own workspaces, with any agent)" : null,
        };
    }

    /// <summary>
    /// The catastrophic hardline rules that are never covered along with another: they ask whenever they share a command.
    /// This is what keeps yolo's whole-key hardline check sound: a combined key never holds a hardline rule, so
    /// it can never equal, or hide, one of the constants.
    /// </summary>
    private static readonly string[] NeverTogether = ["delete-all", "fork-bomb", "force-push", "delete-remote", "gh-delete-repo", "gh-public"];

    /// <summary>
    /// The card for a command with several dangers. When none of <see cref="NeverTogether"/> is among them, it is widened for the
    /// turn (and, in a person's own workspace, always) under the key of the rules together (<see cref="ApprovalKeys.Join"/>), as one
    /// rule's is; and a call is covered with no card when each of its rules is covered on its own (<see cref="ApprovalKeys.Parts"/>).
    /// With one of <see cref="NeverTogether"/> in it, it has no key: it is approved once, as before.
    /// </summary>
    private static ApprovalNeed TogetherNeed(IReadOnlyList<DangerFinding> findings, string reason, Scope target, bool own, string what)
    {
        if (findings.Any(f => NeverTogether.Contains(f.Id))) return new ApprovalNeed(reason, target);
        var key = ApprovalKeys.Join(findings.Select(f => "danger:" + f.Id));
        var actions = string.Join(", ", findings.Select((f, i) => i == 0 ? DangerousCommands.ActionOf(f.Id) : Lower(DangerousCommands.ActionOf(f.Id))));
        return new ApprovalNeed(reason, target)
        {
            TurnKey = key,
            TurnLabel = $"{actions}, all together, for {what} in the rest of this reply",
            StandingKey = own ? key : null,
            StandingLabel = own ? actions + " (all together, in your own workspaces, with any agent)" : null,
        };
    }

    private static string Lower(string action) => char.ToLowerInvariant(action[0]) + action[1..];

    /// <summary>
    /// What a result says when Git asked for a username at a registered provider's host and the command had no transport for that provider.
    /// One sentence for the two cases the core does not tell apart here: the person has not connected it, or this message may not use it.
    /// </summary>
    public const string GitNotAvailable =
        "A connected Git account isn't available to this command. The person you're answering may not have connected it (Settings > Connections), or this message can't use it. Don't ask for a token here.";

    // Git's own words for "no account": a registered provider's whole host between the quotes, and no transport for it on the run.
    private static bool AskedForAnAccount(RunResult result, IReadOnlyList<GitTransport> transports, Git.GitProviderCatalog providers) =>
        providers.All.Any(p => transports.All(t => t.Host != p.GitHost)
            && $"could not read Username for 'https://{p.GitHost}'" is var words
            && (result.Stdout.Contains(words, StringComparison.Ordinal) || result.Stderr.Contains(words, StringComparison.Ordinal)));

    public static async Task<ApprovalNeed?> ApproveWithSecretsAsync(
        TurnContext ctx,
        IServiceProvider services,
        string shown,
        IReadOnlyList<DangerFinding> findings,
        IReadOnlyList<string> secrets,
        string what,
        CancellationToken ct)
    {
        if (Initiators.IsUnattended(ctx.InitiatedBy))
        {
            var codeShipFindings = DangerousCommands.CheckUnattendedCodeShip(shown);
            if (codeShipFindings.Count > 0 && !await IsCodeShipAllowedAsync(ctx, services, ct))
            {
                return ApprovalNeed.Fails(
                    $"Blocked by unattended code-ship guard: {codeShipFindings[0].Reason} " +
                    "Unattended runs can push to feature branches, open PRs, and comment on issues/PRs; enable Allow code-ship on the job or board for protected branches, merges, or releases.");
            }
        }

        if (secrets.Count == 0) return Need(ctx, findings, shown, what);

        var workspace = Workspaces.For(ctx);
        var own = workspace.Scope.Kind == ScopeKind.Person && ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker);
        if (!own) return ApprovalNeed.Fails(SharedRoomSecretsRefusal);

        var keyPresent = services.GetRequiredService<SecretKey>().Present;
        if (!keyPresent) return ApprovalNeed.Fails("Secrets are not configured on this server.");

        var store = services.GetRequiredService<UserSecretStore>();
        var saved = await store.ListAsync(ctx.Org, ctx.Speaker, ct);
        var known = saved.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in secrets)
        {
            if (!known.Contains(s))
                return ApprovalNeed.Fails($"No saved secret named \"{s}\". Add it in Settings → Secrets.");
        }

        var preAuthorized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Initiators.ByJob(ctx.InitiatedBy) && Initiators.JobOf(ctx.InitiatedBy) is { } jobId)
        {
            var db = services.GetRequiredService<IDocumentStore>();
            await using var session = db.QuerySession();
            var job = await JobStore.OwnedAsync(session, jobId, ctx.Speaker.Value, ctx.Org.Value, ct);
            if (job is not null)
            {
                foreach (var granted in job.Secrets) preAuthorized.Add(granted);
            }
        }

        var ungranted = secrets.Where(s => !preAuthorized.Contains(s)).Order(StringComparer.Ordinal).ToArray();
        if (ungranted.Length == 0) return Need(ctx, findings, shown, what);

        var lines = findings.Select(f => f.Reason).Append($"Uses saved secret(s): {string.Join(", ", ungranted)}");
        var reason = string.Join("\n", lines) + "\n\n" + shown;
        if (findings.Any(f => NeverTogether.Contains(f.Id)))
            return new ApprovalNeed(reason, workspace.Scope);

        if (findings.Count == 0 && ungranted.Length == 1)
        {
            var only = ungranted[0];
            var key = "secret:" + only;
            return new ApprovalNeed(reason, workspace.Scope)
            {
                TurnKey = key,
                TurnLabel = $"Use saved secret {only}, for {what} in the rest of this reply",
                StandingKey = key,
                StandingLabel = $"Use saved secret {only} (in your own workspaces, with any agent)",
            };
        }

        var combinedKeys = findings.Select(f => "danger:" + f.Id).Concat(ungranted.Select(s => "secret:" + s));
        var combinedKey = ApprovalKeys.Join(combinedKeys);
        var actionParts = findings.Select((f, i) => i == 0 ? DangerousCommands.ActionOf(f.Id) : Lower(DangerousCommands.ActionOf(f.Id))).ToList();
        actionParts.Add($"use saved secret(s) {string.Join(", ", ungranted)}");
        var actions = string.Join(", ", actionParts);
        actions = char.ToUpperInvariant(actions[0]) + actions[1..];
        return new ApprovalNeed(reason, workspace.Scope)
        {
            TurnKey = combinedKey,
            TurnLabel = $"{actions}, for {what} in the rest of this reply",
            StandingKey = combinedKey,
            StandingLabel = actions + " (in your own workspaces, with any agent)",
        };
    }

    /// <summary>
    /// Runs <paramref name="command"/> in the turn's workspace with the turn's undo point, for at most
    /// <paramref name="seconds"/>. A command that ran is a result whatever its exit code: the model needs its output.
    /// A sandbox that can't be reached is a failed result. Who may see either is read after the sandbox call.
    /// <para>
    /// The command's network window (<see cref="EgressWindows"/>) is open only while the sandbox call is: opened before it, for the
    /// workspace, the org and the room, and closed however the call ends. A policy or held secrets that cannot be read give a window that
    /// is already closed (<see cref="EgressWindows.OpenAsync"/>): the command still runs, with no network. What the window recorded becomes the Network line
    /// (<see cref="NetworkLine"/>), the line right after the one that says how the command ended (<see cref="Describe"/>), before
    /// anything the command printed: a <c>Network:</c> line the command prints can only come after the real one, and cutting a long
    /// result for the model, which keeps its head, never drops it. The sandbox-down failure carries it too, after its sentence.
    /// A command that connected (at least one connection, allowed or refused) also leaves one <see cref="NetworkUse"/> row, labelled with the
    /// very visibility its result gets, after the window is closed and on every path (<see cref="RecordNetworkUseAsync"/>). A command that
    /// never connected leaves none, and a row's failure never changes the result.
    /// A run whose speaker connected a Git provider opens its window with the speaker's Git transports resolved (Task 5's
    /// resolver: the speaker's own authority, never a model argument), and the run request carries their non-secret descriptors
    /// (<see cref="EgressWindow.GitTransports"/>): the sandbox turns them into the command's fixed Git environment, and the
    /// credential itself stays in core memory, attached to allowlisted requests by the broker alone.
    /// </para>
    /// </summary>
    public static async Task<ToolResult> RunAsync(TurnContext ctx, IServiceProvider services, string command, string? stdin, int seconds,
        CancellationToken ct, IReadOnlyList<string>? secrets = null)
    {
        var workspace = Workspaces.For(ctx);
        IReadOnlyDictionary<string, string>? secretEnv = null;
        IReadOnlyList<string> rawSecrets = [];
        IReadOnlyList<string> legacySshKeyVars = [];
        IReadOnlyList<BrokeredSshKey> brokeredSshKeys = [];
        SshAgentLease? sshAgentLease = null;
        SecretInjectionLease? secretInjectionLease = null;
        if (secrets is { Count: > 0 })
        {
            var own = workspace.Scope.Kind == ScopeKind.Person && ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker);
            if (!own) return await FailAsync(ctx, services, SharedRoomSecretsRefusal, ct);
            var resolved = await services.GetRequiredService<UserSecretStore>()
                .ResolveCommandSecretsAsync(ctx.Org, ctx.Speaker, secrets, ct);
            if (resolved.MissingName is not null)
            {
                resolved.Dispose();
                return await FailAsync(ctx, services, $"Saved secret \"{resolved.MissingName}\" could not be read. Check Settings → Secrets.", ct);
            }
            secretEnv = resolved.Env;
            rawSecrets = resolved.RawSecrets;
            legacySshKeyVars = resolved.LegacySshKeyEnvVars;
            brokeredSshKeys = resolved.BrokeredSshKeys;
            sshAgentLease = resolved.SshAgentLease;
            secretInjectionLease = resolved.SecretInjectionLease;
        }
        var sshConfig = await BuildSshConfigForCommandAsync(ctx, services, secretEnv, legacySshKeyVars, brokeredSshKeys, ct);
        var scopedCommand = ApplyWorkspaceSubdir(command, ctx);
        var effectiveCommand = WrapWithSshKeys(scopedCommand, legacySshKeyVars, sshConfig, sshAgentLease?.VirtualHost, brokeredSshKeys);

        var sandbox = services.GetRequiredService<ISandboxClient>();
        var windows = services.GetRequiredService<EgressWindows>();

        var firstChange = await Workspaces.NoteChangeAsync(ctx, workspace, services, ct);
        RunResult? answered = null;
        EgressWindow? window = null;
        CodeModeLease? codeModeLease = null;
        string? codeModeToken = null;
        IReadOnlyList<GitTransport> transports = [];
        string? unavailable = null;
        Visibility? visibility = null;
        try
        {
            codeModeLease = await TryMintCodeModeLeaseAsync(ctx, workspace, seconds, services, ct);
            if (codeModeLease is not null)
            {
                codeModeToken = codeModeLease.Token;
                rawSecrets = rawSecrets.Count == 0 ? [codeModeToken] : [.. rawSecrets, codeModeToken];
            }

            // The window resolves the speaker's Git transports (Task 5's resolver: the speaker's authority only) before the run
            // carries their non-secret descriptors: the sandbox turns them into the command's fixed Git environment, and the
            // broker attaches the credential in core memory. No connection resolves no descriptor and the run is exactly what
            // it always was, so anonymous Git stays available.
            var broker = services.GetRequiredService<Git.IGitBrokerAccess>();
            var ownedLease = sshAgentLease;
            sshAgentLease = null;
            var ownedSecretLease = secretInjectionLease;
            secretInjectionLease = null;
            var ownedCodeMode = codeModeLease;
            codeModeLease = null;
            var unattendedGuarded = Initiators.IsUnattended(ctx.InitiatedBy) && !await IsCodeShipAllowedAsync(ctx, services, ct);
            window = await windows.OpenAsync(workspace.Key, ctx.Org, ctx.Room, ct2 => broker.ResolveAsync(ctx, ct2), ownedLease, ct, unattendedGuarded, ownedSecretLease, ownedCodeMode);
            // Read while the window is open: closing it drops them.
            transports = window.GitTransports;
            var liveCodeModeToken = ownedCodeMode is { IsLive: true } ? codeModeToken : null;
            answered = await sandbox.RunAsync(workspace.Key,
                new RunRequest(effectiveCommand, stdin, seconds + RequestMarginSeconds, CheckpointId.ForTurn(ctx.Turn.Value), CommandSeconds: seconds,
                    GitTransports: transports.Count > 0 ? transports : null,
                    SecretEnvironment: secretEnv is { Count: > 0 } ? secretEnv : null,
                    CodeModeToken: liveCodeModeToken), ct);
        }
        catch (SandboxUnavailableException e)
        {
            unavailable = e.Message;
        }
        finally
        {
            sshAgentLease?.Dispose();
            secretInjectionLease?.Dispose();
            codeModeLease?.Dispose();
            window?.Dispose();
            // However it ended: a call still counted as under way keeps its turn's files from being measured.
            await Workspaces.NoteCallEndedAsync(ctx, workspace, answered?.Checkpoint, firstChange, services);
            // A command that connected leaves its row, on every path, a stopped or timed-out command included: the bytes have left.
            if (window is { Record.IsEmpty: false })
                visibility = await RecordNetworkUseAsync(ctx, workspace, window.Record, services);
        }
        // Read once the window is closed, when it is final.
        var network = window!.Record;
        var blockedHosts = await TryEmitEgressApprovalAsync(ctx, workspace, network, services);

        visibility ??= Visibility.Of(workspace.Scope);
        var line = NetworkLine.Of(network);
        if (answered is not null && rawSecrets.Count > 0)
            answered = answered with { Stdout = ScrubRaw(answered.Stdout, rawSecrets), Stderr = ScrubRaw(answered.Stderr, rawSecrets) };
        if (unavailable is not null)
            return ToolResult.Fail(unavailable + "\n" + line, visibility);

        var described = Describe(answered!, seconds, line,
            AskedForAnAccount(answered!, transports, services.GetRequiredService<Git.GitProviderCatalog>()));
        if (blockedHosts is { Count: > 0 })
            described += $"\nBlocked outbound host(s): {string.Join(", ", blockedHosts)}. An inline approval card was posted in chat — wait for an organization administrator to allow access before retrying.";
        return ToolResult.Ok(described, visibility);
    }

    private static async Task<IReadOnlyList<string>?> TryEmitEgressApprovalAsync(
        TurnContext ctx,
        Workspace workspace,
        EgressRecord network,
        IServiceProvider services)
    {
        if (Initiators.IsUnattended(ctx.InitiatedBy) || network.Refused == 0)
            return null;

        var hosts = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in network.Rows)
        {
            if (row.Verdict.Refused != EgressRefusal.NotAllowed || row.HostHidden || string.IsNullOrWhiteSpace(row.Host))
                continue;
            if (WorkspaceNetworkAllowlist.TryNormalizePattern(row.Host, out var normalized, out _))
            {
                hosts.Add(normalized);
                if (hosts.Count >= EgressApprovalRules.MaxHosts)
                    break;
            }
        }
        if (hosts.Count == 0)
            return null;

        var hostList = hosts.ToList();
        var store = services.GetService<IDocumentStore>();
        if (store is null)
            return hostList;

        try
        {
            var approvalStore = services.GetService<EgressApprovalRequestStore>() ?? new EgressApprovalRequestStore();
            await using (var q = store.QuerySession())
            {
                var existing = await approvalStore.FindPendingMatchAsync(
                    q, ctx.Org.Value, ctx.Thread.Value, workspace.Key, hostList, CancellationToken.None);
                if (existing is not null)
                    return hostList;
            }

            var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
            var req = new EgressApprovalRequest
            {
                Id = Guid.NewGuid(),
                OrgId = ctx.Org.Value,
                RoomId = ctx.Room.Value,
                ThreadId = ctx.Thread.Value,
                WorkspaceKey = workspace.Key,
                Agent = ctx.Agent.Value,
                RequestedBy = ctx.Speaker.Value,
                Hosts = hostList,
                Status = EgressApprovalStatus.Pending,
                CreatedAt = clock.GetUtcNow(),
            };

            var committed = false;
            if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
            {
                await using var outboxScope = scopeFactory.CreateAsyncScope();
                if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
                {
                    await using var session = store.LightweightSession();
                    outbox.Enroll(session);
                    session.Insert(req);
                    await outbox.SendAsync(new EgressApprovalRequestCreated(req.Id, req.ThreadId));
                    await session.SaveChangesAsync(CancellationToken.None);
                    committed = true;
                }
            }
            if (!committed)
            {
                await using var session = store.LightweightSession();
                session.Insert(req);
                await session.SaveChangesAsync(CancellationToken.None);
                if (services.GetService<IMessageBus>() is { } bus)
                    await bus.SendAsync(new EgressApprovalRequestCreated(req.Id, req.ThreadId));
            }
        }
        catch
        {
            // Never fail or alter the command result if approval emission encounters a transient error.
        }

        return hostList;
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

    /// <summary>
    /// Prepends a <c>cd -- '&lt;posix-quoted-path&gt;' || exit 97\n</c> preamble when <see cref="TurnContext.WorkspaceSubdir"/>
    /// is set, so commands, interpreters, and background processes start in the subagent's worktree directory.
    /// <para>
    /// <strong>Security note:</strong> <see cref="TurnContext.WorkspaceSubdir"/> is workspace organization, not a security
    /// isolation wall — shell commands run in the same sandbox workspace and can <c>cd ..</c> to the parent workspace.
    /// </para>
    /// </summary>
    public static string ApplyWorkspaceSubdir(string command, TurnContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.WorkspaceSubdir))
            return command;

        if (!SandboxPath.TryNormalize(ctx.WorkspaceSubdir, out var cleanSubdir, out var error))
            throw new ArgumentException(error, nameof(ctx));

        if (cleanSubdir == ".")
            return command;

        var quoted = cleanSubdir.Replace("'", "'\\''", StringComparison.Ordinal);
        return $"cd -- '{quoted}' || exit 97\n{command}";
    }

    /// <summary>
    /// Builds an ephemeral OpenSSH config for the command when the org has host aliases/SSH users/custom ports
    /// or an injected SSH key has a default username.
    /// </summary>
    public static Task<string?> BuildSshConfigForCommandAsync(
        TurnContext ctx,
        IServiceProvider services,
        IReadOnlyDictionary<string, string>? secretEnv,
        IReadOnlyList<string> sshKeyVars,
        CancellationToken ct) =>
        BuildSshConfigForCommandAsync(ctx, services, secretEnv, sshKeyVars, brokeredKeys: null, ct);

    public static async Task<string?> BuildSshConfigForCommandAsync(
        TurnContext ctx,
        IServiceProvider services,
        IReadOnlyDictionary<string, string>? secretEnv,
        IReadOnlyList<string> sshKeyVars,
        IReadOnlyList<BrokeredSshKey>? brokeredKeys,
        CancellationToken ct)
    {
        string? defaultKeyUser = null;
        var activeKeyFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (brokeredKeys is not null)
        {
            foreach (var key in brokeredKeys)
            {
                activeKeyFiles[key.Name] = $"{key.Name}.pub";
                if (defaultKeyUser is null && !string.IsNullOrWhiteSpace(key.Username))
                    defaultKeyUser = key.Username;
            }
        }
        if (sshKeyVars.Count > 0)
        {
            foreach (var keyVar in sshKeyVars)
            {
                activeKeyFiles[keyVar] = keyVar;
                if (defaultKeyUser is null && secretEnv is not null && secretEnv.TryGetValue($"{keyVar}_USERNAME", out var u) && !string.IsNullOrWhiteSpace(u))
                    defaultKeyUser = u;
            }
        }

        IReadOnlyList<InternalDestination> destinations = [];
        if (services.GetService<InternalDestinations>() is { } destStore)
            destinations = await destStore.ListAsync(ctx.Org, ct);

        return NetworkEndpointHelper.BuildSshHostsConfig(destinations, defaultKeyUser, activeKeyFiles: activeKeyFiles.Count > 0 ? activeKeyFiles : null);
    }

    /// <summary>
    /// Wraps <paramref name="command"/> with an ephemeral <c>mktemp -d</c> preamble that materializes injected SSH key
    /// environment variables into <c>0600</c> files (<c>${NAME}_FILE</c>), exports <c>MESHSTEAD_SSH_KEYS</c>, unsets the
    /// raw secret env vars, leaves stdin untouched, and deletes the temporary directory on exit.
    /// </summary>
    public static string WrapWithSshKeys(string command, IReadOnlyList<string> sshKeyEnvVars) =>
        WrapWithSshKeys(command, sshKeyEnvVars, sshConfig: null, sshAgentHost: null, brokeredKeys: null);

    /// <summary>
    /// Overload of <see cref="WrapWithSshKeys(string, IReadOnlyList{string})"/> that also materializes an ephemeral
    /// OpenSSH config (<c>MESHSTEAD_SSH_CONFIG</c>) when <paramref name="sshConfig"/> is provided.
    /// </summary>
    public static string WrapWithSshKeys(string command, IReadOnlyList<string> sshKeyEnvVars, string? sshConfig) =>
        WrapWithSshKeys(command, sshKeyEnvVars, sshConfig, sshAgentHost: null, brokeredKeys: null);

    /// <summary>
    /// Full overload supporting out-of-VM <c>SSH_AUTH_SOCK</c> brokering via <c>socat</c> and public-key-only <c>${NAME}_FILE</c> exports.
    /// </summary>
    public static string WrapWithSshKeys(
        string command,
        IReadOnlyList<string> sshKeyEnvVars,
        string? sshConfig,
        string? sshAgentHost,
        IReadOnlyList<BrokeredSshKey>? brokeredKeys)
    {
        var hasBrokered = !string.IsNullOrEmpty(sshAgentHost) || brokeredKeys is { Count: > 0 };
        if (sshKeyEnvVars.Count == 0 && string.IsNullOrEmpty(sshConfig) && !hasBrokered) return command;

        var sb = new StringBuilder();
        sb.Append("__ms_ssh_dir=\"$(mktemp -d /tmp/meshstead-ssh.XXXXXX)\" || exit 1\n");
        sb.Append("trap '[ -n \"${__ms_ssh_agent_pid:-}\" ] && kill \"$__ms_ssh_agent_pid\" 2>/dev/null || true; rm -rf \"$__ms_ssh_dir\"' EXIT INT TERM\n");

        if (brokeredKeys is { Count: > 0 })
        {
            foreach (var key in brokeredKeys)
            {
                var pubB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(key.PublicKeyLine.TrimEnd('\n') + "\n"));
                sb.Append($"printf '%s' '{pubB64}' | base64 -d > \"$__ms_ssh_dir/{key.Name}.pub\" || exit 1\n")
                  .Append($"chmod 644 \"$__ms_ssh_dir/{key.Name}.pub\" || exit 1\n")
                  .Append($"export {key.Name}_FILE=\"$__ms_ssh_dir/{key.Name}.pub\"\n");
            }
        }

        if (!string.IsNullOrEmpty(sshAgentHost))
        {
            // Keep background '&' on its own statement; chaining '&&' before '&' backgrounds the whole pipeline.
            sb.Append($"socat UNIX-LISTEN:\"$__ms_ssh_dir/agent.sock\",mode=600,fork \"PROXY:127.0.0.1:{sshAgentHost}:22,proxyport=${{MESHSTEAD_PROXY_PORT:-3128}}\" </dev/null >/dev/null 2>&1 &\n")
              .Append("__ms_ssh_agent_pid=$!\n")
              .Append("__ms_i=0; while [ ! -S \"$__ms_ssh_dir/agent.sock\" ] && [ \"$__ms_i\" -lt 50 ]; do sleep 0.02; __ms_i=$((__ms_i+1)); done\n")
              .Append("export SSH_AUTH_SOCK=\"$__ms_ssh_dir/agent.sock\"\n");
        }

        foreach (var keyVar in sshKeyEnvVars)
        {
            sb.Append($"printf '%s\\n' \"${keyVar}\" > \"$__ms_ssh_dir/{keyVar}\" || exit 1\n")
              .Append($"chmod 600 \"$__ms_ssh_dir/{keyVar}\" || exit 1\n")
              .Append($"export {keyVar}_FILE=\"$__ms_ssh_dir/{keyVar}\" MESHSTEAD_SSH_KEYS=\"${{MESHSTEAD_SSH_KEYS:+$MESHSTEAD_SSH_KEYS:}}$__ms_ssh_dir/{keyVar}\"\n")
              .Append($"unset {keyVar}\n");
        }

        if (!string.IsNullOrEmpty(sshConfig))
        {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sshConfig));
            sb.Append($"printf '%s' '{b64}' | base64 -d | sed -e \"s/{NetworkEndpointHelper.ProxyPortPlaceholder}/${{MESHSTEAD_PROXY_PORT:-3128}}/g\" -e \"s|{NetworkEndpointHelper.SshDirPlaceholder}|$__ms_ssh_dir|g\" > \"$__ms_ssh_dir/ssh_config\" || exit 1\n")
              .Append("chmod 600 \"$__ms_ssh_dir/ssh_config\" || exit 1\n")
              .Append("export MESHSTEAD_SSH_CONFIG=\"$__ms_ssh_dir/ssh_config\"\n");

            // Ensure ssh/scp/sftp honor MESHSTEAD_SSH_CONFIG even on older guest root images.
            sb.Append("mkdir -p \"$__ms_ssh_dir/bin\" || exit 1\n");
            foreach (var tool in new[] { "ssh", "scp", "sftp" })
            {
                var shim = $"#!/bin/sh\nhas_cfg=0\nfor a in \"$@\"; do case \"$a\" in --) break ;; -F|-F?*) has_cfg=1 ;; esac; done\nif [ \"$has_cfg\" -eq 0 ] && [ -n \"${{MESHSTEAD_SSH_CONFIG:-}}\" ] && [ -r \"${{MESHSTEAD_SSH_CONFIG}}\" ]; then set -- -F \"${{MESHSTEAD_SSH_CONFIG}}\" \"$@\"; fi\nif [ -x /usr/local/bin/{tool} ]; then exec /usr/local/bin/{tool} \"$@\"; fi\nexec /usr/bin/{tool} \"$@\"\n";
                var shimB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(shim));
                sb.Append($"printf '%s' '{shimB64}' | base64 -d > \"$__ms_ssh_dir/bin/{tool}\" && chmod 755 \"$__ms_ssh_dir/bin/{tool}\" || exit 1\n");
            }
            sb.Append("export PATH=\"$__ms_ssh_dir/bin:$PATH\"\n");
        }

        sb.Append(command);
        return sb.ToString();
    }

    /// <summary>
    /// The label of the command's result, with the row for <paramref name="record"/> written under it.
    /// </summary>
    private static async Task<Visibility?> RecordNetworkUseAsync(TurnContext ctx, Workspace workspace, EgressRecord record,
        IServiceProvider services)
    {
        var label = Visibility.Of(workspace.Scope);
        await services.GetRequiredService<NetworkUseStore>().AddAsync(ctx, record, label, CancellationToken.None);
        return label;
    }

    /// <summary>A failed result for arguments that won't do, scoped to the workspace like every other answer of these tools.</summary>
    public static Task<ToolResult> FailAsync(TurnContext ctx, IServiceProvider services, string message, CancellationToken ct) =>
        Task.FromResult(ToolResult.Fail(message, Visibility.Of(Workspaces.For(ctx).Scope)));

    /// <summary>
    /// The core's own lines first, then what the command printed: how the command ended (<see cref="Ending"/>), the
    /// <paramref name="network"/> line, where a person connects a Git account when <paramref name="gitNotAvailable"/>, what became of the undo
    /// point when it is not what it should be; then stdout, then
    /// <c>[stderr]</c> and stderr when there is any, and <c>[output cut]</c> when the sandbox cut it.
    /// </summary>
    public static string Describe(RunResult result, int seconds, string network, bool gitNotAvailable = false)
    {
        var lines = new List<string> { Ending(result, seconds), network };
        if (gitNotAvailable) lines.Add(GitNotAvailable);
        if (UndoNote(result.Checkpoint) is { } note) lines.Add(note);
        var stdout = WithoutFinalNewline(result.Stdout);
        if (stdout.Length > 0) lines.Add(stdout);
        var stderr = WithoutFinalNewline(result.Stderr);
        if (stderr.Length > 0)
        {
            lines.Add("[stderr]");
            lines.Add(stderr);
        }
        if (result.OutputCut) lines.Add("[output cut]");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The first line of a result: <c>exit &lt;code&gt;</c> for a command that ended by itself, the code and the reason
    /// for one that was stopped (<c>exit 124 (timed out after 60 seconds)</c>,
    /// <c>exit 137 (killed: out of memory in the workspace)</c>), and <c>no exit code</c> with the reason when no process
    /// returned one: the sandbox lost track of it, it never started, or its start got no answer.
    /// </summary>
    public static string Ending(RunResult result, int seconds)
    {
        var exit = "exit " + result.ExitCode.ToString(CultureInfo.InvariantCulture);
        return result.End switch
        {
            RunEnd.TimedOut => $"{exit} (timed out after {seconds.ToString(CultureInfo.InvariantCulture)} seconds)",
            RunEnd.OutOfMemory => exit + " (killed: out of memory in the workspace)",
            RunEnd.Lost => "no exit code (the sandbox lost track of the command: the workspace was shut down or stopped answering)",
            RunEnd.NotStarted => "no exit code (not started: its time ran out before the command could start)",
            RunEnd.Unanswered => "no exit code (the sandbox got no answer starting the command within its time: it may not have run, or may still be running)",
            _ => exit,
        };
    }

    /// <summary>What to tell the model about a turn's undo point when it is not what it should be, or null.</summary>
    public static string? UndoNote(CheckpointState state) => state switch
    {
        CheckpointState.Failed => "[No undo point could be made for this turn.]",
        CheckpointState.CreatedWhileBusy => "[The undo point was taken while another command was running.]",
        _ => null,
    };

    private static string WithoutFinalNewline(string? text)
    {
        text ??= "";
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) return text[..^2];
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    private static async Task<bool> IsCodeShipAllowedAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetService<IDocumentStore>();
        if (db is null) return false;

        await using var session = db.QuerySession();
        if (Initiators.JobOf(ctx.InitiatedBy) is { } jobId)
        {
            var job = await JobStore.OwnedAsync(session, jobId, ctx.Speaker.Value, ctx.Org.Value, ct);
            return job is { AllowCodeShip: true } && job.Arrival?.Source != JobArrivalSource.Webhook;
        }
        if (Initiators.BoardCardOf(ctx.InitiatedBy) is { } cardId)
        {
            var card = await session.LoadAsync<Meshstead.Boards.WorkCard>(cardId, ct);
            if (card is null || card.OrgId != ctx.Org.Value) return false;
            var board = await session.LoadAsync<Meshstead.Boards.WorkBoard>(card.BoardId, ct);
            return board is { AllowCodeShip: true, Archived: false };
        }
        return false;
    }

    private static async Task<CodeModeLease?> TryMintCodeModeLeaseAsync(
        TurnContext ctx,
        Workspace workspace,
        int seconds,
        IServiceProvider services,
        CancellationToken ct)
    {
        // Only mint when the egress listener is active and this is a persistent p-/r- workspace.
        if (services.GetService<EgressListener>() is null)
            return null;
        if (string.IsNullOrEmpty(workspace.Key)
            || workspace.Key[0] is not ('p' or 'r')
            || WorkspaceKey.IsScratch(workspace.Key)
            || WorkspaceKey.IsMcp(workspace.Key))
        {
            return null;
        }

        var db = services.GetService<IDocumentStore>();
        if (db is null)
            return null;

        AgentDefinition? agent;
        await using (var q = db.QuerySession())
        {
            var batch = q.CreateBatchQuery();
            var agentTask = batch.Load<AgentDefinition>(ctx.Agent.Value);
            await batch.Execute(ct).ConfigureAwait(false);
            agent = await agentTask.ConfigureAwait(false);
        }

        if (agent is null || agent.OrgId != ctx.Org.Value)
            return null;

        var callScope = services.GetService<ToolCallScope>();
        var allowed = ComputeCodeModeAllowedTools(agent, ctx, services.GetService<IToolCatalog>(), callScope?.EffectiveTools);
        var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
        return CodeModeLease.Mint(
            workspace.Key,
            ctx,
            allowed,
            expiresAt: clock.GetUtcNow().AddSeconds(seconds + RequestMarginSeconds),
            delegationDepth: callScope?.DelegationDepth ?? 0,
            parentSubagentRunId: callScope?.ParentSubagentRunId,
            clock: clock);
    }

    internal static FrozenSet<string> ComputeCodeModeAllowedTools(
        AgentDefinition agent,
        TurnContext ctx,
        IToolCatalog? catalog,
        IReadOnlyCollection<string>? effectiveTools)
    {
        var rawNames = new HashSet<string>(agent.Tools, StringComparer.Ordinal) { ArtifactReadTool.Name };
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (catalog is not null)
        {
            var offeredBuiltIns = JobTools.OfferedTo(catalog.For(rawNames), ctx.InitiatedBy, gated: false);
            foreach (var def in offeredBuiltIns)
                allowed.Add(def.Name);
        }
        // Preserve assigned dynamic MCP tools (not present in ToolRegistry).
        foreach (var name in agent.Tools)
        {
            if (name.StartsWith("mcp_", StringComparison.Ordinal))
                allowed.Add(name);
        }
        if (effectiveTools is not null)
        {
            // SubagentToolRunner excludes always-offered artifact_read from EffectiveTools; preserve it here.
            var effectiveWithArtifact = new HashSet<string>(effectiveTools, StringComparer.Ordinal) { ArtifactReadTool.Name };
            allowed.IntersectWith(effectiveWithArtifact);
        }
        return allowed.ToFrozenSet(StringComparer.Ordinal);
    }
}
