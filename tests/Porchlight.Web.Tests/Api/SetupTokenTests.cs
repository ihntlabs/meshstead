using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Porchlight.Web.Setup;

namespace Porchlight.Web.Tests.Api;

public class SetupTokenTests
{
    private const string PublicAddress = "https://p.example";

    private static IConfiguration Config(string dataDir, string? overrideToken = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Porchlight:DataDir"] = dataDir,
            ["Porchlight:PublicUrl"] = PublicAddress,
        };
        if (overrideToken is not null) settings["Porchlight:SetupToken"] = overrideToken;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static SetupToken Create(string dataDir, string? overrideToken = null, ILogger<SetupToken>? logger = null)
    {
        var config = Config(dataDir, overrideToken);
        return new SetupToken(config, PublicUrl.Read(config), logger ?? NullLogger<SetupToken>.Instance);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static (bool Ok, string Output) RunCommand(IConfiguration config)
    {
        var output = new StringWriter();
        var ok = new SetupLinkCommand { Configuration = config, Output = output }.Execute(new SetupLinkInput());
        return (ok, output.ToString());
    }

    [Fact]
    public void setup_token_file_is_private_and_removed_after_use()
    {
        var dir = Directory.CreateTempSubdirectory("porchlight-token-").FullName;
        var token = Create(dir);

        token.Issue();

        var path = Path.Combine(dir, "setup-token");
        File.Exists(path).ShouldBeTrue();
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var written = File.ReadAllText(path).Trim();
        written.Length.ShouldBeGreaterThanOrEqualTo(32);
        token.Matches(written).ShouldBeTrue();
        token.Matches(written + "x").ShouldBeFalse();
        token.Matches("").ShouldBeFalse();

        token.Consume();

        File.Exists(path).ShouldBeFalse();
        token.Matches(written).ShouldBeFalse();
    }

    [Fact]
    public void configured_token_overrides_generated_value()
    {
        var dir = Directory.CreateTempSubdirectory("porchlight-token-").FullName;
        var token = Create(dir, "configured");
        token.Issue();
        token.Matches("configured").ShouldBeTrue();
    }

    [Fact]
    public void no_token_matches_before_issue()
    {
        var token = Create(Directory.CreateTempSubdirectory("porchlight-token-").FullName);
        token.Matches("").ShouldBeFalse();
    }

    [Fact]
    public void setup_link_uses_the_public_url_and_a_fragment()
    {
        var url = new PublicUrl(new Uri("https://p.example"));
        SetupToken.Link(url, "abc").ShouldBe("https://p.example/setup#token=abc");
        // Only the origin: a path or trailing slash on the public address does not leak into the link.
        SetupToken.Link(new PublicUrl(new Uri("https://p.example/base/")), "abc").ShouldBe("https://p.example/setup#token=abc");
    }

    [Fact]
    public void issue_logs_the_link_not_a_bare_token()
    {
        var logger = new CapturingLogger<SetupToken>();
        var dir = Directory.CreateTempSubdirectory("porchlight-token-").FullName;
        Create(dir, logger: logger).Issue();

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        var written = File.ReadAllText(Path.Combine(dir, "setup-token")).Trim();
        entry.Message.ShouldBe($"Open this link to set up Porchlight: https://p.example/setup#token={written}");
    }

    [Fact]
    public void issue_with_a_configured_token_logs_the_link_with_it()
    {
        var logger = new CapturingLogger<SetupToken>();
        Create(Directory.CreateTempSubdirectory("porchlight-token-").FullName, "configured", logger).Issue();

        logger.Entries.ShouldHaveSingleItem().Message.ShouldContain("https://p.example/setup#token=configured");
    }

    [Fact]
    public void setup_link_command_prints_the_link_from_the_token_file()
    {
        var dir = Directory.CreateTempSubdirectory("porchlight-token-").FullName;
        Create(dir).Issue();
        var written = File.ReadAllText(Path.Combine(dir, "setup-token")).Trim();

        var (ok, output) = RunCommand(Config(dir));

        ok.ShouldBeTrue();
        output.Trim().ShouldBe($"https://p.example/setup#token={written}");
    }

    [Fact]
    public void setup_link_command_says_so_after_setup()
    {
        var dir = Directory.CreateTempSubdirectory("porchlight-token-").FullName;
        var token = Create(dir);
        token.Issue();
        token.Consume(); // what a completed setup does: the file is gone

        var (ok, output) = RunCommand(Config(dir));

        ok.ShouldBeFalse(); // JasperFx turns false into exit code 1
        output.Trim().ShouldBe("No setup link: Porchlight is already set up, or hasn't started yet.");
    }
}
