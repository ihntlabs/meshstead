namespace Meshstead.Web;

/// <summary>
/// The address people open Meshstead at (<c>Meshstead:PublicUrl</c>). Required in strict/hardened mode: passkeys are
/// bound to its host, and links the app prints (such as the setup link) start with it. In quickstart / non-strict mode
/// (<c>Meshstead:Quickstart=true</c> or <c>Meshstead:Strict=false</c>), an unset value defaults to <c>http://localhost:8080</c>.
/// </summary>
public sealed record PublicUrl(Uri Value)
{
    public const string QuickstartDefault = "http://localhost:8080";

    /// <summary>
    /// Whether missing <c>Meshstead:PublicUrl</c> is refused. Defaults to <c>true</c> unless
    /// <c>Meshstead:Quickstart=true</c> or <c>Meshstead:Strict=false</c> (with explicit <c>Meshstead:Strict=true</c> winning).
    /// </summary>
    public static bool IsStrict(IConfiguration config)
    {
        if (bool.TryParse(config["Meshstead:Strict"], out var strict))
            return strict;
        if (bool.TryParse(config["Meshstead:Quickstart"], out var quickstart) && quickstart)
            return false;
        return true;
    }

    public static PublicUrl Read(IConfiguration config)
    {
        var raw = config["Meshstead:PublicUrl"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!IsStrict(config))
                return new PublicUrl(new Uri(QuickstartDefault));

            throw new InvalidOperationException(
                "Meshstead:PublicUrl is not set. Set it to the address people open Meshstead at, for example https://meshstead.example.org.");
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException(
                "Meshstead:PublicUrl must be an absolute address, for example https://meshstead.example.org.");

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Meshstead:PublicUrl must use https (passkeys need it); only localhost may use http.");

        return new PublicUrl(uri);
    }
}

/// <summary>
/// Reads <see cref="PublicUrl"/> when the host starts, so a missing or wrong setting stops startup with its
/// message instead of failing the first sign-in. Registered first so it runs before database work.
/// Commands that build the host without starting it (such as codegen) are not blocked.
/// </summary>
public sealed class PublicUrlCheck(PublicUrl publicUrl, IConfiguration? config = null, ILogger<PublicUrlCheck>? logger = null) : IHostedService
{
    public PublicUrl PublicUrl { get; } = publicUrl;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is not null && string.IsNullOrWhiteSpace(config["Meshstead:PublicUrl"]))
            logger?.LogInformation("Meshstead:PublicUrl is not set; using quickstart default {PublicUrl}.", PublicUrl.Value);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
