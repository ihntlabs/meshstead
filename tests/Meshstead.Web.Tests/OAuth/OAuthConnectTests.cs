using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Web.Delivery;
using Meshstead.Web.OAuth;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.OAuth;

[Collection("meshstead")]
public class OAuthConnectTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_oauth_clients_crud_and_member_availability()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "github", "mail_calendar");

        // Catalog exposes registered OAuth apps cleanly and Core types stay provider-agnostic
        var catalog = f.Host.Services.GetRequiredService<IOAuthAppCatalog>();
        catalog.TryGet("google", out var googleDesc).ShouldBeTrue();
        googleDesc!.CallbackPath.ShouldBe("/api/oauth/google/callback");
        catalog.TryGet("github", out var githubDesc).ShouldBeTrue();
        githubDesc!.CallbackPath.ShouldBe("/api/oauth/connections/github/callback");
        typeof(OAuthClientsConfig).GetProperty("Google").ShouldBeNull();
        typeof(OAuthClientsConfig).GetProperty("GitHub").ShouldBeNull();
        typeof(OAuthConnectFlowState).GetProperty("AccountLabel").ShouldBeNull();

        // Initially not configured
        var availBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/oauth-clients");
            s.StatusCodeShouldBe(200);
        });
        using var beforeDoc = JsonDocument.Parse(availBefore.ReadAsText());
        beforeDoc.RootElement.GetProperty("google").GetBoolean().ShouldBeFalse();
        beforeDoc.RootElement.GetProperty("github").GetBoolean().ShouldBeFalse();

        // Member cannot access admin endpoint
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/admin/oauth-clients");
            s.StatusCodeShouldBe(403);
        });

        // Admin configures Google OAuth
        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { enabled = true, clientId = "google-cid-123", clientSecret = "google-secret-xyz9" })
                .ToUrl("/api/admin/oauth-clients/google");
            s.StatusCodeShouldBe(200);
        });
        using var putDoc = JsonDocument.Parse(putRes.ReadAsText());
        putDoc.RootElement.GetProperty("configured").GetBoolean().ShouldBeTrue();
        putDoc.RootElement.GetProperty("clientSecretSet").GetBoolean().ShouldBeTrue();
        putDoc.RootElement.GetProperty("clientSecretLast4").GetString().ShouldBe("xyz9");
        putRes.ReadAsText().ShouldNotContain("google-secret-xyz9");

        // Re-save with unchanged clientId and blank secret preserves secret
        var resave = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { enabled = true, clientId = "google-cid-123", clientSecret = "" })
                .ToUrl("/api/admin/oauth-clients/google");
            s.StatusCodeShouldBe(200);
        });
        using var resaveDoc = JsonDocument.Parse(resave.ReadAsText());
        resaveDoc.RootElement.GetProperty("configured").GetBoolean().ShouldBeTrue();

        // Known secrets includes the client secret
        var known = await f.Host.Services.GetServices<IKnownSecrets>()
            .OfType<OAuthClientsKnownSecrets>()
            .Single()
            .ListAsync(CancellationToken.None);
        known.ShouldContain("google-secret-xyz9");

        // Member availability now shows google: true, github: false (no clientId leaked)
        var availAfter = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/oauth-clients");
            s.StatusCodeShouldBe(200);
        });
        availAfter.ReadAsText().ShouldNotContain("google-cid-123");
        using var afterDoc = JsonDocument.Parse(availAfter.ReadAsText());
        afterDoc.RootElement.GetProperty("google").GetBoolean().ShouldBeTrue();
        afterDoc.RootElement.GetProperty("github").GetBoolean().ShouldBeFalse();

        // Admin configures GitHub OAuth -> /api/me/git/connections exposes oauth.available & scopeOptions
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new { enabled = true, clientId = "gh-cid-123", clientSecret = "gh-secret-xyz9" })
                .ToUrl("/api/admin/oauth-clients/github");
            s.StatusCodeShouldBe(200);
        });

        var adminListRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Get.Url("/api/admin/oauth-clients");
            s.StatusCodeShouldBe(200);
        });
        using var adminListDoc = JsonDocument.Parse(adminListRes.ReadAsText());
        adminListDoc.RootElement.ValueKind.ShouldBe(JsonValueKind.Array);
        adminListDoc.RootElement.GetArrayLength().ShouldBeGreaterThanOrEqualTo(2);

        var gitConnRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/git/connections");
            s.StatusCodeShouldBe(200);
        });
        using var gitConnDoc = JsonDocument.Parse(gitConnRes.ReadAsText());
        var ghCard = gitConnDoc.RootElement.EnumerateArray().First(c => c.GetProperty("kind").GetString() == "github");
        ghCard.GetProperty("oauth").GetProperty("available").GetBoolean().ShouldBeTrue();
        ghCard.GetProperty("oauth").GetProperty("scopeOptions").GetArrayLength().ShouldBe(2);

        // Delete removes config
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Delete.Url("/api/admin/oauth-clients/google");
            s.StatusCodeShouldBe(200);
        });

        var availDeleted = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Get.Url("/api/me/oauth-clients");
            s.StatusCodeShouldBe(200);
        });
        using var delDoc = JsonDocument.Parse(availDeleted.ReadAsText());
        delDoc.RootElement.GetProperty("google").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task mail_access_mode_toggle_preserves_secret_blob_integrity()
    {
        var w = await f.SkillWorldAsync();
        await f.EnablePluginsAsync(w.Admin, "github", "mail_calendar");
        using var scope = f.Host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
        var saved = await store.SaveAsync(
            new OrgId(w.Org),
            new PersonId(w.MemberA),
            "work",
            MailCalAccountKind.Jmap,
            "alice@example.com",
            "https://jmap.example.test",
            useTls: true,
            smtpEndpoint: null,
            smtpUseTls: true,
            defaultCalendarId: null,
            payload: new MailCalSecretPayload(null, null, "bearer-tok-123", null, null, null, null),
            now: DateTimeOffset.UtcNow,
            ct: CancellationToken.None);

        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { mailAccessMode = "read_only" }).ToUrl($"/api/me/mail-calendar/{saved.Id}/access-mode");
            s.StatusCodeShouldBe(200);
        });
        using var doc = JsonDocument.Parse(updated.ReadAsText());
        doc.RootElement.GetProperty("mailAccessMode").GetString().ShouldBe("read_only");

        // SecretBlob must still decrypt after mode change!
        var reloaded = await store.FindAsync(new OrgId(w.Org), new PersonId(w.MemberA), saved.Id, CancellationToken.None);
        reloaded.ShouldNotBeNull();
        reloaded!.MailAccessMode.ShouldBe(MailAccessMode.ReadOnly);
        var secret = await store.OpenSecretAsync(reloaded, CancellationToken.None);
        secret.ShouldNotBeNull();
        secret!.BearerToken.ShouldBe("bearer-tok-123");
    }

    [Fact]
    public void send_channel_delivery_formats_mail_approval_body_excerpt()
    {
        var pending = new PendingApproval
        {
            TurnId = Guid.NewGuid(),
            Step = 1,
            CallId = "c1",
            Agent = "assistant",
            Tool = "mail_send",
            ArgumentsJson = JsonSerializer.Serialize(new { to = new[] { "bob@example.com" }, subject = "Hi", body = "Hello Bob,\nHere is the update." }),
            Owner = Guid.NewGuid(),
            Target = "bob@example.com",
            Reason = "Send email to bob@example.com",
            RequestedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
        };

        var excerpt = SendChannelDeliveryHandler.FormatMailApprovalExcerpt(pending);
        excerpt.ShouldContain("Body:\nHello Bob,\nHere is the update.");

        var longBody = new string('x', 600);
        var longPending = new PendingApproval
        {
            TurnId = pending.TurnId,
            Step = 1,
            CallId = "c1",
            Agent = "assistant",
            Tool = "mail_send",
            ArgumentsJson = JsonSerializer.Serialize(new { to = new[] { "bob@example.com" }, subject = "Hi", body = longBody }),
            Owner = pending.Owner,
            Target = "bob@example.com",
            Reason = "Send email to bob@example.com",
            RequestedAt = pending.RequestedAt,
            ExpiresAt = pending.ExpiresAt,
        };
        var truncated = SendChannelDeliveryHandler.FormatMailApprovalExcerpt(longPending);
        truncated.ShouldContain("truncated");

        var otherTool = new PendingApproval
        {
            TurnId = pending.TurnId,
            Step = 1,
            CallId = "c1",
            Agent = "assistant",
            Tool = "terminal",
            ArgumentsJson = "{}",
            Owner = pending.Owner,
            Target = "shell",
            Reason = "Run command",
            RequestedAt = pending.RequestedAt,
            ExpiresAt = pending.ExpiresAt,
        };
        SendChannelDeliveryHandler.FormatMailApprovalExcerpt(otherTool).ShouldBe("");
    }
}
