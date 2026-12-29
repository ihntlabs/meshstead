using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ArchUnitNET.Domain.Dependencies;
using Meshstead.Web.Setup;
using Meshstead.Web.Tests.Architecture;

namespace Meshstead.Web.Tests.Api;

public class SetupTokenTests
{
    private const string PublicAddress = "https://p.example";

    private static IConfiguration Config(string dataDir, string? overrideToken = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Meshstead:DataDir"] = dataDir,
            ["Meshstead:PublicUrl"] = PublicAddress,
        };
        if (overrideToken is not null) settings["Meshstead:SetupToken"] = overrideToken;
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
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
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
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        var token = Create(dir, "configured");
        token.Issue();
        token.Matches("configured").ShouldBeTrue();
    }

    [Fact]
    public void no_token_matches_before_issue()
    {
        var token = Create(Directory.CreateTempSubdirectory("meshstead-token-").FullName);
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
    public void setup_link_escapes_a_token_that_would_not_survive_a_fragment()
    {
        // A configured token is whatever the operator typed. The page decodes with URLSearchParams, where a raw
        // + is a space and & or # end the value, so every one of these must be percent-encoded.
        var url = new PublicUrl(new Uri("https://p.example"));
        SetupToken.Link(url, "a+b&c#d%e f").ShouldBe("https://p.example/setup#token=a%2Bb%26c%23d%25e%20f");
    }

    [Fact]
    public void issue_deletes_a_stale_generated_token_file_when_the_token_is_configured()
    {
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        var path = Path.Combine(dir, "setup-token");
        File.WriteAllText(path, "old-generated-token\n"); // left by an earlier run that had no configured token

        Create(dir, "configured").Issue();

        File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public void setup_link_command_prints_the_configured_tokens_link()
    {
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;

        var (ok, output) = RunCommand(Config(dir, "a+b"));

        ok.ShouldBeTrue();
        output.Replace("\r", "").Trim().ShouldBe("https://p.example/setup#token=a%2Bb\nThis link works until setup is done.");
    }

    [Fact]
    public void setup_link_command_prefers_the_configured_token_over_a_leftover_file()
    {
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        File.WriteAllText(Path.Combine(dir, "setup-token"), "old-generated-token\n");

        var (ok, output) = RunCommand(Config(dir, "configured"));

        ok.ShouldBeTrue();
        output.ShouldContain("#token=configured");
        output.ShouldNotContain("old-generated-token");
    }

    [Fact]
    public void issue_logs_the_link_not_a_bare_token()
    {
        var logger = new CapturingLogger<SetupToken>();
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        Create(dir, logger: logger).Issue();

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        var written = File.ReadAllText(Path.Combine(dir, "setup-token")).Trim();
        entry.Message.ShouldBe($"Open this link to set up Meshstead: https://p.example/setup#token={written}");
    }

    [Fact]
    public void issue_with_a_configured_token_logs_the_link_with_it()
    {
        var logger = new CapturingLogger<SetupToken>();
        Create(Directory.CreateTempSubdirectory("meshstead-token-").FullName, "configured", logger).Issue();

        logger.Entries.ShouldHaveSingleItem().Message.ShouldContain("https://p.example/setup#token=configured");
    }

    [Fact]
    public void setup_link_command_prints_the_link_from_the_token_file()
    {
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        Create(dir).Issue();
        var written = File.ReadAllText(Path.Combine(dir, "setup-token")).Trim();

        var (ok, output) = RunCommand(Config(dir));

        ok.ShouldBeTrue();
        output.Trim().ShouldBe($"https://p.example/setup#token={written}");
    }

    [Fact]
    public void setup_link_command_says_so_after_setup()
    {
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        var token = Create(dir);
        token.Issue();
        token.Consume(); // what a completed setup does: the file is gone

        var (ok, output) = RunCommand(Config(dir));

        ok.ShouldBeFalse(); // JasperFx turns false into exit code 1
        output.Trim().ShouldBe("No setup link: Meshstead is already set up, or hasn't started yet.");
    }

    [Fact]
    public void the_command_is_found_by_the_name_the_readme_and_setup_page_give()
    {
        // As RunJasperFxCommands finds it: by scanning the app's assembly. People type this name.
        var factory = new JasperFx.CommandLine.CommandFactory();
        factory.RegisterCommands(typeof(SetupLinkCommand).Assembly);
        factory.AllCommandTypes().ShouldContain(typeof(SetupLinkCommand));
        JasperFx.CommandLine.CommandFactory.CommandNameFor(typeof(SetupLinkCommand)).ShouldBe("setup-link");
    }

    /// <summary>
    /// The token is compared in fixed time: <see cref="SetupToken.Matches"/> makes exactly the calls below, and
    /// <see cref="System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> is the
    /// only comparison among them. No request can see the difference (both answer the same 403), so the calls the compiled method makes
    /// are what is read (ArchUnitNET, as <c>ArchitectureModel</c> loads the app). An allowlist, not a denylist: any other call (an
    /// <c>Equals</c> or <c>==</c> early-out, a length check, a comparer) is a change to this list and fails here until it is argued for
    /// (review 1, I1: an <c>if (!Equals(candidate, current)) return false;</c> before the fixed-time compare survived a denylist).
    /// </summary>
    [Fact]
    public void the_token_is_compared_in_fixed_time()
    {
        var matches = ArchitectureModel.Find(typeof(SetupToken)).Members.Single(m => m.Name.StartsWith("Matches(", StringComparison.Ordinal));
        var calls = matches.Dependencies.OfType<MethodCallDependency>()
            .Select(c => $"{c.TargetMember.DeclaringType.FullName}.{c.TargetMember.Name.Split('(')[0]}")
            .Distinct().Order(StringComparer.Ordinal).ToList();

        calls.ShouldBe([
            "System.ReadOnlySpan`1.op_Implicit",                                   // byte[] to ReadOnlySpan<byte>, for FixedTimeEquals
            "System.Security.Cryptography.CryptographicOperations.FixedTimeEquals", // the one comparison
            "System.String.IsNullOrEmpty",                                         // an empty candidate never matches
            "System.Text.Encoding.GetBytes",
            "System.Text.Encoding.get_UTF8",
            "System.Threading.Lock+Scope.Dispose",                                 // lock (_gate), around reading the current token
            "System.Threading.Lock.EnterScope",
        ], "SetupToken.Matches makes a call it did not; if it compares the token, it must do so in fixed time");
    }

    /// <summary>
    /// A completed setup consumes the generated token: <c>SetupEndpoint.Post</c> (called directly; it takes no session) leaves it matching
    /// nothing and its file gone, so the link stops working at once (review 1, M3: nothing pinned the call). Its writes come back as the
    /// four inserts: the shared lock, the org, its admin and the admin's invite.
    /// </summary>
    [Fact]
    public void a_completed_setup_consumes_the_generated_token()
    {
        var dir = Directory.CreateTempSubdirectory("meshstead-token-").FullName;
        var token = Create(dir);
        token.Issue();
        var path = Path.Combine(dir, "setup-token");
        var written = File.ReadAllText(path).Trim();
        token.Matches(written).ShouldBeTrue("control: the token works before setup");

        var (completed, lockInsert, org, admin, invite) = SetupEndpoint.Post(new SetupOrg(written, "  Johnsons ", " Jeff "), token, TimeProvider.System);

        token.Matches(written).ShouldBeFalse("a completed setup consumes the token");
        File.Exists(path).ShouldBeFalse("and deletes its file");
        lockInsert.Entity.Id.ShouldBe("setup", "the one id two setups contend for");
        org.Entity.Name.ShouldBe("Johnsons");
        admin.Entity.ShouldSatisfyAllConditions(
            a => a.OrgId.ShouldBe(org.Entity.Id), a => a.DisplayName.ShouldBe("Jeff"), a => a.Role.ShouldBe(Meshstead.Orgs.OrgRole.Admin));
        invite.Entity.PersonId.ShouldBe(admin.Entity.Id);
        completed.InviteCode.ShouldNotBeNullOrWhiteSpace();
        completed.InviteCode.ShouldNotBe(invite.Entity.Id, "the stored invite id is the SHA-256 hash, not the raw code");
        (completed.PersonId, Meshstead.Orgs.Invite.HashCode(completed.InviteCode)).ShouldBe((admin.Entity.Id, invite.Entity.Id));
    }
}
