using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Porchlight.Web.Setup;

namespace Porchlight.Web.Tests.Api;

public class SetupTokenTests
{
    private static SetupToken Create(string dataDir, string? overrideToken = null)
    {
        var settings = new Dictionary<string, string?> { ["Porchlight:DataDir"] = dataDir };
        if (overrideToken is not null) settings["Porchlight:SetupToken"] = overrideToken;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new SetupToken(config, NullLogger<SetupToken>.Instance);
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
}
