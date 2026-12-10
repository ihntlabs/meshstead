using Marten;
using Meshstead.Core.SystemMail;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.SystemMail;
using Meshstead.Web.Tests.Api;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.SystemMail;

[Collection("meshstead")]
public class SystemEmailAndRecoveryTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_can_configure_and_test_system_email_without_exposing_password()
    {
        var setup = await f.SetupOrgAsync();

        var initial = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });
        var initialView = (await initial.ReadAsJsonAsync<SystemEmailView>()).ShouldNotBeNull();
        initialView.Enabled.ShouldBeFalse();
        initialView.PasswordSet.ShouldBeFalse();

        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(
                Enabled: true,
                Host: "smtp.example.test",
                Port: 587,
                UseImplicitTls: false,
                RequireStartTls: true,
                Username: "mailer",
                Password: "secret-smtp-password",
                FromAddress: "noreply@example.test",
                FromName: "Meshstead")).ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });
        var saved = (await putRes.ReadAsJsonAsync<SystemEmailView>()).ShouldNotBeNull();
        saved.Enabled.ShouldBeTrue();
        saved.PasswordSet.ShouldBeTrue();
        saved.Host.ShouldBe("smtp.example.test");
        var raw = putRes.ReadAsText();
        raw.ShouldNotContain("secret-smtp-password");

        // Saving again with null password preserves existing encrypted password.
        var updateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(
                Enabled: true,
                Host: "smtp2.example.test",
                Port: 587,
                UseImplicitTls: false,
                RequireStartTls: true,
                Username: "mailer",
                Password: null,
                FromAddress: "noreply@example.test",
                FromName: "Meshstead")).ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });
        var updated = (await updateRes.ReadAsJsonAsync<SystemEmailView>()).ShouldNotBeNull();
        updated.PasswordSet.ShouldBeTrue();
        updated.Host.ShouldBe("smtp2.example.test");

        var testRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new TestSystemEmail("admin@example.test")).ToUrl("/api/admin/system-email/test");
            s.StatusCodeShouldBe(200);
        });
        var testResult = (await testRes.ReadAsJsonAsync<TestSystemEmailResult>()).ShouldNotBeNull();
        testResult.Ok.ShouldBeTrue();
        f.SystemEmail.Sent.Count.ShouldBe(1);
        f.SystemEmail.Sent[0].Message.ToEmail.ShouldBe("admin@example.test");
        f.SystemEmail.Sent[0].Config.Password.ShouldBe("secret-smtp-password");
    }

    [Fact]
    public async Task recovery_email_is_enumeration_safe_and_enforces_cooldown()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(
                Enabled: true,
                Host: "smtp.example.test",
                Port: 587,
                UseImplicitTls: false,
                RequireStartTls: true,
                Username: null,
                Password: null,
                FromAddress: "noreply@example.test",
                FromName: null)).ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });

        var clientIp = TestAddresses.Next();
        var alice = await f.AddPersonAsync(setup.PersonId, "Alice");
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new { inviteCode = alice.InviteCode, name = "alice", password = "correct horse battery" })
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<Meshstead.Messages.SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(setup.PersonId);
                    s.Put.Json(new { email = "alice@example.test" }).ToUrl($"/api/admin/people/{alice.PersonId}/email");
                    s.StatusCodeShouldBe(204);
                });
            }));
        f.SystemEmail.Reset();

        // Unknown email still returns 200 generic response without sending anything.
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new RequestRecoveryEmail("nobody@example.test")).ToUrl("/api/auth/recovery/request");
            s.StatusCodeShouldBe(200);
        });
        f.SystemEmail.Sent.ShouldBeEmpty();

        // Eligible account sends one recovery email via Wolverine queue.
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<Meshstead.Messages.SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
                    s.Post.Json(new RequestRecoveryEmail("alice@example.test")).ToUrl("/api/auth/recovery/request");
                    s.StatusCodeShouldBe(200);
                });
            }));

        f.SystemEmail.Sent.Count.ShouldBe(1);
        f.SystemEmail.Sent[0].Message.ToEmail.ShouldBe("alice@example.test");
        f.SystemEmail.Sent[0].Message.Body.ShouldContain("https://meshstead.test/register?code=");

        // Second request within 5 minutes is suppressed by cooldown.
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new RequestRecoveryEmail("alice@example.test")).ToUrl("/api/auth/recovery/request");
            s.StatusCodeShouldBe(200);
        });
        f.SystemEmail.Sent.Count.ShouldBe(1);

        // Existing unused recovery invite is persisted.
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var recoveryInvites = await session.Query<Invite>()
            .Where(i => i.PersonId == alice.PersonId && i.IsRecovery && i.UsedAt == null)
            .ToListAsync();
        recoveryInvites.Count.ShouldBe(1);
    }
}
