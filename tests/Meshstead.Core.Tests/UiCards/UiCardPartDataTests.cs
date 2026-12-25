using System.Text;
using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.UiCards;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.UiCards;

public sealed class UiCardPartDataTests
{
    [Fact]
    public void try_parse_round_trips_all_six_blocks_and_three_actions_with_out_of_order_type()
    {
        var json = """
            {
              "title": "Deployment Summary",
              "subtitle": "Production rollout v2.4",
              "tone": "success",
              "badge": "Healthy",
              "footer": "Updated 1m ago",
              "blocks": [
                {
                  "items": [
                    { "label": "Error Rate", "value": "0.02%", "delta": "-0.08%", "tone": "success" },
                    { "label": "P95 Latency", "value": "142ms", "delta": "+4ms", "tone": "neutral" }
                  ],
                  "type": "metrics"
                },
                {
                  "type": "key_value",
                  "items": [
                    { "label": "Commit", "value": "a1b2c3d", "mono": true },
                    { "label": "Region", "value": "us-east-1" }
                  ]
                },
                {
                  "type": "table",
                  "columns": ["Service", "Version", "Status"],
                  "rows": [
                    ["api", "2.4.0"],
                    ["worker", "2.4.0", "ok", "extra-ignored"]
                  ]
                },
                {
                  "type": "list",
                  "items": [
                    { "title": "Smoke tests", "detail": "42/42 passed", "badge": "CI", "tone": "success", "status": "done" },
                    { "title": "Canary bake", "status": "in_progress" }
                  ]
                },
                {
                  "type": "callout",
                  "text": "Traffic shifted 100% to new revision.",
                  "tone": "info"
                },
                {
                  "type": "text",
                  "markdown": "All health checks are **green**."
                }
              ],
              "actions": [
                { "label": "Check logs", "prompt": "Show recent error logs for api", "style": "primary", "type": "send_prompt" },
                { "type": "open_url", "label": "Dashboard", "url": "https://status.example.com/prod", "style": "outline" },
                { "type": "copy", "label": "Copy SHA", "text": "a1b2c3d", "style": "secondary" }
              ]
            }
            """;

        UiCardPartData.TryParse(json, out var card, out var error).ShouldBeTrue(error);
        card.ShouldNotBeNull();
        card.Title.ShouldBe("Deployment Summary");
        card.Subtitle.ShouldBe("Production rollout v2.4");
        card.Tone.ShouldBe("success");
        card.Badge.ShouldBe("Healthy");
        card.Footer.ShouldBe("Updated 1m ago");
        card.Untrusted.ShouldBeFalse();
        card.Blocks.Count.ShouldBe(6);
        card.Actions!.Count.ShouldBe(3);

        // Table rows are padded/trimmed to match column count.
        var table = card.Blocks[2].ShouldBeOfType<UiCardTableBlock>();
        table.Rows[0].ShouldBe(["api", "2.4.0", ""]);
        table.Rows[1].ShouldBe(["worker", "2.4.0", "ok"]);

        // CamelCase JSON wire round-trip.
        var serialized = card.ToJson();
        serialized.ShouldContain("\"title\":\"Deployment Summary\"");
        serialized.ShouldContain("\"type\":\"metrics\"");
        serialized.ShouldContain("\"type\":\"key_value\"");
        serialized.ShouldContain("\"type\":\"send_prompt\"");
        serialized.ShouldContain("\"untrusted\":false");

        var reparsed = UiCardPartData.TryParse(serialized);
        reparsed.ShouldNotBeNull();
        reparsed.Title.ShouldBe(card.Title);
        reparsed.Blocks.Count.ShouldBe(6);
        reparsed.Actions!.Count.ShouldBe(3);

        var summary = card.Summary();
        summary.ShouldContain("Deployment Summary");
        summary.ShouldContain("[Healthy]");
        summary.ShouldContain("Error Rate: 0.02%");
    }

    [Theory]
    [InlineData("https://example.com/docs?q=1#top", true)]
    [InlineData("http://localhost:5173/app", true)]
    [InlineData("http://localhost/health", true)]
    [InlineData("http://127.0.0.1:8080/status", true)]
    [InlineData("http://example.com/insecure", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,<script>alert(1)</script>", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("https://user:pass@example.com/path", false)]
    [InlineData("https://admin@example.com/path", false)]
    [InlineData("https://example.com/\u202Eevil", false)]
    [InlineData("https://example.com/\u200Bhidden", false)]
    [InlineData("https://example.com/line\nbreak", false)]
    [InlineData("https://example.com/has space", false)]
    [InlineData("/apps", true)]
    [InlineData("/apps/11111111-2222-3333-4444-555555555555", true)]
    [InlineData("/APPS/11111111-2222-3333-4444-555555555555", true)]
    [InlineData("/boards", true)]
    [InlineData("/boards/11111111-2222-3333-4444-555555555555", true)]
    [InlineData("/lists", true)]
    [InlineData("/lists/11111111-2222-3333-4444-555555555555", true)]
    [InlineData("/rooms/11111111-2222-3333-4444-555555555555", true)]
    [InlineData("/rooms/11111111-2222-3333-4444-555555555555/threads/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", true)]
    [InlineData("/admin/people", false)]
    [InlineData("/rooms", false)]
    [InlineData("//evil.example/apps/11111111-2222-3333-4444-555555555555", false)]
    [InlineData("/apps/11111111-2222-3333-4444-555555555555?x=1", false)]
    [InlineData("/apps/11111111-2222-3333-4444-555555555555#frag", false)]
    [InlineData("/apps/not-a-uuid", false)]
    public void action_url_validation_enforces_strict_allowlist_and_blocks_spoofing(string url, bool expected)
    {
        UiCardPartData.TryValidateActionUrl(url, out var validated).ShouldBe(expected);
        if (expected)
            validated.ShouldBe(url.Trim());
        else
            validated.ShouldBeNull();
    }

    [Fact]
    public void try_parse_enforces_limits_and_16kib_cap()
    {
        // Missing blocks
        UiCardPartData.TryParse("""{"title":"Empty","blocks":[]}""", out _, out _).ShouldBeFalse();

        // Too many blocks (> 12)
        var thirteenBlocks = string.Join(",", Enumerable.Range(0, 13).Select(_ => """{"type":"callout","text":"hi"}"""));
        UiCardPartData.TryParse($$"""{"title":"Too many","blocks":[{{thirteenBlocks}}]}""", out _, out _).ShouldBeFalse();

        // Too many actions (> 4)
        var fiveActions = string.Join(",", Enumerable.Range(0, 5).Select(i => $$"""{"type":"copy","label":"C{{i}}","text":"v"}"""));
        UiCardPartData.TryParse($$"""{"title":"Actions","blocks":[{"type":"callout","text":"ok"}],"actions":[{{fiveActions}}]}""", out _, out _).ShouldBeFalse();

        // Unknown block type
        UiCardPartData.TryParse("""{"title":"Bad","blocks":[{"type":"iframe","src":"https://evil.com"}]}""", out _, out _).ShouldBeFalse();

        // Invalid tone / status
        UiCardPartData.TryParse("""{"title":"Bad","tone":"purple","blocks":[{"type":"callout","text":"hi"}]}""", out _, out _).ShouldBeFalse();
        UiCardPartData.TryParse("""{"title":"Bad","blocks":[{"type":"list","items":[{"title":"A","status":"unknown"}]}]}""", out _, out _).ShouldBeFalse();

        // Exceeds 16 KiB serialized JSON cap (5 text blocks of 3,800 chars = ~19 KiB)
        var bigText = new string('a', 3_800);
        var fiveTextBlocks = string.Join(",", Enumerable.Range(0, 5).Select(_ => $$"""{"type":"text","markdown":"{{bigText}}"}"""));
        UiCardPartData.TryParse($$"""{"title":"Oversized","blocks":[{{fiveTextBlocks}}]}""", out _, out var sizeError).ShouldBeFalse();
        sizeError.ShouldNotBeNull();
        sizeError.ShouldContain("16384");
    }

    [Fact]
    public void try_parse_sanitizes_invisible_unicode_and_scrub_redacts_secrets()
    {
        var json = """
            {
              "title": "Report\u202E\u200B for secret-token-99999",
              "badge": "API\u200B",
              "blocks": [
                { "type": "key_value", "items": [{ "label": "Key", "value": "secret-token-99999" }] },
                { "type": "callout", "text": "Use secret-token-99999 here" }
              ],
              "actions": [
                { "type": "send_prompt", "label": "Run", "prompt": "Replay with secret-token-99999" },
                { "type": "copy", "label": "Copy", "text": "secret-token-99999" },
                { "type": "open_url", "label": "Safe", "url": "https://example.com/ok" }
              ]
            }
            """;

        UiCardPartData.TryParse(json, out var card, out _).ShouldBeTrue();
        card!.Title.ShouldNotContain('\u202E');
        card.Title.ShouldNotContain('\u200B');
        card.Badge.ShouldBe("API");

        var held = HeldSecrets.Of(["secret-token-99999"]);
        var scrubbed = card.Scrub(s => AnswerText.Clean(s, held, out _, out _));
        var scrubbedJson = scrubbed.ToJson();
        scrubbedJson.ShouldNotContain("secret-token-99999");
        scrubbed.Summary().ShouldNotContain("secret-token-99999");
        scrubbed.Actions!.Count.ShouldBe(3);
    }

    [Fact]
    public async Task render_card_tool_schema_registration_and_execution_follow_contract()
    {
        var tool = new RenderCardTool();
        tool.Definition.Name.ShouldBe("render_card");
        tool.Definition.Group.ShouldBe(ToolGroups.Basics);
        tool.Definition.Effect.ShouldBe(ToolEffect.Read);
        Encoding.UTF8.GetByteCount(tool.Definition.ParametersSchema).ShouldBeLessThan(1_536);
        using (var schemaDoc = JsonDocument.Parse(tool.Definition.ParametersSchema))
        {
            schemaDoc.RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
        }

        // Registered in DI under AddMeshsteadTools and NOT in ToolRegistry.AlwaysOffered.
        var di = new ServiceCollection();
        di.AddMeshsteadTools(new ConfigurationBuilder().Build());
        di.Any(d => d.ServiceType == typeof(ITool) && d.ImplementationType == typeof(RenderCardTool)).ShouldBeTrue();
        new ToolRegistry([tool]).AlwaysOffered.ShouldNotContain(RenderCardTool.Name);

        var ctx = MakeTurnContext();
        var services = new ServiceCollection().BuildServiceProvider();
        var call = new ToolCall("c1", RenderCardTool.Name,
            """{"title":"Server Health","blocks":[{"type":"metrics","items":[{"label":"CPU","value":"23%"}]}]}""");

        (await tool.ApprovalNeededAsync(call, ctx, services, CancellationToken.None)).ShouldBeNull();

        var ok = await tool.InvokeAsync(call, ctx, services, CancellationToken.None);
        ok.Outcome.ShouldBe(ToolOutcome.Succeeded);
        ok.Content.ShouldBe("Rendered card: Server Health");
        ok.Outputs.Count.ShouldBe(1);
        var cardOut = ok.Outputs[0].ShouldBeOfType<UiCardOutput>();
        cardOut.Untrusted.ShouldBeFalse();
        UiCardPartData.TryParse(cardOut.Json)!.Title.ShouldBe("Server Health");

        var bad = await tool.InvokeAsync(
            new ToolCall("c2", RenderCardTool.Name, """{"title":"Bad","blocks":[]}"""),
            ctx,
            services,
            CancellationToken.None);
        bad.Outcome.ShouldBe(ToolOutcome.Failed);
        bad.Outputs.ShouldBeEmpty();
    }

    [Fact]
    public async Task tool_output_checks_validates_caps_enforces_untrusted_and_scrubs_ui_cards()
    {
        var ctx = MakeTurnContext();
        var secret = "super-secret-meshstead-card-key-42";
        var files = new InMemoryFiles();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton<IKnownSecrets>(new StaticSecrets(secret))
            .BuildServiceProvider();

        var cmd = new ExecuteTool(ctx.Thread.Value, ctx.Turn.Value, 1, new ToolCall("c1", RenderCardTool.Name, "{}"),
            TurnContextWire.From(ctx), DateTimeOffset.UtcNow.AddMinutes(1));
        Task<IReadOnlySet<string>> NoClaimed(IEnumerable<string?> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

        string MakeCardJson(string title) =>
            $$"""{"title":"{{title}}","untrusted":false,"blocks":[{"type":"callout","text":"Secret {{secret}} and sk-proj-1234567890abcdefghijklmnop"}]}""";

        // 1) render_card: caps at 4 cards per call and scrubs both held secrets and key shapes.
        var fiveCards = Enumerable.Range(1, 5)
            .Select(i => (ToolOutput)new UiCardOutput(MakeCardJson($"Card {i}"), Untrusted: false))
            .ToList();
        var res = await ToolOutputChecks.CheckAsync(fiveCards, cmd, new RenderCardTool().Definition, services, NoClaimed, CancellationToken.None);

        res.Parts.Count.ShouldBe(ToolOutputChecks.MaxUiCardsPerCall);
        res.Notes.ShouldContain("4 cards");
        foreach (var part in res.Parts)
        {
            part.PartId.ShouldStartWith("uc-");
            part.Kind.ShouldBe(TurnPartKinds.UiCard);
            part.KindVersion.ShouldBe(TurnPartKinds.UiCardVersion);
            part.DataJson.ShouldNotContain(secret);
            part.Summary.ShouldNotContain(secret);
            part.DataJson.ShouldNotContain("sk-proj-1234567890abcdefghijklmnop");
        }

        // 2) mcp_* tool with Untrusted=true forces untrusted=true even if JSON claimed false.
        var mcpTool = new ToolDefinition("mcp_demo_status", "status", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));
        var mcpRes = await ToolOutputChecks.CheckAsync(
            [new UiCardOutput(MakeCardJson("From MCP"), Untrusted: true)],
            cmd,
            mcpTool,
            services,
            NoClaimed,
            CancellationToken.None);
        mcpRes.Parts.Count.ShouldBe(1);
        var parsedMcpCard = UiCardPartData.TryParse(mcpRes.Parts[0].DataJson);
        parsedMcpCard.ShouldNotBeNull();
        parsedMcpCard.Untrusted.ShouldBeTrue();

        // 3) Unrelated tool cannot emit UiCardOutput.
        var otherTool = new ToolDefinition("web_fetch", "fetch", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));
        var otherRes = await ToolOutputChecks.CheckAsync(
            [new UiCardOutput(MakeCardJson("Spoof"))],
            cmd,
            otherTool,
            services,
            NoClaimed,
            CancellationToken.None);
        otherRes.Parts.ShouldBeEmpty();
        otherRes.Notes.ShouldContain(ToolOutputChecks.UnknownKind);

        // 4) Fails closed when IKnownSecrets throws.
        var brokenServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton<IKnownSecrets>(new ThrowingSecrets())
            .BuildServiceProvider();
        var brokenRes = await ToolOutputChecks.CheckAsync(
            [new UiCardOutput(MakeCardJson("Blocked"))],
            cmd,
            new RenderCardTool().Definition,
            brokenServices,
            NoClaimed,
            CancellationToken.None);
        brokenRes.Parts.ShouldBeEmpty();
        brokenRes.Notes.ShouldContain("secrets");
    }

    private static TurnContext MakeTurnContext()
    {
        var speaker = new PersonId(Guid.NewGuid());
        return new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            speaker,
            new HashSet<PersonId> { speaker },
            new AgentId("jules"),
            null,
            [Initiators.Person(speaker)],
            new TurnId(Guid.NewGuid()));
    }

    private sealed class StaticSecrets(params string[] values) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(values);
    }

    private sealed class ThrowingSecrets : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
            throw new InvalidOperationException("vault offline");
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
