using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Meshstead.Web.Tests.Api;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Auth;

[Collection("meshstead")]
public class TotpAuthTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Password = "correct horse battery";
    private const string NewPassword = "another long passphrase";

    private IDocumentStore Store => f.Host.Services.GetRequiredService<IDocumentStore>();

    private static string? FindSetCookie(HttpResponse response, string name) =>
        response.Headers.SetCookie.FirstOrDefault(c =>
            c is not null && c.StartsWith($"{name}=", StringComparison.Ordinal)
            && !c.StartsWith($"{name}=;", StringComparison.Ordinal));

    private static string? FindDeleteCookie(HttpResponse response, string name) =>
        response.Headers.SetCookie.FirstOrDefault(c =>
            c is not null && c.StartsWith($"{name}=;", StringComparison.Ordinal));

    private static string CookiePair(string setCookie) => setCookie.Split(';')[0];

    private AuthenticationTicket UnprotectAuthCookie(string cookiePair)
    {
        var value = cookiePair["meshstead.auth=".Length..];
        var options = f.Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme);
        return options.TicketDataFormat.Unprotect(value).ShouldNotBeNull("valid auth ticket");
    }

    private async Task<string> SignInForCookieAsync(Guid personId, string amr = "pwd", bool persistent = true)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var users = sp.GetRequiredService<UserManager<MeshsteadUser>>();
        var signIn = sp.GetRequiredService<SignInManager<MeshsteadUser>>();
        var accessor = sp.GetRequiredService<IHttpContextAccessor>();

        var login = (await users.FindByIdAsync(personId.ToString()))!;
        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(personId))!.OrgId;

        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("localhost");
        httpContext.Request.Headers.UserAgent = "Mozilla/5.0 (X11; Linux x86_64) Firefox/122.0";
        accessor.HttpContext = httpContext;
        try
        {
            await SignIns.SignInNewSessionAsync(httpContext, Store, signIn, login, orgId, amr, f.Clock, persistent);
            return CookiePair(FindSetCookie(httpContext.Response, "meshstead.auth").ShouldNotBeNull());
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private async Task<(byte[] SecretBytes, string Base32, List<string> RecoveryCodes, string AuthCookie)> EnrollWithCookieAsync(Guid personId)
    {
        var authCookie = await SignInForCookieAsync(personId, "pwd");
        var start = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Url("/api/me/totp/setup");
            s.StatusCodeShouldBe(200);
        });
        start.Context.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        start.Context.Response.Headers.Pragma.ToString().ShouldBe("no-cache");

        var started = (await start.ReadAsJsonAsync<TotpSetupStarted>()).ShouldNotBeNull();
        TotpAuthenticator.TryDecodeBase32(started.Secret, out var secretBytes).ShouldBeTrue();
        secretBytes.Length.ShouldBe(TotpAuthenticator.SecretByteLength);

        var code = TotpAuthenticator.ComputeCode(secretBytes, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        var confirm = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { code }).ToUrl("/api/me/totp/confirm");
            s.StatusCodeShouldBe(200);
        });
        confirm.Context.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        confirm.Context.Response.Headers.Pragma.ToString().ShouldBe("no-cache");

        var confirmed = (await confirm.ReadAsJsonAsync<TotpSetupConfirmed>()).ShouldNotBeNull();
        confirmed.RecoveryCodes.Count.ShouldBe(TotpRecoveryCodes.CodeCount);
        var refreshedCookie = CookiePair(FindSetCookie(confirm.Context.Response, "meshstead.auth").ShouldNotBeNull());
        return (secretBytes, started.Secret, [.. confirmed.RecoveryCodes], refreshedCookie);
    }

    private Task<IScenarioResult> PasswordSignInAsync(string name, string password) =>
        f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new { name, password }).ToUrl("/api/auth/password/signin");
            s.IgnoreStatusCode();
        });

    private Task<IScenarioResult> VerifyTotpAsync(string? code, string? challengeCookiePair) =>
        f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            if (challengeCookiePair is not null)
                s.WithRequestHeader("Cookie", challengeCookiePair);
            s.Post.Json(new { code }).ToUrl("/api/auth/totp/verify");
            s.IgnoreStatusCode();
        });

    private async Task<IReadOnlyList<UserSession>> LoadSessionsAsync(Guid personId)
    {
        await using var q = Store.QuerySession();
        return await q.Query<UserSession>().Where(s => s.PersonId == personId).ToListAsync();
    }

    private async Task<UserTotp?> LoadTotpAsync(Guid personId)
    {
        await using var q = Store.QuerySession();
        return await q.LoadAsync<UserTotp>(personId);
    }

    private async Task<string> CreateInviteAsync(Guid personId, bool isRecovery = false)
    {
        var (invite, code) = Invite.Issue(personId, f.Clock.GetUtcNow(), isRecovery: isRecovery);
        await using var s = Store.LightweightSession();
        s.Store(invite);
        await s.SaveChangesAsync();
        return code;
    }

    private async Task EnableSsoOnlyAsync(Guid orgId)
    {
        await using var s = Store.LightweightSession();
        s.Store(new OidcProviderConfig
        {
            OrgId = orgId,
            Enabled = true,
            SsoOnly = true,
            IssuerUrl = "https://idp.example.test",
            ClientId = "meshstead-test",
        });
        await s.SaveChangesAsync();
    }

    [Fact]
    public async Task enroll_confirm_restart_pending_and_expired_cleanup_work()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var cookie = await SignInForCookieAsync(jeff.PersonId);

        // Start setup twice: second call restarts pending state without 409 concurrency error.
        var start1 = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", cookie);
            s.Post.Url("/api/me/totp/setup");
            s.StatusCodeShouldBe(200);
        });
        var s1 = (await start1.ReadAsJsonAsync<TotpSetupStarted>()).ShouldNotBeNull();
        s1.OtpAuthUri.ShouldStartWith("otpauth://totp/");
        start1.Context.Response.Headers.CacheControl.ToString().ShouldBe("no-store");

        var start2 = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", cookie);
            s.Post.Url("/api/me/totp/setup");
            s.StatusCodeShouldBe(200);
        });
        var s2 = (await start2.ReadAsJsonAsync<TotpSetupStarted>()).ShouldNotBeNull();
        s2.Secret.ShouldNotBe(s1.Secret);

        // Expire pending setup -> confirm returns 400 and cleans up UserTotp document.
        f.Clock.Advance(TimeSpan.FromMinutes(16));
        cookie = await SignInForCookieAsync(jeff.PersonId);
        TotpAuthenticator.TryDecodeBase32(s2.Secret, out var expiredSecret).ShouldBeTrue();
        expiredSecret.Length.ShouldBe(TotpAuthenticator.SecretByteLength);
        var expiredCode = TotpAuthenticator.ComputeCode(expiredSecret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        var confirmExpired = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", cookie);
            s.Post.Json(new { code = expiredCode }).ToUrl("/api/me/totp/confirm");
            s.StatusCodeShouldBe(400);
        });
        using (var doc = JsonDocument.Parse(await confirmExpired.ReadAsTextAsync()))
            doc.RootElement.GetProperty("title").GetString().ShouldBe(SignInRules.TotpSetupExpiredTitle);
        (await LoadTotpAsync(jeff.PersonId)).ShouldBeNull();

        // Full enrollment upgrades amr from "pwd" -> "pwd+totp" and patches UserSession.SignInMethod.
        var (_, _, _, refreshedCookie) = await EnrollWithCookieAsync(jeff.PersonId);
        var ticket = UnprotectAuthCookie(refreshedCookie);
        ticket.Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);
        var sessions = await LoadSessionsAsync(jeff.PersonId);
        sessions.Any(x => x.SignInMethod == SignIns.PasswordTotpAmr).ShouldBeTrue();

        // GET /api/me/sign-in reports TotpEnabled = true and 10 remaining codes.
        var infoRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", refreshedCookie);
            s.Get.Url("/api/me/sign-in");
            s.StatusCodeShouldBe(200);
        });
        var info = (await infoRes.ReadAsJsonAsync<MySignInInfo>()).ShouldNotBeNull();
        info.TotpEnabled.ShouldBeTrue();
        info.TotpRecoveryCodesRemaining.ShouldBe(10);
        info.TotpEnabledAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task password_signin_issues_challenge_cookie_and_same_tick_verify_is_single_use()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (secret, _, _, _) = await EnrollWithCookieAsync(jeff.PersonId);
        var sessionsBefore = (await LoadSessionsAsync(jeff.PersonId)).Count;

        // Password sign-in returns 200 { twoFactorRequired: true } with no meshstead.auth and path-scoped meshstead.2fa.
        var signInRes = await PasswordSignInAsync("jeff.j", Password);
        signInRes.Context.Response.StatusCode.ShouldBe(200);
        var body = (await signInRes.ReadAsJsonAsync<PasswordSignInChallengeResponse>()).ShouldNotBeNull();
        body.TwoFactorRequired.ShouldBeTrue();
        FindSetCookie(signInRes.Context.Response, "meshstead.auth").ShouldBeNull();
        (await LoadSessionsAsync(jeff.PersonId)).Count.ShouldBe(sessionsBefore);

        var challengeSetCookie = FindSetCookie(signInRes.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull();
        challengeSetCookie.ShouldContain("httponly", Case.Insensitive);
        challengeSetCookie.ShouldContain("secure", Case.Insensitive);
        challengeSetCookie.ShouldContain("samesite=lax", Case.Insensitive);
        challengeSetCookie.ShouldContain($"path={TwoFactorChallengeCookie.CookiePath}", Case.Insensitive);
        var challengePair = CookiePair(challengeSetCookie);

        // Replaying the enrollment code (same step as LastUsedTimeStep) fails with 401.
        var replayEnrollmentCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        (await VerifyTotpAsync(replayEnrollmentCode, challengePair)).Context.Response.StatusCode.ShouldBe(401);

        // Advance clock by 30s to a new step; do NOT advance between password signin and verify (frozen same-tick test).
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var signInSameTick = await PasswordSignInAsync("jeff.j", Password);
        signInSameTick.Context.Response.StatusCode.ShouldBe(200);
        var sameTickChallenge = CookiePair(FindSetCookie(signInSameTick.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());

        var nextCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        var verified = await VerifyTotpAsync(nextCode, sameTickChallenge);
        verified.Context.Response.StatusCode.ShouldBe(200);
        var verifiedDto = (await verified.ReadAsJsonAsync<TotpSignInVerified>()).ShouldNotBeNull();
        verifiedDto.UsedRecoveryCode.ShouldBeFalse();
        verifiedDto.RemainingRecoveryCodes.ShouldBeNull();

        var deleteChallenge = FindDeleteCookie(verified.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull();
        deleteChallenge.ShouldContain($"path={TwoFactorChallengeCookie.CookiePath}", Case.Insensitive);

        var authCookie = CookiePair(FindSetCookie(verified.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(authCookie).Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);

        // Replaying the consumed challenge nonce (even with a brand-new +1 step code) fails with 401.
        var plusOneCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()) + 1);
        (await VerifyTotpAsync(plusOneCode, sameTickChallenge)).Context.Response.StatusCode.ShouldBe(401);

        // Sign-out clears meshstead.2fa with matching Path.
        var signOutRes = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Url("/api/auth/signout");
            s.StatusCodeShouldBe(204);
        });
        var cleared = FindDeleteCookie(signOutRes.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull();
        cleared.ShouldContain($"path={TwoFactorChallengeCookie.CookiePath}", Case.Insensitive);
    }

    [Fact]
    public async Task concurrent_totp_replay_allows_only_one_and_does_not_lock_out_loser()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (secret, _, _, _) = await EnrollWithCookieAsync(jeff.PersonId);

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var c1 = CookiePair(FindSetCookie((await PasswordSignInAsync("jeff.j", Password)).Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        var c2 = CookiePair(FindSetCookie((await PasswordSignInAsync("jeff.j", Password)).Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        var code = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));

        var results = await Task.WhenAll(VerifyTotpAsync(code, c1), VerifyTotpAsync(code, c2));
        results.Count(r => r.Context.Response.StatusCode == 200).ShouldBe(1);
        results.Count(r => r.Context.Response.StatusCode == 401).ShouldBe(1);

        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var user = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
        // 0 when the loser hits Marten ConcurrencyException; 1 if thread scheduling ran its LoadAsync strictly after commit (replayed step).
        user.AccessFailedCount.ShouldBeLessThanOrEqualTo(1);
        (await users.IsLockedOutAsync(user)).ShouldBeFalse();
    }

    [Fact]
    public async Task recovery_code_signin_and_disable_work_when_secret_is_missing_or_corrupt()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (_, _, recoveryCodes, authCookie) = await EnrollWithCookieAsync(jeff.PersonId);

        // Corrupt ProtectedSecret and inject a malformed recovery-code hash row.
        await using (var s = Store.LightweightSession())
        {
            var doc = (await s.LoadAsync<UserTotp>(jeff.PersonId))!;
            doc.ProtectedSecret = null;
            doc.RecoveryCodes.Insert(0, new TotpRecoveryCodeHash { SaltBase64 = "!!!not-base64!!!", HashBase64 = "bad" });
            s.Update(doc);
            await s.SaveChangesAsync();
        }

        // Recovery-code sign-in succeeds without needing ProtectedSecret.
        var c = CookiePair(FindSetCookie((await PasswordSignInAsync("jeff.j", Password)).Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        var res = await VerifyTotpAsync(recoveryCodes[0].ToLowerInvariant().Replace("-", " "), c);
        res.Context.Response.StatusCode.ShouldBe(200);
        var verified = (await res.ReadAsJsonAsync<TotpSignInVerified>()).ShouldNotBeNull();
        verified.UsedRecoveryCode.ShouldBeTrue();
        verified.RemainingRecoveryCodes.ShouldBe(10); // 9 real + 1 malformed dummy row

        // Reusing the same recovery code fails.
        var c2 = CookiePair(FindSetCookie((await PasswordSignInAsync("jeff.j", Password)).Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        (await VerifyTotpAsync(recoveryCodes[0], c2)).Context.Response.StatusCode.ShouldBe(401);

        // Disable via recovery code also succeeds without ProtectedSecret and downgrades amr.
        var disableRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(ctx => ctx.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { code = recoveryCodes[1] }).ToUrl("/api/me/totp/disable");
            s.StatusCodeShouldBe(204);
        });
        var downgraded = CookiePair(FindSetCookie(disableRes.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(downgraded).Principal.FindFirstValue("amr").ShouldBe("pwd");
        (await LoadTotpAsync(jeff.PersonId)).ShouldBeNull();
    }

    [Fact]
    public async Task lockout_and_post_lockout_recovery_reset_failures_cleanly()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (secret, _, _, _) = await EnrollWithCookieAsync(jeff.PersonId);

        var c = CookiePair(FindSetCookie((await PasswordSignInAsync("jeff.j", Password)).Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        for (int i = 0; i < 4; i++)
        {
            var r = await VerifyTotpAsync("000000", c);
            r.Context.Response.StatusCode.ShouldBe(401);
            FindDeleteCookie(r.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldBeNull();
        }

        // 5th bad attempt triggers lockout and clears meshstead.2fa.
        var lockedRes = await VerifyTotpAsync("000000", c);
        lockedRes.Context.Response.StatusCode.ShouldBe(401);
        FindDeleteCookie(lockedRes.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull();

        // Password sign-in while locked out returns uniform 401.
        (await PasswordSignInAsync("jeff.j", Password)).Context.Response.StatusCode.ShouldBe(401);

        // Move lockout end into the past via Identity (system clock comparison).
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var user = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            (await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddSeconds(-1))).Succeeded.ShouldBeTrue();
        }

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var cAfter = CookiePair(FindSetCookie((await PasswordSignInAsync("jeff.j", Password)).Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        var okCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        (await VerifyTotpAsync(okCode, cAfter)).Context.Response.StatusCode.ShouldBe(200);
    }

    [Fact]
    public async Task sso_only_recovery_invite_blocks_passkey_and_completes_totp_challenge()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (secret, _, _, _) = await EnrollWithCookieAsync(jeff.PersonId);

        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(setup.PersonId))!.OrgId;
        await EnableSsoOnlyAsync(orgId);

        // Non-recovery challenge issued before SsoOnly should be rejected with 403.
        var dataProtection = f.Host.Services.GetRequiredService<IDataProtectionProvider>();
        string currentStamp;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            currentStamp = (await users.FindByIdAsync(jeff.PersonId.ToString()))!.SecurityStamp!;
        }
        var nonRecoveryHttp = new DefaultHttpContext();
        TwoFactorChallengeCookie.Issue(nonRecoveryHttp, dataProtection, jeff.PersonId, currentStamp, f.Clock.GetUtcNow(), isRecoveryReset: false);
        var nonRecoveryPair = CookiePair(FindSetCookie(nonRecoveryHttp.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        (await VerifyTotpAsync("123456", nonRecoveryPair)).Context.Response.StatusCode.ShouldBe(403);

        // Recovery invite reports TotpEnabled = true and refuses passkey registration options/register.
        var recoveryCode = await CreateInviteAsync(jeff.PersonId, isRecovery: true);
        var inviteInfoRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.Post.Json(new { inviteCode = recoveryCode }).ToUrl("/api/auth/invite");
            s.StatusCodeShouldBe(200);
        });
        var inviteInfo = (await inviteInfoRes.ReadAsJsonAsync<InviteInfo>()).ShouldNotBeNull();
        inviteInfo.TotpEnabled.ShouldBeTrue();

        var pkOpt = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { inviteCode = recoveryCode }).ToUrl("/api/auth/passkey/register/options");
            s.StatusCodeShouldBe(403);
        });
        using (var doc = JsonDocument.Parse(await pkOpt.ReadAsTextAsync()))
            doc.RootElement.GetProperty("title").GetString().ShouldBe(SignInRules.InviteRequiresTotpPasswordResetTitle);

        var pkReg = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { inviteCode = recoveryCode, credential = JsonDocument.Parse("{}").RootElement }).ToUrl("/api/auth/passkey/register");
            s.StatusCodeShouldBe(403);
        });
        using (var doc = JsonDocument.Parse(await pkReg.ReadAsTextAsync()))
            doc.RootElement.GetProperty("title").GetString().ShouldBe(SignInRules.InviteRequiresTotpPasswordResetTitle);

        // Password recovery resets password, keeps TOTP enabled, emits RecoveryCompleted, and returns IsRecoveryReset challenge.
        ITrackedSession? tracked = null;
        IScenarioResult? regRes = null;
        tracked = await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<NotifySecurityEvent>(f.Host).ExecuteAndWaitAsync(async Task (_) =>
        {
            regRes = await f.Host.Scenario(s =>
            {
                s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
                s.Post.Json(new { inviteCode = recoveryCode, name = "jeff.j", password = NewPassword }).ToUrl("/api/auth/password/register");
                s.StatusCodeShouldBe(200);
            });
        });
        tracked.Sent.MessagesOf<NotifySecurityEvent>()
            .Any(m => m.PersonId == jeff.PersonId && m.Kind == SecurityAlertKind.RecoveryCompleted)
            .ShouldBeTrue();

        var recoveryChallenge = CookiePair(FindSetCookie(regRes!.Context.Response, TwoFactorChallengeCookie.CookieName).ShouldNotBeNull());
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var totpCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        var verified = await VerifyTotpAsync(totpCode, recoveryChallenge);
        verified.Context.Response.StatusCode.ShouldBe(200, await verified.ReadAsTextAsync());
        var authCookie = CookiePair(FindSetCookie(verified.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(authCookie).Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);
    }

    [Fact]
    public async Task reverify_change_password_rename_and_remove_password_sync_amr_and_sessions()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        // Add a passkey so RemovePassword is permitted.
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var login = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            (await users.AddOrUpdatePasskeyAsync(login, AuthCallerTests.FakePasskey())).Succeeded.ShouldBeTrue();
        }

        var (secret, _, _, authCookie) = await EnrollWithCookieAsync(jeff.PersonId);

        // Password reverify without code fails; replayed code fails with 400 TotpCodeJustUsedTitle (no lockout increment).
        var noCode = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { password = Password }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(400);
        });
        using (var doc = JsonDocument.Parse(await noCode.ReadAsTextAsync()))
            doc.RootElement.GetProperty("title").GetString().ShouldBe(SignInRules.InvalidTotpOrRecoveryCodeTitle);

        var replayCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        var replayed = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { password = Password, code = replayCode }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(400);
        });
        using (var doc = JsonDocument.Parse(await replayed.ReadAsTextAsync()))
            doc.RootElement.GetProperty("title").GetString().ShouldBe(SignInRules.TotpCodeJustUsedTitle);

        // Advance clock and reverify with fresh TOTP code.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var freshCode = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        var reverifyOk = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { password = Password, code = freshCode }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(204);
        });
        authCookie = CookiePair(FindSetCookie(reverifyOk.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(authCookie).Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);

        // ChangePassword preserves "pwd+totp".
        var changePw = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { currentPassword = Password, newPassword = NewPassword }).ToUrl("/api/me/password");
            s.StatusCodeShouldBe(204);
        });
        authCookie = CookiePair(FindSetCookie(changePw.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(authCookie).Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);

        // RenameSignIn preserves "pwd+totp".
        var rename = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { name = "jeff.renamed", password = NewPassword }).ToUrl("/api/me/sign-in-name");
            s.StatusCodeShouldBe(204);
        });
        authCookie = CookiePair(FindSetCookie(rename.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(authCookie).Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);

        // RemovePassword deletes UserTotp, downgrades "pwd+totp" -> "pwd", and patches UserSession.SignInMethod.
        var removed = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Delete.Url("/api/me/password");
            s.StatusCodeShouldBe(204);
        });
        authCookie = CookiePair(FindSetCookie(removed.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(authCookie).Principal.FindFirstValue("amr").ShouldBe("pwd");
        (await LoadTotpAsync(jeff.PersonId)).ShouldBeNull();
        (await LoadSessionsAsync(jeff.PersonId)).ShouldAllBe(x => x.SignInMethod == "pwd");
    }

    [Fact]
    public async Task admin_visibility_and_break_glass_reset_cover_active_disabled_and_refusals()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var member = await f.AddPersonAsync(setup.PersonId, "Member");
        var disabledMember = await f.AddPersonAsync(setup.PersonId, "Disabled");
        await PasswordLogins.CreateAsync(f, setup.PersonId, "admin.a", Password);
        await PasswordLogins.CreateAsync(f, member.PersonId, "member.m", Password);
        await PasswordLogins.CreateAsync(f, disabledMember.PersonId, "disabled.d", Password);
        await EnrollWithCookieAsync(setup.PersonId);
        await EnrollWithCookieAsync(member.PersonId);
        await EnrollWithCookieAsync(disabledMember.PersonId);

        // Deactivate disabledMember -> confirmed TOTP must remain enabled.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{disabledMember.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        (await LoadTotpAsync(disabledMember.PersonId)).ShouldNotBeNull().Enabled.ShouldBeTrue();

        // Admin sign-in listing reports Totp accurately.
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Get.Url("/api/admin/people/sign-in");
            s.StatusCodeShouldBe(200);
        });
        var rows = (await listRes.ReadAsJsonAsync<List<PersonSignIn>>()).ShouldNotBeNull();
        rows.Single(r => r.PersonId == member.PersonId).Totp.ShouldBeTrue();
        rows.Single(r => r.PersonId == disabledMember.PersonId).Totp.ShouldBeTrue();

        // Self-reset refused with 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{setup.PersonId}/reset-totp");
            s.StatusCodeShouldBe(409);
        });

        // Reset active member -> deletes UserTotp + sessions, rotates stamp, writes audit, sends alert.
        string oldStamp;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            oldStamp = (await users.FindByIdAsync(member.PersonId.ToString()))!.SecurityStamp!;
        }

        var tracked = await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<NotifySecurityEvent>(f.Host).ExecuteAndWaitAsync(async Task (_) =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Url($"/api/admin/people/{member.PersonId}/reset-totp");
                s.StatusCodeShouldBe(204);
            });
        });
        tracked.Sent.MessagesOf<NotifySecurityEvent>()
            .Any(m => m.PersonId == member.PersonId && m.Kind == SecurityAlertKind.TotpResetByAdmin)
            .ShouldBeTrue();

        (await LoadTotpAsync(member.PersonId)).ShouldBeNull();
        (await LoadSessionsAsync(member.PersonId)).ShouldBeEmpty();
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            (await users.FindByIdAsync(member.PersonId.ToString()))!.SecurityStamp.ShouldNotBe(oldStamp);
        }

        await using (var q = Store.QuerySession())
        {
            var audits = await q.Query<OrgAudit>().Where(a => a.Kind == OrgAuditKind.PersonTotpReset && a.Subject == member.PersonId).ToListAsync();
            audits.Count.ShouldBe(1);
        }

        // Second reset when not enabled -> 409.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{member.PersonId}/reset-totp");
            s.StatusCodeShouldBe(409);
        });

        // Reset disabled (non-erased) member -> allowed (204).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{disabledMember.PersonId}/reset-totp");
            s.StatusCodeShouldBe(204);
        });
        (await LoadTotpAsync(disabledMember.PersonId)).ShouldBeNull();
    }

    [Fact]
    public async Task deactivate_clears_pending_sweep_erases_expired_and_export_excludes_totp_secrets()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var pending = await f.AddPersonAsync(setup.PersonId, "Pending");
        var confirmed = await f.AddPersonAsync(setup.PersonId, "Confirmed");
        await PasswordLogins.CreateAsync(f, pending.PersonId, "pending.p", Password);
        await PasswordLogins.CreateAsync(f, confirmed.PersonId, "confirmed.c", Password);

        // Start pending setup for pending user.
        var pendingCookie = await SignInForCookieAsync(pending.PersonId);
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", pendingCookie);
            s.Post.Url("/api/me/totp/setup");
            s.StatusCodeShouldBe(200);
        });
        (await LoadTotpAsync(pending.PersonId)).ShouldNotBeNull().Enabled.ShouldBeFalse();

        // Deactivation removes unconfirmed pending setup.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{pending.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        (await LoadTotpAsync(pending.PersonId)).ShouldBeNull();

        // Enroll confirmed user and verify data export zip contains zero secret or recovery codes.
        var (_, base32, recoveryCodes, _) = await EnrollWithCookieAsync(confirmed.PersonId);
        var exportRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(confirmed.PersonId);
            s.Get.Url("/api/me/data-export");
            s.StatusCodeShouldBe(200);
        });
        var exportBody = exportRes.Context.Response.Body;
        if (exportBody.CanSeek)
            exportBody.Position = 0;
        using (var archive = new ZipArchive(exportBody, ZipArchiveMode.Read, leaveOpen: true))
        {
            var manifestEntry = archive.GetEntry("manifest.json").ShouldNotBeNull();
            using (var sr = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
                (await sr.ReadToEndAsync()).ShouldContain("two-factor authentication secrets and recovery codes");

            foreach (var entry in archive.Entries)
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                var text = await sr.ReadToEndAsync();
                text.ShouldNotContain(base32);
                foreach (var rc in recoveryCodes)
                    text.ShouldNotContain(rc);
            }
        }

        // Sweep deletes expired unconfirmed pending row while preserving enabled UserTotp.
        var staleId = Guid.NewGuid();
        await using (var s = Store.LightweightSession())
        {
            s.Store(new UserTotp
            {
                Id = staleId,
                PersonId = staleId,
                OrgId = Guid.NewGuid(),
                Enabled = false,
                PendingProtectedSecret = "stale",
                PendingExpiresAt = f.Clock.GetUtcNow().AddMinutes(-1),
            });
            await s.SaveChangesAsync();
        }
        var ops = SweepExpiredUserSessionsHandler.Handle(new SweepExpiredUserSessions(f.Clock.GetUtcNow()));
        await using (var s = Store.LightweightSession())
        {
            foreach (var op in ops)
                op.Execute(s);
            await s.SaveChangesAsync();
        }
        (await LoadTotpAsync(staleId)).ShouldBeNull();
        (await LoadTotpAsync(confirmed.PersonId)).ShouldNotBeNull().Enabled.ShouldBeTrue();

        // ErasePerson deletes UserTotp completely.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Url($"/api/admin/people/{confirmed.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<ErasePerson>(f.Host).ExecuteAndWaitAsync(async Task (_) =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Json(new { confirm = true }).ToUrl($"/api/admin/people/{confirmed.PersonId}/erase");
                s.StatusCodeShouldBe(202);
            });
        });
        (await LoadTotpAsync(confirmed.PersonId)).ShouldBeNull();
    }

    [Fact]
    public async Task regenerate_and_disable_handle_version_checked_concurrency_cleanly()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (secret, _, recoveryCodes, authCookie) = await EnrollWithCookieAsync(jeff.PersonId);

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var code = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));

        // Fire regenerate + disable concurrently against the same live code/recovery code;
        // version-checked delete prevents silent last-write-wins.
        var regenTask = f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { code }).ToUrl("/api/me/totp/recovery-codes/regenerate");
            s.IgnoreStatusCode();
        });
        var disableTask = f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { code = recoveryCodes[0] }).ToUrl("/api/me/totp/disable");
            s.IgnoreStatusCode();
        });

        var results = await Task.WhenAll(regenTask, disableTask);
        var statuses = results.Select(r => r.Context.Response.StatusCode).ToArray();
        statuses.All(s => s is 200 or 204 or 400 or 409).ShouldBeTrue($"unexpected statuses: {string.Join(", ", statuses)}");
        statuses.ShouldNotBe([200, 204]); // Never allow both to silently succeed!
    }

    [Fact]
    public async Task peer_admin_can_reset_another_admins_totp()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var peer = await f.AddPersonAsync(setup.PersonId, "PeerAdmin", role: OrgRole.Admin);
        await PasswordLogins.CreateAsync(f, setup.PersonId, "admin.one", Password);
        await PasswordLogins.CreateAsync(f, peer.PersonId, "admin.two", Password);
        await EnrollWithCookieAsync(peer.PersonId);

        var tracked = await f.Host.TrackActivity().WaitForMessageToBeReceivedAt<NotifySecurityEvent>(f.Host).ExecuteAndWaitAsync(async Task (_) =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Url($"/api/admin/people/{peer.PersonId}/reset-totp");
                s.StatusCodeShouldBe(204);
            });
        });

        tracked.Sent.MessagesOf<NotifySecurityEvent>()
            .Any(m => m.PersonId == peer.PersonId && m.Kind == SecurityAlertKind.TotpResetByAdmin)
            .ShouldBeTrue();
        (await LoadTotpAsync(peer.PersonId)).ShouldBeNull();
        (await LoadSessionsAsync(peer.PersonId)).ShouldBeEmpty();
        await using var q = Store.QuerySession();
        (await q.Query<OrgAudit>().AnyAsync(a => a.Kind == OrgAuditKind.PersonTotpReset && a.Subject == peer.PersonId && a.Actor == setup.PersonId))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task disable_totp_is_allowed_under_sso_only_while_setup_and_regenerate_are_refused()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (secret, _, recoveryCodes, authCookie) = await EnrollWithCookieAsync(jeff.PersonId);

        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(setup.PersonId))!.OrgId;
        await EnableSsoOnlyAsync(orgId);

        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Url("/api/me/totp/setup");
            s.StatusCodeShouldBe(403);
        });

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var code = TotpAuthenticator.ComputeCode(secret, TotpAuthenticator.GetTimeStep(f.Clock.GetUtcNow()));
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { code }).ToUrl("/api/me/totp/recovery-codes/regenerate");
            s.StatusCodeShouldBe(403);
        });

        var disableRes = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { code = recoveryCodes[0] }).ToUrl("/api/me/totp/disable");
            s.StatusCodeShouldBe(204);
        });
        var downgraded = CookiePair(FindSetCookie(disableRes.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(downgraded).Principal.FindFirstValue("amr").ShouldBe("pwd");
        (await LoadTotpAsync(jeff.PersonId)).ShouldBeNull();
    }

    [Fact]
    public async Task password_reverify_accepts_single_use_recovery_code_and_rejects_reuse()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        var (_, _, recoveryCodes, authCookie) = await EnrollWithCookieAsync(jeff.PersonId);

        f.Clock.Advance(TimeSpan.FromMinutes(11));

        var ok = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", authCookie);
            s.Post.Json(new { password = Password, code = recoveryCodes[0] }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(204);
        });
        var refreshed = CookiePair(FindSetCookie(ok.Context.Response, "meshstead.auth").ShouldNotBeNull());
        UnprotectAuthCookie(refreshed).Principal.FindFirstValue("amr").ShouldBe(SignIns.PasswordTotpAmr);
        (await LoadTotpAsync(jeff.PersonId)).ShouldNotBeNull().RecoveryCodes.Count.ShouldBe(9);

        // Reusing the consumed recovery code fails with 400.
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", refreshed);
            s.Post.Json(new { password = Password, code = recoveryCodes[0] }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(400);
        });
    }
}
