using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class RecoveryInviteCommandTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IDocumentStore Store => f.Host.Services.GetRequiredService<IDocumentStore>();

    private async Task<(bool Ok, string Output)> RunCommandAsync(string target)
    {
        var writer = new StringWriter();
        var cmd = new RecoveryInviteCommand
        {
            Services = f.Host.Services,
            Configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Meshstead:PublicUrl"] = "https://meshstead.example.test",
                })
                .Build(),
            Output = writer,
        };
        var ok = await cmd.Execute(new RecoveryInviteInput { Target = target });
        return (ok, writer.ToString());
    }

    private static string ExtractCode(string output)
    {
        var firstLine = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
        var marker = "/register?code=";
        var idx = firstLine.IndexOf(marker, StringComparison.Ordinal);
        idx.ShouldBeGreaterThan(-1);
        return Uri.UnescapeDataString(firstLine[(idx + marker.Length)..]);
    }

    [Fact]
    public async Task issues_recovery_invite_by_guid_username_or_display_name_with_1h_ttl_and_audit()
    {
        var jeff = await f.SetupOrgAsync();
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", "correct horse battery");

        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(jeff.PersonId))!.OrgId;

        // By GUID
        var (ok1, out1) = await RunCommandAsync(jeff.PersonId.ToString());
        ok1.ShouldBeTrue(out1);
        out1.ShouldContain("https://meshstead.example.test/register?code=");
        out1.ShouldContain("Note: under SSO-only this is a single local sign-in; disable SSO-only or link SSO before signing out.");
        var code1 = ExtractCode(out1);

        await using (var q = Store.QuerySession())
        {
            (await q.LoadAsync<Invite>(code1)).ShouldBeNull();
            var inv = (await q.LoadAsync<Invite>(Invite.HashCode(code1))).ShouldNotBeNull();
            inv.IsRecovery.ShouldBeTrue();
            inv.PersonId.ShouldBe(jeff.PersonId);
            (inv.ExpiresAt - f.Clock.GetUtcNow()).ShouldBeLessThanOrEqualTo(Invite.RecoveryLifetime + TimeSpan.FromSeconds(5));
            (inv.ExpiresAt - f.Clock.GetUtcNow()).ShouldBeGreaterThan(TimeSpan.FromMinutes(59));

            var audits = await q.Query<OrgAudit>()
                .Where(a => a.OrgId == orgId && a.Kind == OrgAuditKind.RecoveryInviteIssued)
                .ToListAsync();
            audits.Count.ShouldBe(1);
            audits[0].Actor.ShouldBe(Guid.Empty);
            audits[0].Subject.ShouldBe(jeff.PersonId);
        }

        // By username (deletes previous unused invite)
        var (ok2, out2) = await RunCommandAsync("JEFF.J");
        ok2.ShouldBeTrue(out2);
        var code2 = ExtractCode(out2);
        code2.ShouldNotBe(code1);
        await using (var q = Store.QuerySession())
        {
            (await q.LoadAsync<Invite>(Invite.HashCode(code1))).ShouldBeNull();
            (await q.LoadAsync<Invite>(Invite.HashCode(code2))).ShouldNotBeNull();
        }

        // By exact case-insensitive display name
        var (ok3, out3) = await RunCommandAsync("jeff");
        ok3.ShouldBeTrue(out3);
        ExtractCode(out3).ShouldNotBe(code2);
    }

    [Fact]
    public async Task rejects_missing_ambiguous_and_deactivated_people()
    {
        var jeff = await f.SetupOrgAsync();
        await f.AddPersonAsync(jeff.PersonId, "Alex");
        await f.AddPersonAsync(jeff.PersonId, "Alex");
        var disabled = await f.AddPersonAsync(jeff.PersonId, "Disabled Person");

        await using (var w = Store.LightweightSession())
        {
            var p = (await w.LoadAsync<Person>(disabled.PersonId))!;
            p.DisabledAt = f.Clock.GetUtcNow();
            w.Store(p);
            await w.SaveChangesAsync();
        }

        var (okMissing, outMissing) = await RunCommandAsync("nobody-here");
        okMissing.ShouldBeFalse();
        outMissing.ShouldContain("No person found");

        var (okAmbiguous, outAmbiguous) = await RunCommandAsync("alex");
        okAmbiguous.ShouldBeFalse();
        outAmbiguous.ShouldContain("Multiple people match");

        var (okDeactivated, outDeactivated) = await RunCommandAsync(disabled.PersonId.ToString());
        okDeactivated.ShouldBeFalse();
        outDeactivated.ShouldBe("This account is deactivated; reactivate it in Admin first." + Environment.NewLine);
    }

    [Fact]
    public async Task recovery_invite_bypasses_sso_only_and_revokes_existing_user_sessions()
    {
        var jeff = await f.SetupOrgAsync();
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", "correct horse battery");

        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(jeff.PersonId))!.OrgId;

        // Sign in to create an existing UserSession
        string oldCookie;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var users = sp.GetRequiredService<UserManager<MeshsteadUser>>();
            var signIn = sp.GetRequiredService<SignInManager<MeshsteadUser>>();
            var accessor = sp.GetRequiredService<IHttpContextAccessor>();
            var login = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            var httpContext = new DefaultHttpContext { RequestServices = sp };
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString("localhost");
            accessor.HttpContext = httpContext;
            try
            {
                await SignIns.SignInNewSessionAsync(httpContext, Store, signIn, login, orgId, "pwd", f.Clock, persistent: true);
                oldCookie = httpContext.Response.Headers.SetCookie
                    .First(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal) && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))!
                    .Split(';')[0];
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        // Enable SSO-only on the org
        await using (var w = Store.LightweightSession())
        {
            w.Store(new OidcProviderConfig
            {
                OrgId = orgId,
                Enabled = true,
                SsoOnly = true,
                IssuerUrl = "https://idp.example.test",
                ClientId = "meshstead",
            });
            await w.SaveChangesAsync();
        }

        var (ok, output) = await RunCommandAsync("jeff.j");
        ok.ShouldBeTrue(output);
        var code = ExtractCode(output);

        // Register new password using recovery invite despite SSO-only
        var reg = await f.Host.Scenario(s =>
        {
            var from = TestAddresses.Next();
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.Post.Json(new { inviteCode = code, password = "brand new recovery passphrase" })
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });
        var newCookie = reg.Context.Response.Headers.SetCookie
            .First(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal) && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))!
            .Split(';')[0];

        // Old session cookie is revoked (401); new session cookie works (200)
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", oldCookie);
            s.Get.Url("/api/me/sessions");
            s.StatusCodeShouldBe(401);
        });
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", newCookie);
            s.Get.Url("/api/me/sessions");
            s.StatusCodeShouldBe(200);
        });
    }
}
