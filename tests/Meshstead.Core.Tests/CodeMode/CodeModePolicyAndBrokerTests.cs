using System.Collections.Frozen;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.CodeMode;
using Meshstead.Tools.Git;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Core.Tests.CodeMode;

public sealed class CodeModePolicyAndBrokerTests
{
    private static readonly OrgId Org = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly RoomId SharedRoom = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    private static readonly ThreadId Thread = new(Guid.Parse("33333333-3333-3333-3333-333333333333"));
    private static readonly PersonId Alice = new(Guid.Parse("44444444-4444-4444-4444-444444444444"));
    private static readonly PersonId Bob = new(Guid.Parse("55555555-5555-5555-5555-555555555555"));
    private static readonly AgentId Agent = new("assistant");
    private static readonly TurnId Turn = new(Guid.Parse("66666666-6666-6666-6666-666666666666"));

    private static string PersonKey => WorkspaceKey.ForPerson(Alice.Value, Agent.Value);
    private static string RoomKey => WorkspaceKey.ForRoom(SharedRoom.Value);
    private static string ScratchKey => WorkspaceKey.ForScratch(Guid.Parse("77777777-7777-7777-7777-777777777777"));
    private static string McpKey => WorkspaceKey.ForMcp(Org.Value, "docs");

    private static TurnContext MakeContext(IReadOnlySet<PersonId>? audience = null) =>
        new(Org, SharedRoom, Thread, Alice, audience ?? new HashSet<PersonId> { Alice, Bob }, Agent, Agent,
            [new Initiator(InitiatorKind.Person, Alice.Value.ToString())], Turn);

    private static OrgSnapshot MakeOrgSnapshot() => new(
        Org,
        new Dictionary<PersonId, OrgRole> { [Alice] = OrgRole.Admin, [Bob] = OrgRole.Member },
        new Dictionary<RoomId, IReadOnlySet<PersonId>> { [SharedRoom] = new HashSet<PersonId> { Alice, Bob } });

    private static Organization MakeOrgDoc(IReadOnlyCollection<string>? disabledPlugins = null)
    {
        var org = new Organization { Id = Org.Value, Name = "Test Org" };
        if (disabledPlugins is not null)
            org.DisabledPlugins = [.. disabledPlugins];
        return org;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixedPolicy(EgressPolicy policy) : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(policy);
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, string? workspaceKey, CancellationToken ct) => Task.FromResult(policy);
        public Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct) => Task.FromResult(policy);
    }

    private sealed class StaticSecrets(params string[] values) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(values);
    }

    private sealed class ThrowingSecrets : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => throw new InvalidOperationException("boom");
    }

    private sealed class StubTool(
        string name,
        ToolEffect effect = ToolEffect.Read,
        string group = ToolGroups.Knowledge,
        string description = "Stub tool",
        TimeSpan? timeout = null,
        Func<ToolCall, TurnContext, IServiceProvider, CancellationToken, Task<ApprovalNeed?>>? approval = null,
        Func<ToolCall, TurnContext, IServiceProvider, CancellationToken, Task<ToolResult>>? invoke = null) : ITool
    {
        public ToolDefinition Definition { get; } = new(
            name,
            description,
            """{"type":"object","properties":{"q":{"type":"string"}}}""",
            effect,
            timeout ?? TimeSpan.FromSeconds(10),
            Group: group);

        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            approval is not null ? approval(call, ctx, services, ct) : Task.FromResult<ApprovalNeed?>(null);

        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            invoke is not null
                ? invoke(call, ctx, services, ct)
                : Task.FromResult(ToolResult.Ok($"ok:{name}", Visibility.Of(Scope.Room(ctx.Room))));
    }

    private sealed class FixedOrgSnapshotSource(OrgSnapshot snapshot) : IOrgSnapshotSource
    {
        public Task<OrgSnapshot> GetAsync(OrgId org, CancellationToken ct) => Task.FromResult(snapshot);
    }

    private sealed class StubPluginCatalog(IReadOnlyDictionary<string, string> toolPlugins) : IPluginCatalog
    {
        public IReadOnlyList<PluginInfo> All => [];
        public string? PluginOfTool(string toolName) => toolPlugins.TryGetValue(toolName, out var p) ? p : null;
        public string? PluginOfConnectionKind(string kindId) => null;
        public string? PluginOfOAuthApp(string oauthAppId) => null;
        public bool TryGet(string pluginId, out PluginInfo? info)
        {
            info = null;
            return false;
        }
    }

    [Fact]
    public void ExecuteCodeTool_description_stays_under_limit_and_documents_code_mode()
    {
        var desc = new ExecuteCodeTool().Definition.Description;
        desc.Length.ShouldBeLessThanOrEqualTo(1_010);
        desc.Length.ShouldBeLessThan(ToolRegistry.MaxDescriptionChars);
        desc.ShouldContain("$MESHSTEAD_CODE_MODE_URL/v1/tools");
        desc.ShouldContain("$MESHSTEAD_CODE_MODE_TOKEN");
    }

    [Fact]
    public void Lease_minting_accepts_p_and_r_and_refuses_scratch_and_mcp()
    {
        var ctx = MakeContext();
        var allowed = new[] { "read_file" }.ToFrozenSet(StringComparer.Ordinal);
        var exp = DateTimeOffset.UtcNow.AddMinutes(5);

        using var pLease = CodeModeLease.Mint(PersonKey, ctx, allowed, exp);
        pLease.Token.Length.ShouldBe(43);
        pLease.IsLive.ShouldBeTrue();
        pLease.MatchesToken(pLease.Token).ShouldBeTrue();
        pLease.MatchesToken(pLease.Token + "x").ShouldBeFalse();
        pLease.ToString().ShouldNotContain(pLease.Token);

        using var rLease = CodeModeLease.Mint(RoomKey, ctx, allowed, exp);
        rLease.IsLive.ShouldBeTrue();

        Should.Throw<ArgumentException>(() => CodeModeLease.Mint(ScratchKey, ctx, allowed, exp));
        Should.Throw<ArgumentException>(() => CodeModeLease.Mint(McpKey, ctx, allowed, exp));
        Should.Throw<ArgumentException>(() => CodeModeLease.Mint("invalid", ctx, allowed, exp));
    }

    [Fact]
    public void Lease_revocation_expiry_and_budgets_are_enforced_atomically()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), new[] { "read_file" }.ToFrozenSet(StringComparer.Ordinal),
            clock.Now.AddSeconds(30), clock: clock);

        for (var i = 0; i < CodeModeLimits.MaxCallsPerLease; i++)
            lease.TryReserveCall().ShouldBeTrue();
        lease.TryReserveCall().ShouldBeFalse();
        lease.RemainingCalls.ShouldBe(0);

        lease.TryReserveResponseBytes(CodeModeLimits.MaxSingleResponseBytes + 1).ShouldBeFalse();
        lease.TryReserveResponseBytes(256 * 1024).ShouldBeTrue();
        lease.TryReserveResponseBytes(256 * 1024).ShouldBeTrue();
        lease.TryReserveResponseBytes(256 * 1024).ShouldBeTrue();
        lease.TryReserveResponseBytes(256 * 1024).ShouldBeTrue();
        lease.TryReserveResponseBytes(1).ShouldBeFalse();

        clock.Now = clock.Now.AddSeconds(30);
        lease.IsLive.ShouldBeFalse();
        lease.MatchesToken(lease.Token).ShouldBeFalse();

        var lease2 = CodeModeLease.Mint(RoomKey, MakeContext(), new[] { "read_file" }.ToFrozenSet(StringComparer.Ordinal),
            clock.Now.AddSeconds(30), clock: clock);
        lease2.IsLive.ShouldBeTrue();
        lease2.Revoke();
        lease2.IsLive.ShouldBeFalse();
        lease2.MatchesToken(lease2.Token).ShouldBeFalse();
    }

    [Theory]
    [InlineData("execute_code", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("terminal", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("skill_run_script", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("process", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("browser", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("workspace_preview", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("delegate_task", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("share_file", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("write_file", ToolEffect.Write, ToolGroups.Workspace)]
    [InlineData("edit_file", ToolEffect.Write, ToolGroups.Workspace)]
    // False-Read side-effect built-ins: MUST be blocked even when ToolEffect == Read!
    [InlineData("react_to_message", ToolEffect.Read, ToolGroups.Other)]
    [InlineData("scratchpad", ToolEffect.Read, ToolGroups.Other)]
    [InlineData("render_card", ToolEffect.Read, ToolGroups.Other)]
    [InlineData("job_check", ToolEffect.Read, ToolGroups.Jobs)]
    // Admin & network-probing tools (including Read ones!)
    [InlineData("admin_inspect_harness", ToolEffect.Read, ToolGroups.Other)]
    [InlineData("admin_discover_local_providers", ToolEffect.Read, ToolGroups.Other)]
    [InlineData("admin_manage_agent", ToolEffect.Write, ToolGroups.Other)]
    [InlineData("mcp_register_server", ToolEffect.Write, ToolGroups.Other)]
    [InlineData("mcp_enable_tools", ToolEffect.Write, ToolGroups.Other)]
    [InlineData("network_allow_endpoints", ToolEffect.Write, ToolGroups.Other)]
    // Device & LAN bridge tools
    [InlineData("device_status", ToolEffect.Read, ToolGroups.Device)]
    [InlineData("device_mcp_app_read", ToolEffect.Read, ToolGroups.Device)]
    [InlineData("bridge_mcp_lan_status", ToolEffect.Read, ToolGroups.Device)]
    // Vault, secret & inline credential setup tools
    [InlineData("vault_fill", ToolEffect.Write, ToolGroups.Vault)]
    [InlineData("request_credentials", ToolEffect.Write, ToolGroups.Vault)]
    [InlineData("ssh_key_generate", ToolEffect.Write, ToolGroups.Other)]
    [InlineData("request_mail_calendar_config", ToolEffect.Write, ToolGroups.Other)]
    [InlineData("admin_request_config", ToolEffect.Write, ToolGroups.Other)]
    [InlineData("custom_vault_tool", ToolEffect.Read, ToolGroups.Vault)]
    public void Policy_hard_blocks_all_forbidden_categories_regardless_of_effect(string toolName, ToolEffect effect, string group)
    {
        var policy = new CodeModeToolPolicy();
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), new[] { toolName }.ToFrozenSet(StringComparer.Ordinal), DateTimeOffset.UtcNow.AddMinutes(5));
        var tool = new StubTool(toolName, effect, group);

        var decision = policy.EvaluateBuiltIn(toolName, tool, lease, MakeOrgDoc());
        decision.Allowed.ShouldBeFalse();
        decision.ErrorCode.ShouldBe(CodeModeToolPolicy.BlockedCategory);
    }

    [Fact]
    public void Policy_checks_assignment_plugin_enablement_effect_and_allowlist()
    {
        var policy = new CodeModeToolPolicy();
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(),
            new[] { "read_file", "memory_save", "ha_get_state", "future_unlisted_read" }.ToFrozenSet(StringComparer.Ordinal),
            DateTimeOffset.UtcNow.AddMinutes(5));

        var plugins = new StubPluginCatalog(new Dictionary<string, string> { ["ha_get_state"] = "homeassistant" });

        policy.EvaluateBuiltIn("read_file", new StubTool("read_file", ToolEffect.Read), lease, MakeOrgDoc(), plugins)
            .Allowed.ShouldBeTrue();

        policy.EvaluateBuiltIn("list_files", new StubTool("list_files", ToolEffect.Read), lease, MakeOrgDoc(), plugins)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.UnauthorizedTool);

        policy.EvaluateBuiltIn("ha_get_state", new StubTool("ha_get_state", ToolEffect.Read), lease, MakeOrgDoc(["homeassistant"]), plugins)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.UnauthorizedTool);

        policy.EvaluateBuiltIn("memory_save", new StubTool("memory_save", ToolEffect.Write), lease, MakeOrgDoc(), plugins)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.MutatingTool);

        policy.EvaluateBuiltIn("future_unlisted_read", new StubTool("future_unlisted_read", ToolEffect.Read), lease, MakeOrgDoc(), plugins)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.BlockedCategory);
    }

    [Fact]
    public void Policy_allows_read_only_app_tools_and_blocks_mutating_app_tools()
    {
        var policy = new CodeModeToolPolicy();
        var appTools = new[]
        {
            "app_list", "app_read_state", "app_sql_query", "app_get_bundle",
            "app_publish", "app_write_state", "app_sql_exec",
        };
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), appTools.ToFrozenSet(StringComparer.Ordinal),
            DateTimeOffset.UtcNow.AddMinutes(5));
        var org = MakeOrgDoc();

        policy.EvaluateBuiltIn("app_list", new StubTool("app_list", ToolEffect.Read, ToolGroups.Apps), lease, org)
            .Allowed.ShouldBeTrue();
        policy.EvaluateBuiltIn("app_read_state", new StubTool("app_read_state", ToolEffect.Read, ToolGroups.Apps), lease, org)
            .Allowed.ShouldBeTrue();
        policy.EvaluateBuiltIn("app_sql_query", new StubTool("app_sql_query", ToolEffect.Read, ToolGroups.Apps), lease, org)
            .Allowed.ShouldBeTrue();
        policy.EvaluateBuiltIn("app_get_bundle", new StubTool("app_get_bundle", ToolEffect.Read, ToolGroups.Apps), lease, org)
            .Allowed.ShouldBeTrue();

        policy.EvaluateBuiltIn("app_publish", new StubTool("app_publish", ToolEffect.Write, ToolGroups.Apps), lease, org)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.MutatingTool);
        policy.EvaluateBuiltIn("app_write_state", new StubTool("app_write_state", ToolEffect.Write, ToolGroups.Apps), lease, org)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.MutatingTool);
        policy.EvaluateBuiltIn("app_sql_exec", new StubTool("app_sql_exec", ToolEffect.Write, ToolGroups.Apps), lease, org)
            .ErrorCode.ShouldBe(CodeModeToolPolicy.MutatingTool);
    }

    [Fact]
    public void Policy_enforces_trusted_read_model_visible_enabled_for_mcp()
    {
        var policy = new CodeModeToolPolicy();
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), new[] { "mcp_docs_search" }.ToFrozenSet(StringComparer.Ordinal), DateTimeOffset.UtcNow.AddMinutes(5));

        var spec = new McpToolSpec("search", "mcp_docs_search", "Search docs", """{"type":"object"}""", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false);
        var trusted = new McpServer { Slug = "docs", Name = "Docs", Enabled = true, Trust = McpTrustLevel.Trusted, Tools = [spec] };
        policy.EvaluateMcp("mcp_docs_search", trusted, spec, lease).Allowed.ShouldBeTrue();

        var untrusted = new McpServer { Slug = "docs", Name = "Docs", Enabled = true, Trust = McpTrustLevel.Untrusted, Tools = [spec] };
        policy.EvaluateMcp("mcp_docs_search", untrusted, spec, lease).ErrorCode.ShouldBe(CodeModeToolPolicy.UntrustedMcp);

        var hiddenSpec = spec with { ModelVisible = false };
        policy.EvaluateMcp("mcp_docs_search", trusted, hiddenSpec, lease).ErrorCode.ShouldBe(CodeModeToolPolicy.UntrustedMcp);

        var writeSpec = spec with { Effect = ToolEffect.Write, ReadOnlyHint = false };
        policy.EvaluateMcp("mcp_docs_search", trusted, writeSpec, lease).ErrorCode.ShouldBe(CodeModeToolPolicy.MutatingTool);

        var overridden = new McpServer
        {
            Slug = "docs",
            Name = "Docs",
            Enabled = true,
            Trust = McpTrustLevel.Trusted,
            Tools = [spec],
            ToolEffectOverrides = new Dictionary<string, ToolEffect> { ["search"] = ToolEffect.Write },
        };
        policy.EvaluateMcp("mcp_docs_search", overridden, spec, lease).ErrorCode.ShouldBe(CodeModeToolPolicy.MutatingTool);

        var disabled = new McpServer { Slug = "docs", Name = "Docs", Enabled = true, Trust = McpTrustLevel.Trusted, Tools = [spec], DisabledTools = ["search"] };
        policy.EvaluateMcp("mcp_docs_search", disabled, spec, lease).ErrorCode.ShouldBe(CodeModeToolPolicy.UnauthorizedTool);
    }

    [Fact]
    public async Task Sanitizer_collapses_split_secrets_strips_plane14_ansi_lease_token_and_fails_closed()
    {
        const string fakeKey = "sk-proj-AbCdEf1234567890GhIjKlMnOpQrStUvWxYz";
        const string leaseToken = "zYxWvUtSrQpOnMlKjIhGfEdCbA_0123456789-abcdef";
        var splitKey = "s\u200Bk-proj-AbCdEf1234567890GhIjKlMnOpQrStUvWxYz";
        var raw = $"\u001b[31mLeak:\u001b[0m {splitKey} \U000E0041\U000E0042\u202E token={leaseToken}";

        var sanitizer = new CodeModeResultSanitizer([new StaticSecrets(fakeKey)]);
        var (cleaned, truncated) = await sanitizer.SanitizeAsync(raw, leaseToken);

        truncated.ShouldBeFalse();
        cleaned.ShouldNotContain("sk-proj-AbCdEf1234567890");
        cleaned.ShouldNotContain(leaseToken);
        cleaned.ShouldNotContain("\u200B");
        cleaned.ShouldNotContain("\U000E0041");
        cleaned.ShouldNotContain("\u202E");
        cleaned.ShouldNotContain("\u001b[");

        // Fail closed on exception from IKnownSecrets.
        var failing = new CodeModeResultSanitizer([new ThrowingSecrets()]);
        var (failClosed, _) = await failing.SanitizeAsync("hello", leaseToken);
        failClosed.ShouldBe(SecretForms.Unchecked);

        // Surrogate-safe truncation at 32,768 chars.
        var emojiPayload = new string('a', CodeModeLimits.MaxPerCallResultChars - 1) + "😀tail";
        var (cut, wasCut) = await sanitizer.SanitizeAsync(emojiPayload, leaseToken);
        wasCut.ShouldBeTrue();
        cut.Length.ShouldBe(CodeModeLimits.MaxPerCallResultChars - 1);
        char.IsHighSurrogate(cut[^1]).ShouldBeFalse();
    }

    [Fact]
    public async Task EgressWindows_admits_code_mode_when_OrgOn_is_false_without_polluting_record_and_refuses_s_and_m()
    {
        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        var ctx = MakeContext();
        var allowed = new[] { "read_file" }.ToFrozenSet(StringComparer.Ordinal);

        // No open lease -> NoCommand (and does NOT pollute NetworkUse/Record)
        using (var noLeaseWin = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None))
        {
            using var conn = windows.Register(RoomKey);
            var verdict = conn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64);
            verdict!.Refused.ShouldBe(EgressRefusal.NoCommand);
            noLeaseWin.Record.IsEmpty.ShouldBeTrue();
        }

        // Open with live CodeModeLease while OrgOn == false -> admitted! Record stays empty!
        var lease = CodeModeLease.Mint(RoomKey, ctx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));
        using (var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: lease))
        {
            using var conn = windows.Register(RoomKey);
            conn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
            conn.CodeModeAdmitted.ShouldBeTrue();
            conn.Open().Refused.ShouldBeNull();
            conn.Moved(123, 456);
            conn.TryResolveCodeMode(lease.Token, out var resolved).ShouldBeTrue();
            ReferenceEquals(resolved, lease).ShouldBeTrue();
            win.Record.IsEmpty.ShouldBeTrue();
        }
        lease.IsLive.ShouldBeFalse();

        // Scratch s- and MCP m- keys are hard refused with Off.
        using (var sConn = windows.Register(ScratchKey))
            sConn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64)!.Refused.ShouldBe(EgressRefusal.Off);
        using (var mConn = windows.Register(McpKey))
            mConn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64)!.Refused.ShouldBe(EgressRefusal.Off);
    }

    [Fact]
    public async Task EgressWindows_admits_connect_port_80_for_node_fetch_and_refuses_connect_443_and_s_m()
    {
        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        var ctx = MakeContext();
        var allowed = new[] { "read_file" }.ToFrozenSet(StringComparer.Ordinal);

        // No open lease -> CONNECT :80 refused with NoCommand (does NOT pollute Record).
        using (var noLeaseWin = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None))
        {
            using var conn = windows.Register(RoomKey);
            conn.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64)!
                .Refused.ShouldBe(EgressRefusal.NoCommand);
            noLeaseWin.Record.IsEmpty.ShouldBeTrue();
        }

        // Open with live CodeModeLease while OrgOn == false:
        // - CONNECT tools.meshstead.internal:80 is admitted (Node 24 undici fetch with NODE_USE_ENV_PROXY=1).
        // - CONNECT tools.meshstead.internal:443 is refused (Code Mode speaks plaintext HTTP/1.1, not TLS).
        var lease = CodeModeLease.Mint(RoomKey, ctx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));
        using (var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: lease))
        {
            using (var conn80 = windows.Register(RoomKey))
            {
                conn80.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
                conn80.CodeModeAdmitted.ShouldBeTrue();
                conn80.Open().Refused.ShouldBeNull();
                conn80.TryResolveCodeMode(lease.Token, out var resolved).ShouldBeTrue();
                ReferenceEquals(resolved, lease).ShouldBeTrue();
            }

            using (var conn443 = windows.Register(RoomKey))
            {
                var verdict443 = conn443.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, EgressDecision.HttpsPort, overRate: false, maxOpen: 64)!;
                verdict443.Refused.ShouldBe(EgressRefusal.Port);
                verdict443.Figure.ShouldBe(EgressDecision.HttpsPort);
                conn443.CodeModeAdmitted.ShouldBeFalse();
                win.Record.IsEmpty.ShouldBeTrue();
            }
        }
        lease.IsLive.ShouldBeFalse();

        // OrgOn == true (both restricted allowlist and open modes): CONNECT :443 MUST NOT fall through to
        // external EgressDecision.Decide / RefuseLocked (no bogus approval cards, no external DNS dial, empty Record).
        var restrictedWindows = new EgressWindows(new FixedPolicy(EgressPolicy.Restricted(new HashSet<string> { "example.com" })));
        var restrictedLease = CodeModeLease.Mint(RoomKey, ctx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));
        using (var win = await restrictedWindows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: restrictedLease))
        {
            using var conn443 = restrictedWindows.Register(RoomKey);
            var verdict = conn443.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, EgressDecision.HttpsPort, overRate: false, maxOpen: 64)!;
            verdict.Refused.ShouldBe(EgressRefusal.Port);
            verdict.Figure.ShouldBe(EgressDecision.HttpsPort);
            conn443.CodeModeAdmitted.ShouldBeFalse();
            win.Record.IsEmpty.ShouldBeTrue();
        }

        var openWindows = new EgressWindows(new FixedPolicy(new EgressPolicy(OrgOn: true)));
        var openLease = CodeModeLease.Mint(RoomKey, ctx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));
        using (var win = await openWindows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: openLease))
        {
            using var conn443 = openWindows.Register(RoomKey);
            var verdict = conn443.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, EgressDecision.HttpsPort, overRate: false, maxOpen: 64)!;
            verdict.Refused.ShouldBe(EgressRefusal.Port);
            verdict.Figure.ShouldBe(EgressDecision.HttpsPort);
            conn443.CodeModeAdmitted.ShouldBeFalse();
            win.Record.IsEmpty.ShouldBeTrue();
        }

        // Scratch s- and MCP m- keys are hard refused on CONNECT :80.
        using (var sConn = windows.Register(ScratchKey))
            sConn.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64)!.Refused.ShouldBe(EgressRefusal.Off);
        using (var mConn = windows.Register(McpKey))
            mConn.Admit(EgressKind.Connect, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64)!.Refused.ShouldBe(EgressRefusal.Off);
    }

    [Fact]
    public async Task EgressWindows_disambiguates_concurrent_leases_in_shared_room_and_cuts_only_closed_window()
    {
        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        var ctx = MakeContext();
        var allowed = new[] { "read_file" }.ToFrozenSet(StringComparer.Ordinal);
        var leaseA = CodeModeLease.Mint(RoomKey, ctx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));
        var leaseB = CodeModeLease.Mint(RoomKey, ctx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));

        var winA = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: leaseA);
        using var winB = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: leaseB);

        using var connA = windows.Register(RoomKey);
        using var connB = windows.Register(RoomKey);
        connA.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
        connB.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
        connA.Open().Refused.ShouldBeNull();
        connB.Open().Refused.ShouldBeNull();

        connA.TryResolveCodeMode(leaseA.Token, out var gotA).ShouldBeTrue();
        ReferenceEquals(gotA, leaseA).ShouldBeTrue();
        connB.TryResolveCodeMode(leaseB.Token, out var gotB).ShouldBeTrue();
        ReferenceEquals(gotB, leaseB).ShouldBeTrue();

        winA.Dispose();
        connA.Cut.IsCancellationRequested.ShouldBeTrue();
        connB.Cut.IsCancellationRequested.ShouldBeFalse();
        leaseA.IsLive.ShouldBeFalse();
        leaseB.IsLive.ShouldBeTrue();
        connB.TryResolveCodeMode(leaseA.Token, out _).ShouldBeFalse();
        connB.TryResolveCodeMode(leaseB.Token, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Broker_serves_origin_and_absolute_form_chunked_batch_visibility_approval_timeout_and_budgets()
    {
        const string fakeKey = "sk-proj-BrokerCanary1234567890ABCDEFGHIJKL";
        var orgDoc = MakeOrgDoc();
        var orgSnap = MakeOrgSnapshot();

        var tools = new ITool[]
        {
            new StubTool("knowledge_search", ToolEffect.Read, ToolGroups.Knowledge, "Search knowledge base",
                invoke: (c, ctx, _, _) => Task.FromResult(ToolResult.Ok($"found:{c.ArgumentsJson}", Visibility.Of(Scope.Room(ctx.Room))))),
            new StubTool("read_file", ToolEffect.Read, ToolGroups.Workspace, "Read workspace file",
                invoke: (_, ctx, _, _) => Task.FromResult(ToolResult.Ok($"s\u200Bk-proj-BrokerCanary1234567890ABCDEFGHIJKL \U000E0041", Visibility.Of(Scope.Room(ctx.Room))))),
            new StubTool("list_read", ToolEffect.Read, ToolGroups.Lists, "Read a list",
                invoke: (_, _, _, _) => Task.FromResult(ToolResult.Ok("private secret list", Visibility.Of(Scope.Person(Alice))))),
            new StubTool("mail_search", ToolEffect.Read, ToolGroups.Mail, "Search mail",
                approval: (_, ctx, _, _) => Task.FromResult<ApprovalNeed?>(new ApprovalNeed("Personal mail", Scope.Person(ctx.Speaker)))),
            new StubTool("session_search", ToolEffect.Read, ToolGroups.Other, "Declined tool",
                approval: (_, _, _, _) => Task.FromResult<ApprovalNeed?>(ApprovalNeed.Fails("Bad query"))),
            new StubTool("web_fetch", ToolEffect.Read, ToolGroups.Web, "Slow fetch", timeout: TimeSpan.FromMilliseconds(80),
                invoke: async (_, _, _, ct) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return ToolResult.Ok("never", Visibility.Of(Scope.Room(SharedRoom)));
                }),
            new StubTool("write_file", ToolEffect.Write, ToolGroups.Workspace, "Write file"),
            new StubTool("react_to_message", ToolEffect.Read, ToolGroups.Other, "False-Read side effect"),
        };

        var services = new ServiceCollection();
        services.AddScoped<ToolCallScope>();
        services.AddSingleton<IOrgSnapshotSource>(new FixedOrgSnapshotSource(orgSnap));
        using var sp = services.BuildServiceProvider();

        var registry = new ToolRegistry(tools);
        var clock = TimeProvider.System;
        var broker = new CodeModeBroker(
            registry,
            new CodeModeToolPolicy(),
            new CodeModeResultSanitizer([new StaticSecrets(fakeKey)]),
            sp.GetRequiredService<IServiceScopeFactory>(),
            clock,
            plugins: null,
            logger: null,
            livenessOverride: (_, _, _) => Task.FromResult<Organization?>(orgDoc));

        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        var allowed = tools.Select(t => t.Definition.Name).ToFrozenSet(StringComparer.Ordinal);
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), allowed, clock.GetUtcNow().AddMinutes(5), clock: clock);
        using var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: lease);

        // 1. Absolute-form GET http://tools.meshstead.internal:80/v1/tools?q=knowledge
        var listResp = await SendRawAsync(windows, broker,
            $"GET http://tools.meshstead.internal:80/v1/tools?q=knowledge HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\nConnection: close\r\n\r\n");
        listResp.Status.ShouldBe(200);
        listResp.Body.ShouldContain("knowledge_search");
        listResp.Body.ShouldNotContain("write_file");
        listResp.Body.ShouldNotContain("react_to_message");

        // 2. Missing/invalid token -> 401
        var badAuth = await SendRawAsync(windows, broker,
            "GET /v1/tools HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer wrong-token\r\n\r\n");
        badAuth.Status.ShouldBe(401);
        badAuth.Body.ShouldContain(CodeModeBroker.InvalidOrExpiredToken);

        // 3. Chunked Transfer-Encoding POST /v1/call batch mixing allowed + blocked + split-secret scrubbing
        var batchJson = """{"calls":[{"id":"1","tool":"knowledge_search","arguments":{"q":"hi"}},{"id":"2","tool":"read_file","arguments":{}},{"id":"3","tool":"write_file","arguments":{}},{"id":"4","tool":"react_to_message","arguments":{}}]}""";
        var chunked = $"{Encoding.UTF8.GetByteCount(batchJson):X}\r\n{batchJson}\r\n0\r\n\r\n";
        var batchResp = await SendRawAsync(windows, broker,
            $"POST http://tools.meshstead.internal/v1/call HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\n\r\n{chunked}");
        batchResp.Status.ShouldBe(200);
        using (var doc = JsonDocument.Parse(batchResp.Body))
        {
            var results = doc.RootElement.GetProperty("results").EnumerateArray().ToList();
            results.Count.ShouldBe(4);
            results[0].GetProperty("ok").GetBoolean().ShouldBeTrue();
            results[1].GetProperty("ok").GetBoolean().ShouldBeTrue();
            results[1].GetProperty("content").GetString()!.ShouldNotContain("BrokerCanary1234567890");
            results[1].GetProperty("content").GetString()!.ShouldNotContain("\U000E0041");
            results[2].GetProperty("error").GetString().ShouldBe(CodeModeToolPolicy.BlockedCategory);
            results[3].GetProperty("error").GetString().ShouldBe(CodeModeToolPolicy.BlockedCategory);
        }

        // 4. Shared-room VisibilityPolicy withholding -> 403 visibility_withheld
        var privJson = """{"tool":"list_read","arguments":{}}""";
        var privResp = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, privJson));
        privResp.Status.ShouldBe(403);
        using (var privDoc = JsonDocument.Parse(privResp.Body))
        {
            privDoc.RootElement.GetProperty("error").GetString().ShouldBe(CodeModeBroker.VisibilityWithheld);
            privDoc.RootElement.GetProperty("message").GetString().ShouldBe(SubagentDelegationPolicy.WithheldResult);
        }
        privResp.Body.ShouldNotContain("private secret list");

        // 5. ApprovalNeededAsync -> 403 approval_required; Failure -> 400 tool_declined
        var approvalResp = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, """{"tool":"mail_search","arguments":{}}"""));
        approvalResp.Status.ShouldBe(403);
        approvalResp.Body.ShouldContain(CodeModeBroker.ApprovalRequired);

        var declinedResp = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, """{"tool":"session_search","arguments":{}}"""));
        declinedResp.Status.ShouldBe(400);
        declinedResp.Body.ShouldContain(CodeModeBroker.ToolDeclined);

        // 6. Batch > 8 -> 400 bad_request
        var tooManyCalls = string.Join(",", Enumerable.Range(1, 9).Select(i => $$$"""{"id":"{{{i}}}","tool":"knowledge_search","arguments":{}}"""));
        var bigBatch = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, $$"""{"calls":[{{tooManyCalls}}]}"""));
        bigBatch.Status.ShouldBe(400);
        bigBatch.Body.ShouldContain(CodeModeBroker.BadRequest);

        // 7. Body > 64 KiB -> 413 payload_too_large; unsupported Content-Encoding -> 413
        var oversized = new string('x', CodeModeLimits.MaxRequestBodyBytes + 1);
        var tooLarge = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, oversized));
        tooLarge.Status.ShouldBe(413);
        tooLarge.Body.ShouldContain(CodeModeBroker.PayloadTooLarge);

        var gzipResp = await SendRawAsync(windows, broker,
            $"POST /v1/call HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\nContent-Encoding: gzip\r\nContent-Length: 2\r\n\r\n{{}}");
        gzipResp.Status.ShouldBe(413);

        // 8. Timeout -> 504 tool_timeout
        var timeoutResp = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, """{"tool":"web_fetch","arguments":{}}"""));
        timeoutResp.Status.ShouldBe(504);
        timeoutResp.Body.ShouldContain(CodeModeBroker.ToolTimeout);

        // 9. Exhaust call budget -> 26th call returns 429 budget_exhausted
        while (lease.RemainingCalls > 0)
        {
            var r = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, """{"tool":"knowledge_search","arguments":{}}"""));
            r.Status.ShouldBe(200);
        }
        var exhausted = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, """{"tool":"knowledge_search","arguments":{}}"""));
        exhausted.Status.ShouldBe(429);
        exhausted.Body.ShouldContain(CodeModeBroker.BudgetExhausted);

        // Record stays completely empty (zero NetworkUse pollution).
        win.Record.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task Subagent_effective_tools_intersection_and_window_dispose_cut_are_enforced()
    {
        var orgDoc = MakeOrgDoc();
        var orgSnap = MakeOrgSnapshot();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tools = new ITool[]
        {
            new StubTool("read_file", ToolEffect.Read, ToolGroups.Workspace, "Read file"),
            new StubTool("knowledge_search", ToolEffect.Read, ToolGroups.Knowledge, "Search knowledge",
                timeout: TimeSpan.FromSeconds(10),
                invoke: async (_, _, _, ct) =>
                {
                    started.SetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        return ToolResult.Ok("late", Visibility.Of(Scope.Room(SharedRoom)));
                    }
                    catch (OperationCanceledException)
                    {
                        canceled.SetResult();
                        throw;
                    }
                }),
        };

        var services = new ServiceCollection();
        services.AddScoped<ToolCallScope>();
        services.AddSingleton<IOrgSnapshotSource>(new FixedOrgSnapshotSource(orgSnap));
        using var sp = services.BuildServiceProvider();

        var broker = new CodeModeBroker(
            new ToolRegistry(tools),
            new CodeModeToolPolicy(),
            new CodeModeResultSanitizer(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            plugins: null,
            logger: null,
            livenessOverride: (_, _, _) => Task.FromResult<Organization?>(orgDoc));

        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));

        // Subagent intersection: agent has {read_file, knowledge_search}, EffectiveTools has {knowledge_search}.
        var intersected = new HashSet<string>(["read_file", "knowledge_search"], StringComparer.Ordinal);
        intersected.IntersectWith(["knowledge_search"]);
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), intersected.ToFrozenSet(StringComparer.Ordinal),
            DateTimeOffset.UtcNow.AddMinutes(5), delegationDepth: 1, parentSubagentRunId: Guid.NewGuid());
        var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: lease);

        // read_file is outside subagent EffectiveTools -> 403 unauthorized_tool
        var denied = await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, """{"tool":"read_file","arguments":{}}"""));
        denied.Status.ShouldBe(403);
        denied.Body.ShouldContain(CodeModeToolPolicy.UnauthorizedTool);

        // Start in-flight knowledge_search, then dispose window -> connection.Cut cancels tool promptly.
        using var conn = windows.Register(RoomKey);
        conn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
        conn.Open().Refused.ShouldBeNull();
        var c2s = new Pipe();
        var s2c = new Pipe();
        await using var clientStream = new DuplexStream(s2c.Reader.AsStream(), c2s.Writer.AsStream());
        await using var serverStream = new DuplexStream(c2s.Reader.AsStream(), s2c.Writer.AsStream());
        var rawReq = Encoding.UTF8.GetBytes(PostRequest("/v1/call", lease.Token, """{"tool":"knowledge_search","arguments":{}}"""));
        await clientStream.WriteAsync(rawReq);
        c2s.Writer.Complete();

        var serveTask = broker.ServeAsync(serverStream, conn, TimeSpan.FromSeconds(10), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        win.Dispose();
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await serveTask.WaitAsync(TimeSpan.FromSeconds(5));
        conn.Cut.IsCancellationRequested.ShouldBeTrue();
        lease.IsLive.ShouldBeFalse();
    }

    [Fact]
    public async Task Chunked_body_over_64KiB_returns_413_immediately_without_buffering_trailing_chunks_and_body_timeout_returns_400()
    {
        var orgDoc = MakeOrgDoc();
        var services = new ServiceCollection();
        services.AddScoped<ToolCallScope>();
        services.AddSingleton<IOrgSnapshotSource>(new FixedOrgSnapshotSource(MakeOrgSnapshot()));
        using var sp = services.BuildServiceProvider();

        var broker = new CodeModeBroker(
            new ToolRegistry([new StubTool("knowledge_search", ToolEffect.Read)]),
            new CodeModeToolPolicy(),
            new CodeModeResultSanitizer(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            plugins: null,
            logger: null,
            livenessOverride: (_, _, _) => Task.FromResult<Organization?>(orgDoc));

        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), new[] { "knowledge_search" }.ToFrozenSet(StringComparer.Ordinal), DateTimeOffset.UtcNow.AddMinutes(5));
        using var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: lease);

        // 1. Multi-chunk stream: 40 KiB + 40 KiB (exceeds 64 KiB) + huge trailing chunk.
        var chunk1 = new string('a', 40 * 1024);
        var chunk2 = new string('b', 40 * 1024);
        var trailingMarker = new string('z', 200 * 1024);
        var head = Encoding.ASCII.GetBytes(
            $"POST /v1/call HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\n\r\n");
        var bodyBytes = Encoding.ASCII.GetBytes(
            $"{chunk1.Length:X}\r\n{chunk1}\r\n{chunk2.Length:X}\r\n{chunk2}\r\n{trailingMarker.Length:X}\r\n{trailingMarker}\r\n0\r\n\r\n");

        var readStream = new CountingReadStream([.. head, .. bodyBytes]);
        using var responseMs = new MemoryStream();
        await using var serverStream = new DuplexStream(readStream, responseMs);
        using (var conn = windows.Register(RoomKey))
        {
            conn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
            conn.Open().Refused.ShouldBeNull();
            await broker.ServeAsync(serverStream, conn, TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        var responseText = Encoding.UTF8.GetString(responseMs.ToArray());
        responseText.ShouldStartWith("HTTP/1.1 413 ");
        responseText.ShouldContain(CodeModeBroker.PayloadTooLarge);
        // Drain is bounded to at most 64 KiB after rejection, so the 200 KiB trailing chunk is never read in full.
        readStream.TotalBytesRead.ShouldBeLessThan(head.Length + bodyBytes.Length);

        // 2. Body-read timeout (stalled stream after headers) -> 400 bad_request.
        var stallHead = Encoding.UTF8.GetBytes(
            $"POST /v1/call HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\nContent-Length: 100\r\nContent-Type: application/json\r\n\r\n{{\"to");
        var stallStream = new StallingAfterPrefixStream(stallHead);
        using var stallOut = new MemoryStream();
        await using var stallDuplex = new DuplexStream(stallStream, stallOut);
        using (var conn = windows.Register(RoomKey))
        {
            conn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, CodeModeLimits.VirtualPort, overRate: false, maxOpen: 64).ShouldBeNull();
            conn.Open().Refused.ShouldBeNull();
            await broker.ServeAsync(stallDuplex, conn, TimeSpan.FromMilliseconds(80), CancellationToken.None);
        }

        var stallResp = Encoding.UTF8.GetString(stallOut.ToArray());
        stallResp.ShouldStartWith("HTTP/1.1 400 ");
        stallResp.ShouldContain("timed out");
    }

    [Fact]
    public async Task Broker_validates_http_version_host_header_and_accepts_origin_form_port_443()
    {
        var orgDoc = MakeOrgDoc();
        var services = new ServiceCollection();
        services.AddScoped<ToolCallScope>();
        services.AddSingleton<IOrgSnapshotSource>(new FixedOrgSnapshotSource(MakeOrgSnapshot()));
        using var sp = services.BuildServiceProvider();

        var broker = new CodeModeBroker(
            new ToolRegistry([new StubTool("knowledge_search", ToolEffect.Read)]),
            new CodeModeToolPolicy(),
            new CodeModeResultSanitizer(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            plugins: null,
            logger: null,
            livenessOverride: (_, _, _) => Task.FromResult<Organization?>(orgDoc));

        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        var lease = CodeModeLease.Mint(RoomKey, MakeContext(), new[] { "knowledge_search" }.ToFrozenSet(StringComparer.Ordinal), DateTimeOffset.UtcNow.AddMinutes(5));
        using var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: lease);

        // Origin-form port 443 (matching ProxyRequest.Parse) MUST be admitted in EgressWindows.Admit.
        using (var conn443 = windows.Register(RoomKey))
        {
            conn443.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
            conn443.CodeModeAdmitted.ShouldBeTrue();
            conn443.Open().Refused.ShouldBeNull();
        }

        // Unsupported HTTP version -> 400
        (await SendRawAsync(windows, broker, $"GET /v1/tools HTTP/2.0\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\n\r\n"))
            .Status.ShouldBe(400);

        // Missing Host on HTTP/1.1 -> 400
        (await SendRawAsync(windows, broker, $"GET /v1/tools HTTP/1.1\r\nAuthorization: Bearer {lease.Token}\r\n\r\n"))
            .Status.ShouldBe(400);

        // Duplicate Host -> 400
        (await SendRawAsync(windows, broker, $"GET /v1/tools HTTP/1.1\r\nHost: tools.meshstead.internal\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\n\r\n"))
            .Status.ShouldBe(400);

        // Evil Host -> 400
        (await SendRawAsync(windows, broker, $"GET /v1/tools HTTP/1.1\r\nHost: evil.example\r\nAuthorization: Bearer {lease.Token}\r\n\r\n"))
            .Status.ShouldBe(400);

        // Valid Host: tools.meshstead.internal:443 -> 200
        (await SendRawAsync(windows, broker, $"GET /v1/tools HTTP/1.1\r\nHost: tools.meshstead.internal:443\r\nAuthorization: Bearer {lease.Token}\r\n\r\n", port: 443))
            .Status.ShouldBe(200);

        // Malformed % query param does NOT throw 500 (WebUtility.UrlDecode)
        (await SendRawAsync(windows, broker, $"GET /v1/tools?q=%ZZ%2 HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {lease.Token}\r\n\r\n"))
            .Status.ShouldBe(200);

        // Oversized id (> 64) and oversized tool (> 128) rejected with 400
        var bigId = new string('i', CodeModeLimits.MaxCallIdLength + 1);
        (await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, $$$"""{"calls":[{"id":"{{{bigId}}}","tool":"knowledge_search","arguments":{}}]}""")))
            .Status.ShouldBe(400);

        var bigTool = new string('t', CodeModeLimits.MaxToolNameLength + 1);
        (await SendRawAsync(windows, broker, PostRequest("/v1/call", lease.Token, $$$"""{"tool":"{{{bigTool}}}","arguments":{}}""")))
            .Status.ShouldBe(400);
    }

    [Fact]
    public async Task Discovery_sanitizes_mcp_metadata_hides_oauth_in_shared_rooms_and_caps_discovery_at_25()
    {
        const string fakeKey = "sk-proj-McpMetaCanary1234567890ABCDEFGHIJ";
        var orgDoc = MakeOrgDoc();
        var privateRoom = new RoomId(Room.PrivateRoomId(Alice, Agent));
        var privateCtx = new TurnContext(Org, privateRoom, Thread, Alice, new HashSet<PersonId> { Alice }, Agent, Agent,
            [new Initiator(InitiatorKind.Person, Alice.Value.ToString())], Turn);

        var pubSpec = new McpToolSpec(
            "search",
            "mcp_docs_search",
            $"Docs s\u200Bk-proj-McpMetaCanary1234567890ABCDEFGHIJ \U000E0041\u202E",
            """{"type":"object","properties":{"q":{"type":"string","description":"hint \u001b[31m\uE0042"}}}""",
            ToolEffect.Read,
            ReadOnlyHint: true,
            DestructiveHint: false);
        var oauthSpec = new McpToolSpec("list", "mcp_personal_list", "Personal OAuth list", """{"type":"object"}""",
            ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false);

        var servers = new List<McpServer>
        {
            new() { Slug = "docs", Name = "Docs", Enabled = true, Trust = McpTrustLevel.Trusted, AuthKind = McpAuthKind.None, Tools = [pubSpec] },
            new() { Slug = "personal", Name = "Personal", Enabled = true, Trust = McpTrustLevel.Trusted, AuthKind = McpAuthKind.OAuth, Tools = [oauthSpec] },
        };

        var policy = new CodeModeToolPolicy();
        var allowed = new[] { "mcp_docs_search", "mcp_personal_list" }.ToFrozenSet(StringComparer.Ordinal);
        var sharedLease = CodeModeLease.Mint(RoomKey, MakeContext(), allowed, DateTimeOffset.UtcNow.AddMinutes(5));
        var privateLease = CodeModeLease.Mint(PersonKey, privateCtx, allowed, DateTimeOffset.UtcNow.AddMinutes(5));

        // OAuth MCP refused in shared room, allowed in own private chat.
        policy.EvaluateMcp("mcp_personal_list", servers[1], oauthSpec, sharedLease).ErrorCode.ShouldBe(CodeModeToolPolicy.UnauthorizedTool);
        policy.EvaluateMcp("mcp_personal_list", servers[1], oauthSpec, privateLease).Allowed.ShouldBeTrue();

        var services = new ServiceCollection();
        services.AddScoped<ToolCallScope>();
        services.AddSingleton<IOrgSnapshotSource>(new FixedOrgSnapshotSource(MakeOrgSnapshot()));
        using var sp = services.BuildServiceProvider();

        var broker = new CodeModeBroker(
            new ToolRegistry([]),
            policy,
            new CodeModeResultSanitizer([new StaticSecrets(fakeKey)]),
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            plugins: null,
            logger: null,
            livenessOverride: (_, _, _) => Task.FromResult<Organization?>(orgDoc),
            mcpListOverride: (_, _, _) => Task.FromResult<IReadOnlyList<McpServer>>(servers));

        var windows = new EgressWindows(new FixedPolicy(EgressPolicy.Off));
        using var win = await windows.OpenAsync(RoomKey, Org, SharedRoom, static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]), null, CancellationToken.None, codeMode: sharedLease);

        // First discovery call returns sanitized mcp_docs_search and hides mcp_personal_list.
        var first = await SendRawAsync(windows, broker,
            $"GET /v1/tools HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {sharedLease.Token}\r\n\r\n");
        first.Status.ShouldBe(200);
        first.Body.ShouldContain("mcp_docs_search");
        first.Body.ShouldNotContain("mcp_personal_list");
        first.Body.ShouldNotContain("McpMetaCanary1234567890");
        first.Body.ShouldNotContain("\\uE0041");
        first.Body.ShouldNotContain("\\u202E");

        // Remaining 24 discovery calls succeed; 26th returns 429 budget_exhausted.
        for (var i = 1; i < CodeModeLimits.MaxDiscoveryCallsPerLease; i++)
        {
            (await SendRawAsync(windows, broker,
                $"GET /v1/tools HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {sharedLease.Token}\r\n\r\n"))
                .Status.ShouldBe(200);
        }
        var exhausted = await SendRawAsync(windows, broker,
            $"GET /v1/tools HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {sharedLease.Token}\r\n\r\n");
        exhausted.Status.ShouldBe(429);
        exhausted.Body.ShouldContain(CodeModeBroker.BudgetExhausted);
    }

    [Fact]
    public void CommandRun_subagent_intersection_retains_artifact_read_and_sanitizer_prewindows_large_output()
    {
        var agent = new AgentDefinition
        {
            Id = Agent.Value,
            OrgId = Org.Value,
            Tools = ["read_file", "knowledge_search", "artifact_read"],
        };
        var catalog = new ToolRegistry([
            new StubTool("read_file", ToolEffect.Read, ToolGroups.Workspace),
            new StubTool("knowledge_search", ToolEffect.Read, ToolGroups.Knowledge),
            new StubTool("artifact_read", ToolEffect.Read, ToolGroups.Workspace),
        ]);

        // Subagent EffectiveTools does NOT explicitly include artifact_read; CommandRun MUST retain it.
        var allowed = CommandRun.ComputeCodeModeAllowedTools(agent, MakeContext(), catalog, effectiveTools: ["knowledge_search"]);
        allowed.ShouldContain("knowledge_search");
        allowed.ShouldContain("artifact_read");
        allowed.ShouldNotContain("read_file");

        // Pre-windowed sanitization catches a secret straddling MaxPerCallResultChars without exceeding the limit.
        const string boundarySecret = "sk-proj-BoundarySecret1234567890XYZABCDEF";
        var prefixLen = CodeModeLimits.MaxPerCallResultChars - 10;
        var large = new string('p', prefixLen) + boundarySecret + new string('t', 20_000);
        var held = HeldSecrets.Of([boundarySecret]);
        var (cleaned, truncated) = CodeModeResultSanitizer.CleanWithHeld(large, held);
        truncated.ShouldBeTrue();
        cleaned.Length.ShouldBeLessThanOrEqualTo(CodeModeLimits.MaxPerCallResultChars);
        cleaned.ShouldNotContain("BoundarySecret1234567890");
    }

    private sealed class CountingReadStream(byte[] data) : Stream
    {
        private int _pos;
        public int TotalBytesRead => _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = data.Length - _pos;
            if (remaining <= 0) return 0;
            var n = Math.Min(remaining, Math.Min(count, 4096));
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var remaining = data.Length - _pos;
            if (remaining <= 0) return ValueTask.FromResult(0);
            var n = Math.Min(remaining, Math.Min(buffer.Length, 4096));
            data.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StallingAfterPrefixStream(byte[] prefix) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < prefix.Length)
            {
                var n = Math.Min(buffer.Length, prefix.Length - _pos);
                prefix.AsSpan(_pos, n).CopyTo(buffer.Span);
                _pos += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string PostRequest(string path, string token, string body) =>
        $"POST {path} HTTP/1.1\r\nHost: tools.meshstead.internal\r\nAuthorization: Bearer {token}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";

    private static async Task<(int Status, string Body)> SendRawAsync(EgressWindows windows, CodeModeBroker broker, string rawRequest, int port = CodeModeLimits.VirtualPort)
    {
        using var conn = windows.Register(RoomKey);
        conn.Admit(EgressKind.Http, CodeModeLimits.VirtualHost, port, overRate: false, maxOpen: 64).ShouldBeNull();
        conn.Open().Refused.ShouldBeNull();

        var c2s = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var s2c = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await using var clientStream = new DuplexStream(s2c.Reader.AsStream(), c2s.Writer.AsStream());
        await using var serverStream = new DuplexStream(c2s.Reader.AsStream(), s2c.Writer.AsStream());

        var reqBytes = Encoding.UTF8.GetBytes(rawRequest);
        await clientStream.WriteAsync(reqBytes);
        c2s.Writer.Complete();

        await broker.ServeAsync(serverStream, conn, TimeSpan.FromSeconds(10), CancellationToken.None);
        s2c.Writer.Complete();

        using var ms = new MemoryStream();
        await clientStream.CopyToAsync(ms);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        split.ShouldBeGreaterThan(0);
        var statusLine = text[..text.IndexOf("\r\n", StringComparison.Ordinal)];
        var status = int.Parse(statusLine.Split(' ')[1]);
        var body = text[(split + 4)..];
        return (status, body);
    }

    private sealed class DuplexStream(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken ct) => write.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => read.ReadAsync(buffer, offset, count, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => read.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => write.WriteAsync(buffer, offset, count, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => write.WriteAsync(buffer, ct);
    }
}
