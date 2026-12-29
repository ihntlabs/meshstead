using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;

namespace Meshstead.Core.Tests.Mcp;

public class McpOAuthClientTests
{
    private sealed class StubTransport(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : IConnectionTransport
    {
        public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) => new Handler(respond);

        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request);
        }
    }

    private static HttpResponseMessage JsonResp(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

    [Fact]
    public async Task discovers_prm_via_www_authenticate_and_as_metadata_and_registers_dcr()
    {
        var transport = new StubTransport(async req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mcp.example.com/mcp" && req.Method == HttpMethod.Post)
            {
                var r = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer",
                    """resource_metadata="https://mcp.example.com/.well-known/oauth-protected-resource", scope="mcp:read mcp:write" """));
                return r;
            }
            if (url == "https://mcp.example.com/.well-known/oauth-protected-resource")
            {
                return JsonResp(new
                {
                    resource = "https://mcp.example.com/mcp",
                    authorization_servers = new[] { "https://auth.example.com" },
                    scopes_supported = new[] { "mcp:read" },
                });
            }
            if (url == "https://auth.example.com/.well-known/oauth-authorization-server")
            {
                return JsonResp(new
                {
                    issuer = "https://auth.example.com",
                    authorization_endpoint = "https://auth.example.com/authorize",
                    token_endpoint = "https://auth.example.com/token",
                    registration_endpoint = "https://auth.example.com/register",
                    code_challenge_methods_supported = new[] { "S256" },
                });
            }
            if (url == "https://auth.example.com/register")
            {
                var body = await req.Content!.ReadAsStringAsync();
                body.ShouldContain("\"token_endpoint_auth_method\":\"none\"");
                body.ShouldContain("https://meshstead.example.com/api/oauth/mcp/callback");
                return JsonResp(new { client_id = "dyn-cid-123", client_secret = "dyn-sec-456" }, HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected request {req.Method} {url}");
        });

        var client = new McpOAuthClient(transport);
        var discovered = await client.DiscoverAsync(new Uri("https://mcp.example.com/mcp"), [], CancellationToken.None);

        discovered.AuthorizationServerIssuer.ShouldBe("https://auth.example.com");
        discovered.AuthorizationEndpoint.ShouldBe("https://auth.example.com/authorize");
        discovered.TokenEndpoint.ShouldBe("https://auth.example.com/token");
        discovered.RegistrationEndpoint.ShouldBe("https://auth.example.com/register");
        discovered.DefaultScopes.ShouldBe("mcp:read mcp:write");

        var reg = await client.RegisterClientAsync(
            new Uri(discovered.RegistrationEndpoint!),
            new Uri("https://meshstead.example.com/api/oauth/mcp/callback"),
            [],
            CancellationToken.None);
        reg.ClientId.ShouldBe("dyn-cid-123");
        reg.ClientSecret.ShouldBe("dyn-sec-456");
    }

    [Fact]
    public async Task rejects_mismatched_as_issuer_and_mismatched_prm_resource()
    {
        var issuerMismatchTransport = new StubTransport(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mcp.example.com/mcp")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (url == "https://mcp.example.com/.well-known/oauth-protected-resource")
                return Task.FromResult(JsonResp(new
                {
                    resource = "https://mcp.example.com/mcp",
                    authorization_servers = new[] { "https://auth.example.com" },
                }));
            if (url == "https://auth.example.com/.well-known/oauth-authorization-server")
                return Task.FromResult(JsonResp(new
                {
                    issuer = "https://evil-attacker.example.com",
                    authorization_endpoint = "https://auth.example.com/authorize",
                    token_endpoint = "https://auth.example.com/token",
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var ex = await Should.ThrowAsync<McpOAuthDiscoveryException>(() =>
            new McpOAuthClient(issuerMismatchTransport).DiscoverAsync(new Uri("https://mcp.example.com/mcp"), [], CancellationToken.None));
        ex.Message.ShouldContain("does not match");

        var resourceMismatchTransport = new StubTransport(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mcp.example.com/mcp")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (url == "https://mcp.example.com/.well-known/oauth-protected-resource")
                return Task.FromResult(JsonResp(new
                {
                    resource = "https://other.example.com/mcp",
                    authorization_servers = new[] { "https://auth.example.com" },
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var resEx = await Should.ThrowAsync<McpOAuthDiscoveryException>(() =>
            new McpOAuthClient(resourceMismatchTransport).DiscoverAsync(new Uri("https://mcp.example.com/mcp"), [], CancellationToken.None));
        resEx.Message.ShouldContain("does not match");
    }

    [Fact]
    public async Task exchanges_code_and_distinguishes_invalid_grant_from_5xx()
    {
        var transport = new StubTransport(async req =>
        {
            var form = await req.Content!.ReadAsStringAsync();
            if (form.Contains("grant_type=authorization_code"))
            {
                form.ShouldContain("code_verifier=ver-123");
                form.ShouldContain("resource=https%3A%2F%2Fmcp.example.com%2Fmcp");
                form.ShouldNotContain("client_secret");
                return JsonResp(new { access_token = "at-1", refresh_token = "rt-1", expires_in = 3600, scope = "mcp:read" });
            }
            if (form.Contains("refresh_token=bad-rt"))
                return JsonResp(new { error = "invalid_grant", error_description = "Token revoked" }, HttpStatusCode.BadRequest);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var client = new McpOAuthClient(transport);
        var tok = await client.ExchangeCodeAsync(
            new Uri("https://auth.example.com/token"),
            "cid-1",
            null,
            "code-1",
            new Uri("https://meshstead.example.com/api/oauth/mcp/callback"),
            "ver-123",
            "https://mcp.example.com/mcp",
            [],
            CancellationToken.None);
        tok.AccessToken.ShouldBe("at-1");
        tok.RefreshToken.ShouldBe("rt-1");

        var ig = await Should.ThrowAsync<McpOAuthExchangeException>(() =>
            client.RefreshTokenAsync(new Uri("https://auth.example.com/token"), "cid-1", null, "bad-rt", "https://mcp.example.com/mcp", [], CancellationToken.None));
        ig.IsInvalidGrant.ShouldBeTrue();

        var srv = await Should.ThrowAsync<McpOAuthExchangeException>(() =>
            client.RefreshTokenAsync(new Uri("https://auth.example.com/token"), "cid-1", null, "ok-rt", "https://mcp.example.com/mcp", [], CancellationToken.None));
        srv.IsInvalidGrant.ShouldBeFalse();
    }

    [Fact]
    public async Task http_401_does_not_trip_health_tracker_and_carries_status_code()
    {
        var transport = new StubTransport(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var health = new McpHealthTracker(new McpStdioOptions(), TimeProvider.System);
        var client = new McpHttpClient(transport, health);
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "oauth_srv",
            Name = "OAuth Server",
            Url = "https://mcp.example.com/mcp",
            AuthKind = McpAuthKind.OAuth,
            Enabled = true,
        };

        for (var i = 0; i < 4; i++)
        {
            var ex = await Should.ThrowAsync<McpClientException>(() =>
                client.CallToolAsync(server, "expired-token", [], "ping", "{}", CancellationToken.None));
            ex.StatusCode.ShouldBe(401);
        }

        health.GetServerHealth(new OrgId(server.OrgId), server.Slug).Status.ShouldBe(McpHealthStatus.Healthy);
    }

    [Fact]
    public async Task discovers_valid_https_revocation_endpoint_and_ignores_invalid_or_insecure_ones()
    {
        var validTransport = new StubTransport(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mcp.example.com/mcp")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (url == "https://mcp.example.com/.well-known/oauth-protected-resource")
                return Task.FromResult(JsonResp(new
                {
                    resource = "https://mcp.example.com/mcp",
                    authorization_servers = new[] { "https://auth.example.com" },
                }));
            if (url == "https://auth.example.com/.well-known/oauth-authorization-server")
                return Task.FromResult(JsonResp(new
                {
                    issuer = "https://auth.example.com",
                    authorization_endpoint = "https://auth.example.com/authorize",
                    token_endpoint = "https://auth.example.com/token",
                    revocation_endpoint = "https://auth.example.com/revoke",
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var validResult = await new McpOAuthClient(validTransport)
            .DiscoverAsync(new Uri("https://mcp.example.com/mcp"), [], CancellationToken.None);
        validResult.RevocationEndpoint.ShouldBe("https://auth.example.com/revoke");

        // Insecure http:// (non-loopback) revocation_endpoint is ignored silently instead of failing discovery
        var insecureTransport = new StubTransport(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mcp.example.com/mcp")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (url == "https://mcp.example.com/.well-known/oauth-protected-resource")
                return Task.FromResult(JsonResp(new
                {
                    resource = "https://mcp.example.com/mcp",
                    authorization_servers = new[] { "https://auth.example.com" },
                }));
            if (url == "https://auth.example.com/.well-known/oauth-authorization-server")
                return Task.FromResult(JsonResp(new
                {
                    issuer = "https://auth.example.com",
                    authorization_endpoint = "https://auth.example.com/authorize",
                    token_endpoint = "https://auth.example.com/token",
                    revocation_endpoint = "http://auth.example.com/revoke",
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var insecureResult = await new McpOAuthClient(insecureTransport)
            .DiscoverAsync(new Uri("https://mcp.example.com/mcp"), [], CancellationToken.None);
        insecureResult.RevocationEndpoint.ShouldBeNull();

        // Malformed revocation_endpoint is ignored silently
        var badUrlTransport = new StubTransport(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mcp.example.com/mcp")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (url == "https://mcp.example.com/.well-known/oauth-protected-resource")
                return Task.FromResult(JsonResp(new
                {
                    resource = "https://mcp.example.com/mcp",
                    authorization_servers = new[] { "https://auth.example.com" },
                }));
            if (url == "https://auth.example.com/.well-known/oauth-authorization-server")
                return Task.FromResult(JsonResp(new
                {
                    issuer = "https://auth.example.com",
                    authorization_endpoint = "https://auth.example.com/authorize",
                    token_endpoint = "https://auth.example.com/token",
                    revocation_endpoint = "not a valid url",
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var badUrlResult = await new McpOAuthClient(badUrlTransport)
            .DiscoverAsync(new Uri("https://mcp.example.com/mcp"), [], CancellationToken.None);
        badUrlResult.RevocationEndpoint.ShouldBeNull();
    }

    [Fact]
    public async Task revoke_token_sends_rfc7009_form_and_classifies_outcomes()
    {
        string? capturedForm = null;
        HttpMethod? capturedMethod = null;
        var okTransport = new StubTransport(async req =>
        {
            capturedMethod = req.Method;
            capturedForm = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var outcome = await new McpOAuthClient(okTransport).RevokeTokenAsync(
            new Uri("https://auth.example.com/revoke"),
            "cid-1",
            "csec-1",
            "rt-secret-123",
            "refresh_token",
            [],
            CancellationToken.None);
        outcome.ShouldBe(OAuthRevocationOutcome.Revoked);
        capturedMethod.ShouldBe(HttpMethod.Post);
        capturedForm.ShouldNotBeNull();
        capturedForm!.ShouldContain("token=rt-secret-123");
        capturedForm.ShouldContain("token_type_hint=refresh_token");
        capturedForm.ShouldContain("client_id=cid-1");
        capturedForm.ShouldContain("client_secret=csec-1");

        // Permanent failures: 400, 401, 403, 404, 405, 422, 501
        foreach (var status in new[]
        {
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden,
            HttpStatusCode.NotFound,
            HttpStatusCode.MethodNotAllowed,
            HttpStatusCode.UnprocessableEntity,
            HttpStatusCode.NotImplemented,
        })
        {
            var permTransport = new StubTransport(_ => Task.FromResult(new HttpResponseMessage(status)));
            var perm = await new McpOAuthClient(permTransport).RevokeTokenAsync(
                new Uri("https://auth.example.com/revoke"), "cid", null, "tok", "access_token", [], CancellationToken.None);
            perm.ShouldBe(OAuthRevocationOutcome.PermanentFailure, $"Expected PermanentFailure for HTTP {(int)status}");
        }

        // Transient failures: 408, 429, 500, 503, HttpRequestException
        foreach (var status in new[]
        {
            HttpStatusCode.RequestTimeout,
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.InternalServerError,
            HttpStatusCode.ServiceUnavailable,
        })
        {
            var transTransport = new StubTransport(_ => Task.FromResult(new HttpResponseMessage(status)));
            var ex = await Should.ThrowAsync<OAuthRevocationTransientException>(() =>
                new McpOAuthClient(transTransport).RevokeTokenAsync(
                    new Uri("https://auth.example.com/revoke"), "cid", "csec-never-leak", "tok-never-leak", null, [], CancellationToken.None));
            ex.Message.ShouldNotContain("tok-never-leak");
            ex.Message.ShouldNotContain("csec-never-leak");
        }

        var netTransport = new StubTransport(_ => throw new HttpRequestException("dns failed"));
        await Should.ThrowAsync<OAuthRevocationTransientException>(() =>
            new McpOAuthClient(netTransport).RevokeTokenAsync(
                new Uri("https://auth.example.com/revoke"), "cid", null, "tok", null, [], CancellationToken.None));

        // SSRF FetchRefusedException -> PermanentFailure (never throws or leaks)
        var ssrfTransport = new StubTransport(_ => throw new FetchRefusedException("169.254.169.254 is blocked", FetchRefusal.Local));
        var ssrfOutcome = await new McpOAuthClient(ssrfTransport).RevokeTokenAsync(
            new Uri("https://auth.example.com/revoke"), "cid", null, "tok", null, [], CancellationToken.None);
        ssrfOutcome.ShouldBe(OAuthRevocationOutcome.PermanentFailure);
    }
}
