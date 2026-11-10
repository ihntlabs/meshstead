using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Marten;
using Porchlight.Circles;

namespace Porchlight.Web.Setup;

/// <summary>
/// The one-time first-run secret. With no circle yet, a token is generated, written to
/// <c>{DataDir}/setup-token</c> (0600) and logged as a link to the setup page. <c>Porchlight:SetupToken</c> overrides it.
/// </summary>
public sealed class SetupToken(IConfiguration config, PublicUrl publicUrl, ILogger<SetupToken> logger)
{
    private readonly Lock _gate = new();
    private readonly string? _configured = config["Porchlight:SetupToken"] is { Length: > 0 } t ? t : null;
    private string? _generated;

    /// <summary>
    /// The setup page's address. The token rides in the fragment, which the browser never sends anywhere. It is
    /// escaped because a configured token is free text and the page decodes the fragment as a query string.
    /// </summary>
    public static string Link(PublicUrl url, string token) =>
        $"{url.Value.GetLeftPart(UriPartial.Authority)}/setup#token={Uri.EscapeDataString(token)}";

    private string FilePath => Path.Combine(config["Porchlight:DataDir"] ?? "/data", "setup-token");

    public void Issue()
    {
        if (_configured is not null)
        {
            // A file from an earlier run with no configured token would let setup-link print a dead link.
            try { if (File.Exists(FilePath)) File.Delete(FilePath); }
            catch (IOException e) { logger.LogWarning(e, "Could not delete a stale setup token file."); }
            // The operator who set it knows it already; the link saves them assembling it.
            logger.LogWarning("Open this link to set up Porchlight: {Link}", Link(publicUrl, _configured));
            return;
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        lock (_gate) _generated = token;

        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Delete(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path, options))
        using (var writer = new StreamWriter(stream))
            writer.WriteLine(token);

        logger.LogWarning("Open this link to set up Porchlight: {Link}", Link(publicUrl, token));
    }

    public bool Matches(string? candidate)
    {
        string? current;
        lock (_gate) current = _configured ?? _generated;
        if (current is null || string.IsNullOrEmpty(candidate)) return false;

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(current));
    }

    /// <summary>Called after a successful setup: the generated token stops working and its file is deleted.</summary>
    public void Consume()
    {
        lock (_gate) _generated = null;
        try { if (File.Exists(FilePath)) File.Delete(FilePath); }
        catch (IOException e) { logger.LogWarning(e, "Could not delete the setup token file."); }
    }
}

/// <summary>Issues the setup token at startup when the install has no circle yet.</summary>
public sealed class SetupTokenStartup(SetupToken token, IDocumentStore store) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        if (!await session.Query<Circle>().AnyAsync(ct)) token.Issue();
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
