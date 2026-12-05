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
        public bool NextEmailVerified { get; set; } = true;
        public string? NextName { get; set; } = "Alice Example";
        public string? OverrideNonce { get; set; }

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
            var payload = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                iss = IssuerUrl,
                aud = clientId,
                sub = NextSubject,
                email = NextEmail,
                email_verified = NextEmailVerified,
                name = NextName,
                nonce,
                iat = now.ToUnixTimeSeconds(),
                exp = now.AddMinutes(5).ToUnixTimeSeconds(),
            })));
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
        string clientId = "meshstead-app")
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

        // Replaying the same state must fail.
        var replay = await CallbackAsync(code, state, cookie);
        replay.Context.Response.StatusCode.ShouldBe(400);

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

        // Missing correlation cookie -> 400
        (await CallbackAsync(code, state, correlationCookie: null)).Context.Response.StatusCode.ShouldBe(400);

        // Mismatched correlation cookie -> 400
        (await CallbackAsync(code, state, correlationCookie: "wrong-cookie-token")).Context.Response.StatusCode.ShouldBe(400);

        // Expired flow state -> 400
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
        (await CallbackAsync("any-code", "expired-state", "corr")).Context.Response.StatusCode.ShouldBe(400);
    }

    [Fact]
    public async Task enforces_domain_allowlist_email_verified_invite_only_and_bad_nonce()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: false, allowedDomains: ["acme.test"]);

        // 1. Disallowed domain -> 403
        _idp!.NextEmail = "intruder@evil.test";
        var (st1, c1, ck1) = await StartFlowAsync();
        (await CallbackAsync(c1, st1, ck1)).Context.Response.StatusCode.ShouldBe(403);

        // 2. Allowed domain, but email_verified == false -> 403
        _idp.NextEmail = "bob@acme.test";
        _idp.NextEmailVerified = false;
        var (stEv, cEv, ckEv) = await StartFlowAsync();
        (await CallbackAsync(cEv, stEv, ckEv)).Context.Response.StatusCode.ShouldBe(403);

        // 3. Allowed domain + verified, but AutoProvisionUsers = false and unlinked -> 403
        _idp.NextEmailVerified = true;
        var (st2, c2, ck2) = await StartFlowAsync();
        (await CallbackAsync(c2, st2, ck2)).Context.Response.StatusCode.ShouldBe(403);

        // 4. Wrong nonce in ID token -> 401
        _idp.OverrideNonce = "tampered-nonce";
        var (st3, c3, ck3) = await StartFlowAsync();
        (await CallbackAsync(c3, st3, ck3)).Context.Response.StatusCode.ShouldBe(401);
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

        // Anonymous callback on LinkPersonId flow -> 401; wrong user -> 403.
        (await CallbackAsync(code, state, linkCookie)).Context.Response.StatusCode.ShouldBe(401);
        (await CallbackAsync(code, state, linkCookie, asPerson: other)).Context.Response.StatusCode.ShouldBe(403);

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

        // Member can unlink because they have a password.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Delete.Url("/api/me/oidc/link");
            s.StatusCodeShouldBe(204);
        });

        // Unlink guard on SSO-only auto-provisioned user.
        _idp.NextSubject = "sub-sso-only";
        _idp.NextEmail = "ssoonly@example.com";
        var (sState, sCode, sCookie) = await StartFlowAsync();
        var sCb = await CallbackAsync(sCode, sState, sCookie);
        sCb.Context.Response.StatusCode.ShouldBe(302);
        var ssoOnlyId = ReadAuthTicket(sCb).Principal.GetPersonId()!.Value.Value;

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
            s.AsPerson(ssoOnlyId);
            s.Delete.Url("/api/me/oidc/link");
            s.StatusCodeShouldBe(409);
        });
    }
}
