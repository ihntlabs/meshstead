namespace Porchlight.Web;

/// <summary>
/// The address people open Porchlight at (<c>Porchlight:PublicUrl</c>). Required: passkeys are bound to its host,
/// and links the app prints (such as the setup link) start with it.
/// </summary>
public sealed record PublicUrl(Uri Value)
{
    public static PublicUrl Read(IConfiguration config)
    {
        var raw = config["Porchlight:PublicUrl"];
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "Porchlight:PublicUrl is not set. Set it to the address people open Porchlight at, for example https://porchlight.example.org.");

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException(
                "Porchlight:PublicUrl must be an absolute address, for example https://porchlight.example.org.");

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Porchlight:PublicUrl must use https (passkeys need it); only localhost may use http.");

        return new PublicUrl(uri);
    }
}

/// <summary>
/// Reads <see cref="PublicUrl"/> when the host starts, so a missing or wrong setting stops startup with its
/// message instead of failing the first sign-in. Registered first so it runs before database work.
/// Commands that build the host without starting it (such as codegen) are not blocked.
/// </summary>
public sealed class PublicUrlCheck(PublicUrl publicUrl) : IHostedService
{
    public PublicUrl PublicUrl { get; } = publicUrl;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
