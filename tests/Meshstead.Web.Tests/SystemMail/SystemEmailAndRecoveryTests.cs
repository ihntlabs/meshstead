using Marten;
using Meshstead.Auth;
using Meshstead.Core.SystemMail;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools.SystemMail;
using Meshstead.Web.Auth;
using Meshstead.Web.Auth.Oidc;
using Meshstead.Web.SystemMail;
using Meshstead.Web.Tests.Api;
using Wolverine;
using Wolverine.Runtime;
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

        // Saving again with null password (same host/port/username) preserves existing encrypted password.
        var updateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(
                Enabled: true,
                Host: "smtp.example.test",
                Port: 587,
                UseImplicitTls: false,
                RequireStartTls: true,
                Username: "mailer",
                Password: null,
                FromAddress: "noreply@example.test",
                FromName: "Meshstead Updated")).ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });
        var updated = (await updateRes.ReadAsJsonAsync<SystemEmailView>()).ShouldNotBeNull();
        updated.PasswordSet.ShouldBeTrue();
        updated.FromName.ShouldBe("Meshstead Updated");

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

        // Unverified email returns 200 generic response without sending a recovery link (S5).
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new RequestRecoveryEmail("alice@example.test")).ToUrl("/api/auth/recovery/request");
            s.StatusCodeShouldBe(200);
        });
        f.SystemEmail.Sent.ShouldBeEmpty();

        // Verify Alice's email, then recovery sends exactly one email via Wolverine queue.
        await using (var ws = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var aliceDoc = (await ws.LoadAsync<Person>(alice.PersonId))!;
            aliceDoc.EmailVerifiedAt = f.Clock.GetUtcNow();
            ws.Store(aliceDoc);
            await ws.SaveChangesAsync();
        }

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

    [Fact]
    public async Task put_system_email_requires_password_reentry_when_host_port_or_username_changes()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(true, "smtp.example.test", 587, false, true, "mailer", "secret-pw", "noreply@example.test", null))
                .ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(true, "evil.example.test", 587, false, true, "mailer", null, "noreply@example.test", null))
                .ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task my_email_requires_recent_signin_enforces_uniqueness_and_alerts_old_email()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(true, "smtp.example.test", 587, false, true, null, null, "noreply@example.test", null))
                .ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });

        var clientIp = TestAddresses.Next();
        var alice = await f.AddPersonAsync(setup.PersonId, "Alice");
        // Drain Bob's invite email so it cannot race Alice's verification email assertion below.
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Json(new { displayName = "Bob", role = "Member", email = "bob@example.test" })
                    .ToUrl("/api/people");
                s.StatusCodeShouldBe(201);
            })));
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new { inviteCode = alice.InviteCode, name = "alice", password = "correct horse battery" })
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });

        // Duplicate email on CreatePerson -> 409
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { displayName = "Carol", role = "Member", email = "BOB@EXAMPLE.TEST" })
                .ToUrl("/api/people");
            s.StatusCodeShouldBe(409);
        });

        var recentAt = f.Clock.GetUtcNow().ToString("O");

        // Duplicate email on PutMyEmail -> 409
        await f.Host.Scenario(s =>
        {
            s.AsPerson(alice.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, recentAt);
            s.Put.Json(new UpdateMyEmail("BOB@example.test")).ToUrl("/api/me/email");
            s.StatusCodeShouldBe(409);
        });

        static string ExtractVerifyToken(string body)
        {
            var marker = "/verify-email?token=";
            var idx = body.IndexOf(marker, StringComparison.Ordinal);
            idx.ShouldBeGreaterThanOrEqualTo(0);
            var start = idx + marker.Length;
            var end = body.IndexOfAny(['\r', '\n', ' '], start);
            return Uri.UnescapeDataString(end < 0 ? body[start..] : body[start..end]);
        }

        // Set initial email with SMTP enabled -> sets PendingEmail and sends verification link
        f.SystemEmail.Reset();
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(alice.PersonId);
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, recentAt);
                s.Put.Json(new UpdateMyEmail("alice-old@example.test")).ToUrl("/api/me/email");
                s.StatusCodeShouldBe(200);
            })));
        var firstVerifyToken = ExtractVerifyToken(f.SystemEmail.Sent.Single().Message.Body);
        f.SystemEmail.Reset();

        // Drain the EmailChanged security alert sent for Alice's initial verification before updating her email again.
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
                s.Post.Json(new VerifyEmailRequest(firstVerifyToken)).ToUrl("/api/auth/email/verify");
                s.StatusCodeShouldBe(200);
            })));
        f.SystemEmail.Reset();

        // Change email -> OldEmail stays until verified; once verified, OldEmail receives EmailChanged alert
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(alice.PersonId);
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, recentAt);
                s.Put.Json(new UpdateMyEmail("alice-new@example.test")).ToUrl("/api/me/email");
                s.StatusCodeShouldBe(200);
            })));
        var secondVerifyToken = ExtractVerifyToken(f.SystemEmail.Sent.Single().Message.Body);
        f.SystemEmail.Reset();

        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
                s.Post.Json(new VerifyEmailRequest(secondVerifyToken)).ToUrl("/api/auth/email/verify");
                s.StatusCodeShouldBe(200);
            })));

        f.SystemEmail.Sent.Select(e => e.Message.ToEmail).ShouldContain("alice-old@example.test");
        f.SystemEmail.Sent.Select(e => e.Message.ToEmail).ShouldContain("alice-new@example.test");

        // Stale sign-in -> 403
        await f.Host.Scenario(s =>
        {
            s.AsPerson(alice.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, (f.Clock.GetUtcNow() - TimeSpan.FromHours(1)).ToString("O"));
            s.Put.Json(new UpdateMyEmail("alice-stale@example.test")).ToUrl("/api/me/email");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task recovery_skips_no_login_and_disabled_and_sso_only_deletes_unused_recovery_invites()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(true, "smtp.example.test", 587, false, true, null, null, "noreply@example.test", null))
                .ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });

        // No login person -> no recovery email sent
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Json(new { displayName = "NoLogin", role = "Member", email = "nologin@example.test" }).ToUrl("/api/people");
                s.StatusCodeShouldBe(201);
            })));
        f.SystemEmail.Reset();
        var ip = TestAddresses.Next();
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new RequestRecoveryEmail("nologin@example.test")).ToUrl("/api/auth/recovery/request");
            s.StatusCodeShouldBe(200);
        });
        f.SystemEmail.Sent.ShouldBeEmpty();

        // Register & disable -> no recovery email sent
        var daveRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { displayName = "Dave", role = "Member", email = "dave@example.test" }).ToUrl("/api/people");
            s.StatusCodeShouldBe(201);
        });
        var dave = (await daveRes.ReadAsJsonAsync<Meshstead.Web.Admin.PersonCreated>())!;
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new { inviteCode = dave.InviteCode, name = "dave", password = "correct horse battery" })
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });

        // Issue recovery email before disabling so we have an unused recovery invite
        f.SystemEmail.Reset();
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
                s.Post.Json(new RequestRecoveryEmail("dave@example.test")).ToUrl("/api/auth/recovery/request");
                s.StatusCodeShouldBe(200);
            })));
        f.SystemEmail.Sent.Count.ShouldBe(1);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{dave.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        f.SystemEmail.Reset();
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new RequestRecoveryEmail("dave@example.test")).ToUrl("/api/auth/recovery/request");
            s.StatusCodeShouldBe(200);
        });
        f.SystemEmail.Sent.ShouldBeEmpty();

        // Turn on OIDC SsoOnly -> deletes unused recovery invites
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var adminPerson = (await session.LoadAsync<Person>(setup.PersonId)).ShouldNotBeNull();
            session.Store(new ExternalLoginLink
            {
                Id = Guid.NewGuid(),
                OrgId = adminPerson.OrgId,
                PersonId = setup.PersonId,
                Issuer = "https://idp.example.test",
                Subject = "admin-sub",
                LinkedAt = f.Clock.GetUtcNow(),
            });
            await session.SaveChangesAsync();
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutAdminOidc(true, "IdP", "https://idp.example.test", "client-1", "secret-1", null, null, false, SsoOnly: true))
                .ToUrl("/api/admin/oidc");
            s.StatusCodeShouldBe(204);
        });

        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var remaining = await q.Query<Invite>()
                .Where(i => i.PersonId == dave.PersonId && i.IsRecovery && i.UsedAt == null)
                .ToListAsync();
            remaining.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task reissue_invite_with_send_email_and_admin_alert_cooldown_and_digest_work()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(true, "smtp.example.test", 587, false, true, null, null, "noreply@example.test", null))
                .ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });

        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, f.Clock.GetUtcNow().ToString("O"));
                s.Put.Json(new UpdateMyEmail("admin@example.test")).ToUrl("/api/me/email");
                s.StatusCodeShouldBe(200);
            })));
        var adminVerifyBody = f.SystemEmail.Sent.Last().Message.Body;
        var tokenIdx = adminVerifyBody.IndexOf("/verify-email?token=", StringComparison.Ordinal) + "/verify-email?token=".Length;
        var tokenEnd = adminVerifyBody.IndexOfAny(['\r', '\n', ' '], tokenIdx);
        var adminToken = Uri.UnescapeDataString(tokenEnd < 0 ? adminVerifyBody[tokenIdx..] : adminVerifyBody[tokenIdx..tokenEnd]);
        await f.Host.TrackActivity().ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new VerifyEmailRequest(adminToken)).ToUrl("/api/auth/email/verify");
            s.StatusCodeShouldBe(200);
        })));
        f.SystemEmail.Reset();

        IScenarioResult erinRes = null!;
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                erinRes = await f.Host.Scenario(s =>
                {
                    s.AsPerson(setup.PersonId);
                    s.Post.Json(new { displayName = "Erin", role = "Member", email = "erin@example.test" }).ToUrl("/api/people");
                    s.StatusCodeShouldBe(201);
                });
            }));
        var erin = (await erinRes.ReadAsJsonAsync<Meshstead.Web.Admin.PersonCreated>())!;
        f.SystemEmail.Reset();

        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Json(new { sendEmail = true }).ToUrl($"/api/people/{erin.PersonId}/invite");
                s.StatusCodeShouldBe(200);
            })));
        f.SystemEmail.Sent.ShouldContain(e => e.Message.ToEmail == "erin@example.test" && e.Message.Body.Contains("/register?code="));

        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(setup.PersonId)).ShouldNotBeNull().OrgId;

        // Admin alert cooldown: second alert of same kind within 1 hour is suppressed
        f.SystemEmail.Reset();
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async ctx => await ctx.SendAsync(new SendAdminOperationalAlert(orgId, "job-outage:model", "Outage", "Body"))));
        f.SystemEmail.Sent.Count.ShouldBe(1);

        await f.Host.TrackActivity().ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async ctx => await ctx.SendAsync(new SendAdminOperationalAlert(orgId, "job-outage:model", "Outage", "Body"))));
        f.SystemEmail.Sent.Count.ShouldBe(1);

        // Offline digest sweep sends digest when person has unread delivery and is offline
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new UpdateEmailDigestPreference(true)).ToUrl("/api/me/email-digest");
            s.StatusCodeShouldBe(200);
        });
        var now = f.Clock.GetUtcNow();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new Meshstead.Delivery.Delivery
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                PersonId = setup.PersonId,
                Title = "Unread update",
                Body = "Check your room",
                Url = "/rooms/" + Guid.NewGuid(),
                SourceKey = "digest-test-1",
                CreatedAt = now.AddMinutes(-10),
            });
            await session.SaveChangesAsync();
        }
        f.SystemEmail.Reset();
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async ctx => await ctx.SendAsync(new SweepOfflineEmailDigests(now))));
        f.SystemEmail.Sent.ShouldContain(e => e.Message.ToEmail == "admin@example.test" && e.Message.Body.Contains("Unread update"));
    }

    [Fact]
    public void send_system_email_handler_configures_transient_retry_policy()
    {
        var graph = f.Host.GetRuntime().Handlers;
        var chain = graph.ChainFor<SendSystemEmail>();
        chain.ShouldNotBeNull();
        chain.Failures.ShouldNotBeNull();
    }

    [Fact]
    public async Task setup_invite_registration_and_oidc_provision_capture_optional_email()
    {
        // Setup with invalid email -> 400
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = "Johnsons", adminDisplayName = "Jeff", email = "not-an-email" })
                .ToUrl("/api/setup");
            s.StatusCodeShouldBe(400);
        });

        // Setup with valid email -> persisted on admin Person
        var setupRes = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = "Johnsons", adminDisplayName = "Jeff", email = "jeff@example.test" })
                .ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        var setup = (await setupRes.ReadAsJsonAsync<Meshstead.Web.Setup.SetupCompleted>())!;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var admin = (await q.LoadAsync<Person>(setup.PersonId)).ShouldNotBeNull();
            admin.Email.ShouldBe("jeff@example.test");
        }

        // Admin invite info reports HasEmail without exposing raw address
        var adminInviteRes = await f.Host.Scenario(s =>
        {
            s.Post.Json(new AskInvite(setup.InviteCode)).ToUrl("/api/auth/invite");
            s.StatusCodeShouldBe(200);
        });
        (await adminInviteRes.ReadAsJsonAsync<InviteInfo>())!.HasEmail.ShouldBeTrue();

        // New member without pre-set email -> HasEmail false, invalid/duplicate email refused without burning invite, valid email saved
        var alice = await f.AddPersonAsync(setup.PersonId, "Alice");
        var aliceInviteRes = await f.Host.Scenario(s =>
        {
            s.Post.Json(new AskInvite(alice.InviteCode)).ToUrl("/api/auth/invite");
            s.StatusCodeShouldBe(200);
        });
        (await aliceInviteRes.ReadAsJsonAsync<InviteInfo>())!.HasEmail.ShouldBeFalse();

        var ip = TestAddresses.Next();
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new CompletePasswordRegistration(alice.InviteCode, "alice", "correct horse battery", Email: "bad-email"))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new CompletePasswordRegistration(alice.InviteCode, "alice", "correct horse battery", Email: "JEFF@EXAMPLE.TEST"))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(409);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new CompletePasswordRegistration(alice.InviteCode, "alice", "correct horse battery", Email: "alice@example.test"))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var aliceDoc = (await q.LoadAsync<Person>(alice.PersonId)).ShouldNotBeNull();
            aliceDoc.Email.ShouldBe("alice@example.test");
        }

        // OIDC auto-provision populates verified unused email, and skips if already taken
        Guid orgId;
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
            orgId = (await q.LoadAsync<Person>(setup.PersonId)).ShouldNotBeNull().OrgId;

        await using var scope = f.Host.Services.CreateAsyncScope();
        var userMgr = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Meshstead.Identity.MeshsteadUser>>();
        await using var qSession = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();

        static Person ExtractPerson(IEnumerable<Wolverine.Marten.IMartenOp> ops) =>
            ops.Select(o => o.GetType().GetProperty("Document")?.GetValue(o) ?? o.GetType().GetProperty("Entity")?.GetValue(o))
                .OfType<Person>()
                .Single();

        var (_, ops1, _) = await OidcHelpers.PrepareProvisionUserAsync(
            qSession,
            userMgr,
            orgId,
            "https://idp.example.test",
            new Meshstead.Auth.OidcIdTokenClaims("sub-new", "https://idp.example.test", "bob@example.test", true, "Bob", null, null),
            f.Clock.GetUtcNow(),
            CancellationToken.None);
        ExtractPerson(ops1).Email.ShouldBe("bob@example.test");

        var (_, ops2, _) = await OidcHelpers.PrepareProvisionUserAsync(
            qSession,
            userMgr,
            orgId,
            "https://idp.example.test",
            new Meshstead.Auth.OidcIdTokenClaims("sub-dup", "https://idp.example.test", "JEFF@EXAMPLE.TEST", true, "Jeff2", null, null),
            f.Clock.GetUtcNow(),
            CancellationToken.None);
        ExtractPerson(ops2).Email.ShouldBeNull();
    }

    [Fact]
    public async Task email_verification_flow_prevents_squatting_enforces_cooldown_and_auto_verifies_emailed_invites()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new PutSystemEmail(true, "smtp.example.test", 587, false, true, null, null, "noreply@example.test", null))
                .ToUrl("/api/admin/system-email");
            s.StatusCodeShouldBe(200);
        });

        var clientIp = TestAddresses.Next();

        // Admin adds Alice with email while SMTP is on -> emailed invite auto-verifies on registration
        IScenarioResult aliceCreateRes = null!;
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                aliceCreateRes = await f.Host.Scenario(s =>
                {
                    s.AsPerson(setup.PersonId);
                    s.Post.Json(new { displayName = "Alice", role = "Member", email = "alice@example.test" }).ToUrl("/api/people");
                    s.StatusCodeShouldBe(201);
                });
            }));
        var alice = (await aliceCreateRes.ReadAsJsonAsync<Meshstead.Web.Admin.PersonCreated>())!;
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new CompletePasswordRegistration(alice.InviteCode, "alice", "correct horse battery"))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var aliceDoc = (await q.LoadAsync<Person>(alice.PersonId)).ShouldNotBeNull();
            aliceDoc.Email.ShouldBe("alice@example.test");
            aliceDoc.EmailVerifiedAt.ShouldNotBeNull();
        }

        // Bob registers with self-entered email while SMTP is on -> stored as PendingEmail + verification email sent
        var bob = await f.AddPersonAsync(setup.PersonId, "Bob");
        f.SystemEmail.Reset();
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
                s.Post.Json(new CompletePasswordRegistration(bob.InviteCode, "bob", "correct horse battery", Email: "bob@example.test"))
                    .ToUrl("/api/auth/password/register");
                s.StatusCodeShouldBe(204);
            })));
        var bobBody = f.SystemEmail.Sent.Single().Message.Body;
        var bobTokenStart = bobBody.IndexOf("/verify-email?token=", StringComparison.Ordinal) + "/verify-email?token=".Length;
        var bobTokenEnd = bobBody.IndexOfAny(['\r', '\n', ' '], bobTokenStart);
        var bobToken = Uri.UnescapeDataString(bobTokenEnd < 0 ? bobBody[bobTokenStart..] : bobBody[bobTokenStart..bobTokenEnd]);

        // Squatting check: Carol can still claim bob@example.test while Bob's PendingEmail is unverified,
        // and Bob's verification attempt is then refused with 409!
        var carol = await f.AddPersonAsync(setup.PersonId, "Carol");
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new CompletePasswordRegistration(carol.InviteCode, "carol", "correct horse battery"))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(carol.PersonId);
            s.Put.Json(new { email = "bob@example.test" }).ToUrl($"/api/admin/people/{carol.PersonId}/email");
            s.StatusCodeShouldBe(403); // non-admin check sanity
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { email = "bob@example.test" }).ToUrl($"/api/admin/people/{carol.PersonId}/email");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new VerifyEmailRequest(bobToken)).ToUrl("/api/auth/email/verify");
            s.StatusCodeShouldBe(409);
        });

        // Bob cancels pending email -> deletes token, clears PendingEmail
        var cancelRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(bob.PersonId);
            s.Delete.Url("/api/me/email/pending");
            s.StatusCodeShouldBe(200);
        });
        (await cancelRes.ReadAsJsonAsync<MyEmailView>())!.PendingEmail.ShouldBeNull();

        // Bob sets a fresh email -> resend within 5 min returns 429 -> verify succeeds and blocks replay
        var recentAt = f.Clock.GetUtcNow().ToString("O");
        f.SystemEmail.Reset();
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<SendSystemEmail>(f.Host)
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => f.Host.Scenario(s =>
            {
                s.AsPerson(bob.PersonId);
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, recentAt);
                s.Put.Json(new UpdateMyEmail("bob-real@example.test")).ToUrl("/api/me/email");
                s.StatusCodeShouldBe(200);
            })));
        var bobRealBody = f.SystemEmail.Sent.Single().Message.Body;
        var tStart = bobRealBody.IndexOf("/verify-email?token=", StringComparison.Ordinal) + "/verify-email?token=".Length;
        var tEnd = bobRealBody.IndexOfAny(['\r', '\n', ' '], tStart);
        var bobRealToken = Uri.UnescapeDataString(tEnd < 0 ? bobRealBody[tStart..] : bobRealBody[tStart..tEnd]);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(bob.PersonId);
            s.Post.Url("/api/me/email/resend-verification");
            s.StatusCodeShouldBe(429);
        });

        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new VerifyEmailRequest(bobRealToken)).ToUrl("/api/auth/email/verify");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = clientIp);
            s.Post.Json(new VerifyEmailRequest(bobRealToken)).ToUrl("/api/auth/email/verify");
            s.StatusCodeShouldBe(400); // single-use token replay refused
        });
    }
}
