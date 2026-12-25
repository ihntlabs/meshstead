using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools.Git;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Out-of-VM HTTP/1.1 broker for Code Mode (<c>http://tools.meshstead.internal</c>), served over
/// <see cref="EgressListener"/> (never Kestrel). Enforces Walls 1–3 on every request: constant-time
/// per-command lease token resolution, single-batch Marten liveness check, dual-gate read-only tool
/// policy, zero-approval execution in isolated scopes, audience visibility enforcement, strict call/byte/time
/// budgets, and mandatory ANSI + invisible-Unicode + secret scrubbing before any byte returns to the sandbox.
/// </summary>
public sealed class CodeModeBroker
{
    public const string InvalidOrExpiredToken = "invalid_or_expired_token";
    public const string ThreadClosed = "thread_closed";
    public const string BadRequest = "bad_request";
    public const string NotFound = "not_found";
    public const string MethodNotAllowed = "method_not_allowed";
    public const string PayloadTooLarge = "payload_too_large";
    public const string BudgetExhausted = "budget_exhausted";
    public const string ToolTimeout = "tool_timeout";
    public const string ToolDeclined = "tool_declined";
    public const string ApprovalRequired = "approval_required";
    public const string VisibilityWithheld = "visibility_withheld";
    public const string SecretCheckFailed = "secret_check_failed";
    public const string InternalError = "internal_error";

    private static readonly byte[] ContinueResponse = "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray();
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false };
    private static readonly byte[] BudgetExceededFallbackJson =
        Encoding.UTF8.GetBytes("""{"ok":false,"error":"budget_exhausted","message":"Code Mode response byte budget exceeded for this command."}""");

    private readonly ToolRegistry _registry;
    private readonly CodeModeToolPolicy _policy;
    private readonly CodeModeResultSanitizer _sanitizer;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly IPluginCatalog? _plugins;
    private readonly ILogger _log;

    // Internal DB-less test hooks (unused in production).
    private readonly Func<TurnContext, IServiceProvider, CancellationToken, Task<Organization?>>? _livenessOverride;
    private readonly Func<OrgId, IServiceProvider, CancellationToken, Task<IReadOnlyList<McpServer>>>? _mcpListOverride;
    private readonly Func<OrgId, string, IServiceProvider, CancellationToken, Task<(McpServer Server, McpToolSpec Spec)?>>? _mcpFindOverride;

    public CodeModeBroker(
        ToolRegistry registry,
        CodeModeToolPolicy policy,
        CodeModeResultSanitizer sanitizer,
        IServiceScopeFactory scopes,
        TimeProvider time,
        IPluginCatalog? plugins = null,
        ILogger<CodeModeBroker>? logger = null)
        : this(registry, policy, sanitizer, scopes, time, plugins, logger, livenessOverride: null, mcpListOverride: null, mcpFindOverride: null)
    {
    }

    internal CodeModeBroker(
        ToolRegistry registry,
        CodeModeToolPolicy policy,
        CodeModeResultSanitizer sanitizer,
        IServiceScopeFactory scopes,
        TimeProvider time,
        IPluginCatalog? plugins,
        ILogger<CodeModeBroker>? logger,
        Func<TurnContext, IServiceProvider, CancellationToken, Task<Organization?>>? livenessOverride,
        Func<OrgId, IServiceProvider, CancellationToken, Task<IReadOnlyList<McpServer>>>? mcpListOverride = null,
        Func<OrgId, string, IServiceProvider, CancellationToken, Task<(McpServer Server, McpToolSpec Spec)?>>? mcpFindOverride = null)
    {
        _registry = registry;
        _policy = policy;
        _sanitizer = sanitizer;
        _scopes = scopes;
        _time = time;
        _plugins = plugins;
        _log = logger ?? NullLogger<CodeModeBroker>.Instance;
        _livenessOverride = livenessOverride;
        _mcpListOverride = mcpListOverride;
        _mcpFindOverride = mcpFindOverride;
    }

    /// <summary>
    /// Serves exactly one HTTP/1.1 request over <paramref name="workspace"/> (<c>Connection: close</c>).
    /// Never logs bearer tokens, tool arguments, or tool outputs.
    /// </summary>
    public async Task ServeAsync(Stream workspace, EgressConnection connection, TimeSpan idle, CancellationToken stopping)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stopping, connection.Cut);
        var responded = false;
        var bodyConsumed = false;
        try
        {
            var head = await GitRequestHeadReader.ReadAsync(workspace, idle, _time, bound.Token).ConfigureAwait(false);
            if (head is null)
            {
                await WriteErrorAsync(workspace, HttpStatusCode.BadRequest, BadRequest, "Malformed HTTP request head.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            if (head.Version is not ("HTTP/1.1" or "HTTP/1.0"))
            {
                await WriteErrorAsync(workspace, HttpStatusCode.BadRequest, BadRequest, "Unsupported HTTP version.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            if (!ValidateHostHeader(head.Version, head.Headers, out var hostError))
            {
                await WriteErrorAsync(workspace, HttpStatusCode.BadRequest, BadRequest, hostError!, stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            if (!TryParseTarget(head.Target, out var path, out var query))
            {
                await WriteErrorAsync(workspace, HttpStatusCode.BadRequest, BadRequest, "Invalid request target for Code Mode.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            var isTools = string.Equals(path, "/v1/tools", StringComparison.Ordinal);
            var isCall = string.Equals(path, "/v1/call", StringComparison.Ordinal);
            if (!isTools && !isCall)
            {
                await WriteErrorAsync(workspace, HttpStatusCode.NotFound, NotFound, "Unknown Code Mode endpoint.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            if (isTools && !string.Equals(head.Method, "GET", StringComparison.Ordinal))
            {
                await WriteErrorAsync(workspace, HttpStatusCode.MethodNotAllowed, MethodNotAllowed, "Use GET for /v1/tools.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }
            if (isCall && !string.Equals(head.Method, "POST", StringComparison.Ordinal))
            {
                await WriteErrorAsync(workspace, HttpStatusCode.MethodNotAllowed, MethodNotAllowed, "Use POST for /v1/call.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            var bearer = ExtractBearerToken(head.Headers);
            if (bearer is null || !connection.TryResolveCodeMode(bearer, out var lease) || lease is null)
            {
                await WriteErrorAsync(workspace, HttpStatusCode.Unauthorized, InvalidOrExpiredToken, "Invalid, expired, or revoked Code Mode token.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            if (!string.Equals(connection.Key, lease.WorkspaceKey, StringComparison.Ordinal))
            {
                await WriteErrorAsync(workspace, HttpStatusCode.Unauthorized, InvalidOrExpiredToken, "Code Mode token does not belong to this workspace.", stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            if (isTools)
            {
                bodyConsumed = !HasRequestBodyFraming(head.Headers);
                await HandleListToolsAsync(workspace, query, lease, bound.Token, stopping).ConfigureAwait(false);
                responded = true;
                connection.Ended(EgressEnd.Closed);
                return;
            }

            bodyConsumed = await HandleCallAsync(workspace, head, lease, idle, bound.Token, stopping).ConfigureAwait(false);
            responded = true;
            connection.Ended(EgressEnd.Closed);
        }
        catch (OperationCanceledException) when (connection.Cut.IsCancellationRequested || stopping.IsCancellationRequested)
        {
            connection.Ended(connection.End ?? EgressEnd.CommandEnded);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            connection.Ended(EgressEnd.Closed);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Code Mode request failed ({Error})", ex.GetType().Name);
            try
            {
                await WriteErrorAsync(workspace, HttpStatusCode.InternalServerError, InternalError, "Code Mode request failed.", stopping).ConfigureAwait(false);
                responded = true;
            }
            catch
            {
                // Socket may already be closed.
            }
            connection.Ended(EgressEnd.Closed);
        }
        finally
        {
            if (responded && !stopping.IsCancellationRequested && !connection.Cut.IsCancellationRequested)
            {
                // Half-close send before draining unread body bytes so the proxy/vsock relay delivers our JSON
                // error response instead of resetting the connection with TCP RST.
                if (workspace is NetworkStream ns)
                {
                    try { ns.Socket.Shutdown(SocketShutdown.Send); } catch { }
                }
                if (!bodyConsumed)
                    await DrainBoundedAsync(workspace, stopping, connection.Cut).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleListToolsAsync(
        Stream workspace,
        string query,
        CodeModeLease lease,
        CancellationToken ct,
        CancellationToken stopping)
    {
        if (!lease.TryReserveDiscovery())
        {
            await WriteErrorAsync(
                workspace,
                HttpStatusCode.TooManyRequests,
                BudgetExhausted,
                $"Code Mode discovery budget exhausted ({CodeModeLimits.MaxDiscoveryCallsPerLease} calls per command).",
                stopping).ConfigureAwait(false);
            return;
        }

        await using var scope = _scopes.CreateAsyncScope();
        var org = await CheckLivenessAsync(lease.Context, scope.ServiceProvider, ct).ConfigureAwait(false);
        if (org is null)
        {
            await WriteErrorAsync(workspace, HttpStatusCode.Forbidden, ThreadClosed, "This conversation is no longer open or accessible.", stopping).ConfigureAwait(false);
            return;
        }

        var heldForContent = await _sanitizer.LoadHeldForContentAsync(lease.Token).ConfigureAwait(false);
        if (heldForContent is null)
        {
            await WriteErrorAsync(workspace, HttpStatusCode.InternalServerError, SecretCheckFailed, SecretForms.NotChecked, stopping).ConfigureAwait(false);
            return;
        }

        ParseQueryParams(query, out var kw, out var groupFilter);
        var entries = new List<ToolEntry>();

        foreach (var def in _registry.All)
        {
            if (!_registry.TryGet(def.Name, out var tool)) continue;
            if (!_policy.EvaluateBuiltIn(def.Name, tool, lease, org, _plugins).Allowed) continue;
            if (!MatchesFilter(def.Name, def.Group, def.Description, kw, groupFilter)) continue;
            entries.Add(new ToolEntry(def.Name, def.Group, def.Description, def.ParametersSchema));
        }

        IReadOnlyList<McpServer> servers = _mcpListOverride is not null
            ? await _mcpListOverride(lease.Context.Org, scope.ServiceProvider, ct).ConfigureAwait(false)
            : scope.ServiceProvider.GetService<McpServerStore>() is { } mcpStore
                ? await mcpStore.ListAsync(lease.Context.Org, ct).ConfigureAwait(false)
                : [];

        foreach (var server in servers)
        {
            if (!server.Enabled || server.Trust != McpTrustLevel.Trusted) continue;
            foreach (var spec in server.Tools ?? [])
            {
                if (!_policy.EvaluateMcp(spec.ToolName, server, spec, lease).Allowed) continue;
                var def = McpRules.ToToolDefinition(server, spec);
                if (!MatchesFilter(def.Name, def.Group, def.Description, kw, groupFilter)) continue;
                // Wall 3: sanitize external MCP metadata before returning it over Code Mode IPC.
                var (cleanDesc, _) = CodeModeResultSanitizer.CleanWithHeld(def.Description, heldForContent);
                var (cleanSchema, _) = CodeModeResultSanitizer.CleanWithHeld(def.ParametersSchema, heldForContent);
                entries.Add(new ToolEntry(def.Name, def.Group, cleanDesc, cleanSchema));
            }
        }

        entries.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));

        var payload = SerializeToolsResponse(entries, lease);
        await WriteBudgetedJsonAsync(workspace, HttpStatusCode.OK, payload, lease, stopping).ConfigureAwait(false);
    }

    private async Task<bool> HandleCallAsync(
        Stream workspace,
        GitRequestHead head,
        CodeModeLease lease,
        TimeSpan idle,
        CancellationToken ct,
        CancellationToken stopping)
    {
        var bodyResult = await ReadRequestBodyAsync(head, workspace, idle, stopping, ct).ConfigureAwait(false);
        if (bodyResult.Status is not HttpStatusCode.OK)
        {
            await WriteErrorAsync(workspace, bodyResult.Status, bodyResult.ErrorCode!, bodyResult.ErrorMessage!, stopping).ConfigureAwait(false);
            return bodyResult.BodyConsumed;
        }

        if (!TryParseCallPayload(bodyResult.Body, out var isBatch, out var calls, out var parseError))
        {
            await WriteErrorAsync(workspace, HttpStatusCode.BadRequest, BadRequest, parseError!, stopping).ConfigureAwait(false);
            return true;
        }

        await using var livenessScope = _scopes.CreateAsyncScope();
        var org = await CheckLivenessAsync(lease.Context, livenessScope.ServiceProvider, ct).ConfigureAwait(false);
        if (org is null)
        {
            await WriteErrorAsync(workspace, HttpStatusCode.Forbidden, ThreadClosed, "This conversation is no longer open or accessible.", stopping).ConfigureAwait(false);
            return true;
        }

        var rawSecrets = await _sanitizer.ListRawSecretsAsync(lease.Token, ct).ConfigureAwait(false);
        if (rawSecrets is null)
        {
            await WriteErrorAsync(workspace, HttpStatusCode.InternalServerError, SecretCheckFailed, SecretForms.NotChecked, stopping).ConfigureAwait(false);
            return true;
        }

        var heldForContent = await _sanitizer.LoadHeldForContentAsync(lease.Token).ConfigureAwait(false);
        if (heldForContent is null)
        {
            await WriteErrorAsync(workspace, HttpStatusCode.InternalServerError, SecretCheckFailed, SecretForms.NotChecked, stopping).ConfigureAwait(false);
            return true;
        }

        if (!isBatch)
        {
            var item = calls[0];
            var outcome = await ExecuteSingleCallAsync(item, lease, org, rawSecrets, heldForContent, ct).ConfigureAwait(false);
            var payload = SerializeSingleResponse(outcome, lease);
            await WriteBudgetedJsonAsync(workspace, outcome.StatusCode, payload, lease, stopping).ConfigureAwait(false);
            return true;
        }

        var results = new CallOutcome[calls.Count];
        var tasks = new Task[calls.Count];
        for (var i = 0; i < calls.Count; i++)
        {
            var index = i;
            tasks[index] = Task.Run(async () =>
            {
                results[index] = await ExecuteSingleCallAsync(calls[index], lease, org, rawSecrets, heldForContent, ct).ConfigureAwait(false);
            }, ct);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }

        var batchPayload = SerializeBatchResponse(results, lease);
        await WriteBudgetedJsonAsync(workspace, HttpStatusCode.OK, batchPayload, lease, stopping).ConfigureAwait(false);
        return true;
    }

    private async Task<CallOutcome> ExecuteSingleCallAsync(
        ParsedCallItem item,
        CodeModeLease lease,
        Organization org,
        IReadOnlyList<string> rawSecrets,
        HeldSecrets heldForContent,
        CancellationToken ct)
    {
        if (!lease.IsLive)
            return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.Unauthorized, InvalidOrExpiredToken, "Code Mode lease expired or was revoked.");

        IDisposable slot;
        try
        {
            slot = await lease.AcquireConcurrencySlotAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.GatewayTimeout, ToolTimeout, "Request cancelled before execution.");
        }

        using (slot)
        {
            if (!lease.TryReserveCall())
            {
                return CallOutcome.Fail(
                    item.Id,
                    item.Tool,
                    HttpStatusCode.TooManyRequests,
                    BudgetExhausted,
                    $"Code Mode call budget exhausted ({CodeModeLimits.MaxCallsPerLease} calls per command).");
            }

            await using var callScopeContainer = _scopes.CreateAsyncScope();
            var services = callScopeContainer.ServiceProvider;

            var (tool, policyFailure) = await ResolveAndAuthorizeToolAsync(item.Tool, lease, org, services, ct).ConfigureAwait(false);
            if (policyFailure is not null || tool is null)
                return CallOutcome.Fail(item.Id, item.Tool, policyFailure!.Value.Status, policyFailure.Value.Code, policyFailure.Value.Message);

            var scrubbedArgs = SecretForms.Scrub(item.ArgumentsJson, rawSecrets);
            if (scrubbedArgs.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.InternalServerError, SecretCheckFailed, SecretForms.NotChecked);

            var remainingLease = lease.RemainingTime;
            if (remainingLease <= TimeSpan.Zero)
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.Unauthorized, InvalidOrExpiredToken, "Code Mode lease expired.");

            var effectiveTimeout = tool.Definition.Timeout < CodeModeLimits.PerCallTimeout
                ? tool.Definition.Timeout
                : CodeModeLimits.PerCallTimeout;
            if (remainingLease < effectiveTimeout)
                effectiveTimeout = remainingLease;

            var callScope = services.GetRequiredService<ToolCallScope>();
            callScope.TurnId = lease.TurnId;
            callScope.Context = lease.Context;
            callScope.Step = 0;
            callScope.CallId = string.IsNullOrEmpty(item.Id) ? $"cm-{Guid.NewGuid():N}"[..16] : item.Id;
            callScope.Budget = effectiveTimeout;
            callScope.Approved = false;
            callScope.ApprovedKey = null;
            callScope.IsCodeMode = true;
            callScope.MaxResultChars = CodeModeLimits.MaxPerCallResultChars;
            callScope.DelegationDepth = lease.DelegationDepth;
            callScope.ParentSubagentRunId = lease.ParentSubagentRunId;
            callScope.EffectiveTools = lease.AllowedToolNames;

            var toolCall = new ToolCall(callScope.CallId, item.Tool, scrubbedArgs);

            using var timeoutCts = new CancellationTokenSource(effectiveTimeout, _time);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            ApprovalNeed? need;
            try
            {
                need = await tool.ApprovalNeededAsync(toolCall, lease.Context, services, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.GatewayTimeout, ToolTimeout, $"Tool '{item.Tool}' timed out.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.GatewayTimeout, ToolTimeout, $"Tool '{item.Tool}' was cancelled.");
            }
            catch (Exception ex)
            {
                var (errText, _) = CodeModeResultSanitizer.CleanWithHeld(ex.Message, heldForContent);
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.BadRequest, ToolDeclined, errText);
            }

            if (need is not null)
            {
                if (need.Failure is { } failure)
                {
                    var (cleanFailure, _) = CodeModeResultSanitizer.CleanWithHeld(failure, heldForContent);
                    return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.BadRequest, ToolDeclined, cleanFailure);
                }
                return CallOutcome.Fail(
                    item.Id,
                    item.Tool,
                    HttpStatusCode.Forbidden,
                    ApprovalRequired,
                    $"Tool '{item.Tool}' requires human approval and cannot be called from Code Mode.");
            }

            ToolResult result;
            try
            {
                result = await tool.InvokeAsync(toolCall, lease.Context, services, linkedCts.Token)
                    .WaitAsync(linkedCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.GatewayTimeout, ToolTimeout, $"Tool '{item.Tool}' timed out.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.GatewayTimeout, ToolTimeout, $"Tool '{item.Tool}' was cancelled.");
            }
            catch (Exception ex)
            {
                var (errText, _) = CodeModeResultSanitizer.CleanWithHeld(ex.Message, heldForContent);
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.BadRequest, ToolDeclined, errText);
            }

            if (result.Outputs is { Count: > 0 } && services.GetService<IArtifactFileStore>() is not null)
            {
                var discardCmd = new ExecuteTool(
                    lease.Context.Thread.Value,
                    lease.TurnId,
                    0,
                    toolCall,
                    TurnContextWire.From(lease.Context),
                    _time.GetUtcNow());
                await ToolOutputChecks.DiscardAsync(result.Outputs, discardCmd, services).ConfigureAwait(false);
            }

            if (result.Visibility is null)
            {
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.Forbidden, VisibilityWithheld, SubagentDelegationPolicy.WithheldResult);
            }

            var orgSnapshot = await ResolveOrgSnapshotAsync(lease.Context.Org, services, ct).ConfigureAwait(false);
            if (orgSnapshot is null || !VisibilityPolicy.UsableFor(lease.Context.Audience, result.Visibility, orgSnapshot))
            {
                return CallOutcome.Fail(item.Id, item.Tool, HttpStatusCode.Forbidden, VisibilityWithheld, SubagentDelegationPolicy.WithheldResult);
            }

            var (cleaned, truncated) = CodeModeResultSanitizer.CleanWithHeld(result.Content, heldForContent);
            var outcomeStr = result.Outcome switch
            {
                ToolOutcome.Succeeded => "succeeded",
                ToolOutcome.Denied => "denied",
                ToolOutcome.Refused => "refused",
                _ => "failed",
            };

            return new CallOutcome(
                Id: item.Id,
                Ok: result.Outcome == ToolOutcome.Succeeded,
                StatusCode: result.Outcome == ToolOutcome.Succeeded ? HttpStatusCode.OK : HttpStatusCode.BadRequest,
                Tool: item.Tool,
                Outcome: outcomeStr,
                Content: cleaned,
                Truncated: truncated,
                Error: result.Outcome == ToolOutcome.Succeeded ? null : outcomeStr,
                Message: result.Outcome == ToolOutcome.Succeeded ? null : cleaned);
        }
    }

    private async Task<(ITool? Tool, (HttpStatusCode Status, string Code, string Message)? Failure)> ResolveAndAuthorizeToolAsync(
        string toolName,
        CodeModeLease lease,
        Organization org,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return (null, (HttpStatusCode.BadRequest, BadRequest, "Tool name is required."));

        // Hard-blocked categories are rejected immediately before lookup.
        if (CodeModeToolPolicy.IsHardBlocked(toolName))
        {
            if (!lease.AllowedToolNames.Contains(toolName))
            {
                // Still return blocked_category for hard-blocked categories (never probe existence).
                return (null, (HttpStatusCode.Forbidden, CodeModeToolPolicy.BlockedCategory, $"Tool '{toolName}' is blocked in Code Mode."));
            }
            return (null, (HttpStatusCode.Forbidden, CodeModeToolPolicy.BlockedCategory, $"Tool '{toolName}' is blocked in Code Mode."));
        }

        if (_registry.TryGet(toolName, out var builtIn))
        {
            var decision = _policy.EvaluateBuiltIn(toolName, builtIn, lease, org, _plugins);
            if (!decision.Allowed)
                return (null, (HttpStatusCode.Forbidden, decision.ErrorCode!, decision.Message!));
            return (builtIn, null);
        }

        if (toolName.StartsWith("mcp_", StringComparison.Ordinal))
        {
            var foundMcp = _mcpFindOverride is not null
                ? await _mcpFindOverride(lease.Context.Org, toolName, services, ct).ConfigureAwait(false)
                : services.GetService<McpServerStore>() is { } mcpStore
                    ? await mcpStore.FindToolAsync(lease.Context.Org, toolName, ct).ConfigureAwait(false)
                    : null;

            if (foundMcp is not null)
            {
                var decision = _policy.EvaluateMcp(toolName, foundMcp.Value.Server, foundMcp.Value.Spec, lease);
                if (!decision.Allowed)
                    return (null, (HttpStatusCode.Forbidden, decision.ErrorCode!, decision.Message!));
                return (new McpDynamicTool(foundMcp.Value.Server, foundMcp.Value.Spec), null);
            }
        }

        if (!lease.AllowedToolNames.Contains(toolName))
            return (null, (HttpStatusCode.Forbidden, CodeModeToolPolicy.UnauthorizedTool, $"Tool '{toolName}' is not assigned to this turn."));

        return (null, (HttpStatusCode.NotFound, NotFound, $"There is no tool named '{toolName}'."));
    }

    private async Task<Organization?> CheckLivenessAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (_livenessOverride is not null)
            return await _livenessOverride(ctx, services, ct).ConfigureAwait(false);

        var threadStatus = services.GetService<IThreadStatus>();
        var db = services.GetService<IDocumentStore>();
        if (threadStatus is null || db is null)
            return null;

        if (!await threadStatus.IsOpenAsync(ctx.Thread.Value, ct).ConfigureAwait(false))
            return null;

        await using var q = db.QuerySession();
        var batch = q.CreateBatchQuery();
        var orgTask = batch.Load<Organization>(ctx.Org.Value);
        var roomTask = batch.Load<Room>(ctx.Room.Value);
        var personTask = batch.Load<Person>(ctx.Speaker.Value);
        var agentTask = batch.Load<AgentDefinition>(ctx.Agent.Value);
        await batch.Execute(ct).ConfigureAwait(false);

        var org = await orgTask.ConfigureAwait(false);
        var room = await roomTask.ConfigureAwait(false);
        var person = await personTask.ConfigureAwait(false);
        var agent = await agentTask.ConfigureAwait(false);

        if (org is null) return null;
        if (room is null || room.Gone || room.Archived || !room.People.Contains(ctx.Speaker.Value)) return null;
        if (person is null || person.DisabledAt is not null) return null;
        if (agent is null || agent.OrgId != ctx.Org.Value) return null;

        return org;
    }

    private static async Task<OrgSnapshot?> ResolveOrgSnapshotAsync(OrgId orgId, IServiceProvider services, CancellationToken ct)
    {
        var source = services.GetService<IOrgSnapshotSource>();
        if (source is null) return null;
        return await source.GetAsync(orgId, ct).ConfigureAwait(false);
    }

    internal static bool TryParseTarget(string target, out string path, out string query)
    {
        path = "";
        query = "";
        if (string.IsNullOrEmpty(target)) return false;

        if (target[0] == '/')
        {
            if (target.StartsWith("//", StringComparison.Ordinal) || target.Contains('#'))
                return false;
            var qIdx = target.IndexOf('?');
            if (qIdx < 0)
            {
                path = target;
                return true;
            }
            path = target[..qIdx];
            query = target[(qIdx + 1)..];
            return true;
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(uri.Host, CodeModeLimits.VirtualHost, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!uri.IsDefaultPort && uri.Port != CodeModeLimits.VirtualPort && uri.Port != EgressDecision.HttpsPort)
            return false;
        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            return false;

        path = uri.AbsolutePath;
        query = uri.Query.Length > 1 ? uri.Query[1..] : "";
        return true;
    }

    internal static bool ValidateHostHeader(string version, IReadOnlyList<KeyValuePair<string, string>> headers, out string? error)
    {
        error = null;
        string? host = null;
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
            if (host is not null)
            {
                error = "Duplicate Host header.";
                return false;
            }
            host = value.Trim();
        }

        if (host is null)
        {
            if (string.Equals(version, "HTTP/1.1", StringComparison.Ordinal))
            {
                error = "Missing Host header.";
                return false;
            }
            return true;
        }

        if (host.Equals(CodeModeLimits.VirtualHost, StringComparison.OrdinalIgnoreCase)
            || host.Equals($"{CodeModeLimits.VirtualHost}:80", StringComparison.OrdinalIgnoreCase)
            || host.Equals($"{CodeModeLimits.VirtualHost}:443", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        error = "Invalid Host header for Code Mode.";
        return false;
    }

    private static bool HasRequestBodyFraming(IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        foreach (var (name, value) in headers)
        {
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && (!long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > 0))
                return true;
        }
        return false;
    }

    private async Task DrainBoundedAsync(Stream workspace, CancellationToken stopping, CancellationToken cut)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CodeModeLimits.DrainTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, cut, timeout.Token);
            var buf = new byte[8192];
            var drained = 0;
            while (drained < CodeModeLimits.MaxRequestBodyBytes)
            {
                var n = await workspace.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, CodeModeLimits.MaxRequestBodyBytes - drained)), linked.Token)
                    .ConfigureAwait(false);
                if (n == 0) break;
                drained += n;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Best-effort drain on closing error connection.
        }
    }

    private static string? ExtractBearerToken(IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        string? found = null;
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null; // Reject duplicate Authorization headers.
            if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
            var token = value[7..].Trim();
            if (token.Length == 0 || token.Any(char.IsWhiteSpace)) return null;
            found = token;
        }
        return found;
    }

    private async Task<(HttpStatusCode Status, byte[] Body, bool BodyConsumed, string? ErrorCode, string? ErrorMessage)> ReadRequestBodyAsync(
        GitRequestHead head,
        Stream workspace,
        TimeSpan idle,
        CancellationToken stopping,
        CancellationToken ct)
    {
        // Reject unsupported Content-Encoding (fail closed with 413).
        foreach (var (name, value) in head.Headers)
        {
            if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(value.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
                    return (HttpStatusCode.RequestEntityTooLarge, [], false, PayloadTooLarge, "Unsupported Content-Encoding.");
            }
        }

        var hasContentLength = TryGetSingleContentLength(head.Headers, out var contentLength, out var clError);
        var hasTransferEncoding = TryGetChunked(head.Headers, out var isChunked, out var teError);
        if (clError is not null || teError is not null || (hasContentLength && hasTransferEncoding))
            return (HttpStatusCode.BadRequest, [], false, BadRequest, clError ?? teError ?? "Conflicting Content-Length and Transfer-Encoding headers.");

        if (!hasContentLength && !isChunked)
        {
            // No framing header means empty body, which fails JSON validation cleanly with 400.
            return (HttpStatusCode.OK, [], true, null, null);
        }

        if (hasContentLength && contentLength > CodeModeLimits.MaxRequestBodyBytes)
            return (HttpStatusCode.RequestEntityTooLarge, [], false, PayloadTooLarge, $"Request body exceeds {CodeModeLimits.MaxRequestBodyBytes} bytes.");

        var expectContinue = head.Headers.Any(h =>
            h.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase)
            && h.Value.Contains("100-continue", StringComparison.OrdinalIgnoreCase));
        if (expectContinue)
            await workspace.WriteAsync(ContinueResponse, stopping).ConfigureAwait(false);

        using var bodyTimeout = new CancellationTokenSource(idle, _time);
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct, bodyTimeout.Token);
        try
        {
            using var content = hasContentLength
                ? GitRequestContent.ForLength(head.After, workspace, contentLength)
                : GitRequestContent.ForChunked(head.After, workspace);
            // Stream directly into a bounded sink rather than ReadAsStreamAsync() so chunked bodies
            // cannot buffer unboundedly via HttpContent.LoadIntoBufferAsync(long.MaxValue).
            using var bounded = new BoundedWriteStream(CodeModeLimits.MaxRequestBodyBytes);
            await content.CopyToAsync(bounded, null, bodyCts.Token).ConfigureAwait(false);
            return (HttpStatusCode.OK, bounded.ToArray(), true, null, null);
        }
        catch (PayloadTooLargeException)
        {
            return (HttpStatusCode.RequestEntityTooLarge, [], false, PayloadTooLarge, $"Request body exceeds {CodeModeLimits.MaxRequestBodyBytes} bytes.");
        }
        catch (OperationCanceledException) when (bodyTimeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return (HttpStatusCode.BadRequest, [], false, BadRequest, "Request body read timed out.");
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            return (HttpStatusCode.BadRequest, [], false, BadRequest, "Malformed or truncated HTTP request body.");
        }
    }

    private static bool TryGetSingleContentLength(IReadOnlyList<KeyValuePair<string, string>> headers, out long length, out string? error)
    {
        length = 0;
        error = null;
        var seen = false;
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen)
            {
                error = "Duplicate Content-Length header.";
                return false;
            }
            if (!long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                error = "Invalid Content-Length header.";
                return false;
            }
            seen = true;
            length = parsed;
        }
        return seen;
    }

    private static bool TryGetChunked(IReadOnlyList<KeyValuePair<string, string>> headers, out bool isChunked, out string? error)
    {
        isChunked = false;
        error = null;
        var seen = false;
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen)
            {
                error = "Duplicate Transfer-Encoding header.";
                return false;
            }
            var trimmed = value.Trim();
            if (!trimmed.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            {
                error = "Unsupported Transfer-Encoding.";
                return false;
            }
            seen = true;
            isChunked = true;
        }
        return seen;
    }

    private static bool TryParseCallPayload(
        byte[] bodyBytes,
        out bool isBatch,
        out List<ParsedCallItem> calls,
        out string? error)
    {
        isBatch = false;
        calls = [];
        error = null;

        if (bodyBytes.Length == 0)
        {
            error = "Request body is empty.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bodyBytes, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            error = "Request body must be valid JSON.";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Request body must be a JSON object.";
                return false;
            }

            if (root.TryGetProperty("calls", out var callsEl))
            {
                isBatch = true;
                if (callsEl.ValueKind != JsonValueKind.Array)
                {
                    error = "\"calls\" must be a JSON array.";
                    return false;
                }
                var count = callsEl.GetArrayLength();
                if (count is < 1 or > CodeModeLimits.MaxBatchSize)
                {
                    error = $"Batch size must be between 1 and {CodeModeLimits.MaxBatchSize}.";
                    return false;
                }

                var idx = 0;
                foreach (var entry in callsEl.EnumerateArray())
                {
                    idx++;
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        error = $"Batch item {idx} must be a JSON object.";
                        return false;
                    }
                    var id = entry.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString() ?? idx.ToString(CultureInfo.InvariantCulture)
                        : idx.ToString(CultureInfo.InvariantCulture);
                    if (!TryParseCallObject(entry, id, out var parsed, out error))
                        return false;
                    calls.Add(parsed);
                }
                return true;
            }

            if (!TryParseCallObject(root, "", out var single, out error))
                return false;
            calls.Add(single);
            return true;
        }
    }

    private static bool TryParseCallObject(JsonElement obj, string id, out ParsedCallItem item, out string? error)
    {
        item = default!;
        error = null;

        if (id.Length > CodeModeLimits.MaxCallIdLength)
        {
            error = $"\"id\" must be at most {CodeModeLimits.MaxCallIdLength} characters.";
            return false;
        }
        var cleanId = InvisibleUnicode.Sanitize(id);

        if (!obj.TryGetProperty("tool", out var toolEl) || toolEl.ValueKind != JsonValueKind.String)
        {
            error = "Missing or invalid \"tool\" string.";
            return false;
        }

        var rawTool = toolEl.GetString();
        if (string.IsNullOrWhiteSpace(rawTool))
        {
            error = "Missing or invalid \"tool\" string.";
            return false;
        }
        if (rawTool.Length > CodeModeLimits.MaxToolNameLength)
        {
            error = $"\"tool\" must be at most {CodeModeLimits.MaxToolNameLength} characters.";
            return false;
        }
        var cleanTool = InvisibleUnicode.Sanitize(rawTool).Trim();
        if (cleanTool.Length == 0 || cleanTool.Length > CodeModeLimits.MaxToolNameLength)
        {
            error = "Missing or invalid \"tool\" string.";
            return false;
        }

        var argsJson = "{}";
        if (obj.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind != JsonValueKind.Null)
        {
            if (argsEl.ValueKind != JsonValueKind.Object)
            {
                error = "\"arguments\" must be a JSON object.";
                return false;
            }
            argsJson = argsEl.GetRawText();
        }

        item = new ParsedCallItem(cleanId, cleanTool, argsJson);
        return true;
    }

    internal static void ParseQueryParams(string query, out string? q, out string? group)
    {
        q = null;
        group = null;
        if (string.IsNullOrEmpty(query)) return;

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            var val = eq < 0 ? "" : WebUtility.UrlDecode(pair[(eq + 1)..]);
            if (key.Equals("q", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                q = val.Trim();
            else if (key.Equals("group", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                group = val.Trim();
        }
    }

    private static bool MatchesFilter(string name, string group, string description, string? q, string? groupFilter)
    {
        if (groupFilter is not null && !string.Equals(group, groupFilter, StringComparison.OrdinalIgnoreCase))
            return false;
        if (q is null) return true;
        return name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || group.Contains(q, StringComparison.OrdinalIgnoreCase)
            || description.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] SerializeToolsResponse(List<ToolEntry> tools, CodeModeLease lease)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteStartArray("tools");
            foreach (var t in tools)
            {
                w.WriteStartObject();
                w.WriteString("name", t.Name);
                w.WriteString("group", t.Group);
                w.WriteString("description", t.Description);
                w.WritePropertyName("parametersSchema");
                WriteRawJsonOrString(w, t.ParametersSchema);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartObject("budget");
            w.WriteNumber("remainingCalls", lease.RemainingCalls);
            w.WriteNumber("maxCalls", CodeModeLimits.MaxCallsPerLease);
            w.WriteNumber("maxBatchSize", CodeModeLimits.MaxBatchSize);
            w.WriteNumber("maxConcurrency", CodeModeLimits.MaxConcurrencyPerLease);
            w.WriteNumber("perCallTimeoutSeconds", (int)CodeModeLimits.PerCallTimeout.TotalSeconds);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static byte[] SerializeSingleResponse(CallOutcome o, CodeModeLease lease)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", o.Ok);
            if (o.Ok)
            {
                w.WriteString("tool", o.Tool);
                w.WriteString("outcome", o.Outcome);
                w.WriteString("content", o.Content ?? "");
                w.WriteBoolean("truncated", o.Truncated);
                w.WriteNumber("remainingCalls", lease.RemainingCalls);
            }
            else
            {
                w.WriteString("error", o.Error ?? BadRequest);
                w.WriteString("message", o.Message ?? "");
                w.WriteString("tool", o.Tool);
                w.WriteNumber("remainingCalls", lease.RemainingCalls);
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static byte[] SerializeBatchResponse(CallOutcome[] outcomes, CodeModeLease lease)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteStartArray("results");
            foreach (var o in outcomes)
            {
                w.WriteStartObject();
                w.WriteString("id", o.Id);
                w.WriteBoolean("ok", o.Ok);
                w.WriteString("tool", o.Tool);
                if (o.Ok)
                {
                    w.WriteString("outcome", o.Outcome);
                    w.WriteString("content", o.Content ?? "");
                    w.WriteBoolean("truncated", o.Truncated);
                }
                else
                {
                    w.WriteString("error", o.Error ?? BadRequest);
                    w.WriteString("message", o.Message ?? "");
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("remainingCalls", lease.RemainingCalls);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static void WriteRawJsonOrString(Utf8JsonWriter w, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.WriteTo(w);
        }
        catch (JsonException)
        {
            w.WriteStringValue(json);
        }
    }

    private static async Task WriteBudgetedJsonAsync(
        Stream workspace,
        HttpStatusCode status,
        byte[] jsonBytes,
        CodeModeLease lease,
        CancellationToken ct)
    {
        if (!lease.TryReserveResponseBytes(jsonBytes.Length))
        {
            await WriteRawHttpAsync(workspace, HttpStatusCode.TooManyRequests, BudgetExceededFallbackJson, ct).ConfigureAwait(false);
            return;
        }
        await WriteRawHttpAsync(workspace, status, jsonBytes, ct).ConfigureAwait(false);
    }

    private static Task WriteErrorAsync(Stream workspace, HttpStatusCode status, string code, string message, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", false);
            w.WriteString("error", code);
            w.WriteString("message", message);
            w.WriteEndObject();
        }
        return WriteRawHttpAsync(workspace, status, ms.ToArray(), ct);
    }

    private static async Task WriteRawHttpAsync(Stream workspace, HttpStatusCode status, byte[] body, CancellationToken ct)
    {
        var reason = status switch
        {
            HttpStatusCode.OK => "OK",
            HttpStatusCode.BadRequest => "Bad Request",
            HttpStatusCode.Unauthorized => "Unauthorized",
            HttpStatusCode.Forbidden => "Forbidden",
            HttpStatusCode.NotFound => "Not Found",
            HttpStatusCode.MethodNotAllowed => "Method Not Allowed",
            HttpStatusCode.RequestEntityTooLarge => "Payload Too Large",
            HttpStatusCode.TooManyRequests => "Too Many Requests",
            HttpStatusCode.GatewayTimeout => "Gateway Timeout",
            _ => "Internal Server Error",
        };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(int)status} {reason}\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + $"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n"
            + "Cache-Control: no-store\r\n"
            + "Connection: close\r\n\r\n");
        await workspace.WriteAsync(head, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await workspace.WriteAsync(body, ct).ConfigureAwait(false);
        await workspace.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed class PayloadTooLargeException : Exception;

    private sealed class BoundedWriteStream(int maxBytes) : Stream
    {
        private readonly MemoryStream _ms = new();

        public byte[] ToArray() => _ms.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _ms.Length;
        public override long Position { get => _ms.Position; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > 0 && _ms.Length + count > maxBytes)
                throw new PayloadTooLargeException();
            _ms.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!buffer.IsEmpty && _ms.Length + buffer.Length > maxBytes)
                throw new PayloadTooLargeException();
            _ms.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _ms.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed record ToolEntry(string Name, string Group, string Description, string ParametersSchema);
    private sealed record ParsedCallItem(string Id, string Tool, string ArgumentsJson);

    private sealed record CallOutcome(
        string Id,
        bool Ok,
        HttpStatusCode StatusCode,
        string Tool,
        string Outcome,
        string? Content,
        bool Truncated,
        string? Error,
        string? Message)
    {
        public static CallOutcome Fail(string id, string tool, HttpStatusCode status, string error, string message) =>
            new(id, Ok: false, status, tool, error, Content: null, Truncated: false, error, message);
    }
}
