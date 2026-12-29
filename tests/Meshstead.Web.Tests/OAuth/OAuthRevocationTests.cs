using System.Net;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Identity;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins.GitHub;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.OAuth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.OAuth;

[Collection("meshstead")]
public class OAuthRevocationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task personal_and_admin_google_mail_delete_revokes_upstream_without_leaking_tokens()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "mail_calendar");

        const string personalRefresh = "rt-personal-google-secret-991";
        const string personalAccess = "at-personal-google-secret-992";
        const string sharedRefresh = "rt-shared-google-secret-993";
        const string jmapBearer = "jmap-bearer-secret-994";

        Guid personalGoogleId;
        Guid personalJmapId;
        Guid sharedGoogleId;

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var mailStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
            var now = f.Clock.GetUtcNow();

            var pGoogle = await mailStore.SaveAsync(
                new OrgId(w.Org),
                new PersonId(w.MemberA),
                "my-gmail",
                MailCalAccountKind.Google,
                "alice@gmail.com",
                "https://gmail.googleapis.com:443",
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: "primary",
                payload: new MailCalSecretPayload(null, null, personalAccess, personalRefresh, null, null, null),
                now: now,
                ct: CancellationToken.None);
            personalGoogleId = pGoogle.Id;

            var pJmap = await mailStore.SaveAsync(
                new OrgId(w.Org),
                new PersonId(w.MemberA),
                "fastmail",
                MailCalAccountKind.Jmap,
                "alice@fastmail.com",
                "https://api.fastmail.com:443",
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: null,
                payload: new MailCalSecretPayload(null, null, jmapBearer, null, null, null, null),
                now: now,
                ct: CancellationToken.None);
            personalJmapId = pJmap.Id;

            var preparedShared = mailStore.PrepareUpsert(
                new OrgId(w.Org),
                new PersonId(w.Admin),
                "team-gmail",
                MailCalAccountKind.Google,
                "team@gmail.com",
                "https://gmail.googleapis.com:443",
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: "primary",
                payload: new MailCalSecretPayload(null, null, "at-shared", sharedRefresh, null, null, null),
                existing: null,
                now: now,
                scope: MailCalAccountScope.Org);
            sharedGoogleId = preparedShared.Account.Id;

            await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            preparedShared.Execute(session);
            await session.SaveChangesAsync();
        }

        // Verify GET /api/me/mail-calendar exposes revocation & connected-apps metadata for Google only.
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/mail-calendar");
            s.StatusCodeShouldBe(200);
        });
        using (var listDoc = JsonDocument.Parse(listRes.ReadAsText()))
        {
            var googleView = listDoc.RootElement.EnumerateArray().Single(a => a.GetProperty("label").GetString() == "my-gmail");
            googleView.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeTrue();
            googleView.GetProperty("connectedAppsUrl").GetString().ShouldBe("https://myaccount.google.com/permissions");

            var jmapView = listDoc.RootElement.EnumerateArray().Single(a => a.GetProperty("label").GetString() == "fastmail");
            jmapView.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeFalse();
            jmapView.GetProperty("connectedAppsUrl").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        // 1. Deleting non-Google JMAP produces ZERO revocations.
        var jmapTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url($"/api/me/mail-calendar/{personalJmapId}");
                    s.StatusCodeShouldBe(204);
                });
            }));
        jmapTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().ShouldBeEmpty();
        f.OAuthRevoker.Calls.ShouldBeEmpty();

        // 2. Deleting personal Google mail stages a sealed PendingOAuthRevocation (no plaintext in Marten JSON),
        //    invokes revoker with refresh token, and deletes both PendingOAuthRevocation + SecretBlob after handling.
        string? rawPendingJsonWhileInFlight = null;
        Guid? pendingRecordId = null;
        Guid? pendingBlobId = null;
        f.OAuthRevoker.Responder = (rev, _) =>
        {
            pendingRecordId = rev.Id;
            pendingBlobId = rev.SecretBlobId;
            using var conn = new NpgsqlConnection(f.ConnectionString);
            conn.Open();
            using var cmd = new NpgsqlCommand(
                "SELECT data::text FROM meshstead.mt_doc_pendingoauthrevocation WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("id", rev.Id);
            rawPendingJsonWhileInFlight = cmd.ExecuteScalar() as string;
            return OAuthRevocationOutcome.Revoked;
        };

        var personalTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url($"/api/me/mail-calendar/{personalGoogleId}");
                    s.StatusCodeShouldBe(204);
                });
            }));

        var sentMsg = personalTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().ShouldHaveSingleItem();
        sentMsg.RevocationId.ShouldBe(pendingRecordId!.Value);
        rawPendingJsonWhileInFlight.ShouldNotBeNull();
        rawPendingJsonWhileInFlight!.ShouldNotContain(personalRefresh);
        rawPendingJsonWhileInFlight.ShouldNotContain(personalAccess);

        var call = f.OAuthRevoker.Calls.ShouldHaveSingleItem();
        call.Revocation.ProviderKind.ShouldBe("google");
        call.Revocation.Protocol.ShouldBe(OAuthRevocationProtocol.Rfc7009);
        call.Revocation.RevocationEndpoint.ShouldBe("https://oauth2.googleapis.com/revoke");
        call.Revocation.UseGuardedTransport.ShouldBeFalse();
        call.Payload.RefreshToken.ShouldBe(personalRefresh);
        call.Payload.AccessToken.ShouldBe(personalAccess);

        // Record and SecretBlob are cleaned up once handled.
        await using (var q = f.Query())
        {
            (await q.LoadAsync<PendingOAuthRevocation>(pendingRecordId.Value)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(pendingBlobId!.Value)).ShouldBeNull();
        }

        // 3. Deleting admin shared Google mail also revokes upstream.
        f.OAuthRevoker.Reset();
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.Admin);
                    s.Delete.Url($"/api/admin/mail-calendar/{sharedGoogleId}");
                    s.StatusCodeShouldBe(204);
                });
            }));

        var sharedCall = f.OAuthRevoker.Calls.ShouldHaveSingleItem();
        sharedCall.Revocation.ProviderKind.ShouldBe("google");
        sharedCall.Payload.RefreshToken.ShouldBe(sharedRefresh);
        await using (var q = f.Query())
        {
            (await q.LoadAsync<PendingOAuthRevocation>(sharedCall.Revocation.Id)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(sharedCall.Revocation.SecretBlobId)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task github_oauth_connection_delete_revokes_upstream_while_manual_pat_does_not()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "github");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { enabled = true, clientId = "gh-cid-test", clientSecret = "gh-csec-test" })
                .ToUrl("/api/admin/oauth-clients/github");
            s.StatusCodeShouldBe(200);
        });

        Connection oauthConn;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var connStore = scope.ServiceProvider.GetRequiredService<ConnectionStore>();
            oauthConn = await connStore.SaveAsync(
                new OrgId(w.Org),
                new PersonId(w.MemberA),
                new GitHubKind(),
                "alice-gh",
                [],
                "gho_oauth_access_token_xyz",
                "Alice",
                "alice@users.noreply.github.com",
                refreshToken: null,
                accessTokenExpiresAt: null,
                CancellationToken.None,
                connectedViaOAuth: true);
        }

        // Verify GET /api/me/git/connections reports connectedViaOAuth, supportsUpstreamRevocation, and connectedAppsUrl
        var gitList = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/git/connections");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(gitList.ReadAsText()))
        {
            var ghCard = doc.RootElement.EnumerateArray().Single(c => c.GetProperty("kind").GetString() == "github");
            ghCard.GetProperty("connectedViaOAuth").GetBoolean().ShouldBeTrue();
            ghCard.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeTrue();
            ghCard.GetProperty("connectedAppsUrl").GetString().ShouldBe("https://github.com/settings/applications");
        }

        // Delete OAuth-connected GitHub connection -> GitHubAppToken revocation fires
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url($"/api/me/git/connections/{oauthConn.Id}");
                    s.StatusCodeShouldBe(204);
                });
            }));

        var ghCall = f.OAuthRevoker.Calls.ShouldHaveSingleItem();
        ghCall.Revocation.ProviderKind.ShouldBe("github");
        ghCall.Revocation.Protocol.ShouldBe(OAuthRevocationProtocol.GitHubAppToken);
        ghCall.Revocation.RevocationEndpoint.ShouldBe("https://api.github.com/applications/gh-cid-test/token");
        ghCall.Payload.AccessToken.ShouldBe("gho_oauth_access_token_xyz");
        ghCall.Payload.ClientId.ShouldBe("gh-cid-test");
        ghCall.Payload.ClientSecret.ShouldBe("gh-csec-test");

        await using (var q = f.Query())
        {
            (await q.LoadAsync<PendingOAuthRevocation>(ghCall.Revocation.Id)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(ghCall.Revocation.SecretBlobId)).ShouldBeNull();
        }

        // Now connect a manual PAT (connectedViaOAuth: false) -> deleting must NOT revoke upstream
        f.OAuthRevoker.Reset();
        Connection patConn;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var connStore = scope.ServiceProvider.GetRequiredService<ConnectionStore>();
            patConn = await connStore.SaveAsync(
                new OrgId(w.Org),
                new PersonId(w.MemberA),
                new GitHubKind(),
                "alice-gh",
                [],
                "github_pat_manual_123456",
                null,
                null,
                CancellationToken.None);
        }

        var patTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url($"/api/me/git/connections/{patConn.Id}");
                    s.StatusCodeShouldBe(204);
                });
            }));
        patTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().ShouldBeEmpty();
        f.OAuthRevoker.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task mcp_oauth_disconnect_and_admin_server_delete_revoke_upstream_only_when_endpoint_advertised()
    {
        var w = await f.SkillWorldAsync();
        var now = f.Clock.GetUtcNow();

        McpServer revocableServer;
        McpServer nonRevocableServer;

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var serverStore = scope.ServiceProvider.GetRequiredService<McpServerStore>();
            var tokenStore = scope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
            var db = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

            var prepRev = await serverStore.PrepareOAuthUpsertAsync(
                new OrgId(w.Org),
                "revocable_mcp",
                "Revocable MCP",
                "https://mcp-rev.example.com/mcp",
                new McpOAuthConfig
                {
                    AuthorizationServerIssuer = "https://auth.mcp-rev.example.com",
                    AuthorizationEndpoint = "https://auth.mcp-rev.example.com/authorize",
                    TokenEndpoint = "https://auth.mcp-rev.example.com/token",
                    RevocationEndpoint = "https://auth.mcp-rev.example.com/revoke",
                    ClientId = "mcp-cid-rev",
                    RegisteredCallbackUrl = "http://localhost/api/oauth/mcp/callback",
                    MetadataDiscoveredAt = now,
                },
                "mcp-csec-rev",
                enabled: true,
                [],
                now,
                CancellationToken.None);
            revocableServer = prepRev.Server;

            var prepNoRev = await serverStore.PrepareOAuthUpsertAsync(
                new OrgId(w.Org),
                "plain_mcp",
                "Plain MCP",
                "https://mcp-plain.example.com/mcp",
                new McpOAuthConfig
                {
                    AuthorizationServerIssuer = "https://auth.mcp-plain.example.com",
                    AuthorizationEndpoint = "https://auth.mcp-plain.example.com/authorize",
                    TokenEndpoint = "https://auth.mcp-plain.example.com/token",
                    RevocationEndpoint = null,
                    ClientId = "mcp-cid-plain",
                    RegisteredCallbackUrl = "http://localhost/api/oauth/mcp/callback",
                    MetadataDiscoveredAt = now,
                },
                null,
                enabled: true,
                [],
                now,
                CancellationToken.None);
            nonRevocableServer = prepNoRev.Server;

            await using (var session = db.LightweightSession())
            {
                prepRev.Execute(session);
                prepNoRev.Execute(session);
                await session.SaveChangesAsync();
            }

            var opsA1 = await tokenStore.PrepareReplacementAsync(
                new OrgId(w.Org), new PersonId(w.MemberA), revocableServer,
                new McpOAuthTokenPayload("at-a-rev", "rt-a-rev", now.AddHours(1), "Bearer"), "read", now, CancellationToken.None);
            var opsB1 = await tokenStore.PrepareReplacementAsync(
                new OrgId(w.Org), new PersonId(w.MemberB), revocableServer,
                new McpOAuthTokenPayload("at-b-rev", "rt-b-rev", now.AddHours(1), "Bearer"), "read", now, CancellationToken.None);
            var opsA2 = await tokenStore.PrepareReplacementAsync(
                new OrgId(w.Org), new PersonId(w.MemberA), nonRevocableServer,
                new McpOAuthTokenPayload("at-a-plain", "rt-a-plain", now.AddHours(1), "Bearer"), "read", now, CancellationToken.None);

            await using (var session = db.LightweightSession())
            {
                foreach (var op in opsA1.Concat(opsB1).Concat(opsA2))
                    op.Execute(session);
                await session.SaveChangesAsync();
            }
        }

        // Verify GET /api/me/mcp/oauth advertises supportsUpstreamRevocation accurately
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/mcp/oauth");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(listRes.ReadAsText()))
        {
            var revView = doc.RootElement.EnumerateArray().Single(x => x.GetProperty("slug").GetString() == "revocable_mcp");
            revView.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeTrue();
            var plainView = doc.RootElement.EnumerateArray().Single(x => x.GetProperty("slug").GetString() == "plain_mcp");
            plainView.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeFalse();
        }

        // 1. MemberA disconnects revocable_mcp -> revokes MemberA's tokens via guarded transport
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url("/api/me/mcp/oauth/revocable_mcp");
                    s.StatusCodeShouldBe(204);
                });
            }));

        var callA = f.OAuthRevoker.Calls.ShouldHaveSingleItem();
        callA.Revocation.UseGuardedTransport.ShouldBeTrue();
        callA.Revocation.RevocationEndpoint.ShouldBe("https://auth.mcp-rev.example.com/revoke");
        callA.Payload.RefreshToken.ShouldBe("rt-a-rev");
        callA.Payload.AccessToken.ShouldBe("at-a-rev");
        callA.Payload.ClientId.ShouldBe("mcp-cid-rev");
        callA.Payload.ClientSecret.ShouldBe("mcp-csec-rev");

        // 2. Admin deletes revocable_mcp -> MemberB's token is STILL revoked even though server + secret blob delete in same commit!
        f.OAuthRevoker.Reset();
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.Admin);
                    s.Delete.Url("/api/admin/mcp/revocable_mcp");
                    s.StatusCodeShouldBe(204);
                });
            }));

        var callB = f.OAuthRevoker.Calls.ShouldHaveSingleItem();
        callB.Revocation.UseGuardedTransport.ShouldBeTrue();
        callB.Payload.RefreshToken.ShouldBe("rt-b-rev");
        callB.Payload.AccessToken.ShouldBe("at-b-rev");
        callB.Payload.ClientSecret.ShouldBe("mcp-csec-rev");

        await using (var q = f.Query())
        {
            (await q.LoadAsync<PendingOAuthRevocation>(callB.Revocation.Id)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(callB.Revocation.SecretBlobId)).ShouldBeNull();
        }

        // 3. MemberA disconnects plain_mcp (no RevocationEndpoint) -> zero revocations
        f.OAuthRevoker.Reset();
        var plainTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url("/api/me/mcp/oauth/plain_mcp");
                    s.StatusCodeShouldBe(204);
                });
            }));
        plainTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().ShouldBeEmpty();
        f.OAuthRevoker.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task deactivate_and_erase_person_queue_revocations_and_erase_backstop_preserves_pending_blobs()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "github", "mail_calendar");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { enabled = true, clientId = "gh-cid-life", clientSecret = "gh-csec-life" })
                .ToUrl("/api/admin/oauth-clients/github");
            s.StatusCodeShouldBe(200);
        });

        var now = f.Clock.GetUtcNow();
        McpServer mcpServer;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var serverStore = scope.ServiceProvider.GetRequiredService<McpServerStore>();
            var db = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var prep = await serverStore.PrepareOAuthUpsertAsync(
                new OrgId(w.Org),
                "life_mcp",
                "Life MCP",
                "https://life-mcp.example.com/mcp",
                new McpOAuthConfig
                {
                    AuthorizationServerIssuer = "https://auth.life-mcp.example.com",
                    AuthorizationEndpoint = "https://auth.life-mcp.example.com/authorize",
                    TokenEndpoint = "https://auth.life-mcp.example.com/token",
                    RevocationEndpoint = "https://auth.life-mcp.example.com/revoke",
                    ClientId = "life-mcp-cid",
                    RegisteredCallbackUrl = "http://localhost/api/oauth/mcp/callback",
                    MetadataDiscoveredAt = now,
                },
                "life-mcp-csec",
                enabled: true,
                [],
                now,
                CancellationToken.None);
            mcpServer = prep.Server;
            await using var session = db.LightweightSession();
            prep.Execute(session);
            await session.SaveChangesAsync();
        }

        async Task SeedCredentialsForPersonAsync(Guid personId, string suffix)
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var connStore = scope.ServiceProvider.GetRequiredService<ConnectionStore>();
            var mailStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
            var tokenStore = scope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
            var db = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

            await connStore.SaveAsync(
                new OrgId(w.Org), new PersonId(personId), new GitHubKind(), $"user-{suffix}", [],
                $"gho_tok_{suffix}", null, null, null, null, CancellationToken.None, connectedViaOAuth: true);

            await mailStore.SaveAsync(
                new OrgId(w.Org), new PersonId(personId), $"gmail-{suffix}", MailCalAccountKind.Google,
                $"{suffix}@gmail.com", "https://gmail.googleapis.com:443", true, null, true, "primary",
                new MailCalSecretPayload(null, null, $"at-g-{suffix}", $"rt-g-{suffix}", null, null, null),
                now, CancellationToken.None);

            var ops = await tokenStore.PrepareReplacementAsync(
                new OrgId(w.Org), new PersonId(personId), mcpServer,
                new McpOAuthTokenPayload($"at-m-{suffix}", $"rt-m-{suffix}", now.AddHours(1), "Bearer"),
                "read", now, CancellationToken.None);
            await using var session = db.LightweightSession();
            foreach (var op in ops) op.Execute(session);
            await session.SaveChangesAsync();
        }

        // Part A: DeactivatePerson queues and executes all 3 upstream revocations for MemberA.
        await SeedCredentialsForPersonAsync(w.MemberA, "deact");
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.Admin);
                    s.Post.Url($"/api/admin/people/{w.MemberA}/deactivate");
                    s.StatusCodeShouldBe(204);
                });
            }));

        f.OAuthRevoker.Calls.Count.ShouldBe(3);
        f.OAuthRevoker.Calls.ShouldContain(c => c.Revocation.ProviderKind == "github" && c.Payload.AccessToken == "gho_tok_deact");
        f.OAuthRevoker.Calls.ShouldContain(c => c.Revocation.ProviderKind == "google" && c.Payload.RefreshToken == "rt-g-deact");
        f.OAuthRevoker.Calls.ShouldContain(c => c.Revocation.ProviderKind == "mcp:life_mcp" && c.Payload.RefreshToken == "rt-m-deact");

        // Part B: ErasePersonHandler stages all 3 revocations AND its DeleteWhere<SecretBlob>(Owner == personId)
        // backstop does NOT delete pending revocation blobs (Owner == Guid.Empty).
        f.OAuthRevoker.Reset();
        await SeedCredentialsForPersonAsync(w.MemberB, "erase");

        // Stage PersonErasure directly so ErasePersonHandler runs while MemberB still has all 3 credentials
        // (simulating erasure with credentials still present or racing before/without prior deactivation cleanup).
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var memberB = await session.LoadAsync<Person>(w.MemberB);
            memberB!.DisabledAt = now;
            memberB.ErasedAt = now;
            session.Store(memberB);
            session.Store(new PersonErasure
            {
                Id = w.MemberB,
                OrgId = w.Org,
                RequestedBy = w.Admin,
                RequestedAt = now,
            });
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new ErasePerson(w.MemberB));

        f.OAuthRevoker.Calls.Count.ShouldBe(3);
        f.OAuthRevoker.Calls.ShouldContain(c => c.Revocation.ProviderKind == "github" && c.Payload.AccessToken == "gho_tok_erase");
        f.OAuthRevoker.Calls.ShouldContain(c => c.Revocation.ProviderKind == "google" && c.Payload.RefreshToken == "rt-g-erase");
        f.OAuthRevoker.Calls.ShouldContain(c => c.Revocation.ProviderKind == "mcp:life_mcp" && c.Payload.RefreshToken == "rt-m-erase");

        await using (var q = f.Query())
        {
            foreach (var c in f.OAuthRevoker.Calls)
            {
                (await q.LoadAsync<PendingOAuthRevocation>(c.Revocation.Id)).ShouldBeNull();
                (await q.LoadAsync<SecretBlob>(c.Revocation.SecretBlobId)).ShouldBeNull();
            }
        }
    }

    [Fact]
    public async Task transient_failure_preserves_record_for_retry_and_permanent_failure_drops_it()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var now = f.Clock.GetUtcNow();
        PreparedOAuthRevocation prepared;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<OAuthRevocationStore>();
            prepared = store.Prepare(
                orgId,
                "google",
                OAuthRevocationProtocol.Rfc7009,
                "https://oauth2.googleapis.com/revoke",
                useGuardedTransport: false,
                new PendingOAuthRevocationPayload(RefreshToken: "rt-retry-secret-777"),
                now)!;
            await using var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().LightweightSession();
            prepared.Execute(session);
            await session.SaveChangesAsync();
        }

        // 1. Transient failure bubbles exception and leaves PendingOAuthRevocation + SecretBlob intact.
        f.OAuthRevoker.Responder = (_, _) => throw new OAuthRevocationTransientException("HTTP 503");
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<OAuthRevocationStore>();
            var revoker = scope.ServiceProvider.GetRequiredService<IOAuthTokenRevoker>();
            var log = scope.ServiceProvider.GetRequiredService<ILogger<RevokeUpstreamOAuthGrant>>();
            var loaded = await RevokeUpstreamOAuthGrantHandler.LoadAsync(prepared.Message, store, CancellationToken.None);
            await Should.ThrowAsync<OAuthRevocationTransientException>(() =>
                RevokeUpstreamOAuthGrantHandler.Handle(prepared.Message, loaded, revoker, log, CancellationToken.None));
        }

        await using (var q = f.Query())
        {
            (await q.LoadAsync<PendingOAuthRevocation>(prepared.Record.Id)).ShouldNotBeNull();
            (await q.LoadAsync<SecretBlob>(prepared.Blob.Id)).ShouldNotBeNull();
        }

        // 2. Permanent failure logs warning (without secrets) and deletes both PendingOAuthRevocation and SecretBlob.
        f.OAuthRevoker.Responder = (_, _) => OAuthRevocationOutcome.PermanentFailure;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(prepared.Message);

        await using (var q = f.Query())
        {
            (await q.LoadAsync<PendingOAuthRevocation>(prepared.Record.Id)).ShouldBeNull();
            (await q.LoadAsync<SecretBlob>(prepared.Blob.Id)).ShouldBeNull();
        }

        foreach (var entry in f.Logs.Entries)
            entry.ShouldNotContain("rt-retry-secret-777");
    }

    [Fact]
    public async Task http_oauth_token_revoker_formats_google_github_and_mcp_requests()
    {
        var requests = new List<(HttpMethod Method, Uri Uri, string? AuthScheme, string? AuthParam, string? Body, string? Accept, string? ApiVersion)>();
        var statusToReturn = HttpStatusCode.OK;
        var stubHandler = new StubHttpHandler(async req =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            var apiVer = req.Headers.TryGetValues("X-GitHub-Api-Version", out var vals) ? string.Join(",", vals) : null;
            requests.Add((req.Method, req.RequestUri!, req.Headers.Authorization?.Scheme, req.Headers.Authorization?.Parameter, body, req.Headers.Accept.ToString(), apiVer));
            return new HttpResponseMessage(statusToReturn);
        });
        var stubFactory = new StubHttpClientFactory(stubHandler);
        var mcpRevoked = new List<(Uri Endpoint, string Token, string? Hint, string? ClientId, string? ClientSecret)>();
        var stubMcpClient = new StubMcpRevokeClient((ep, cid, csec, tok, hint) =>
        {
            mcpRevoked.Add((ep, tok, hint, cid, csec));
            return OAuthRevocationOutcome.Revoked;
        });

        await using var scope = f.Host.Services.CreateAsyncScope();
        var destinations = scope.ServiceProvider.GetRequiredService<InternalDestinations>();
        var revoker = new HttpOAuthTokenRevoker(stubFactory, stubMcpClient, destinations);

        // 1. Google RFC 7009 prefers refresh_token (1 request)
        var googleRev = new PendingOAuthRevocation
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            ProviderKind = "google",
            Protocol = OAuthRevocationProtocol.Rfc7009,
            RevocationEndpoint = "https://oauth2.googleapis.com/revoke",
            UseGuardedTransport = false,
        };
        var googleOutcome = await revoker.RevokeAsync(
            googleRev,
            new PendingOAuthRevocationPayload(RefreshToken: "rt-goog-1", AccessToken: "at-goog-1"),
            CancellationToken.None);
        googleOutcome.ShouldBe(OAuthRevocationOutcome.Revoked);
        var gReq = requests.ShouldHaveSingleItem();
        gReq.Method.ShouldBe(HttpMethod.Post);
        gReq.Uri.ToString().ShouldBe("https://oauth2.googleapis.com/revoke");
        gReq.Body!.ShouldContain("token=rt-goog-1");
        gReq.Body!.ShouldContain("token_type_hint=refresh_token");
        gReq.Body!.ShouldNotContain("at-goog-1");

        // 2. GitHub App Token DELETE with Basic auth + JSON body
        requests.Clear();
        var ghRev = new PendingOAuthRevocation
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            ProviderKind = "github",
            Protocol = OAuthRevocationProtocol.GitHubAppToken,
            RevocationEndpoint = "https://api.github.com/applications/gh-cid/token",
            UseGuardedTransport = false,
        };
        var ghOutcome = await revoker.RevokeAsync(
            ghRev,
            new PendingOAuthRevocationPayload(AccessToken: "gho_abc123", ClientId: "gh-cid", ClientSecret: "gh-csec"),
            CancellationToken.None);
        ghOutcome.ShouldBe(OAuthRevocationOutcome.Revoked);
        var ghReq = requests.ShouldHaveSingleItem();
        ghReq.Method.ShouldBe(HttpMethod.Delete);
        ghReq.AuthScheme.ShouldBe("Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(ghReq.AuthParam!)).ShouldBe("gh-cid:gh-csec");
        ghReq.Accept!.ShouldContain("application/vnd.github+json");
        ghReq.ApiVersion.ShouldBe("2022-11-28");
        ghReq.Body.ShouldBe("""{"access_token":"gho_abc123"}""");

        // 3. Guarded MCP delegates both refresh and distinct access token to IMcpOAuthClient
        var mcpRev = new PendingOAuthRevocation
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            ProviderKind = "mcp:notion",
            Protocol = OAuthRevocationProtocol.Rfc7009,
            RevocationEndpoint = "https://auth.notion.test/revoke",
            UseGuardedTransport = true,
        };
        var mcpOutcome = await revoker.RevokeAsync(
            mcpRev,
            new PendingOAuthRevocationPayload(RefreshToken: "rt-mcp", AccessToken: "at-mcp", ClientId: "cid-m", ClientSecret: "csec-m"),
            CancellationToken.None);
        mcpOutcome.ShouldBe(OAuthRevocationOutcome.Revoked);
        mcpRevoked.Count.ShouldBe(2);
        mcpRevoked[0].Token.ShouldBe("rt-mcp");
        mcpRevoked[0].Hint.ShouldBe("refresh_token");
        mcpRevoked[1].Token.ShouldBe("at-mcp");
        mcpRevoked[1].Hint.ShouldBe("access_token");

        // 4. Non-HTTPS direct endpoint is refused permanently without sending HTTP
        requests.Clear();
        var insecureRev = new PendingOAuthRevocation
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            ProviderKind = "google",
            Protocol = OAuthRevocationProtocol.Rfc7009,
            RevocationEndpoint = "http://oauth2.googleapis.com/revoke",
            UseGuardedTransport = false,
        };
        (await revoker.RevokeAsync(insecureRev, new PendingOAuthRevocationPayload(RefreshToken: "rt-1"), CancellationToken.None))
            .ShouldBe(OAuthRevocationOutcome.PermanentFailure);
        requests.ShouldBeEmpty();

        // 5. 503 throws OAuthRevocationTransientException without leaking token
        statusToReturn = HttpStatusCode.ServiceUnavailable;
        var ex = await Should.ThrowAsync<OAuthRevocationTransientException>(() =>
            revoker.RevokeAsync(googleRev, new PendingOAuthRevocationPayload(RefreshToken: "rt-secret-no-leak"), CancellationToken.None));
        ex.Message.ShouldNotContain("rt-secret-no-leak");
    }

    [Fact]
    public async Task google_sibling_accounts_sharing_address_only_revoke_when_last_account_is_deleted()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "mail_calendar");

        var now = f.Clock.GetUtcNow();
        Guid personalId;
        Guid sharedId;

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var mailStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
            var personal = await mailStore.SaveAsync(
                new OrgId(w.Org),
                new PersonId(w.MemberA),
                "alice-personal",
                MailCalAccountKind.Google,
                "Alice@Gmail.com",
                "https://gmail.googleapis.com:443",
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: "primary",
                payload: new MailCalSecretPayload(null, null, "at-p", "rt-sibling-1", null, null, null),
                now: now,
                ct: CancellationToken.None);
            personalId = personal.Id;

            var preparedShared = mailStore.PrepareUpsert(
                new OrgId(w.Org),
                new PersonId(w.Admin),
                "alice-org",
                MailCalAccountKind.Google,
                "alice@gmail.com",
                "https://gmail.googleapis.com:443",
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: "primary",
                payload: new MailCalSecretPayload(null, null, "at-s", "rt-sibling-2", null, null, null),
                existing: null,
                now: now,
                scope: MailCalAccountScope.Org);
            sharedId = preparedShared.Account.Id;
            await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            preparedShared.Execute(session);
            await session.SaveChangesAsync();
        }

        // Both list views report supportsUpstreamRevocation: false while connectedAppsUrl stays populated.
        var personalList = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/mail-calendar");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(personalList.ReadAsText()))
        {
            var view = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == personalId);
            view.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeFalse();
            view.GetProperty("connectedAppsUrl").GetString().ShouldBe("https://myaccount.google.com/permissions");
        }

        var adminListBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Get.Url("/api/admin/mail-calendar");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(adminListBefore.ReadAsText()))
        {
            var view = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == sharedId);
            view.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeFalse();
            view.GetProperty("connectedAppsUrl").GetString().ShouldBe("https://myaccount.google.com/permissions");
        }

        // Deleting the first (personal) account stages 0 revocations because the org sibling survives.
        var firstTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.MemberA);
                    s.Delete.Url($"/api/me/mail-calendar/{personalId}");
                    s.StatusCodeShouldBe(204);
                });
            }));
        firstTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().ShouldBeEmpty();
        f.OAuthRevoker.Calls.ShouldBeEmpty();

        // Now the surviving org account is the last one -> reports supportsUpstreamRevocation: true.
        var adminListAfter = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Get.Url("/api/admin/mail-calendar");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(adminListAfter.ReadAsText()))
        {
            var view = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == sharedId);
            view.GetProperty("supportsUpstreamRevocation").GetBoolean().ShouldBeTrue();
        }

        // Deleting the last remaining account stages 1 revocation.
        var secondTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.Admin);
                    s.Delete.Url($"/api/admin/mail-calendar/{sharedId}");
                    s.StatusCodeShouldBe(204);
                });
            }));
        secondTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().Count().ShouldBe(1);
        f.OAuthRevoker.Calls.ShouldHaveSingleItem().Payload.RefreshToken.ShouldBe("rt-sibling-2");
    }

    [Fact]
    public async Task deactivate_and_erase_respect_google_sibling_guard_and_deduplicate_removed_siblings()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "mail_calendar");
        var now = f.Clock.GetUtcNow();

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var mailStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
            var db = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

            // MemberA personal + surviving org Google account sharing the same address (different casing)
            await mailStore.SaveAsync(
                new OrgId(w.Org), new PersonId(w.MemberA), "a-shared-mail", MailCalAccountKind.Google,
                "shared-grant@gmail.com", "https://gmail.googleapis.com:443", true, null, true, "primary",
                new MailCalSecretPayload(null, null, "at-a", "rt-a-shared", null, null, null), now, CancellationToken.None);

            var orgSibling = mailStore.PrepareUpsert(
                new OrgId(w.Org), new PersonId(w.Admin), "org-shared-mail", MailCalAccountKind.Google,
                "SHARED-GRANT@gmail.com", "https://gmail.googleapis.com:443", true, null, true, "primary",
                new MailCalSecretPayload(null, null, "at-org", "rt-org-shared", null, null, null),
                existing: null, now: now, scope: MailCalAccountScope.Org);

            await using (var session = db.LightweightSession())
            {
                orgSibling.Execute(session);
                await session.SaveChangesAsync();
            }

            // MemberB has TWO personal Google accounts with the same address (and no org sibling)
            await mailStore.SaveAsync(
                new OrgId(w.Org), new PersonId(w.MemberB), "bob-mail", MailCalAccountKind.Google,
                "bob-dup@gmail.com", "https://gmail.googleapis.com:443", true, null, true, "primary",
                new MailCalSecretPayload(null, null, "at-b1", "rt-b-dup-1", null, null, null), now, CancellationToken.None);
            await mailStore.SaveAsync(
                new OrgId(w.Org), new PersonId(w.MemberB), "bob-cal", MailCalAccountKind.Google,
                "BOB-DUP@gmail.com", "https://gmail.googleapis.com:443", true, null, true, "primary",
                new MailCalSecretPayload(null, null, "at-b2", "rt-b-dup-2", null, null, null), now, CancellationToken.None);
        }

        // Deactivate MemberA -> 0 Google revocations because org sibling survives.
        var deactTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(w.Admin);
                    s.Post.Url($"/api/admin/people/{w.MemberA}/deactivate");
                    s.StatusCodeShouldBe(204);
                });
            }));
        deactTracked.Sent.MessagesOf<RevokeUpstreamOAuthGrant>().ShouldBeEmpty();
        f.OAuthRevoker.Calls.ShouldBeEmpty();

        // Erase MemberB -> removing 2 personal Google accounts with the same address stages exactly 1 revocation.
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var memberB = await session.LoadAsync<Person>(w.MemberB);
            memberB!.DisabledAt = now;
            memberB.ErasedAt = now;
            session.Store(memberB);
            session.Store(new PersonErasure
            {
                Id = w.MemberB,
                OrgId = w.Org,
                RequestedBy = w.Admin,
                RequestedAt = now,
            });
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new ErasePerson(w.MemberB));

        var call = f.OAuthRevoker.Calls.ShouldHaveSingleItem();
        call.Revocation.ProviderKind.ShouldBe("google");
        call.Payload.RefreshToken.ShouldBeOneOf("rt-b-dup-1", "rt-b-dup-2");
    }

    [Fact]
    public async Task google_oauth_reconnect_callback_replaces_credentials_without_revoking_upstream()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "mail_calendar");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { enabled = true, clientId = "goog-cid-reconn", clientSecret = "goog-csec-reconn" })
                .ToUrl("/api/admin/oauth-clients/google");
            s.StatusCodeShouldBe(200);
        });

        var now = f.Clock.GetUtcNow();
        Guid existingId;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var mailStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
            var existing = await mailStore.SaveAsync(
                new OrgId(w.Org),
                new PersonId(w.MemberA),
                "google",
                MailCalAccountKind.Google,
                "alice@gmail.com",
                "https://gmail.googleapis.com:443",
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: "primary",
                payload: new MailCalSecretPayload(null, null, "at-old", "rt-old", null, null, null),
                now: now,
                ct: CancellationToken.None);
            existingId = existing.Id;
        }

        // Seed a flow state matching StartGoogleMailCalOAuthEndpoint and run GoogleOAuthCallbackEndpoint.Get
        var flowId = "flow-reconn-" + Guid.NewGuid().ToString("N");
        var flow = new OAuthConnectFlowState
        {
            Id = flowId,
            OrgId = w.Org,
            PersonId = w.MemberA,
            ProviderId = "google",
            CodeVerifier = "verifier-123",
            CorrelationToken = "corr-123",
            ReturnUrl = "/settings/integrations?tab=mail-cal",
            ExpiresAt = now.AddMinutes(10),
        };
        var db = f.Host.Services.GetRequiredService<IDocumentStore>();
        Person caller;
        Organization org;
        await using (var session = db.LightweightSession())
        {
            session.Insert(flow);
            await session.SaveChangesAsync();
            caller = (await session.LoadAsync<Person>(w.MemberA))!;
            org = (await session.LoadAsync<Organization>(w.Org))!;
        }

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var stubExchanger = new StubOAuthCodeExchanger(
                new OAuthTokenExchangeResult("at-reconnected-new", "rt-reconnected-new", 3600),
                "alice@gmail.com");

            var (_, ops, cascade) = await GoogleOAuthCallbackEndpoint.Get(
                "auth-code-1",
                new GoogleOAuthLoaded(flow, caller, org),
                db,
                sp.GetRequiredService<IOAuthAppCatalog>(),
                sp.GetRequiredService<IOAuthClientResolver>(),
                stubExchanger,
                sp.GetRequiredService<MailCalAccountStore>(),
                sp.GetRequiredService<SecretKey>(),
                sp.GetRequiredService<PublicUrl>(),
                f.Clock,
                CancellationToken.None);

            cascade.OfType<RevokeUpstreamOAuthGrant>().ShouldBeEmpty();

            await using var writeSession = db.LightweightSession();
            foreach (var op in ops)
                op.Execute(writeSession);
            await writeSession.SaveChangesAsync();

            var reloaded = await sp.GetRequiredService<MailCalAccountStore>()
                .FindAsync(new OrgId(w.Org), new PersonId(w.MemberA), existingId, CancellationToken.None);
            reloaded.ShouldNotBeNull();
            var secret = await sp.GetRequiredService<MailCalAccountStore>().OpenSecretAsync(reloaded!, CancellationToken.None);
            secret!.BearerToken.ShouldBe("at-reconnected-new");
            secret.RefreshToken.ShouldBe("rt-reconnected-new");
        }

        await using (var q = f.Query())
            (await q.Query<PendingOAuthRevocation>().CountAsync()).ShouldBe(0);
        f.OAuthRevoker.Calls.ShouldBeEmpty();
    }

    private sealed class StubOAuthCodeExchanger(OAuthTokenExchangeResult result, string email) : IOAuthCodeExchanger
    {
        public Task<OAuthTokenExchangeResult> ExchangeAuthorizationCodeAsync(
            string tokenEndpoint, string clientId, string clientSecret, string code, string redirectUri, string? codeVerifier, CancellationToken ct) =>
            Task.FromResult(result);

        public Task<OAuthTokenExchangeResult> RefreshAccessTokenAsync(
            string tokenEndpoint, string clientId, string clientSecret, string refreshToken, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> FetchGoogleAccountEmailAsync(string accessToken, bool tryGmailProfile, CancellationToken ct) =>
            Task.FromResult<string?>(email);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubMcpRevokeClient(
        Func<Uri, string?, string?, string, string?, OAuthRevocationOutcome> revoke) : IMcpOAuthClient
    {
        public Task<McpOAuthDiscoveryResult> DiscoverAsync(Uri mcpEndpoint, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<McpOAuthRegistrationResult> RegisterClientAsync(Uri registrationEndpoint, Uri callbackUri, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<McpOAuthTokenExchangeResult> ExchangeCodeAsync(Uri tokenEndpoint, string clientId, string? clientSecret, string code, Uri redirectUri, string codeVerifier, string resource, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<McpOAuthTokenExchangeResult> RefreshTokenAsync(Uri tokenEndpoint, string clientId, string? clientSecret, string refreshToken, string resource, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<OAuthRevocationOutcome> RevokeTokenAsync(Uri revocationEndpoint, string? clientId, string? clientSecret, string token, string? tokenTypeHint, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            Task.FromResult(revoke(revocationEndpoint, clientId, clientSecret, token, tokenTypeHint));
    }
}
