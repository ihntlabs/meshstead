using System.Text.Json;
using Meshstead.BrowserProfiles;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Vault;

namespace Meshstead.Core.Tests.BrowserProfiles;

public class BrowserProfileSessionAndVaultFillTests
{
    [Fact]
    public void hydration_and_snapshot_scripts_are_pure_in_memory_with_zero_disk_paths()
    {
        var stateJson = """{"cookies":[{"name":"sid","value":"abc","domain":".Example.COM","path":"/"}],"origins":[{"origin":"https://portal.example.com","localStorage":[{"name":"theme","value":"dark"}]}]}""";
        var hydrateArgs = BrowserProfileSessionManager.BuildHydrationArgumentsJson(stateJson, "rev-1");
        var snapshotArgs = BrowserProfileSessionManager.BuildSnapshotArgumentsJson();
        var clearArgs = BrowserProfileSessionManager.BuildClearContextArgumentsJson();

        foreach (var payload in new[] { hydrateArgs, snapshotArgs, clearArgs })
        {
            payload.ShouldNotContain("/tmp");
            payload.ShouldNotContain("/workspace");
            payload.ShouldNotContain("user-data-dir");
        }

        using var hydrateDoc = JsonDocument.Parse(hydrateArgs);
        var hydrateCode = hydrateDoc.RootElement.GetProperty("code").GetString()!;
        hydrateCode.ShouldContain("__meshsteadHydratedRev");
        hydrateCode.ShouldContain("__meshstead_ls_hydrated_");
        hydrateCode.ShouldContain("sessionStorage.getItem(guardKey)");
        hydrateCode.ShouldContain("sessionStorage.setItem(guardKey, '1')");
        hydrateCode.ShouldContain("{ rev, map: originMap }");
        hydrateCode.ShouldContain("addCookies");
        hydrateCode.ShouldContain("addInitScript");
        hydrateCode.ShouldContain("localStorage");
        snapshotArgs.ShouldContain("storageState");
        clearArgs.ShouldContain("clearCookies");
    }

    [Fact]
    public void strip_playwright_output_and_extract_snapshot_domains_keep_metadata_only()
    {
        var raw = """
            ### Result
            {"ok":true,"state":{"cookies":[{"name":"secret_cookie","value":"top_secret_val","domain":".App.Example.COM"},{"name":"s2","value":"v2","domain":"app.example.com"}],"origins":[{"origin":"https://Portal.Example.COM:443","localStorage":[{"name":"jwt","value":"secret_jwt"}]}]}}
            ### Ran Playwright code
            ```js
            await page.context().storageState();
            ```
            """;

        var cleaned = BrowserProfileSessionManager.StripPlaywrightOutput(raw);
        cleaned.ShouldNotContain("Ran Playwright code");

        var ok = BrowserProfileSessionManager.TryExtractSnapshotState(
            cleaned, out var stateJson, out var domains, out var cookieCount, out var originCount, out var error);
        ok.ShouldBeTrue(error);
        stateJson.ShouldContain("secret_cookie");
        cookieCount.ShouldBe(2);
        originCount.ShouldBe(1);
        domains.ShouldBe(["app.example.com", "portal.example.com"]);
        domains.ShouldNotContain(d => d.Contains("secret_cookie") || d.Contains("top_secret_val") || d.Contains("jwt"));
    }

    [Fact]
    public void extract_snapshot_caps_domains_at_limit()
    {
        var cookies = Enumerable.Range(0, BrowserProfileLimits.MaxDomains + 20)
            .Select(i => new { name = $"c{i}", value = $"v{i}", domain = $"d{i:D3}.example.com" })
            .ToArray();
        var json = JsonSerializer.Serialize(new { ok = true, state = new { cookies, origins = Array.Empty<object>() } });

        BrowserProfileSessionManager.TryExtractSnapshotState(
            json, out _, out var domains, out var cookieCount, out var originCount, out var error).ShouldBeTrue(error);
        cookieCount.ShouldBe(BrowserProfileLimits.MaxDomains + 20);
        originCount.ShouldBe(0);
        domains.Count.ShouldBe(BrowserProfileLimits.MaxDomains);
    }

    [Fact]
    public async Task invoke_run_code_falls_back_from_unsafe_to_legacy_tool_name()
    {
        var stub = new StubStdioClient((tool, _) =>
        {
            if (tool == "browser_run_code_unsafe")
                return new McpCallResult(true, "Unknown tool: browser_run_code_unsafe");
            return new McpCallResult(false, "### Result\n{\"ok\":true,\"already\":false}\n### Ran Playwright code\n```js\n1\n```");
        });

        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var server = BrowserTool.ServerFor(org, BrowserProfileScope.Personal(org.Value, Guid.NewGuid(), "assistant"));

        var (ok, cleaned, err) = await BrowserProfileSessionManager.InvokeRunCodeAsync(
            stub, org, room, server, """{"code":"async (p) => ({ok:true})"}""", "p-test-assistant", CancellationToken.None);

        ok.ShouldBeTrue(err);
        stub.Calls.Select(c => c.RemoteTool).ShouldBe(["browser_run_code_unsafe", "browser_run_code"]);
        stub.Calls.All(c => c.ServerSlug == server.Slug).ShouldBeTrue();
        cleaned.ShouldContain("\"ok\":true");
        cleaned.ShouldNotContain("Ran Playwright code");
    }

    [Theory]
    [InlineData("password", null, null, null, null, true)]
    [InlineData("hidden", null, null, null, null, true)]
    [InlineData("text", "current-password", null, null, null, true)]
    [InlineData("text", "one-time-code", null, null, null, true)]
    [InlineData("text", "cc-number", null, null, null, true)]
    [InlineData("text", "cc-csc", null, null, null, true)]
    [InlineData("text", null, "api_key", null, null, true)]
    [InlineData("text", null, "api-key", null, null, true)]
    [InlineData("text", null, null, "totp_code", null, true)]
    [InlineData("text", null, null, "user_passwd", null, true)]
    [InlineData("text", null, null, null, "Enter 2FA code", true)]
    [InlineData("text", null, "ssn", null, null, true)]
    [InlineData("text", null, "username", "login-user", "Username", false)]
    [InlineData("email", "email", "email", "email-input", "Email address", false)]
    [InlineData("search", null, "q", "search", "Search", false)]
    public void recorder_sensitive_field_signature_matches_security_rules(
        string? type, string? autocomplete, string? name, string? id, string? ariaLabel, bool expected)
    {
        BrowserWorkflowRecorder.IsSensitiveFieldSignature(type, autocomplete, name, id, ariaLabel)
            .ShouldBe(expected);
    }

    [Fact]
    public void recorder_start_script_masks_before_reading_value_and_persists_on_context()
    {
        var args = BrowserWorkflowRecorder.BuildStartRecordingArgumentsJson();
        using var doc = JsonDocument.Parse(args);
        var code = doc.RootElement.GetProperty("code").GetString()!;

        code.ShouldContain("ctx.exposeBinding('__meshsteadRecordStep'");
        code.ShouldContain("ctx.__meshsteadRecording");
        code.ShouldContain("ctx.addInitScript");
        code.ShouldContain("framenavigated");
        code.ShouldContain("one-time-code");
        code.ShouldContain("api[_-]?key");
        code.ShouldContain("totp|2fa");
        code.ShouldContain("url: window.location.href");

        // maskedFields must increment AFTER deduplication so change+blur on one field counts once.
        var fillSecretIdx = code.IndexOf("if (kind === 'fill_secret')", StringComparison.Ordinal);
        var dedupReturnIdx = code.IndexOf("prev.kind === 'fill_secret'", fillSecretIdx, StringComparison.Ordinal);
        var maskedIncIdx = code.IndexOf("rec.maskedFields += 1;", fillSecretIdx, StringComparison.Ordinal);
        fillSecretIdx.ShouldBeGreaterThan(0);
        dedupReturnIdx.ShouldBeGreaterThan(fillSecretIdx);
        maskedIncIdx.ShouldBeGreaterThan(dedupReturnIdx);

        // Emit url: window.location.href for every DOM step (fill_secret, select, fill, click, submit).
        code.ShouldContain("kind: 'fill_secret', url, origin");
        code.ShouldContain("kind: 'select', url, origin");
        code.ShouldContain("kind: 'fill', url, origin");
        System.Text.RegularExpressions.Regex.IsMatch(code, @"kind:\s*'click',\s*url:\s*window\.location\.href").ShouldBeTrue();
        System.Text.RegularExpressions.Regex.IsMatch(code, @"kind:\s*'submit',\s*url:\s*window\.location\.href").ShouldBeTrue();

        var sensitiveCheckIdx = code.IndexOf("if (isSensitive(el))", StringComparison.Ordinal);
        var readValueIdx = code.IndexOf("el.value", StringComparison.Ordinal);
        sensitiveCheckIdx.ShouldBeGreaterThan(0);
        readValueIdx.ShouldBeGreaterThan(sensitiveCheckIdx);
    }

    [Fact]
    public async Task recorder_start_stop_and_drain_masks_secret_values_and_rejects_job_scope()
    {
        var org = new OrgId(Guid.NewGuid());
        var owner = Guid.NewGuid();
        var room = new RoomId(Guid.NewGuid());
        var personal = BrowserProfileScope.Personal(org.Value, owner, "assistant");
        var job = BrowserProfileScope.Job(org.Value, owner, "assistant", Guid.NewGuid());

        var stdio = new StubStdioClient((_, args) =>
        {
            if (args.Contains("exposeBinding", StringComparison.Ordinal))
                return new McpCallResult(false, """{"ok":true,"active":true,"stepCount":1,"maskedFields":0,"startedAt":12345}""");
            if (args.Contains("rec.active = false", StringComparison.Ordinal))
                return new McpCallResult(false, """{"ok":true,"active":false,"maskedFields":1,"startedAt":12345,"steps":[{"kind":"navigate","url":"https://app.example.com/login","atMs":1},{"kind":"fill_secret","selector":"#pw","label":"Password","value":"SHOULD_DROP","atMs":2},{"kind":"fill","selector":"#user","label":"User","value":"alice","atMs":3}]}""");
            return new McpCallResult(false, """{"ok":true,"active":true,"stepCount":3,"maskedFields":1,"startedAt":12345}""");
        });

        var sandbox = new StubSandboxClient();
        // BrowserProfileSessionManager is passed; no saved profile needed because we don't hit DB — test direct error/parse paths.
        var drain = BrowserWorkflowRecorder.ParseDrainResult(
            """{"ok":true,"active":false,"maskedFields":1,"startedAt":12345,"steps":[{"kind":"navigate","url":"https://app.example.com/login","atMs":1},{"kind":"fill_secret","selector":"#pw","label":"Password","value":"SHOULD_DROP","atMs":2},{"kind":"fill","selector":"#user","label":"User","value":"alice","atMs":3}]}""");

        drain.Succeeded.ShouldBeTrue();
        drain.MaskedFieldCount.ShouldBe(1);
        drain.Steps.Count.ShouldBe(3);
        drain.Steps[1].Kind.ShouldBe(RecordedBrowserStepKind.FillSecret);
        drain.Steps[1].Value.ShouldBeNull();
        drain.Steps[2].Value.ShouldBe("alice");

        var recorder = new BrowserWorkflowRecorder(stdio, sandbox, null!);
        var (ok, _, err) = await recorder.StartRecordingAsync(job, room, "p-test-assistant", CancellationToken.None);
        ok.ShouldBeFalse();
        err.ShouldNotBeNullOrWhiteSpace();

        var stopJob = await recorder.StopAndDrainAsync(job, room, "p-test-assistant", CancellationToken.None);
        stopJob.Succeeded.ShouldBeFalse();

        var state = await recorder.GetRecordingStateAsync(personal, room, "p-test-assistant", CancellationToken.None);
        state.Active.ShouldBeTrue();
        state.StepCount.ShouldBe(3);
        state.MaskedFieldCount.ShouldBe(1);

        // Fresh room with null numeric fields must not throw InvalidOperationException.
        var emptyState = BrowserWorkflowRecorder.ParseRecordingState(
            """{"ok":true,"active":false,"stepCount":null,"maskedFields":null,"startedAt":null}""",
            defaultActive: false);
        emptyState.Active.ShouldBeFalse();
        emptyState.StepCount.ShouldBe(0);
        emptyState.MaskedFieldCount.ShouldBe(0);
        emptyState.StartedAtMs.ShouldBeNull();

        var nullDrain = BrowserWorkflowRecorder.ParseDrainResult(
            """{"ok":true,"active":false,"maskedFields":null,"steps":[{"kind":"click","selector":"#ok","atMs":null}]}""");
        nullDrain.Succeeded.ShouldBeTrue();
        nullDrain.MaskedFieldCount.ShouldBe(0);
        nullDrain.Steps.Single().AtMs.ShouldBe(0L);
    }

    [Fact]
    public async Task vault_fill_bridge_routes_to_scoped_builtin_server_override()
    {
        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var scope = BrowserProfileScope.Job(org.Value, Guid.NewGuid(), "assistant", Guid.NewGuid());
        var overrideServer = BrowserTool.ServerFor(org, scope);

        var stub = new StubStdioClient((_, _) =>
            new McpCallResult(false, """### Result\n{"ok":true,"origin":"https://portal.example.com:443","filled":["password"],"submitted":false}"""));
        var scrubber = new McpSecretScrubber(null, "super-secret-pw");

        var request = new VaultFillExecutionRequest(
            org,
            room,
            McpServerSlug: null,
            AllowedOrigins: ["https://portal.example.com:443"],
            Fields: [new VaultFillField("password", "#pw", "super-secret-pw", IsSecret: true)],
            SubmitSelector: null,
            ExpectedUrl: "https://portal.example.com/login",
            WorkspaceKey: "p-test-assistant",
            BuiltInServerOverride: overrideServer);

        var result = await McpVaultFillBridge.InvokeCandidatesAsync(
            stub,
            overrideServer,
            new Dictionary<string, string>(),
            scrubber,
            request,
            "p-test-assistant",
            McpVaultFillBridge.SelectRemoteToolCandidates(overrideServer),
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue(result.Content);
        stub.Calls.Single().ServerSlug.ShouldBe(scope.ServerSlug);
        result.Content.ShouldNotContain("super-secret-pw");
    }

    [Fact]
    public void browser_tool_definition_includes_profile_actions()
    {
        var tool = new BrowserTool();
        tool.Definition.ParametersSchema.ShouldContain("\"save_profile\"");
        tool.Definition.ParametersSchema.ShouldContain("\"clear_profile\"");
    }

    private sealed record RecordedCall(string ServerSlug, string RemoteTool, string ArgsJson);

    private sealed class StubStdioClient(Func<string, string, McpCallResult> handler) : IMcpStdioClient
    {
        public List<RecordedCall> Calls { get; } = [];

        public Task<McpSyncResult> DiscoverToolsAsync(
            OrgId org, string slug, string command, IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env, CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null) =>
            throw new NotSupportedException();

        public Task<McpCallResult> CallToolAsync(
            OrgId org, RoomId? room, McpServer server, IReadOnlyDictionary<string, string> env,
            string remoteToolName, string argumentsJson, CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null, string? workspaceKeyOverride = null,
            IMcpElicitationHandler? elicitationHandler = null)
        {
            Calls.Add(new RecordedCall(server.Slug, remoteToolName, argumentsJson));
            return Task.FromResult(handler(remoteToolName, argumentsJson));
        }
    }

    private sealed class StubSandboxClient : ISandboxClient
    {
        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct) =>
            Task.FromResult(new RunResult(0, "", "", RunEnd.Exited, false));
        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> checkpoints, CancellationToken ct) => throw new NotSupportedException();
    }
}
