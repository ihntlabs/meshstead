using System.Security.Cryptography;
using System.Text;
using Meshstead.Sandbox.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// Every request but <c>GET /health</c> needs <c>Authorization: Bearer &lt;token&gt;</c>. A wrong or missing token is a
/// 401 with an empty body, before routing reaches an endpoint, so nothing is bound, validated or run for it.
/// </summary>
static class TokenAuth
{
    public static void UseSandboxToken(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<IOptions<SandboxSettings>>();
        app.Use(async (context, next) =>
        {
            if (IsHealth(context.Request) || Matches(context.Request.Headers.Authorization, settings.Value.Token))
            {
                await next(context);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        });
    }

    private static bool IsHealth(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && request.Path.Equals("/health", StringComparison.Ordinal);

    private static bool Matches(Microsoft.Extensions.Primitives.StringValues header, string token)
    {
        const string scheme = "Bearer ";
        if (header.Count != 1 || header[0] is not { } value || !value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        // Hashing first makes both sides the same length, so the comparison's time says nothing about the token's length.
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(value[scheme.Length..]));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }
}
