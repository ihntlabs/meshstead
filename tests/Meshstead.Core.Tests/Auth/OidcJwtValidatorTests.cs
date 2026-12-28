using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.Auth;
using Shouldly;

namespace Meshstead.Core.Tests.Auth;

public class OidcJwtValidatorTests
{
    private const string Issuer = "https://idp.example.com";
    private const string ClientId = "meshstead-client";
    private const string Nonce = "test-nonce-123";

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeProvider Clock = new FixedTimeProvider(Now);

    [Theory]
    [InlineData("RS256")]
    [InlineData("RS384")]
    [InlineData("RS512")]
    public void validates_rsa_signed_id_token(string alg)
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-key-1", alg);
        var token = SignRsaJwt(rsa, "rsa-key-1", alg, DefaultClaims());

        var claims = OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, Nonce, Clock);

        claims.Subject.ShouldBe("user-42");
        claims.Issuer.ShouldBe(Issuer);
        claims.Email.ShouldBe("alice@example.com");
        claims.EmailVerified.ShouldBe(true);
        claims.Name.ShouldBe("Alice");
    }

    [Theory]
    [InlineData("ES256")]
    [InlineData("ES384")]
    [InlineData("ES512")]
    public void validates_ecdsa_signed_id_token(string alg)
    {
        var curve = alg switch
        {
            "ES256" => ECCurve.NamedCurves.nistP256,
            "ES384" => ECCurve.NamedCurves.nistP384,
            _ => ECCurve.NamedCurves.nistP521,
        };
        using var ecdsa = ECDsa.Create(curve);
        var jwk = ExportEcJwk(ecdsa, "ec-key-1", alg);
        var token = SignEcJwt(ecdsa, "ec-key-1", alg, DefaultClaims());

        var claims = OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, Nonce, Clock);

        claims.Subject.ShouldBe("user-42");
        claims.Email.ShouldBe("alice@example.com");
    }

    [Fact]
    public void rejects_tampered_payload()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", DefaultClaims());

        var parts = token.Split('.');
        var tamperedPayload = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            iss = Issuer,
            aud = ClientId,
            sub = "admin-override",
            exp = Now.AddMinutes(5).ToUnixTimeSeconds(),
            nonce = Nonce,
        })));
        var tampered = $"{parts[0]}.{tamperedPayload}.{parts[2]}";

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(tampered, [jwk], Issuer, ClientId, Nonce, Clock));
    }

    [Fact]
    public void rejects_expired_token()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var claims = DefaultClaims();
        claims["exp"] = Now.AddMinutes(-5).ToUnixTimeSeconds();
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", claims);

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, Nonce, Clock))
            .Message.ShouldContain("expired");
    }

    [Fact]
    public void rejects_future_nbf()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var claims = DefaultClaims();
        claims["nbf"] = Now.AddMinutes(5).ToUnixTimeSeconds();
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", claims);

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, Nonce, Clock))
            .Message.ShouldContain("nbf");
    }

    [Fact]
    public void rejects_wrong_nonce()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", DefaultClaims());

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, "wrong-nonce", Clock))
            .Message.ShouldContain("nonce");
    }

    [Fact]
    public void rejects_wrong_issuer()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", DefaultClaims());

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], "https://other.example.com", ClientId, Nonce, Clock))
            .Message.ShouldContain("issuer");
    }

    [Fact]
    public void rejects_wrong_audience_and_accepts_array_audience()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", DefaultClaims());

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, "other-client", Nonce, Clock))
            .Message.ShouldContain("audience");

        var multiAudClaims = DefaultClaims();
        multiAudClaims["aud"] = new[] { "other", ClientId };
        multiAudClaims["azp"] = ClientId;
        var multiToken = SignRsaJwt(rsa, "rsa-1", "RS256", multiAudClaims);

        var parsed = OidcJwtValidator.ValidateIdToken(multiToken, [jwk], Issuer, ClientId, Nonce, Clock);
        parsed.Subject.ShouldBe("user-42");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("HS256")]
    public void rejects_unsupported_algorithms(string alg)
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var header = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg, typ = "JWT" })));
        var payload = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(DefaultClaims())));
        var token = $"{header}.{payload}.";

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, Nonce, Clock));
    }

    [Fact]
    public void pkce_s256_matches_rfc_7636_vector()
    {
        // RFC 7636 Appendix B test vector
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string expectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        PkceHelper.ComputeS256Challenge(verifier).ShouldBe(expectedChallenge);
        PkceHelper.GenerateCodeVerifier().Length.ShouldBeGreaterThanOrEqualTo(43);
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/tenant/v2.0", true)]
    [InlineData("https://accounts.google.com", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://127.0.0.1:9000/issuer", true)]
    [InlineData("http://idp.example.com", false)]
    [InlineData("ftp://idp.example.com", false)]
    [InlineData("https://user:pass@idp.example.com", false)]
    [InlineData("https://idp.example.com#frag", false)]
    public void endpoint_url_enforces_https_except_loopback(string url, bool expected)
    {
        OidcClient.IsValidEndpointUrl(url, out _).ShouldBe(expected);
    }

    [Theory]
    [InlineData("https://idp.example.com", true)]
    [InlineData("https://login.microsoftonline.com/tenant/v2.0", true)]
    [InlineData("https://idp.example.com?foo=bar", false)]
    [InlineData("http://127.0.0.1:9000", true)]
    public void issuer_url_rejects_query_strings(string url, bool expected)
    {
        OidcClient.IsValidIssuerUrl(url, out _).ShouldBe(expected);
    }

    [Fact]
    public void rejects_jwk_alg_mismatch_and_ec_crv_mismatch()
    {
        using var rsa = RSA.Create(2048);
        var rsaJwkWrongAlg = ExportRsaJwk(rsa, "rsa-1", "RS384");
        var rsaToken = SignRsaJwt(rsa, "rsa-1", "RS256", DefaultClaims());

        Should.Throw<OidcSignatureValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(rsaToken, [rsaJwkWrongAlg], Issuer, ClientId, Nonce, Clock));

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecJwkWrongCrv = ExportEcJwk(ecdsa, "ec-1", "ES256") with { Crv = "P-384" };
        var ecToken = SignEcJwt(ecdsa, "ec-1", "ES256", DefaultClaims());

        Should.Throw<OidcSignatureValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(ecToken, [ecJwkWrongCrv], Issuer, ClientId, Nonce, Clock));
    }

    [Fact]
    public void rejects_single_audience_with_mismatched_azp()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");
        var claims = DefaultClaims();
        claims["azp"] = "other-client";
        var token = SignRsaJwt(rsa, "rsa-1", "RS256", claims);

        Should.Throw<OidcTokenValidationException>(() =>
            OidcJwtValidator.ValidateIdToken(token, [jwk], Issuer, ClientId, Nonce, Clock))
            .Message.ShouldContain("audience");
    }

    [Fact]
    public void tracks_explicit_false_vs_missing_email_verified()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");

        var falseClaims = DefaultClaims();
        falseClaims["email_verified"] = false;
        var falseToken = SignRsaJwt(rsa, "rsa-1", "RS256", falseClaims);
        OidcJwtValidator.ValidateIdToken(falseToken, [jwk], Issuer, ClientId, Nonce, Clock)
            .EmailVerified.ShouldBe(false);

        var omittedClaims = DefaultClaims();
        omittedClaims.Remove("email_verified");
        var omittedToken = SignRsaJwt(rsa, "rsa-1", "RS256", omittedClaims);
        OidcJwtValidator.ValidateIdToken(omittedToken, [jwk], Issuer, ClientId, Nonce, Clock)
            .EmailVerified.ShouldBeNull();

        var stringTrueClaims = DefaultClaims();
        stringTrueClaims["email_verified"] = "true";
        OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", stringTrueClaims), [jwk], Issuer, ClientId, Nonce, Clock)
            .EmailVerified.ShouldBe(true);

        var stringFalseClaims = DefaultClaims();
        stringFalseClaims["email_verified"] = "FALSE";
        OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", stringFalseClaims), [jwk], Issuer, ClientId, Nonce, Clock)
            .EmailVerified.ShouldBe(false);

        var invalidStringClaims = DefaultClaims();
        invalidStringClaims["email_verified"] = "yes";
        OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", invalidStringClaims), [jwk], Issuer, ClientId, Nonce, Clock)
            .EmailVerified.ShouldBeNull();
    }

    [Fact]
    public void parses_groups_claim_distinguishing_omitted_empty_and_populated()
    {
        using var rsa = RSA.Create(2048);
        var jwk = ExportRsaJwk(rsa, "rsa-1", "RS256");

        var omittedClaims = DefaultClaims();
        OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", omittedClaims), [jwk], Issuer, ClientId, Nonce, Clock)
            .Groups.ShouldBeNull();

        var emptyArrayClaims = DefaultClaims();
        emptyArrayClaims["groups"] = Array.Empty<string>();
        var emptyArrayGroups = OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", emptyArrayClaims), [jwk], Issuer, ClientId, Nonce, Clock).Groups;
        emptyArrayGroups.ShouldNotBeNull();
        emptyArrayGroups.ShouldBeEmpty();

        var emptyStringClaims = DefaultClaims();
        emptyStringClaims["groups"] = "   ";
        var emptyStringGroups = OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", emptyStringClaims), [jwk], Issuer, ClientId, Nonce, Clock).Groups;
        emptyStringGroups.ShouldNotBeNull();
        emptyStringGroups.ShouldBeEmpty();

        var populatedClaims = DefaultClaims();
        populatedClaims["groups"] = new[] { " eng ", "", "ops" };
        var populatedGroups = OidcJwtValidator.ValidateIdToken(SignRsaJwt(rsa, "rsa-1", "RS256", populatedClaims), [jwk], Issuer, ClientId, Nonce, Clock).Groups;
        populatedGroups.ShouldNotBeNull();
        populatedGroups.ShouldBe(["eng", "ops"]);
    }

    [Fact]
    public async Task discover_async_rejects_mismatched_issuer_in_discovery_document()
    {
        var handler = new StubDiscoveryHandler("""
            {
              "issuer": "https://evil.example.com",
              "authorization_endpoint": "https://idp.example.com/authorize",
              "token_endpoint": "https://idp.example.com/token",
              "jwks_uri": "https://idp.example.com/jwks"
            }
            """);
        var client = new OidcClient(() => new HttpClient(handler), Clock);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            client.DiscoverAsync("https://idp.example.com", forceRefresh: true));
    }

    private sealed class StubDiscoveryHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private static Dictionary<string, object> DefaultClaims() => new()
    {
        ["iss"] = Issuer,
        ["aud"] = ClientId,
        ["sub"] = "user-42",
        ["email"] = "alice@example.com",
        ["email_verified"] = true,
        ["name"] = "Alice",
        ["nonce"] = Nonce,
        ["iat"] = Now.ToUnixTimeSeconds(),
        ["exp"] = Now.AddMinutes(10).ToUnixTimeSeconds(),
    };

    private static OidcJwk ExportRsaJwk(RSA rsa, string kid, string alg)
    {
        var p = rsa.ExportParameters(false);
        return new OidcJwk("RSA", kid, "sig", alg,
            PkceHelper.Base64UrlEncode(p.Modulus!),
            PkceHelper.Base64UrlEncode(p.Exponent!),
            null, null, null);
    }

    private static OidcJwk ExportEcJwk(ECDsa ecdsa, string kid, string alg)
    {
        var p = ecdsa.ExportParameters(false);
        var crv = alg switch { "ES256" => "P-256", "ES384" => "P-384", _ => "P-521" };
        return new OidcJwk("EC", kid, "sig", alg,
            null, null, crv,
            PkceHelper.Base64UrlEncode(p.Q.X!),
            PkceHelper.Base64UrlEncode(p.Q.Y!));
    }

    private static string SignRsaJwt(RSA rsa, string kid, string alg, Dictionary<string, object> claims)
    {
        var hash = alg switch
        {
            "RS256" => HashAlgorithmName.SHA256,
            "RS384" => HashAlgorithmName.SHA384,
            _ => HashAlgorithmName.SHA512,
        };
        var header = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg, kid, typ = "JWT" })));
        var payload = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(claims)));
        var input = Encoding.ASCII.GetBytes($"{header}.{payload}");
        var sig = rsa.SignData(input, hash, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{PkceHelper.Base64UrlEncode(sig)}";
    }

    private static string SignEcJwt(ECDsa ecdsa, string kid, string alg, Dictionary<string, object> claims)
    {
        var hash = alg switch
        {
            "ES256" => HashAlgorithmName.SHA256,
            "ES384" => HashAlgorithmName.SHA384,
            _ => HashAlgorithmName.SHA512,
        };
        var header = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg, kid, typ = "JWT" })));
        var payload = PkceHelper.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(claims)));
        var input = Encoding.ASCII.GetBytes($"{header}.{payload}");
        var sig = ecdsa.SignData(input, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{payload}.{PkceHelper.Base64UrlEncode(sig)}";
    }
}
