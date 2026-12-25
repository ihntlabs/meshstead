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
    bool? EmailVerified,
    string? Name,
    string? PreferredUsername,
    IReadOnlyList<string>? Groups = null,
    DateTimeOffset? AuthTime = null);

/// <summary>Exception thrown when an OIDC ID token fails cryptographic or claim validation.</summary>
public class OidcTokenValidationException(string message) : Exception(message);

/// <summary>Exception thrown specifically when signature verification or JWK lookup fails (eligible for JWKS refresh retry).</summary>
public sealed class OidcSignatureValidationException(string message) : OidcTokenValidationException(message);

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
        bool? emailVerified = payload.TryGetProperty("email_verified", out var ev)
            ? ev.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when string.Equals(ev.GetString(), "true", StringComparison.OrdinalIgnoreCase) => true,
                JsonValueKind.String when string.Equals(ev.GetString(), "false", StringComparison.OrdinalIgnoreCase) => false,
                _ => null,
            }
            : null;
        var name = GetOptionalString(payload, "name");
        var preferredUsername = GetOptionalString(payload, "preferred_username");
        var groups = GetOptionalStringList(payload, "groups");
        var authTime = GetOptionalUnixTimestamp(payload, "auth_time");

        return new OidcIdTokenClaims(sub, iss!, email, emailVerified, name, preferredUsername, groups, authTime);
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
            .Where(k => k.Alg is null || string.Equals(k.Alg, alg, StringComparison.Ordinal))
            .Where(k => kid is null || string.Equals(k.Kid, kid, StringComparison.Ordinal))
            .ToList();

        if (candidates.Count == 0)
            throw new OidcSignatureValidationException($"No matching {expectedKty} signing key found in JWKS.");

        foreach (var jwk in candidates)
        {
            if (TryVerifyWithKey(alg, signingInput, signature, jwk))
                return;
        }

        throw new OidcSignatureValidationException("ID token signature verification failed.");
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
                "ES256" => VerifyEcdsa(signingInput, signature, jwk, "P-256", ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256),
                "ES384" => VerifyEcdsa(signingInput, signature, jwk, "P-384", ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384),
                "ES512" => VerifyEcdsa(signingInput, signature, jwk, "P-521", ECCurve.NamedCurves.nistP521, HashAlgorithmName.SHA512),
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

    private static bool VerifyEcdsa(byte[] signingInput, byte[] signature, OidcJwk jwk, string expectedCrv, ECCurve curve, HashAlgorithmName hash)
    {
        if (!string.Equals(jwk.Crv, expectedCrv, StringComparison.Ordinal)
            || string.IsNullOrEmpty(jwk.X)
            || string.IsNullOrEmpty(jwk.Y))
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

        bool matched;
        if (aud.ValueKind == JsonValueKind.String)
        {
            matched = string.Equals(aud.GetString(), expectedAudience, StringComparison.Ordinal);
        }
        else if (aud.ValueKind == JsonValueKind.Array)
        {
            matched = false;
            foreach (var item in aud.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && string.Equals(item.GetString(), expectedAudience, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }
        }
        else
        {
            return false;
        }

        if (!matched)
            return false;

        // OIDC Core 3.1.3.7: whenever azp is present, it must equal client_id.
        if (GetOptionalString(payload, "azp") is { } azp)
            return string.Equals(azp, expectedAudience, StringComparison.Ordinal);

        return true;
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

    private static IReadOnlyList<string>? GetOptionalStringList(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.String)
        {
            var val = el.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : [val.Trim()];
        }
        if (el.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
                list.Add(s.Trim());
        }
        return list.Count > 0 ? list : null;
    }

    private static DateTimeOffset? GetOptionalUnixTimestamp(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number)
            return null;
        if (!el.TryGetInt64(out var seconds))
            return null;
        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }
}
