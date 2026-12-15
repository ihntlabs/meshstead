using System.Text;
using System.Text.Json.Nodes;
using Meshstead.Artifacts;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Mcp;

public sealed class McpAppPartDataTests
{
    [Theory]
    [InlineData("ui://weather/widget.html", true, "ui://weather/widget.html")]
    [InlineData("UI://Charts/Bar?v=2", true, "ui://Charts/Bar?v=2")]
    [InlineData("ui://dashboard", true, "ui://dashboard")]
    [InlineData("https://example.com/widget.html", false, null)]
    [InlineData("javascript:alert(1)", false, null)]
    [InlineData("ui://", false, null)]
    [InlineData("ui:///no-host", false, null)]
    [InlineData("ui://user:pass@host/app", false, null)]
    [InlineData("ui://host/with space", false, null)]
    [InlineData("ui://host/<script>", false, null)]
    [InlineData("ui://host/\u202Eapp", false, null)]
    [InlineData("", false, null)]
    public void try_normalize_ui_resource_uri_enforces_ui_scheme_and_safety(string raw, bool expected, string? expectedUri)
    {
        McpRules.TryNormalizeUiResourceUri(raw, out var uri).ShouldBe(expected);
        uri.ShouldBe(expectedUri);
    }

    [Fact]
    public void try_normalize_ui_resource_uri_rejects_overlong_uris()
    {
        var tooLong = "ui://app/" + new string('a', McpRules.MaxUiResourceUriLength);
        McpRules.TryNormalizeUiResourceUri(tooLong, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://cdn.example.com", false, true, "https://cdn.example.com")]
    [InlineData("HTTPS://API.Example.COM:8443", false, true, "https://api.example.com:8443")]
    [InlineData("https://*.example.com", false, true, "https://*.example.com")]
    [InlineData("wss://stream.example.com:443", false, true, "wss://stream.example.com:443")]
    [InlineData("wss://*.example.com", false, true, "wss://*.example.com")]
    [InlineData("https://1.1.1.1", false, true, "https://1.1.1.1")]
    [InlineData("http://localhost:3000", false, false, null)]
    [InlineData("http://localhost:3000", true, true, "http://localhost:3000")]
    [InlineData("ws://localhost:5173", true, true, "ws://localhost:5173")]
    [InlineData("https://localhost:8443", true, true, "https://localhost:8443")]
    [InlineData("http://example.com", true, false, null)]
    [InlineData("ws://example.com", true, false, null)]
    [InlineData("https://example.com/path", false, false, null)]
    [InlineData("https://example.com/", false, false, null)]
    [InlineData("https://example.com; script-src 'unsafe-eval'", false, false, null)]
    [InlineData("*", false, false, null)]
    [InlineData("'self'", false, false, null)]
    [InlineData("data:", false, false, null)]
    [InlineData("blob:", false, false, null)]
    [InlineData("https://*.com", false, false, null)]
    [InlineData("https://user:pass@example.com", false, false, null)]
    [InlineData("https://127.0.0.1", false, false, null)]
    [InlineData("https://10.0.0.1", false, false, null)]
    [InlineData("https://172.16.0.5", false, false, null)]
    [InlineData("https://192.168.1.10", false, false, null)]
    [InlineData("https://169.254.169.254", false, false, null)]
    [InlineData("https://100.64.0.1", false, false, null)]
    [InlineData("https://0.0.0.0", false, false, null)]
    [InlineData("https://[::1]", false, false, null)]
    [InlineData("https://[fe80::1]", false, false, null)]
    [InlineData("https://[fc00::1]", false, false, null)]
    [InlineData("https://2130706433", false, false, null)]
    [InlineData("https://127.1", false, false, null)]
    [InlineData("https://printer.local", false, false, null)]
    [InlineData("https://sub.localhost", true, false, null)]
    public void try_sanitize_csp_origin_blocks_injections_paths_and_private_ips(
        string raw, bool allowLocalhost, bool expected, string? expectedOrigin)
    {
        McpRules.TrySanitizeCspOrigin(raw, out var origin, allowLocalhost).ShouldBe(expected);
        origin.ShouldBe(expectedOrigin);
    }

    [Fact]
    public void mcp_app_part_data_validates_sanitizes_csp_caps_sizes_and_scrubs_secrets()
    {
        var serverId = Guid.NewGuid();
        var artifactId = ArtifactIds.New();
        var secret = "mcp-app-secret-value-987654";

        var csp = McpAppPartData.TryParseCspJson("""
            {
              "connectDomains": ["https://api.example.com", "https://127.0.0.1", "https://evil.com/path", "https://api.example.com"],
              "resourceDomains": ["https://*.cdn.example.com", "'self'", "data:"],
              "frameDomains": [],
              "baseUriDomains": ["https://base.example.com"]
            }
            """);
        csp.ShouldNotBeNull();
        csp.ConnectDomains.ShouldBe(["https://api.example.com"]);
        csp.ResourceDomains.ShouldBe(["https://*.cdn.example.com"]);
        csp.FrameDomains.ShouldBeEmpty();
        csp.BaseUriDomains.ShouldBe(["https://base.example.com"]);

        // Untrusted forces ClipboardWrite = false.
        var untrusted = McpAppPartData.CreateValidated(
            serverId, "demo", "Demo Server", "show_chart", "ui://demo/chart.html",
            "Sales Chart", artifactId, "text/html;profile=mcp-app", csp,
            clipboardWrite: true, prefersBorder: true,
            toolInputJson: $$"""{"token":"{{secret}}"}""",
            toolResultText: $"Loaded with {secret}",
            structuredContentJson: $$"""{"rows":[{"note":"{{secret}}"}]}""",
            isError: false, untrusted: true);
        untrusted.ShouldNotBeNull();
        untrusted.ClipboardWrite.ShouldBeFalse();
        untrusted.Source.ShouldBe("org-mcp");

        // Scrubbing redacts secrets while keeping JSON valid.
        var held = HeldSecrets.Of([secret]);
        var scrubbed = untrusted.Scrub(s => AnswerText.Clean(s, held, out _, out _));
        scrubbed.ToJson().ShouldNotContain(secret);
        scrubbed.Summary().ShouldNotContain(secret);
        JsonNode.Parse(scrubbed.ToolInputJson!).ShouldNotBeNull();
        JsonNode.Parse(scrubbed.StructuredContentJson!).ShouldNotBeNull();

        // Round-trip via TryParse.
        var parsed = McpAppPartData.TryParse(scrubbed.ToJson());
        parsed.ShouldNotBeNull();
        parsed.ServerId.ShouldBe(serverId);
        parsed.ArtifactId.ShouldBe(artifactId);
        parsed.Csp!.ConnectDomains.ShouldBe(["https://api.example.com"]);

        // Oversized ToolInputJson / StructuredContentJson drop to null; ToolResultText truncates cleanly within 32 KiB UTF-8.
        var hugeInput = "{\"x\":\"" + new string('a', McpAppPartData.MaxToolInputBytes + 100) + "\"}";
        var hugeStructured = "{\"y\":\"" + new string('b', McpAppPartData.MaxStructuredContentBytes + 100) + "\"}";
        var hugeText = string.Concat(Enumerable.Repeat("🚀", 10_000)); // 40,000 UTF-8 bytes of 4-byte emoji
        var capped = McpAppPartData.CreateValidated(
            serverId, "demo", "Demo", "show_chart", "ui://demo/chart.html",
            "Chart", artifactId, null, null,
            clipboardWrite: false, prefersBorder: false,
            toolInputJson: hugeInput,
            toolResultText: hugeText,
            structuredContentJson: hugeStructured,
            isError: false, untrusted: false);
        capped.ShouldNotBeNull();
        capped.MimeType.ShouldBe(McpAppPartData.DefaultMimeType);
        capped.ToolInputJson.ShouldBeNull();
        capped.StructuredContentJson.ShouldBeNull();
        capped.ToolResultText.ShouldNotBeNull();
        Encoding.UTF8.GetByteCount(capped.ToolResultText).ShouldBeLessThanOrEqualTo(McpAppPartData.MaxToolResultBytes);
        // Must not end on a broken UTF-16 surrogate pair.
        char.IsHighSurrogate(capped.ToolResultText[^1]).ShouldBeFalse();
    }

    [Fact]
    public void mcp_tool_spec_written_before_ui_fields_deserializes_with_backward_compatible_defaults()
    {
        var marten = new Marten.StoreOptions().Serializer();
        var modern = new McpToolSpec(
            "render_dashboard",
            "mcp_acme_render_dashboard",
            "Renders dashboard",
            """{"type":"object"}""",
            ToolEffect.Read,
            ReadOnlyHint: true,
            DestructiveHint: false,
            UiResourceUri: "ui://acme/dashboard.html",
            ModelVisible: false,
            AppVisible: true);

        var fullJson = marten.ToJson(modern);
        fullJson.ShouldContain("\"UiResourceUri\"", Case.Insensitive);
        fullJson.ShouldContain("\"ModelVisible\"", Case.Insensitive);
        fullJson.ShouldContain("\"AppVisible\"", Case.Insensitive);

        // Round-trip modern 10-field payload.
        var roundTripped = marten.FromJson<McpToolSpec>(new MemoryStream(Encoding.UTF8.GetBytes(fullJson)));
        roundTripped.ShouldBe(modern);

        // Strip the 3 newly added fields to simulate pre-existing 7-field JSONB rows in mt_doc_mcpserver.
        var node = JsonNode.Parse(fullJson)!.AsObject();
        foreach (var key in node.Select(p => p.Key)
            .Where(k => k.Equals("UiResourceUri", StringComparison.OrdinalIgnoreCase)
                || k.Equals("ModelVisible", StringComparison.OrdinalIgnoreCase)
                || k.Equals("AppVisible", StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            node.Remove(key);
        }
        var oldJson = node.ToJsonString();

        var legacy = marten.FromJson<McpToolSpec>(new MemoryStream(Encoding.UTF8.GetBytes(oldJson)));
        legacy.RemoteName.ShouldBe("render_dashboard");
        legacy.ToolName.ShouldBe("mcp_acme_render_dashboard");
        legacy.UiResourceUri.ShouldBeNull();
        legacy.ModelVisible.ShouldBeTrue();
        legacy.AppVisible.ShouldBeTrue();

        // EnabledModelTools excludes ModelVisible == false while EnabledTools keeps it.
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            Enabled = true,
            Tools =
            [
                new McpToolSpec("public_tool", "mcp_acme_public_tool", "", "{}", ToolEffect.Read, true, false, ModelVisible: true, AppVisible: true),
                new McpToolSpec("app_only_helper", "mcp_acme_app_only_helper", "", "{}", ToolEffect.Read, true, false, ModelVisible: false, AppVisible: true),
            ],
        };
        server.EnabledTools().Select(t => t.RemoteName).ShouldBe(["public_tool", "app_only_helper"]);
        server.EnabledModelTools().Select(t => t.RemoteName).ShouldBe(["public_tool"]);
    }

    [Fact]
    public async Task tool_output_checks_validates_scrubs_and_cleans_up_mcp_app_outputs()
    {
        var speaker = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            speaker,
            new HashSet<PersonId> { speaker },
            new AgentId("jules"),
            null,
            [Initiators.Person(speaker)],
            new TurnId(Guid.NewGuid()));

        var secret = "mcp-secret-token-xyz-9999";
        var files = new InMemoryFiles();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton<IKnownSecrets>(new StaticSecrets(secret))
            .BuildServiceProvider();

        var mcpTool = new ToolDefinition("mcp_acme_chart", "chart", "{}", ToolEffect.Read, TimeSpan.FromSeconds(30));
        var cmd = new ExecuteTool(ctx.Thread.Value, ctx.Turn.Value, 1, new ToolCall("c1", mcpTool.Name, "{}"),
            TurnContextWire.From(ctx), DateTimeOffset.UtcNow.AddMinutes(1));

        var goodId = ArtifactIds.New();
        var oversizedId = ArtifactIds.New();
        var claimedId = ArtifactIds.New();
        var badMetaId = ArtifactIds.New();
        files.Stored[goodId] = "<!doctype html><h1>Hello</h1>"u8.ToArray();
        files.Stored[oversizedId] = new byte[McpRules.MaxAppResourceBytes + 1];
        files.Stored[claimedId] = "<!doctype html><h1>Claimed</h1>"u8.ToArray();
        files.Stored[badMetaId] = "<!doctype html><h1>Bad</h1>"u8.ToArray();

        Task<IReadOnlySet<string>> ClaimedLookup(IEnumerable<string?> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal) { claimedId });

        McpAppOutput MakeApp(string? artifactId, string resourceUri = "ui://acme/chart.html") => new(
            ServerId: Guid.NewGuid(),
            ServerSlug: "acme",
            ServerName: "Acme",
            RemoteToolName: "chart",
            ResourceUri: resourceUri,
            Title: $"Chart {secret}",
            ArtifactId: artifactId,
            MimeType: McpAppPartData.DefaultMimeType,
            CspJson: """{"connectDomains":["https://api.acme.example","https://192.168.1.1"]}""",
            ClipboardWrite: true,
            PrefersBorder: true,
            ToolInputJson: $$"""{"key":"{{secret}}"}""",
            ToolResultText: $"Result with {secret}",
            StructuredContentJson: $$"""{"secret":"{{secret}}"}""",
            IsError: false,
            Untrusted: false);

        var res = await ToolOutputChecks.CheckAsync(
            [
                MakeApp(goodId),
                MakeApp(oversizedId),
                MakeApp(claimedId),
                MakeApp(badMetaId, resourceUri: "https://not-ui.example"),
            ],
            cmd,
            mcpTool,
            services,
            ClaimedLookup,
            CancellationToken.None);

        res.Parts.Count.ShouldBe(1);
        var part = res.Parts[0];
        part.PartId.ShouldStartWith("ma-");
        part.Kind.ShouldBe(TurnPartKinds.McpApp);
        part.KindVersion.ShouldBe(TurnPartKinds.McpAppVersion);
        part.DataJson.ShouldNotContain(secret);
        part.Summary.ShouldNotContain(secret);

        var parsed = McpAppPartData.TryParse(part.DataJson);
        parsed.ShouldNotBeNull();
        parsed.ArtifactId.ShouldBe(goodId);
        parsed.Csp!.ConnectDomains.ShouldBe(["https://api.acme.example"]);

        // Good & claimed artifacts survive; oversized and bad-metadata blobs are deleted.
        files.Stored.ContainsKey(goodId).ShouldBeTrue();
        files.Stored.ContainsKey(claimedId).ShouldBeTrue("already-claimed artifact must never be deleted");
        files.Stored.ContainsKey(oversizedId).ShouldBeFalse("oversized MCP app blob must be deleted");
        files.Stored.ContainsKey(badMetaId).ShouldBeFalse("rejected MCP app blob must be deleted");

        // Non-MCP tool cannot emit McpAppOutput (and unclaimed blob is cleaned up).
        var spoofId = ArtifactIds.New();
        files.Stored[spoofId] = "<!doctype html><p>spoof</p>"u8.ToArray();
        var nonMcpTool = new ToolDefinition("render_card", "card", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));
        var spoofRes = await ToolOutputChecks.CheckAsync(
            [MakeApp(spoofId)],
            cmd,
            nonMcpTool,
            services,
            ClaimedLookup,
            CancellationToken.None);
        spoofRes.Parts.ShouldBeEmpty();
        spoofRes.Notes.ShouldContain(ToolOutputChecks.UnknownKind);
        files.Stored.ContainsKey(spoofId).ShouldBeFalse();

        // DiscardAsync cleans up unclaimed McpAppOutput blobs on failed calls while preserving claimed ones.
        var orphanId = ArtifactIds.New();
        files.Stored[orphanId] = "<!doctype html><p>orphan</p>"u8.ToArray();
        await ToolOutputChecks.DiscardAsync(
            [MakeApp(orphanId), MakeApp(claimedId)],
            cmd,
            services,
            ClaimedLookup);
        files.Stored.ContainsKey(orphanId).ShouldBeFalse("failed call orphan MCP app blob must be deleted");
        files.Stored.ContainsKey(claimedId).ShouldBeTrue("claimed MCP app blob must never be deleted");
    }

    private sealed class StaticSecrets(params string[] values) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(values);
    }

    private sealed class InMemoryFiles : IArtifactFileStore
    {
        public Dictionary<string, byte[]> Stored { get; } = new(StringComparer.Ordinal);

        public async Task<StoredFile?> WriteAsync(Guid threadId, string id, Stream content, long maxBytes, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            Stored[id] = bytes;
            return new StoredFile(bytes.Length, "sha256");
        }

        public Task<Stream?> OpenReadAsync(Guid threadId, string id, CancellationToken ct) =>
            Task.FromResult<Stream?>(Stored.TryGetValue(id, out var bytes) ? new MemoryStream(bytes, writable: false) : null);

        public Task DeleteAsync(Guid threadId, string id)
        {
            Stored.Remove(id);
            return Task.CompletedTask;
        }

        public Task DeleteThreadAsync(Guid threadId)
        {
            Stored.Clear();
            return Task.CompletedTask;
        }
    }
}
