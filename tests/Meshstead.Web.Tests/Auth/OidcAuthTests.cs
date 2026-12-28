using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Meshstead.Web.Auth.Oidc;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Auth;

[Collection("meshstead")]
public class OidcAuthTests(MeshsteadFixture f) : IAsyncLifetime
{
    private MockOidcIdp? _idp;

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        _idp = await MockOidcIdp.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_idp is not null)
            await _idp.DisposeAsync();
    }

    private sealed class MockOidcIdp : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly RSA _rsa;
        private const string Kid = "mock-rsa-1";

        public string IssuerUrl { get; }
        public string? NextSubject { get; set; } = "sub-alice";
        public string? NextEmail { get; set; } = "alice@example.com";
        public bool? NextEmailVerified { get; set; } = true;
        public string? NextName { get; set; } = "Alice Example";
        public string? OverrideNonce { get; set; }
        public long? NextAuthTime { get; set; }

        private readonly Dictionary<string, string> _codeToNonce = new();

        private MockOidcIdp(WebApplication app, RSA rsa, string issuerUrl)
        {
            _app = app;
            _rsa = rsa;
            IssuerUrl = issuerUrl;
        }

        public static async Task<MockOidcIdp> StartAsync()
        {
            var rsa = RSA.Create(2048);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();

            MockOidcIdp? idp = null;
            string? baseUrl = null;

            app.MapGet("/.well-known/openid-configuration", () => Results.Json(new
            {
                issuer = baseUrl,
                authorization_endpoint = $"{baseUrl}/authorize",
                token_endpoint = $"{baseUrl}/token",
                jwks_uri = $"{baseUrl}/jwks.json",
            }));

            app.MapGet("/jwks.json", () =>
            {
                var p = rsa.ExportParameters(false);
                return Results.Json(new
                {
                    keys = new[]
                    {
                        new
                        {
                            kty = "RSA",
                            use = "sig",
                            alg = "RS256",
                            kid = Kid,
                            n = PkceHelper.Base64UrlEncode(p.Modulus!),
                            e = PkceHelper.Base64UrlEncode(p.Exponent!),
                        },
                    },
                });
            });

            app.MapPost("/token", async (HttpRequest req) =>
            {
                var form = await req.ReadFormAsync();
                var code = form["code"].ToString();
                var nonce = idp!.OverrideNonce ?? (idp._codeToNonce.TryGetValue(code, out var n) ? n : "unknown");
                var idToken = idp.SignIdToken(form["client_id"].ToString(), nonce);
                return Results.Json(new
                {
                    token_type = "Bearer",
                    access_token = "mock-access-token",
                    id_token = idToken,
                });
            });

            await app.StartAsync();
            baseUrl = app.Urls.First().TrimEnd('/');
            idp = new MockOidcIdp(app, rsa, baseUrl);
            return idp;
        }

        public string IssueCodeForAuthorizeUrl(string authorizeLocation)
        {
            var uri = new Uri(authorizeLocation);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var nonce = query["nonce"] ?? "";
            var code = "code-" + Guid.NewGuid().ToString("N");
            _codeToNonce[code] = nonce;
            return code;
        }

        private string SignIdToken(string clientId, string nonce)
        {
            var now = DateTimeOffset.UtcNow;
            var header = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                alg = "RS256",
                kid = Kid,
                typ = "JWT",
            })));
            var payloadDict = new Dictionary<string, object?>
            {
                ["iss"] = IssuerUrl,
                ["aud"] = clientId,
                ["sub"] = NextSubject,
                ["email"] = NextEmail,
                ["name"] = NextName,
                ["nonce"] = nonce,
                ["iat"] = now.ToUnixTimeSeconds(),
                ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
            };
            if (NextEmailVerified is { } emailVerified)
                payloadDict["email_verified"] = emailVerified;
            if (NextAuthTime is { } authTime)
                payloadDict["auth_time"] = authTime;

            var payload = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadDict)));
            var input = Encoding.ASCII.GetBytes($"{header}.{payload}");
            var sig = _rsa.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return $"{header}.{payload}.{PkceHelper.Base64UrlEncode(sig)}";
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            _rsa.Dispose();
        }
    }

    private async Task ConfigureOidcAsync(
        Guid admin,
        bool enabled = true,
        bool autoProvision = true,
        List<string>? allowedDomains = null,
        string? secret = "super-secret-value-1234",
        string? issuerOverride = null,
        string clientId = "meshstead-app",
        bool ssoOnly = false)
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                enabled,
                displayName = "Okta SSO",
                issuerUrl = issuerOverride ?? _idp!.IssuerUrl,
                clientId,
                clientSecret = secret,
                scopes = new[] { "openid", "profile", "email" },
                allowedEmailDomains = allowedDomains ?? [],
                autoProvisionUsers = autoProvision,
                ssoOnly,
            }).ToUrl("/api/admin/oidc");
            s.StatusCodeShouldBe(204);
        });
    }

    private static string ExtractCorrelationCookie(IScenarioResult r)
    {
        var prefix = $"{OidcHelpers.CorrelationCookieName}=";
        var header = r.Context.Response.Headers.SetCookie
            .FirstOrDefault(c => c is not null && c.StartsWith(prefix, StringComparison.Ordinal))
            .ShouldNotBeNull("expected correlation cookie");
        return header[prefix.Length..].Split(';')[0];
    }

    private async Task<(string State, string Code, string CorrelationCookie)> StartFlowAsync(string? returnUrl = null)
    {
        var url = returnUrl is null ? "/api/auth/oidc/start" : $"/api/auth/oidc/start?returnUrl={Uri.EscapeDataString(returnUrl)}";
        var startRes = await f.Host.Scenario(s =>
        {
            s.Get.Url(url);
            s.StatusCodeShouldBe(302);
        });
        var authUrl = startRes.Context.Response.Headers.Location.ToString();
        var state = HttpUtility.ParseQueryString(new Uri(authUrl).Query)["state"]!;
        var code = _idp!.IssueCodeForAuthorizeUrl(authUrl);
        return (state, code, ExtractCorrelationCookie(startRes));
    }

    private Task<IScenarioResult> CallbackAsync(string code, string state, string? correlationCookie, Guid? asPerson = null) =>
        f.Host.Scenario(s =>
        {
            if (asPerson is { } p)
                s.AsPerson(p);
            if (correlationCookie is not null)
                s.WithRequestHeader("Cookie", $"{OidcHelpers.CorrelationCookieName}={correlationCookie}");
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
            s.IgnoreStatusCode();
        });

    private AuthenticationTicket ReadAuthTicket(IScenarioResult r)
    {
        var cookie = r.Context.Response.Headers.SetCookie.FirstOrDefault(c =>
                c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
                && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))
            .ShouldNotBeNull("expected meshstead.auth cookie");
        var value = cookie["meshstead.auth=".Length..].Split(';')[0];
        var options = f.Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme);
        return options.TicketDataFormat.Unprotect(value).ShouldNotBeNull();
    }

    [Fact]
    public async Task admin_crud_and_discovery_test_and_secret_clearing_work()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/admin/oidc");
            s.StatusCodeShouldBe(403);
        });

        await ConfigureOidcAsync(admin, secret: "my-client-secret-9876");

        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/oidc");
            s.StatusCodeShouldBe(200);
        });
        var raw = await getRes.ReadAsTextAsync();
        raw.ShouldNotContain("my-client-secret-9876");
        var view = (await getRes.ReadAsJsonAsync<OidcAdminView>()).ShouldNotBeNull();
        view.Configured.ShouldBeTrue();
        view.Enabled.ShouldBeTrue();
        view.ProviderDisplay.ShouldBe("Okta SSO");
        view.ClientSecretSet.ShouldBeTrue();
        view.ClientSecretLast4.ShouldBe("9876");

        // OidcKnownSecrets exposes the decrypted client secret for scrubbing/egress checks.
        var knownSecrets = f.Host.Services.GetServices<IKnownSecrets>().OfType<OidcKnownSecrets>().Single();
        var listed = await knownSecrets.ListAsync(CancellationToken.None);
        listed.ShouldContain("my-client-secret-9876");

        // Changing ClientId without supplying a new secret must clear the old secret.
        await ConfigureOidcAsync(admin, secret: null, clientId: "different-client-id");
        var afterClientChange = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/oidc");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<OidcAdminView>();
        afterClientChange!.ClientSecretSet.ShouldBeFalse();
        afterClientChange.ClientSecretLast4.ShouldBeNull();

        // Changing IssuerUrl path on same authority without supplying a new secret must clear the old secret.
        await ConfigureOidcAsync(admin, secret: "tenant-a-secret-1111", issuerOverride: "https://login.example.com/tenantA", clientId: "app-1");
        await ConfigureOidcAsync(admin, secret: null, issuerOverride: "https://login.example.com/tenantB", clientId: "app-1");
        var afterPathChange = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/oidc");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<OidcAdminView>();
        afterPathChange!.ClientSecretSet.ShouldBeFalse();

        // Restore valid mock IdP URL and test discovery.
        await ConfigureOidcAsync(admin, secret: "my-client-secret-9876");
        var testRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/admin/oidc/test");
            s.StatusCodeShouldBe(200);
        });
        var probe = (await testRes.ReadAsJsonAsync<OidcDiscoveryTestView>()).ShouldNotBeNull();
        probe.Configured.ShouldBeTrue();
        probe.Reachable.ShouldBeTrue();
        probe.JwkCount.ShouldBe(1);

        var status = await (await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/status");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<OidcPublicStatus>();
        status.ShouldBe(new OidcPublicStatus(true, "Okta SSO"));

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/oidc");
            s.StatusCodeShouldBe(204);
        });

        var afterDelete = await (await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/status");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<OidcPublicStatus>();
        afterDelete!.Enabled.ShouldBeFalse();
    }

    [Fact]
    public async Task start_rejects_open_redirects_and_allows_local_paths()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin);

        foreach (var bad in new[] { "//evil.example", "https://evil.example/cb", "/\\evil.example", "relative/path" })
        {
            await f.Host.Scenario(s =>
            {
                s.Get.Url($"/api/auth/oidc/start?returnUrl={Uri.EscapeDataString(bad)}");
                s.StatusCodeShouldBe(400);
            });
        }

        var ok = await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/start?returnUrl=%2Fsettings%2Fsign-in");
            s.StatusCodeShouldBe(302);
        });
        var location = ok.Context.Response.Headers.Location.ToString();
        location.ShouldStartWith($"{_idp!.IssuerUrl}/authorize?");
        location.ShouldContain("code_challenge_method=S256");
    }

    [Fact]
    public async Task full_signin_flow_auto_provisions_with_placeholder_username_and_reuses_linked_person()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        var (state, code, cookie) = await StartFlowAsync("/chat");
        var cbRes = await CallbackAsync(code, state, cookie);
        cbRes.Context.Response.StatusCode.ShouldBe(302);
        cbRes.Context.Response.Headers.Location.ToString().ShouldBe("/chat");

        var ticket1 = ReadAuthTicket(cbRes);
        var personId1 = ticket1.Principal.GetPersonId().ShouldNotBeNull();
        ticket1.Principal.FindFirst("amr")?.Value.ShouldBe("oidc");

        // Auto-provisioned user has placeholder UserName so GET /api/me/sign-in reports Name == null.
        var signInInfo = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(personId1.Value);
            s.Get.Url("/api/me/sign-in");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<MySignInInfo>();
        signInInfo!.Name.ShouldBeNull();

        // Replaying the same state must redirect with invalid_state.
        var replay = await CallbackAsync(code, state, cookie);
        replay.Context.Response.StatusCode.ShouldBe(302);
        replay.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.InvalidState}");

        // Second sign-in with the same (iss, sub) signs into the same Person.
        var (state2, code2, cookie2) = await StartFlowAsync();
        var cb2 = await CallbackAsync(code2, state2, cookie2);
        cb2.Context.Response.StatusCode.ShouldBe(302);
        ReadAuthTicket(cb2).Principal.GetPersonId().ShouldBe(personId1);
    }

    [Fact]
    public async Task rejects_login_csrf_and_expired_flow_state()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        var (state, code, _) = await StartFlowAsync();

        // Missing correlation cookie -> 302 invalid_state
        var missingCookie = await CallbackAsync(code, state, correlationCookie: null);
        missingCookie.Context.Response.StatusCode.ShouldBe(302);
        missingCookie.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.InvalidState}");

        // Mismatched correlation cookie -> 302 invalid_state
        var wrongCookie = await CallbackAsync(code, state, correlationCookie: "wrong-cookie-token");
        wrongCookie.Context.Response.StatusCode.ShouldBe(302);
        wrongCookie.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.InvalidState}");

        // Expired flow state -> 302 invalid_state
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Insert(new OidcFlowState
            {
                Id = "expired-state",
                OrgId = Guid.NewGuid(),
                Nonce = "n",
                CodeVerifier = "v",
                CorrelationToken = "corr",
                ReturnUrl = "/",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            });
            await session.SaveChangesAsync();
        }
        var expired = await CallbackAsync("any-code", "expired-state", "corr");
        expired.Context.Response.StatusCode.ShouldBe(302);
        expired.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.InvalidState}");
    }

    [Fact]
    public async Task enforces_domain_allowlist_email_verified_invite_only_and_bad_nonce()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: false, allowedDomains: ["acme.test"]);

        // 1. Disallowed domain -> 302 domain_not_allowed
        _idp!.NextEmail = "intruder@evil.test";
        var (st1, c1, ck1) = await StartFlowAsync();
        var r1 = await CallbackAsync(c1, st1, ck1);
        r1.Context.Response.StatusCode.ShouldBe(302);
        r1.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.DomainNotAllowed}");

        // 2. Allowed domain, but email_verified == false -> 302 email_not_verified
        _idp.NextEmail = "bob@acme.test";
        _idp.NextEmailVerified = false;
        var (stEv, cEv, ckEv) = await StartFlowAsync();
        var rEv = await CallbackAsync(cEv, stEv, ckEv);
        rEv.Context.Response.StatusCode.ShouldBe(302);
        rEv.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.EmailNotVerified}");

        // 2b. Allowed domain, but email_verified omitted (null) -> 302 email_not_verified (S6)
        _idp.NextEmailVerified = null;
        var (stOm, cOm, ckOm) = await StartFlowAsync();
        var rOm = await CallbackAsync(cOm, stOm, ckOm);
        rOm.Context.Response.StatusCode.ShouldBe(302);
        rOm.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.EmailNotVerified}");

        // 3. Allowed domain + verified, but AutoProvisionUsers = false and unlinked -> 302 not_provisioned
        _idp.NextEmailVerified = true;
        var (st2, c2, ck2) = await StartFlowAsync();
        var r2 = await CallbackAsync(c2, st2, ck2);
        r2.Context.Response.StatusCode.ShouldBe(302);
        r2.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.NotProvisioned}");

        // 4. Wrong nonce in ID token -> 302 token_invalid
        _idp.OverrideNonce = "tampered-nonce";
        var (st3, c3, ck3) = await StartFlowAsync();
        var r3 = await CallbackAsync(c3, st3, ck3);
        r3.Context.Response.StatusCode.ShouldBe(302);
        r3.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.TokenInvalid}");
    }

    [Fact]
    public async Task account_linking_requires_matching_session_and_enforces_unlink_guard()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var user = new MeshsteadUser
            {
                Id = member,
                PersonId = member,
                UserName = "member1",
                SecurityStamp = Guid.NewGuid().ToString("N"),
            };
            (await users.CreateAsync(user, "correct horse battery")).Succeeded.ShouldBeTrue();
        }

        // Member starts OIDC link flow.
        var linkRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new { returnUrl = "/settings/sign-in" }).ToUrl("/api/me/oidc/link");
            s.StatusCodeShouldBe(200);
        });
        var linkCookie = ExtractCorrelationCookie(linkRes);
        var linkBody = await linkRes.ReadAsJsonAsync<LinkOidcResponse>();
        var state = HttpUtility.ParseQueryString(new Uri(linkBody!.AuthorizeUrl).Query)["state"]!;
        var code = _idp!.IssueCodeForAuthorizeUrl(linkBody.AuthorizeUrl);

        // Anonymous callback on LinkPersonId flow -> 302 link_session_mismatch; wrong user -> 302 link_session_mismatch.
        var anonCb = await CallbackAsync(code, state, linkCookie);
        anonCb.Context.Response.StatusCode.ShouldBe(302);
        anonCb.Context.Response.Headers.Location.ToString().ShouldBe($"/settings/account?tab=sign-in&sso_error={OidcErrorCodes.LinkSessionMismatch}");

        var wrongUserCb = await CallbackAsync(code, state, linkCookie, asPerson: other);
        wrongUserCb.Context.Response.StatusCode.ShouldBe(302);
        wrongUserCb.Context.Response.Headers.Location.ToString().ShouldBe($"/settings/account?tab=sign-in&sso_error={OidcErrorCodes.LinkSessionMismatch}");

        // Matching member completes link -> 302.
        var cbRes = await CallbackAsync(code, state, linkCookie, asPerson: member);
        cbRes.Context.Response.StatusCode.ShouldBe(302);
        cbRes.Context.Response.Headers.Location.ToString().ShouldBe("/settings/sign-in");

        var myStatus = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/me/oidc");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<MyOidcStatus>();
        myStatus!.Linked.ShouldBeTrue();
        myStatus.CanUnlink.ShouldBeTrue();

        // Unlink without recent sign-in -> 403.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Delete.Url("/api/me/oidc/link");
            s.StatusCodeShouldBe(403);
        });

        // Sign in with password to get a recent sign-in cookie, then unlink -> 204.
        var signInRes = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { name = "member1", password = "correct horse battery" }).ToUrl("/api/auth/password/signin");
            s.StatusCodeShouldBe(204);
        });
        var authCookie = ExtractCookie(signInRes, "meshstead.auth");
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}");
            s.Delete.Url("/api/me/oidc/link");
            s.StatusCodeShouldBe(204);
        });

        // Unlink guard on SSO-only auto-provisioned user (even with recent sign-in cookie -> 409).
        _idp.NextSubject = "sub-sso-only";
        _idp.NextEmail = "ssoonly@example.com";
        var (sState, sCode, sCookie) = await StartFlowAsync();
        var sCb = await CallbackAsync(sCode, sState, sCookie);
        sCb.Context.Response.StatusCode.ShouldBe(302);
        var ssoOnlyId = ReadAuthTicket(sCb).Principal.GetPersonId()!.Value.Value;
        var ssoAuthCookie = ExtractCookie(sCb, "meshstead.auth");

        var ssoStatus = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(ssoOnlyId);
            s.Get.Url("/api/me/oidc");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<MyOidcStatus>();
        ssoStatus!.Linked.ShouldBeTrue();
        ssoStatus.CanUnlink.ShouldBeFalse();

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={ssoAuthCookie}");
            s.Delete.Url("/api/me/oidc/link");
            s.StatusCodeShouldBe(409);
        });
    }

    private static string ExtractCookie(IScenarioResult r, string name)
    {
        var prefix = $"{name}=";
        var header = r.Context.Response.Headers.SetCookie
            .FirstOrDefault(c => c is not null && c.StartsWith(prefix, StringComparison.Ordinal)
                && !c.StartsWith($"{prefix};", StringComparison.Ordinal))
            .ShouldNotBeNull($"expected {name} cookie");
        return header[prefix.Length..].Split(';')[0];
    }

    [Fact]
    public async Task start_redirects_on_not_configured_and_provider_unreachable()
    {
        await f.SetupOrgAsync("Admin");

        var notConfigured = await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/start");
            s.StatusCodeShouldBe(302);
        });
        notConfigured.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.NotConfigured}");

        var admin = await f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession()
            .Query<Meshstead.Orgs.Person>().FirstAsync();
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var deadPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await ConfigureOidcAsync(admin.Id, issuerOverride: $"http://127.0.0.1:{deadPort}");

        var unreachable = await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/start");
            s.StatusCodeShouldBe(302);
        });
        unreachable.Context.Response.Headers.Location.ToString().ShouldBe($"/signin?sso_error={OidcErrorCodes.ProviderUnreachable}");
    }

    [Fact]
    public async Task sso_only_admin_guard_counts_and_local_auth_gate_work()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var memberAdded = await f.AddPersonAsync(admin, "Member");
        var member = memberAdded.PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        // ssoOnly without enabled -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                enabled = false,
                displayName = "Okta SSO",
                issuerUrl = _idp!.IssuerUrl,
                clientId = "meshstead-app",
                autoProvisionUsers = true,
                ssoOnly = true,
            }).ToUrl("/api/admin/oidc");
            s.StatusCodeShouldBe(400);
        });

        // ssoOnly when admin has no link -> 409
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                enabled = true,
                displayName = "Okta SSO",
                issuerUrl = _idp!.IssuerUrl,
                clientId = "meshstead-app",
                autoProvisionUsers = true,
                ssoOnly = true,
            }).ToUrl("/api/admin/oidc");
            s.StatusCodeShouldBe(409);
        });

        // Link admin to current issuer.
        var linkRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/me/oidc/link");
            s.StatusCodeShouldBe(200);
        });
        var linkCookie = ExtractCorrelationCookie(linkRes);
        var linkBody = await linkRes.ReadAsJsonAsync<LinkOidcResponse>();
        var linkState = HttpUtility.ParseQueryString(new Uri(linkBody!.AuthorizeUrl).Query)["state"]!;
        var linkCode = _idp!.IssueCodeForAuthorizeUrl(linkBody.AuthorizeUrl);
        (await CallbackAsync(linkCode, linkState, linkCookie, asPerson: admin)).Context.Response.StatusCode.ShouldBe(302);

        // Admin changing issuerUrl to a NEW issuer while enabling ssoOnly -> 409 (self-lockout guard checks NEW issuer).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                enabled = true,
                displayName = "Okta SSO",
                issuerUrl = "https://new-idp.example.com",
                clientId = "meshstead-app",
                autoProvisionUsers = true,
                ssoOnly = true,
            }).ToUrl("/api/admin/oidc");
            s.StatusCodeShouldBe(409);
        });

        // Enable ssoOnly with matching issuer -> 204.
        await ConfigureOidcAsync(admin, autoProvision: true, ssoOnly: true);

        // Also create an OIDC-only member to test OidcOnlyMemberCount.
        _idp.NextSubject = "sub-oidc-only-member";
        _idp.NextEmail = "oidconly@example.com";
        var (sState, sCode, sCookie) = await StartFlowAsync();
        (await CallbackAsync(sCode, sState, sCookie)).Context.Response.StatusCode.ShouldBe(302);

        var adminView = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/oidc");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<OidcAdminView>();
        adminView!.SsoOnly.ShouldBeTrue();
        adminView.UnlinkedActiveMemberCount.ShouldBe(1); // 'member' is unlinked
        adminView.OidcOnlyMemberCount.ShouldBe(2); // 'admin' (no local auth) + OIDC-only member

        var pubStatus = await (await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/status");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<OidcPublicStatus>();
        pubStatus!.SsoOnly.ShouldBeTrue();

        // LocalAuthGate returns 403 on local sign-in routes.
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { name = "x", password = "y" }).ToUrl("/api/auth/password/signin");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.Post.Url("/api/auth/passkey/signin/options");
            s.StatusCodeShouldBe(403);
        });
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { credential = new { } }).ToUrl("/api/auth/passkey/signin");
            s.StatusCodeShouldBe(403);
        });

        // Normal invite vs recovery invite on passkey/register/options & /api/auth/invite.
        var normalInvite = memberAdded.InviteCode;
        var normalInfo = await (await f.Host.Scenario(s =>
        {
            s.Post.Json(new { inviteCode = normalInvite }).ToUrl("/api/auth/invite");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<InviteInfo>();
        normalInfo!.SsoOnly.ShouldBeTrue();
        normalInfo.IsRecovery.ShouldBeFalse();

        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { inviteCode = normalInvite }).ToUrl("/api/auth/passkey/register/options");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task reverify_oidc_enforces_prompt_login_max_age_auth_time_and_preserves_session()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        // Unlinked user cannot start reverify -> 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/me/reverify/oidc");
            s.StatusCodeShouldBe(400);
        });

        // Sign in via OIDC to create a real session with sid & amr=oidc.
        var (st, cd, ck) = await StartFlowAsync();
        var cb = await CallbackAsync(cd, st, ck);
        cb.Context.Response.StatusCode.ShouldBe(302);
        var ticketBefore = ReadAuthTicket(cb);
        var personId = ticketBefore.Principal.GetPersonId()!.Value.Value;
        var sidBefore = ticketBefore.Principal.GetSessionId().ShouldNotBeNull();
        var authCookie = ExtractCookie(cb, "meshstead.auth");

        // Stale auth_time -> 302 reauth_required.
        _idp!.NextAuthTime = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        var revRes1 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}");
            s.Post.Json(new { }).ToUrl("/api/me/reverify/oidc");
            s.StatusCodeShouldBe(200);
        });
        var revBody1 = await revRes1.ReadAsJsonAsync<ReverifyOidcResponse>();
        revBody1!.AuthorizeUrl.ShouldContain("prompt=login");
        revBody1.AuthorizeUrl.ShouldContain("max_age=0");
        var revState1 = HttpUtility.ParseQueryString(new Uri(revBody1.AuthorizeUrl).Query)["state"]!;
        var revCode1 = _idp.IssueCodeForAuthorizeUrl(revBody1.AuthorizeUrl);
        var revCb1 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}; {OidcHelpers.CorrelationCookieName}={ExtractCorrelationCookie(revRes1)}");
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(revCode1)}&state={Uri.EscapeDataString(revState1)}");
            s.StatusCodeShouldBe(302);
        });
        revCb1.Context.Response.Headers.Location.ToString().ShouldBe($"/settings/account?tab=sign-in&sso_error={OidcErrorCodes.ReauthRequired}");

        // Missing auth_time -> 302 reauth_required.
        _idp.NextAuthTime = null;
        var revResMissing = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}");
            s.Post.Json(new { }).ToUrl("/api/me/reverify/oidc");
            s.StatusCodeShouldBe(200);
        });
        var revBodyMissing = await revResMissing.ReadAsJsonAsync<ReverifyOidcResponse>();
        var revStateMissing = HttpUtility.ParseQueryString(new Uri(revBodyMissing!.AuthorizeUrl).Query)["state"]!;
        var revCodeMissing = _idp.IssueCodeForAuthorizeUrl(revBodyMissing.AuthorizeUrl);
        var revCbMissing = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}; {OidcHelpers.CorrelationCookieName}={ExtractCorrelationCookie(revResMissing)}");
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(revCodeMissing)}&state={Uri.EscapeDataString(revStateMissing)}");
            s.StatusCodeShouldBe(302);
        });
        revCbMissing.Context.Response.Headers.Location.ToString().ShouldBe($"/settings/account?tab=sign-in&sso_error={OidcErrorCodes.ReauthRequired}");

        // Wrong subject -> 302 reauth_mismatch.
        _idp.NextAuthTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _idp.NextSubject = "sub-someone-else";
        var revRes2 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}");
            s.Post.Json(new { }).ToUrl("/api/me/reverify/oidc");
            s.StatusCodeShouldBe(200);
        });
        var revBody2 = await revRes2.ReadAsJsonAsync<ReverifyOidcResponse>();
        var revState2 = HttpUtility.ParseQueryString(new Uri(revBody2!.AuthorizeUrl).Query)["state"]!;
        var revCode2 = _idp.IssueCodeForAuthorizeUrl(revBody2.AuthorizeUrl);
        var revCb2 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}; {OidcHelpers.CorrelationCookieName}={ExtractCorrelationCookie(revRes2)}");
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(revCode2)}&state={Uri.EscapeDataString(revState2)}");
            s.StatusCodeShouldBe(302);
        });
        revCb2.Context.Response.Headers.Location.ToString().ShouldBe($"/settings/account?tab=sign-in&sso_error={OidcErrorCodes.ReauthMismatch}");

        // Valid reverify -> 302, preserves sid & persistence.
        _idp.NextSubject = "sub-alice";
        _idp.NextAuthTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var revRes3 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}");
            s.Post.Json(new { returnUrl = "/settings/account?tab=sign-in" }).ToUrl("/api/me/reverify/oidc");
            s.StatusCodeShouldBe(200);
        });
        var revBody3 = await revRes3.ReadAsJsonAsync<ReverifyOidcResponse>();
        var revState3 = HttpUtility.ParseQueryString(new Uri(revBody3!.AuthorizeUrl).Query)["state"]!;
        var revCode3 = _idp.IssueCodeForAuthorizeUrl(revBody3.AuthorizeUrl);
        var revCb3 = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", $"meshstead.auth={authCookie}; {OidcHelpers.CorrelationCookieName}={ExtractCorrelationCookie(revRes3)}");
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(revCode3)}&state={Uri.EscapeDataString(revState3)}");
            s.StatusCodeShouldBe(302);
        });
        revCb3.Context.Response.Headers.Location.ToString().ShouldBe("/settings/account?tab=sign-in");
        var ticketAfter = ReadAuthTicket(revCb3);
        ticketAfter.Principal.GetPersonId()!.Value.Value.ShouldBe(personId);
        ticketAfter.Principal.GetSessionId().ShouldBe(sidBefore);
        ticketAfter.Properties.IsPersistent.ShouldBe(ticketBefore.Properties.IsPersistent);
    }
}
