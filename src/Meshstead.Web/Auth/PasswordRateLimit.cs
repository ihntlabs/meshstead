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
    public const string InvitePolicy = "invite";
    public const string ApiV1Policy = "api-v1";
    public const string WebhookPolicy = "webhook";
    public const string NodePairPolicy = "node-pair";
    public const string DataExportPolicy = "data-export";

    public const int PermitsPerMinute = 10;
    public const int InvitePermitsPerMinute = 120;
    public const int ApiV1PermitsPerMinute = 120;
    public const int WebhookPermitsPerMinute = 120;
    public const int NodePairPermitsPerMinute = 10;
    public const int DataExportPermitsPerMinute = 5;

    /// <summary>The partition of every request whose connection has no remote address.</summary>
    private const string NoAddress = "no-address";

    public static IServiceCollection Add(IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(Policy, context => FixedWindow(
                context.Connection.RemoteIpAddress?.ToString() ?? NoAddress,
                PermitsPerMinute));
            o.AddPolicy(InvitePolicy, context => FixedWindow(
                context.Connection.RemoteIpAddress?.ToString() ?? NoAddress,
                InvitePermitsPerMinute));
            o.AddPolicy(ApiV1Policy, context =>
            {
                var key = context.User.GetPersonId()?.Value.ToString()
                    ?? context.Connection.RemoteIpAddress?.ToString()
                    ?? NoAddress;
                return FixedWindow(key, ApiV1PermitsPerMinute);
            });
            o.AddPolicy(WebhookPolicy, context => FixedWindow(
                context.Connection.RemoteIpAddress?.ToString() ?? NoAddress,
                WebhookPermitsPerMinute));
            o.AddPolicy(NodePairPolicy, context => FixedWindow(
                context.Connection.RemoteIpAddress?.ToString() ?? NoAddress,
                NodePairPermitsPerMinute));
            o.AddPolicy(DataExportPolicy, context =>
            {
                var key = context.User.GetPersonId()?.Value.ToString()
                    ?? context.Connection.RemoteIpAddress?.ToString()
                    ?? NoAddress;
                return FixedWindow(key, DataExportPermitsPerMinute);
            });
            o.OnRejected = (rejected, _) => new ValueTask(Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: SignInRules.TooManyTitle)
                .ExecuteAsync(rejected.HttpContext));
        });

    private static RateLimitPartition<string> FixedWindow(string partitionKey, int permitsPerMinute) =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
}
