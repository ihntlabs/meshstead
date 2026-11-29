using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Meshstead.Web.Auth;

/// <summary>
/// The one limit every password route shares: 10 tries a minute from one client address (the peer's, or the one a known proxy
/// forwarded), in a fixed window with no queue, so a guesser gets ten guesses a minute whichever route they use. A request with no
/// address is limited in one shared partition rather than let through. Over the limit the answer is the titled 429.
/// </summary>
public static class PasswordRateLimit
{
    public const string Policy = "password";

    public const int PermitsPerMinute = 10;

    /// <summary>The partition of every request whose connection has no remote address.</summary>
    private const string NoAddress = "no-address";

    public static IServiceCollection Add(IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(Policy, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? NoAddress,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = PermitsPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
            o.OnRejected = (rejected, _) => new ValueTask(Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: SignInRules.TooManyTitle)
                .ExecuteAsync(rejected.HttpContext));
        });
}
