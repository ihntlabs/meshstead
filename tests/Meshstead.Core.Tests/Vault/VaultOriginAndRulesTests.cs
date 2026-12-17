using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Vault;
using Meshstead.Vault;

namespace Meshstead.Core.Tests.Vault;

public class VaultOriginAndRulesTests
{
    [Theory]
    [InlineData("https://Example.COM", "https://example.com:443")]
    [InlineData("https://example.com/", "https://example.com:443")]
    [InlineData("http://panel.local", "http://panel.local:80")]
    [InlineData("https://panel.example.com:2222", "https://panel.example.com:2222")]
    [InlineData("http://10.0.0.12:8080/", "http://10.0.0.12:8080")]
    [InlineData("https://[::1]:8443", "https://[::1]:8443")]
    public void allowed_origins_canonicalize_scheme_host_and_port(string raw, string expected)
    {
        VaultOrigin.TryParseAllowedOrigin(raw, out var canonical, out var error).ShouldBeTrue(error);
        canonical.ShouldBe(expected);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://example.com/login")]
    [InlineData("https://example.com?a=1")]
    [InlineData("https://example.com#frag")]
    [InlineData("https://user:pass@example.com")]
    [InlineData("https://example.com:")]
    [InlineData("https://10.0.0.020")]
    [InlineData("https://10.1")]
    [InlineData("https://example.com%2f")]
    public void invalid_allowed_origins_are_rejected(string raw)
    {
        VaultOrigin.TryParseAllowedOrigin(raw, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void strict_origin_matching_checks_scheme_host_and_port()
    {
        string[] allowed = ["https://panel.example.com:2222", "https://app.example.com"];

        VaultOrigin.IsOriginAllowed("https://panel.example.com:2222/CMD_LOGIN?tab=1", allowed).ShouldBeTrue();
        VaultOrigin.IsOriginAllowed("https://APP.example.com:443/signin", allowed).ShouldBeTrue();

        // Scheme mismatch
        VaultOrigin.IsOriginAllowed("http://panel.example.com:2222/CMD_LOGIN", allowed).ShouldBeFalse();
        // Port mismatch (443 vs 2222)
        VaultOrigin.IsOriginAllowed("https://panel.example.com/CMD_LOGIN", allowed).ShouldBeFalse();
        // Host / subdomain mismatch
        VaultOrigin.IsOriginAllowed("https://evil.panel.example.com:2222/CMD_LOGIN", allowed).ShouldBeFalse();
        // Userinfo smuggling rejected
        VaultOrigin.IsOriginAllowed("https://evil.com@panel.example.com:2222/CMD_LOGIN", allowed).ShouldBeFalse();
        // Non-http schemes rejected
        VaultOrigin.IsOriginAllowed("javascript:alert(1)", allowed).ShouldBeFalse();
    }

    [Fact]
    public void vault_request_rules_normalize_fields_and_derive_secret_names()
    {
        VaultRequestRules.TryNormalizeFields(null, out var defaults, out _).ShouldBeTrue();
        defaults.ShouldBe(["username", "password"]);

        VaultRequestRules.TryNormalizeFields(["Token"], out var tokenOnly, out _).ShouldBeTrue();
        tokenOnly.ShouldBe(["token"]);

        VaultRequestRules.TryNormalizeFields(["username", "token"], out _, out var mixErr).ShouldBeFalse();
        mixErr.ShouldNotBeNullOrWhiteSpace();

        VaultRequestRules.TryNormalizeFields(["username"], out _, out var userOnlyErr).ShouldBeFalse();
        userOnlyErr.ShouldNotBeNullOrWhiteSpace();

        VaultRequestRules.TryNormalizeFields(["password"], out var pwOnly, out _).ShouldBeTrue();
        pwOnly.ShouldBe(["password"]);

        VaultRequestRules.TryResolveSecretName(null, "DirectAdmin Panel", out var derived, out _).ShouldBeTrue();
        derived.ShouldBe("DIRECTADMIN_PANEL");

        VaultRequestRules.TryResolveSecretName(null, "PATH", out var reservedAvoided, out _).ShouldBeTrue();
        reservedAvoided.ShouldBe("PATH_VAULT");

        VaultRequestRules.ResolveSecretKind(["username", "password"], "alice").ShouldBe(UserSecretKind.Login);
        VaultRequestRules.ResolveSecretKind(["token"], null).ShouldBe(UserSecretKind.Token);
    }

    [Fact]
    public void approval_authority_restricts_submit_to_target_person_and_allows_admin_cancel()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var roomId = new RoomId(Guid.NewGuid());
        var target = new PersonId(Guid.NewGuid());
        var admin = new PersonId(Guid.NewGuid());
        var peer = new PersonId(Guid.NewGuid());
        var outsider = new PersonId(Guid.NewGuid());

        var org = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole>
            {
                [target] = OrgRole.Member,
                [admin] = OrgRole.Admin,
                [peer] = OrgRole.Member,
                [outsider] = OrgRole.Member,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [roomId] = new HashSet<PersonId> { target, admin, peer },
            });

        var req = new VaultRequest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId.Value,
            RoomId = roomId.Value,
            ThreadId = Guid.NewGuid(),
            TurnId = Guid.NewGuid(),
            TargetPersonId = target.Value,
            Audience = [target.Value, admin.Value, peer.Value],
            ServiceName = "DirectAdmin",
            AllowedOrigins = ["https://panel.example.com:2222"],
            Fields = ["username", "password"],
            SecretName = "DIRECTADMIN",
        };

        ApprovalAuthority.ForVaultRequest(target, req, roomId, org).ShouldBe((true, true));
        ApprovalAuthority.ForVaultRequest(admin, req, roomId, org).ShouldBe((false, true));
        ApprovalAuthority.ForVaultRequest(peer, req, roomId, org).ShouldBe((false, false));
        ApprovalAuthority.CanSeeVaultRequest(outsider, req, roomId, org).ShouldBeFalse();
        ApprovalAuthority.ForVaultRequest(outsider, req, roomId, org).ShouldBe((false, false));

        req.Status = VaultRequestStatus.Submitted;
        ApprovalAuthority.ForVaultRequest(target, req, roomId, org).ShouldBe((false, false));
        ApprovalAuthority.ForVaultRequest(admin, req, roomId, org).ShouldBe((false, false));
        req.Status = VaultRequestStatus.Cancelled;
        ApprovalAuthority.ForVaultRequest(target, req, roomId, org).ShouldBe((false, false));
    }

    [Fact]
    public void mcp_vault_fill_bridge_strips_ran_code_and_parses_origin_errors()
    {
        var rawPlaywrightOutput =
            """
            ### Result
            {"ok":true,"origin":"https://panel.example.com:2222","filled":["username","password"],"submitted":true}
            ### Ran Playwright code
            ```js
            async (page) => { await page.fill('#pass', '[removed: a key]'); }
            ```
            """;

        var (ok, summary) = McpVaultFillBridge.ExtractResultSummary(rawPlaywrightOutput, isError: false);
        ok.ShouldBeTrue();
        summary.ShouldNotContain("Ran Playwright code");
        summary.ShouldContain("panel.example.com:2222");

        var rawMismatch =
            """
            ### Result
            {"ok":false,"error":"Origin mismatch: active page origin https://evil.test:443 is not in allowed origins."}
            """;

        var (failOk, failMsg) = McpVaultFillBridge.ExtractResultSummary(rawMismatch, isError: false);
        failOk.ShouldBeFalse();
        failMsg.ShouldContain("Origin mismatch");
    }

    [Fact]
    public void mcp_vault_fill_bridge_requires_run_code_and_builds_origin_checked_script()
    {
        var serverWithRunCode = new Meshstead.Mcp.McpServer
        {
            Slug = "playwright",
            Tools =
            [
                new Meshstead.Mcp.McpToolSpec("browser_navigate", "mcp_playwright_browser_navigate", "", "{}", Meshstead.Tools.ToolEffect.Write, false, false),
                new Meshstead.Mcp.McpToolSpec("browser_run_code", "mcp_playwright_browser_run_code", "", "{}", Meshstead.Tools.ToolEffect.Write, false, false),
            ],
        };
        McpVaultFillBridge.SelectRemoteTool(serverWithRunCode).ShouldBe("browser_run_code");
        McpVaultFillBridge.SelectRemoteToolCandidates(serverWithRunCode).ShouldBe(["browser_run_code", "browser_run_code_unsafe"]);

        var serverWithUnsafeRunCode = new Meshstead.Mcp.McpServer
        {
            Slug = "playwright",
            Tools =
            [
                new Meshstead.Mcp.McpToolSpec("browser_run_code_unsafe", "mcp_playwright_browser_run_code_unsafe", "", "{}", Meshstead.Tools.ToolEffect.Write, false, false),
            ],
        };
        McpVaultFillBridge.SelectRemoteTool(serverWithUnsafeRunCode).ShouldBe("browser_run_code_unsafe");
        McpVaultFillBridge.SelectRemoteToolCandidates(serverWithUnsafeRunCode).ShouldBe(["browser_run_code_unsafe", "browser_run_code"]);

        var serverWithEvalOnly = new Meshstead.Mcp.McpServer
        {
            Slug = "playwright",
            Tools =
            [
                new Meshstead.Mcp.McpToolSpec("browser_evaluate", "mcp_playwright_browser_evaluate", "", "{}", Meshstead.Tools.ToolEffect.Write, false, false),
            ],
        };
        McpVaultFillBridge.SelectRemoteTool(serverWithEvalOnly).ShouldBeNull();
        McpVaultFillBridge.SelectRemoteToolCandidates(serverWithEvalOnly).ShouldBeEmpty();

        var args = McpVaultFillBridge.BuildArgumentsJson(
            new VaultFillExecutionRequest(
                new OrgId(Guid.NewGuid()),
                new RoomId(Guid.NewGuid()),
                "playwright",
                ["https://panel.example.com:2222"],
                [new VaultFillField("password", "#pass", "super-secret-pw", true)],
                "#submit",
                null));

        args.ShouldContain("https://panel.example.com:2222");
        args.ShouldContain("page.url()");
        args.ShouldContain("#pass");
        args.ShouldContain("#submit");

        var builtIn = Meshstead.Tools.BrowserTool.BuiltInServer(new OrgId(Guid.NewGuid()));
        builtIn.Command.ShouldBe(Meshstead.Tools.BrowserTool.WrapperCommand);
        McpVaultFillBridge.SelectRemoteTool(builtIn).ShouldBe("browser_run_code_unsafe");
        McpVaultFillBridge.SelectRemoteToolCandidates(builtIn).ShouldBe(["browser_run_code_unsafe", "browser_run_code"]);
    }

    [Fact]
    public async Task mcp_vault_fill_bridge_tries_unsafe_first_falls_back_only_on_tool_not_found()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var roomId = new RoomId(Guid.NewGuid());
        var builtIn = Meshstead.Tools.BrowserTool.BuiltInServer(orgId);
        var candidates = McpVaultFillBridge.SelectRemoteToolCandidates(builtIn);
        var request = new VaultFillExecutionRequest(
            orgId,
            roomId,
            null,
            ["https://panel.example.com:2222"],
            [new VaultFillField("password", "#pass", "super-secret-pw", true)],
            "#submit",
            null);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var scrubber = new Meshstead.Tools.Mcp.McpSecretScrubber(env, ["super-secret-pw"]);

        // 1. Built-in server tries browser_run_code_unsafe first and succeeds in 1 call.
        var okStub = new StubVaultStdioClient(tool => new Meshstead.Tools.Mcp.McpCallResult(
            IsError: false,
            Content: """{"ok":true,"origin":"https://panel.example.com:2222","filled":["password"],"submitted":true}"""));
        var okRes = await McpVaultFillBridge.InvokeCandidatesAsync(okStub, builtIn, env, scrubber, request, null, candidates, CancellationToken.None);
        okRes.Succeeded.ShouldBeTrue(okRes.Content);
        okStub.CalledTools.ShouldBe(["browser_run_code_unsafe"]);

        // 2. When browser_run_code_unsafe fails with IsError Tool not found, falls back to browser_run_code and succeeds.
        var errFallbackStub = new StubVaultStdioClient(tool => tool == "browser_run_code_unsafe"
            ? new Meshstead.Tools.Mcp.McpCallResult(IsError: true, Content: "Tool \"browser_run_code_unsafe\" not found.")
            : new Meshstead.Tools.Mcp.McpCallResult(IsError: false, Content: """{"ok":true,"origin":"https://panel.example.com:2222","filled":["password"],"submitted":true}"""));
        var errFallbackRes = await McpVaultFillBridge.InvokeCandidatesAsync(errFallbackStub, builtIn, env, scrubber, request, null, candidates, CancellationToken.None);
        errFallbackRes.Succeeded.ShouldBeTrue(errFallbackRes.Content);
        errFallbackStub.CalledTools.ShouldBe(["browser_run_code_unsafe", "browser_run_code"]);

        // 3. When browser_run_code_unsafe throws McpClientException Tool not found, falls back to browser_run_code and succeeds.
        var exFallbackStub = new StubVaultStdioClient(tool => tool == "browser_run_code_unsafe"
            ? throw new Meshstead.Tools.Mcp.McpClientException("Tool \"browser_run_code_unsafe\" not found.")
            : new Meshstead.Tools.Mcp.McpCallResult(IsError: false, Content: """{"ok":true,"origin":"https://panel.example.com:2222","filled":["password"],"submitted":true}"""));
        var exFallbackRes = await McpVaultFillBridge.InvokeCandidatesAsync(exFallbackStub, builtIn, env, scrubber, request, null, candidates, CancellationToken.None);
        exFallbackRes.Succeeded.ShouldBeTrue(exFallbackRes.Content);
        exFallbackStub.CalledTools.ShouldBe(["browser_run_code_unsafe", "browser_run_code"]);

        // 4. Normal execution errors (selector / origin mismatch) do NOT retry and return scrubbed immediately.
        var normalErrStub = new StubVaultStdioClient(_ => new Meshstead.Tools.Mcp.McpCallResult(
            IsError: true,
            Content: "TimeoutError: locator('#pass') not found for super-secret-pw"));
        var normalErrRes = await McpVaultFillBridge.InvokeCandidatesAsync(normalErrStub, builtIn, env, scrubber, request, null, candidates, CancellationToken.None);
        normalErrRes.Succeeded.ShouldBeFalse();
        normalErrRes.Content.ShouldNotContain("super-secret-pw");
        normalErrStub.CalledTools.ShouldBe(["browser_run_code_unsafe"]);
    }

    private sealed class StubVaultStdioClient(Func<string, Meshstead.Tools.Mcp.McpCallResult> onCall) : Meshstead.Tools.Mcp.IMcpStdioClient
    {
        public List<string> CalledTools { get; } = [];

        public Task<Meshstead.Tools.Mcp.McpSyncResult> DiscoverToolsAsync(
            OrgId org, string slug, string command, IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new Meshstead.Tools.Mcp.McpSyncResult([]));

        public Task<Meshstead.Tools.Mcp.McpCallResult> CallToolAsync(
            OrgId org, RoomId? room, Meshstead.Mcp.McpServer server, IReadOnlyDictionary<string, string> env,
            string remoteToolName, string argumentsJson, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null,
            string? workspaceKeyOverride = null, Meshstead.Tools.Mcp.IMcpElicitationHandler? elicitationHandler = null)
        {
            CalledTools.Add(remoteToolName);
            return Task.FromResult(onCall(remoteToolName));
        }
    }
}
