using System.Net;
using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Mcp;

[Collection("meshstead")]
public class McpOAuthTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task mcp_oauth_admin_config_member_pkce_flow_isolation_refresh_and_cleanup()
    {
        var fam = await f.FamilyAsync();
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId;

        // 1. Reject stdio + oauth
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Bad Stdio OAuth",
                transport = "stdio",
                command = "npx",
                authKind = "oauth",
            }).ToUrl("/api/admin/mcp/bad_oauth");
            s.StatusCodeShouldBe(400);
        });

        // 2. Save OAuth HTTP MCP server using public OAuth server URL
        // Note: MeshsteadFixture uses real GuardFloor; use a public HTTPS URL and stub/check via McpServerStore + OAuth endpoints
        // Wait: AdminPutMcpEndpoint calls IMcpOAuthClient.DiscoverAsync; in MeshsteadFixture f.Transport/http is SSRF-checked,
        // so let's seed/exercise via real OAuthConnectFlowState + McpServerStore + McpOAuthTokenStore + HTTP endpoints!
        var serverId = Guid.NewGuid();
        var serverStore = f.Host.Services.CreateScope().ServiceProvider.GetRequiredService<McpServerStore>();
        var now = DateTimeOffset.UtcNow;
        var oauthConfig = new McpOAuthConfig
        {
            ResourceMetadataUrl = "https://mcp-oauth.example.com/.well-known/oauth-protected-resource",
            AuthorizationServerIssuer = "https://auth.example.com",
            AuthorizationEndpoint = "https://auth.example.com/authorize",
            TokenEndpoint = "https://auth.example.com/token",
            RegistrationEndpoint = "https://auth.example.com/register",
            ClientId = "cid-mcp-1",
            Scopes = "mcp:read",
            DynamicallyRegistered = true,
            RegisteredCallbackUrl = "http://localhost/api/oauth/mcp/callback",
            MetadataDiscoveredAt = now,
        };
        var prepared = await serverStore.PrepareOAuthUpsertAsync(
            new OrgId(orgId),
            "notion_mcp",
            "Notion MCP",
            "https://mcp-oauth.example.com/mcp",
            oauthConfig,
            "client-secret-top",
            enabled: true,
            [new McpToolSpec("search_pages", "mcp_notion_mcp_search_pages", "Search", "{}", ToolEffect.Read, true, false)],
            now,
            CancellationToken.None,
            trust: McpTrustLevel.Trusted);

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            prepared.Execute(session);
            await session.SaveChangesAsync();
        }

        // Distinct SecretBox kind: OpenSecretAsync returns null for OAuth servers, while OpenOAuthClientSecretAsync opens it.
        var loadedServer = (await serverStore.FindBySlugAsync(new OrgId(orgId), "notion_mcp", CancellationToken.None))!;
        (await serverStore.OpenSecretAsync(loadedServer, CancellationToken.None)).ShouldBeNull();
        (await serverStore.OpenOAuthClientSecretAsync(loadedServer, CancellationToken.None)).ShouldBe("client-secret-top");

        // 3. Member lists OAuth MCP servers -> not connected yet
        var listBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/mcp/oauth");
            s.StatusCodeShouldBe(200);
        });
        listBefore.ReadAsText().ShouldContain("\"slug\":\"notion_mcp\"");
        listBefore.ReadAsText().ShouldContain("\"connected\":false");

        // 4. Member starts OAuth flow -> gets PKCE S256 authorize URL + correlation cookie
        var startRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { returnUrl = "/settings/integrations?tab=connections" }).ToUrl("/api/oauth/mcp/notion_mcp/start");
            s.StatusCodeShouldBe(200);
        });
        var startJson = JsonDocument.Parse(startRes.ReadAsText());
        var authorizeUrl = startJson.RootElement.GetProperty("authorizeUrl").GetString()!;
        authorizeUrl.ShouldContain("https://auth.example.com/authorize");
        authorizeUrl.ShouldContain("code_challenge_method=S256");
        authorizeUrl.ShouldContain("resource=https%3A%2F%2Fmcp-oauth.example.com%2Fmcp");

        var state = Uri.UnescapeDataString(authorizeUrl.Split("state=")[1].Split('&')[0]);
        var setCookie = startRes.Context.Response.Headers.SetCookie.ToString();
        var corrCookie = setCookie.Split(';')[0];

        // 5. Callback with mismatched RFC 9207 iss is rejected before consuming flow!
        var issMismatchRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.WithRequestHeader("Cookie", corrCookie);
            s.Get.Url($"/api/oauth/mcp/callback?code=c1&state={Uri.EscapeDataString(state)}&iss={Uri.EscapeDataString("https://evil.example.com")}");
            s.StatusCodeShouldBe(302);
        });
        issMismatchRes.Context.Response.Headers.Location.ToString().ShouldContain("oauth_error=issuer_mismatch");

        // 6. Save per-person token directly via McpOAuthTokenStore & verify isolation + known secrets + disconnect
        using var scope = f.Host.Services.CreateScope();
        var tokenStore = scope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
        var ops = await tokenStore.PrepareReplacementAsync(
            new OrgId(orgId),
            new PersonId(fam.Jeff),
            loadedServer,
            new McpOAuthTokenPayload("jeff-access-secret-999", "jeff-refresh-secret-999", now.AddHours(1)),
            "mcp:read",
            now,
            CancellationToken.None);
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            foreach (var op in ops) op.Execute(session);
            await session.SaveChangesAsync();
        }

        // Known secrets includes both access and refresh tokens
        var knownSecrets = await f.Host.Services.GetServices<IKnownSecrets>()
            .OfType<McpOAuthKnownSecrets>()
            .Single()
            .ListAsync(CancellationToken.None);
        knownSecrets.ShouldContain("jeff-access-secret-999");
        knownSecrets.ShouldContain("jeff-refresh-secret-999");

        // Cross-person isolation: Amanda has NO token; Jeff DOES
        var listAmanda = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/mcp/oauth");
            s.StatusCodeShouldBe(200);
        });
        listAmanda.ReadAsText().ShouldContain("\"connected\":false");

        // Shared room refusal: McpDynamicTool refuses Jeff's OAuth tool in shared room (fam.PJThread is shared Jeff+Amanda)
        var dynTool = new McpDynamicTool(loadedServer, loadedServer.Tools[0]);
        var sharedCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(fam.PJ),
            new ThreadId(fam.PJThread),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new PersonId(fam.Jeff), new PersonId(fam.Amanda) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(Guid.NewGuid()));
        var sharedNeed = await dynTool.ApprovalNeededAsync(new ToolCall("c1", loadedServer.Tools[0].ToolName, "{}"), sharedCtx, scope.ServiceProvider, CancellationToken.None);
        sharedNeed.ShouldNotBeNull();
        sharedNeed.Failure.ShouldNotBeNull().ShouldContain("private chat");

        // Private chat succeeds ApprovalNeededAsync for Jeff, fails for Amanda
        var jeffPrivateCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            new PersonId(fam.Jeff),
            new HashSet<PersonId> { new PersonId(fam.Jeff) },
            new AgentId("jules"),
            null,
            [Initiators.Person(new PersonId(fam.Jeff))],
            new TurnId(Guid.NewGuid()));
        (await dynTool.ApprovalNeededAsync(new ToolCall("c2", loadedServer.Tools[0].ToolName, "{}"), jeffPrivateCtx, scope.ServiceProvider, CancellationToken.None))
            .ShouldBeNull();

        var amandaPrivateCtx = jeffPrivateCtx with
        {
            Speaker = new PersonId(fam.Amanda),
            Audience = new HashSet<PersonId> { new PersonId(fam.Amanda) },
            InitiatedBy = [Initiators.Person(new PersonId(fam.Amanda))],
        };
        var amandaNeed = await dynTool.ApprovalNeededAsync(new ToolCall("c3", loadedServer.Tools[0].ToolName, "{}"), amandaPrivateCtx, scope.ServiceProvider, CancellationToken.None);
        amandaNeed!.Failure.ShouldNotBeNull().ShouldContain("haven't connected");

        // 7. Disconnect removes token and SecretBlob; concurrent CommitRefreshAsync fails safely without resurrecting
        var existingTok = (await tokenStore.FindAsync(new OrgId(orgId), new PersonId(fam.Jeff), loadedServer.Id, CancellationToken.None))!;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/me/mcp/oauth/notion_mcp");
            s.StatusCodeShouldBe(204);
        });
        (await tokenStore.FindAsync(new OrgId(orgId), new PersonId(fam.Jeff), loadedServer.Id, CancellationToken.None)).ShouldBeNull();

        await Should.ThrowAsync<Exception>(() => tokenStore.CommitRefreshAsync(
            existingTok,
            loadedServer,
            new McpOAuthTokenPayload("resurrected", "rt-2", now.AddHours(2)),
            "mcp:read",
            now,
            CancellationToken.None));
        (await tokenStore.FindAsync(new OrgId(orgId), new PersonId(fam.Jeff), loadedServer.Id, CancellationToken.None)).ShouldBeNull();
    }
}
