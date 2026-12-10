using System.Security.Cryptography;
using System.Text;
using Marten;
using Meshstead.Connections;
using Meshstead.Web.Auth.Oidc;
using Npgsql;

namespace Meshstead.Web.OAuth;

internal static class OAuthHelpers
{
    public const string CorrelationCookieName = "meshstead.oauth.corr";
    public static readonly TimeSpan FlowStateTtl = TimeSpan.FromMinutes(10);

    public static string CallbackUrl(PublicUrl publicUrl, OAuthAppDescriptor descriptor) =>
        new Uri(publicUrl.Value, descriptor.CallbackPath).ToString();

    public static void SetCorrelationCookie(HttpContext httpContext, string correlationToken, DateTimeOffset expiresAt)
    {
        httpContext.Response.Cookies.Append(CorrelationCookieName, correlationToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
            Path = "/api/oauth",
            Expires = expiresAt,
            IsEssential = true,
        });
    }

    public static bool VerifyAndClearCorrelationCookie(HttpContext httpContext, string expectedToken)
    {
        var hasCookie = httpContext.Request.Cookies.TryGetValue(CorrelationCookieName, out var actual);
        httpContext.Response.Cookies.Delete(CorrelationCookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
            Path = "/api/oauth",
        });

        if (!hasCookie || string.IsNullOrEmpty(actual) || string.IsNullOrEmpty(expectedToken))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(actual),
            Encoding.UTF8.GetBytes(expectedToken));
    }

    public static async Task<bool> ConsumeFlowStateAsync(
        IDocumentStore store,
        string stateId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var cmd = new NpgsqlCommand($$"""
            delete from {{store.Options.DatabaseSchemaName}}.mt_doc_oauthconnectflowstate
            where id = @id and (data->>'ExpiresAt')::timestamptz > @now
            """);
        cmd.Parameters.AddWithValue("id", stateId);
        cmd.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await session.ExecuteAsync(cmd, ct) == 1;
    }

    public static string AppendQuery(string basePath, string key, string value)
    {
        var sep = basePath.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{basePath}{sep}{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
    }

    public static string SafeReturnUrl(string? raw, string fallback) =>
        OidcHelpers.IsSafeLocalReturnUrl(raw) ? raw! : fallback;
}
