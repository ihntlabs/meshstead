using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Meshstead.Auth;

/// <summary>A JSON Web Key (JWK) parsed from an OIDC provider's JWKS endpoint.</summary>
public sealed record OidcJwk(
    string Kty,
    string? Kid,
    string? Use,
    string? Alg,
    string? N,
    string? E,
    string? Crv,
    string? X,
    string? Y);

/// <summary>Validated claims extracted from an OIDC ID token.</summary>
public sealed record OidcIdTokenClaims(
    string Subject,
    string Issuer,
    string? Email,
    bool EmailVerified,
    string? Name,
    string? PreferredUsername);

/// <summary>Exception thrown when an OIDC ID token fails cryptographic or claim validation.</summary>
public sealed class OidcTokenValidationException(string message) : Exception(message);

/// <summary>
/// Pure .NET cryptographic JWT ID-token validator supporting RS256/RS384/RS512 and ES256/ES384/ES512
/// via <see cref="System.Security.Cryptography"/> with zero external NuGet dependencies.
/// </summary>
public static class OidcJwtValidator
{
    private static readonly TimeSpan DefaultClockSkew = TimeSpan.FromSeconds(60);

    public static OidcIdTokenClaims ValidateIdToken(
        string idToken,
        IReadOnlyList<OidcJwk> jwks,
        string expectedIssuer,
        string expectedAudience,
        string? expectedNonce,
        TimeProvider? clock = null,
        TimeSpan? clockSkew = null)
    {
        if (string.IsNullOrWhiteSpace(idToken))
            throw new OidcTokenValidationException("ID token is empty.");

        var parts = idToken.Split('.');
        if (parts.Length != 3)
            throw new OidcTokenValidationException("ID token must have 3 JWT segments.");

        byte[] headerBytes, payloadBytes, signatureBytes;
        try
        {
            headerBytes = PkceHelper.Base64UrlDecode(parts[0]);
            payloadBytes = PkceHelper.Base64UrlDecode(parts[1]);
            signatureBytes = PkceHelper.Base64UrlDecode(parts[2]);
        }
        catch (FormatException)
        {
            throw new OidcTokenValidationException("ID token contains invalid base64url encoding.");
        }

        using var headerDoc = ParseJson(headerBytes, "header");
        var header = headerDoc.RootElement;
        if (header.ValueKind != JsonValueKind.Object)
            throw new OidcTokenValidationException("ID token header is not a JSON object.");

        var alg = GetOptionalString(header, "alg");
        var kid = GetOptionalString(header, "kid");

        if (string.IsNullOrEmpty(alg) || !IsSupportedAlgorithm(alg))
            throw new OidcTokenValidationException($"Unsupported or missing JWT signing algorithm '{alg}'.");

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        VerifySignature(alg, kid, signingInput, signatureBytes, jwks);

        using var payloadDoc = ParseJson(payloadBytes, "payload");
        var payload = payloadDoc.RootElement;
        if (payload.ValueKind != JsonValueKind.Object)
            throw new OidcTokenValidationException("ID token payload is not a JSON object.");

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var skew = clockSkew ?? DefaultClockSkew;

        var iss = GetOptionalString(payload, "iss");
        if (!string.Equals(iss, expectedIssuer, StringComparison.Ordinal))
            throw new OidcTokenValidationException("ID token issuer does not match expected issuer.");

        if (!MatchesAudience(payload, expectedAudience))
            throw new OidcTokenValidationException("ID token audience does not match client_id.");

        var exp = GetOptionalUnixTimestamp(payload, "exp")
            ?? throw new OidcTokenValidationException("ID token is missing 'exp' claim.");
        if (exp <= now - skew)
            throw new OidcTokenValidationException("ID token has expired.");

        if (GetOptionalUnixTimestamp(payload, "nbf") is { } nbf && nbf > now + skew)
            throw new OidcTokenValidationException("ID token is not yet valid ('nbf').");

        if (expectedNonce is not null)
        {
            var nonce = GetOptionalString(payload, "nonce");
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(nonce ?? ""),
                    Encoding.UTF8.GetBytes(expectedNonce)))
                throw new OidcTokenValidationException("ID token nonce does not match.");
        }

        var sub = GetOptionalString(payload, "sub");
        if (string.IsNullOrWhiteSpace(sub))
            throw new OidcTokenValidationException("ID token is missing 'sub' claim.");

        var email = GetOptionalString(payload, "email");
        var emailVerified = payload.TryGetProperty("email_verified", out var ev) && ev.ValueKind == JsonValueKind.True;
        var name = GetOptionalString(payload, "name");
        var preferredUsername = GetOptionalString(payload, "preferred_username");

        return new OidcIdTokenClaims(sub, iss!, email, emailVerified, name, preferredUsername);
    }

    private static bool IsSupportedAlgorithm(string alg) => alg is
        "RS256" or "RS384" or "RS512" or
        "ES256" or "ES384" or "ES512";

    private static void VerifySignature(
        string alg,
        string? kid,
        byte[] signingInput,
        byte[] signature,
        IReadOnlyList<OidcJwk> jwks)
    {
        var expectedKty = alg.StartsWith("RS", StringComparison.Ordinal) ? "RSA" : "EC";
        var candidates = jwks
            .Where(k => string.Equals(k.Kty, expectedKty, StringComparison.Ordinal))
            .Where(k => k.Use is null || string.Equals(k.Use, "sig", StringComparison.Ordinal))
            .Where(k => kid is null || string.Equals(k.Kid, kid, StringComparison.Ordinal))
            .ToList();

        if (candidates.Count == 0)
            throw new OidcTokenValidationException($"No matching {expectedKty} signing key found in JWKS.");

        foreach (var jwk in candidates)
        {
            if (TryVerifyWithKey(alg, signingInput, signature, jwk))
                return;
        }

        throw new OidcTokenValidationException("ID token signature verification failed.");
    }

    private static bool TryVerifyWithKey(string alg, byte[] signingInput, byte[] signature, OidcJwk jwk)
    {
        try
        {
            return alg switch
            {
                "RS256" => VerifyRsa(signingInput, signature, jwk, HashAlgorithmName.SHA256),
                "RS384" => VerifyRsa(signingInput, signature, jwk, HashAlgorithmName.SHA384),
                "RS512" => VerifyRsa(signingInput, signature, jwk, HashAlgorithmName.SHA512),
                "ES256" => VerifyEcdsa(signingInput, signature, jwk, ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256),
                "ES384" => VerifyEcdsa(signingInput, signature, jwk, ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384),
                "ES512" => VerifyEcdsa(signingInput, signature, jwk, ECCurve.NamedCurves.nistP521, HashAlgorithmName.SHA512),
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyRsa(byte[] signingInput, byte[] signature, OidcJwk jwk, HashAlgorithmName hash)
    {
        if (string.IsNullOrEmpty(jwk.N) || string.IsNullOrEmpty(jwk.E))
            return false;

        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = PkceHelper.Base64UrlDecode(jwk.N),
            Exponent = PkceHelper.Base64UrlDecode(jwk.E),
        });
        return rsa.VerifyData(signingInput, signature, hash, RSASignaturePadding.Pkcs1);
    }

    private static bool VerifyEcdsa(byte[] signingInput, byte[] signature, OidcJwk jwk, ECCurve curve, HashAlgorithmName hash)
    {
        if (string.IsNullOrEmpty(jwk.X) || string.IsNullOrEmpty(jwk.Y))
            return false;

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportParameters(new ECParameters
        {
            Curve = curve,
            Q = new ECPoint
            {
                X = PkceHelper.Base64UrlDecode(jwk.X),
                Y = PkceHelper.Base64UrlDecode(jwk.Y),
            },
        });
        return ecdsa.VerifyData(signingInput, signature, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool MatchesAudience(JsonElement payload, string expectedAudience)
    {
        if (!payload.TryGetProperty("aud", out var aud))
            return false;

        if (aud.ValueKind == JsonValueKind.String)
            return string.Equals(aud.GetString(), expectedAudience, StringComparison.Ordinal);

        if (aud.ValueKind == JsonValueKind.Array)
        {
            var matched = false;
            var count = 0;
            foreach (var item in aud.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    count++;
                    if (string.Equals(item.GetString(), expectedAudience, StringComparison.Ordinal))
                        matched = true;
                }
            }

            if (!matched)
                return false;

            // OIDC Core 3.1.3.7: if multiple audiences, azp (if present) should match client_id.
            if (count > 1 && GetOptionalString(payload, "azp") is { } azp)
                return string.Equals(azp, expectedAudience, StringComparison.Ordinal);

            return true;
        }

        return false;
    }

    private static JsonDocument ParseJson(byte[] utf8Bytes, string partName)
    {
        try
        {
            return JsonDocument.Parse(utf8Bytes);
        }
        catch (JsonException)
        {
            throw new OidcTokenValidationException($"ID token {partName} is not valid JSON.");
        }
    }

    private static string? GetOptionalString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static DateTimeOffset? GetOptionalUnixTimestamp(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number)
            return null;
        if (!el.TryGetInt64(out var seconds))
            return null;
        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }
}
