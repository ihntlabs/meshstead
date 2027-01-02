using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Meshstead.Web.Auth;

/// <summary>
/// Encrypted payload carried by the short-lived <c>meshstead.2fa</c> challenge cookie between
/// password verification and <c>POST /api/auth/totp/verify</c>.
/// </summary>
public sealed record TwoFactorChallengePayload(
    Guid ChallengeId,
    Guid PersonId,
    string SecurityStamp,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    bool IsRecoveryReset = false);

/// <summary>
/// Issues, reads, and clears the 5-minute path-scoped (<c>/api/auth/totp</c>) pre-auth 2FA challenge cookie.
/// </summary>
public static class TwoFactorChallengeCookie
{
    public const string CookieName = "meshstead.2fa";
    public const string CookiePath = "/api/auth/totp";
    public const string Purpose = "Meshstead.Auth.TwoFactorChallenge.v1";

    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(1);

    public static void Issue(
        HttpContext context,
        IDataProtectionProvider dataProtection,
        Guid personId,
        string securityStamp,
        DateTimeOffset now,
        bool isRecoveryReset = false)
    {
        var payload = new TwoFactorChallengePayload(
            Guid.NewGuid(),
            personId,
            securityStamp,
            now,
            now + ChallengeLifetime,
            isRecoveryReset);

        var protector = dataProtection.CreateProtector(Purpose);
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var token = Base64Url.EncodeToString(protector.Protect(json));

        context.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = CookiePath,
            IsEssential = true,
            MaxAge = ChallengeLifetime,
        });
    }

    public static void Clear(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = CookiePath,
            IsEssential = true,
        });

    public static bool TryRead(
        HttpContext context,
        IDataProtectionProvider dataProtection,
        DateTimeOffset now,
        out TwoFactorChallengePayload? payload)
    {
        payload = null;
        if (!context.Request.Cookies.TryGetValue(CookieName, out var token) || string.IsNullOrWhiteSpace(token))
            return false;

        byte[] protectedBytes;
        try
        {
            protectedBytes = Base64Url.DecodeFromChars(token);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] plainBytes;
        try
        {
            plainBytes = dataProtection.CreateProtector(Purpose).Unprotect(protectedBytes);
        }
        catch (CryptographicException)
        {
            return false;
        }

        TwoFactorChallengePayload? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<TwoFactorChallengePayload>(plainBytes);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed is null
            || parsed.ChallengeId == Guid.Empty
            || parsed.PersonId == Guid.Empty
            || now >= parsed.ExpiresAt
            || parsed.IssuedAt > now + MaxFutureSkew)
        {
            return false;
        }

        payload = parsed;
        return true;
    }

    public static bool SecurityStampMatches(string? currentStamp, string? challengeStamp)
    {
        if (currentStamp is null || challengeStamp is null)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(currentStamp),
            Encoding.UTF8.GetBytes(challengeStamp));
    }
}
