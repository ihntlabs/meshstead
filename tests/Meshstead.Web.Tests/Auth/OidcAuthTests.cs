using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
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
        public string? NextName { get; set; } = "Alice Example";
        public string? OverrideNonce { get; set; }
        public string? LastNonceReceivedFromAuthorize { get; private set; }
        public string? LastCodeChallenge { get; private set; }
        public string? LastCodeVerifierReceived { get; private set; }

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
                idp!.LastCodeVerifierReceived = form["code_verifier"].ToString();
                var nonce = idp.OverrideNonce ?? (idp._codeToNonce.TryGetValue(code, out var n) ? n : "unknown");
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
            LastNonceReceivedFromAuthorize = nonce;
            LastCodeChallenge = query["code_challenge"];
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
                email_verified = true,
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
        string? secret = "super-secret-value-1234")
    {
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                enabled,
                displayName = "Okta SSO",
                issuerUrl = _idp!.IssuerUrl,
                clientId = "meshstead-app",
                clientSecret = secret,
                scopes = new[] { "openid", "profile", "email" },
                allowedEmailDomains = allowedDomains ?? [],
                autoProvisionUsers = autoProvision,
            }).ToUrl("/api/admin/oidc");
            s.StatusCodeShouldBe(204);
        });
    }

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
    public async Task admin_crud_and_discovery_test_work_without_exposing_secret()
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
        var view = await getRes.ReadAsJsonAsync<OidcAdminView>();
        view.ShouldNotBeNull();
        view.Configured.ShouldBeTrue();
        view.Enabled.ShouldBeTrue();
        view.ProviderDisplay.ShouldBe("Okta SSO");
        view.ClientSecretSet.ShouldBeTrue();
        view.ClientSecretLast4.ShouldBe("9876");

        var testRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl("/api/admin/oidc/test");
            s.StatusCodeShouldBe(200);
        });
        var probe = await testRes.ReadAsJsonAsync<OidcDiscoveryTestView>();
        probe.ShouldNotBeNull();
        probe.Configured.ShouldBeTrue();
        probe.Reachable.ShouldBeTrue();
        probe.JwkCount.ShouldBe(1);

        var statusRes = await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/status");
            s.StatusCodeShouldBe(200);
        });
        var status = await statusRes.ReadAsJsonAsync<OidcPublicStatus>();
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
    public async Task full_signin_flow_auto_provisions_and_reuses_linked_person()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        var startRes = await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/start?returnUrl=%2Fchat");
            s.StatusCodeShouldBe(302);
        });
        var authUrl = startRes.Context.Response.Headers.Location.ToString();
        var state = HttpUtility.ParseQueryString(new Uri(authUrl).Query)["state"]!;
        var code = _idp!.IssueCodeForAuthorizeUrl(authUrl);

        var cbRes = await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
            s.StatusCodeShouldBe(302);
        });
        cbRes.Context.Response.Headers.Location.ToString().ShouldBe("/chat");

        var ticket1 = ReadAuthTicket(cbRes);
        var personId1 = ticket1.Principal.GetPersonId().ShouldNotBeNull();
        ticket1.Principal.FindFirst("amr")?.Value.ShouldBe("oidc");

        // Replaying the same state must fail.
        await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
            s.StatusCodeShouldBe(400);
        });

        // Second sign-in with the same (iss, sub) signs into the same Person.
        var start2 = await f.Host.Scenario(s =>
        {
            s.Get.Url("/api/auth/oidc/start");
            s.StatusCodeShouldBe(302);
        });
        var authUrl2 = start2.Context.Response.Headers.Location.ToString();
        var state2 = HttpUtility.ParseQueryString(new Uri(authUrl2).Query)["state"]!;
        var code2 = _idp.IssueCodeForAuthorizeUrl(authUrl2);

        var cb2 = await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(code2)}&state={Uri.EscapeDataString(state2)}");
            s.StatusCodeShouldBe(302);
        });
        var personId2 = ReadAuthTicket(cb2).Principal.GetPersonId();
        personId2.ShouldBe(personId1);
    }

    [Fact]
    public async Task enforces_domain_allowlist_and_invite_only_and_rejects_bad_nonce()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: false, allowedDomains: ["acme.test"]);

        // 1. Disallowed domain
        _idp!.NextEmail = "intruder@evil.test";
        var s1 = await f.Host.Scenario(s => { s.Get.Url("/api/auth/oidc/start"); s.StatusCodeShouldBe(302); });
        var auth1 = s1.Context.Response.Headers.Location.ToString();
        var st1 = HttpUtility.ParseQueryString(new Uri(auth1).Query)["state"]!;
        var c1 = _idp.IssueCodeForAuthorizeUrl(auth1);
        await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(c1)}&state={Uri.EscapeDataString(st1)}");
            s.StatusCodeShouldBe(403);
        });

        // 2. Allowed domain, but AutoProvisionUsers = false and unlinked
        _idp.NextEmail = "bob@acme.test";
        var s2 = await f.Host.Scenario(s => { s.Get.Url("/api/auth/oidc/start"); s.StatusCodeShouldBe(302); });
        var auth2 = s2.Context.Response.Headers.Location.ToString();
        var st2 = HttpUtility.ParseQueryString(new Uri(auth2).Query)["state"]!;
        var c2 = _idp.IssueCodeForAuthorizeUrl(auth2);
        await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(c2)}&state={Uri.EscapeDataString(st2)}");
            s.StatusCodeShouldBe(403);
        });

        // 3. Wrong nonce in ID token
        _idp.OverrideNonce = "tampered-nonce";
        var s3 = await f.Host.Scenario(s => { s.Get.Url("/api/auth/oidc/start"); s.StatusCodeShouldBe(302); });
        var auth3 = s3.Context.Response.Headers.Location.ToString();
        var st3 = HttpUtility.ParseQueryString(new Uri(auth3).Query)["state"]!;
        var c3 = _idp.IssueCodeForAuthorizeUrl(auth3);
        await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(c3)}&state={Uri.EscapeDataString(st3)}");
            s.StatusCodeShouldBe(401);
        });
    }

    [Fact]
    public async Task account_linking_and_unlink_guard_work()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await ConfigureOidcAsync(admin, autoProvision: true);

        // Give member a password so they are allowed to unlink later.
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

        // Member links their OIDC account.
        var linkRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new { returnUrl = "/settings/sign-in" }).ToUrl("/api/me/oidc/link");
            s.StatusCodeShouldBe(200);
        });
        var linkBody = await linkRes.ReadAsJsonAsync<LinkOidcResponse>();
        var state = HttpUtility.ParseQueryString(new Uri(linkBody!.AuthorizeUrl).Query)["state"]!;
        var code = _idp!.IssueCodeForAuthorizeUrl(linkBody.AuthorizeUrl);

        var cbRes = await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
            s.StatusCodeShouldBe(302);
        });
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

        // Now test unlink guard on an SSO-only auto-provisioned user.
        _idp.NextSubject = "sub-sso-only";
        _idp.NextEmail = "ssoonly@example.com";
        var sStart = await f.Host.Scenario(s => { s.Get.Url("/api/auth/oidc/start"); s.StatusCodeShouldBe(302); });
        var authUrl = sStart.Context.Response.Headers.Location.ToString();
        var sState = HttpUtility.ParseQueryString(new Uri(authUrl).Query)["state"]!;
        var sCode = _idp.IssueCodeForAuthorizeUrl(authUrl);
        var sCb = await f.Host.Scenario(s =>
        {
            s.Get.Url($"/api/auth/oidc/callback?code={Uri.EscapeDataString(sCode)}&state={Uri.EscapeDataString(sState)}");
            s.StatusCodeShouldBe(302);
        });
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
