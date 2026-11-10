using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Marten;
using Porchlight.Circles;

namespace Porchlight.Web.Setup;

/// <summary>
/// The one-time first-run secret. With no circle yet, a token is generated, written to
/// <c>{DataDir}/setup-token</c> (0600) and logged. <c>Porchlight:SetupToken</c> overrides it.
/// </summary>
public sealed class SetupToken(IConfiguration config, ILogger<SetupToken> logger)
{
    private readonly Lock _gate = new();
    private readonly string? _configured = config["Porchlight:SetupToken"] is { Length: > 0 } t ? t : null;
    private string? _generated;

    private string FilePath => Path.Combine(config["Porchlight:DataDir"] ?? "/data", "setup-token");

    public void Issue()
    {
        if (_configured is not null)
        {
            logger.LogInformation("Porchlight setup token is set by configuration (Porchlight:SetupToken).");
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

        logger.LogWarning("Porchlight setup token: {Token}", token);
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
