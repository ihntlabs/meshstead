using Alba;
using JasperFx.CommandLine;
using Marten;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Meshstead.Providers;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

[CollectionDefinition("meshstead")]
public sealed class MeshsteadCollection : ICollectionFixture<MeshsteadFixture>;

public sealed class MeshsteadFixture : IAsyncLifetime
{
    public const string SetupToken = "test-setup-token";
    public const string KnownProxy = "10.0.0.5";

    private PostgreSqlContainer? _container;

    public IAlbaHost Host { get; private set; } = null!;
    public FakeChatClient Model { get; } = new();
    public TestTools Tools { get; } = new();
    public TestWebFetch WebFetch { get; } = new();
    /// <summary>Holds two list saves so that they collide (see <see cref="ListSaveGate"/>). Disarmed unless a test arms it.</summary>
    public ListSaveGate ListGate { get; } = new();
    /// <summary>Fails one matching commit, once (see <see cref="CommitFailure"/>). Disarmed unless a test arms it.</summary>
    public CommitFailure CommitFailure { get; } = new();
    /// <summary>Everything the host logs, cleared in <see cref="ResetAsync"/>.</summary>
    public CapturedLogs Logs { get; } = new();
    /// <summary>The HTTP answer every openai-compatible provider gets from the test host's factory.</summary>
    public ProviderStub Provider { get; } = new();
    /// <summary>The sandbox the test host's ISandboxClient resolves to.</summary>
    public FakeSandbox Sandbox { get; } = new();
    /// <summary>The host's clock: real time, plus whatever a test moves it forward by. Reset to real time in <see cref="ResetAsync"/>.</summary>
    public TestClock Clock { get; } = new();

    /// <summary>The one host an admin allowed <c>web_fetch</c> to reach on the LAN, in the test host's settings.</summary>
    public const string AllowedLanHost = "nas.test";
    public string ConnectionString { get; private set; } = "";

    /// <summary>
    /// The host's Npgsql command timeout. Marten waits on a held stream lock until the command times out and
    /// then throws StreamLockedException, so with the default 30 s a lock conflict is a long stall. A short
    /// timeout makes it a quick, faithful failure. Only the host's connection string carries it.
    /// </summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(2);

    private string HostConnectionString => new NpgsqlConnectionStringBuilder(ConnectionString)
        { CommandTimeout = (int)CommandTimeout.TotalSeconds }.ConnectionString;

    public string WebRoot { get; private set; } = "";
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "meshstead-tests-" + Guid.NewGuid().ToString("N"));

    public async ValueTask InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_PG");
        if (string.IsNullOrWhiteSpace(external))
        {
            _container = new PostgreSqlBuilder("pgvector/pgvector:pg17")
                .WithDatabase("meshstead_test")
                .Build();
            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }
        else
        {
            ConnectionString = external;
        }

        JasperFxEnvironment.AutoStartHost = true;

        // A stand-in for the built web app, so SPA hosting is testable without running pnpm.
        WebRoot = Directory.CreateTempSubdirectory("meshstead-webroot-").FullName;
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "index.html"), "<!doctype html><title>Meshstead</title><div id=\"app\"></div>");
        Directory.CreateDirectory(Path.Combine(WebRoot, "assets"));
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "assets", "app.js"), "console.log('meshstead')");

        Host = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", HostConnectionString);
            x.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.WebRootKey, WebRoot);
            x.UseSetting("Meshstead:SetupToken", SetupToken);
            x.UseSetting("Meshstead:Providers:echo:Kind", "echo");
            x.UseSetting("Meshstead:Proxy:KnownProxies:0", KnownProxy);
            x.UseSetting("Meshstead:DataDir", DataDir);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:Tools:WebFetch:AllowHosts:0", AllowedLanHost);
            x.UseSetting("Meshstead:Sandbox:Url", "http://sandbox.test");
            x.UseSetting("Meshstead:Sandbox:Token", "test-sandbox-token-0123456789abcdef");
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.AddSingleton<IAgentChatClientFactory>(sp => new FakeAwareChatClientFactory(
                    new OpenAiCompatibleClientFactory(sp.GetRequiredService<ProviderDirectory>(), new HttpClient(Provider)),
                    Model));
                services.AddSingleton<ILoggerProvider>(Logs);
                services.AddLogging(b => b.AddFilter<CapturedLogs>(null, LogLevel.Debug));
                services.RunWolverineInSoloMode();
                foreach (var tool in Tools.All) services.AddSingleton(tool);
                services.AddScoped<TestTools.ScopeProbe>();
                services.ConfigureMarten(o => { o.Listeners.Add(ListGate); o.Listeners.Add(CommitFailure); });
                // web_fetch's handler and guard, with a scripted lookup and a dial that lands on loopback.
                services.AddSingleton<IWebFetchTransport>(WebFetch);
                services.AddSingleton<ISandboxClient>(Sandbox);
                services.AddSingleton<TimeProvider>(Clock);
                services.AddAuthentication(o =>
                    {
                        o.DefaultScheme = TestAuthHandler.SchemeName;
                        o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });
    }

    public async Task ResetAsync()
    {
        Model.Reset();
        Clock.Reset();
        Logs.Clear();
        Provider.Reset();
        Tools.Reset();
        WebFetch.Reset();
        Sandbox.Reset();
        ListGate.Disarm();
        CommitFailure.Disarm();
        Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = new ToolSettings().MaxResultChars;
        var turns = Host.Services.GetRequiredService<TurnSettings>();
        turns.Timeout = TurnSettings.DefaultTimeout;
        turns.CommitDelays = CommitRetry.ProductionDelays;
        // One attempt per provider call unless a test asks for retries, so failure tests see one failure.
        turns.RetryDelays = [];
        turns.MaxSteps = 12;
        turns.ToolStartWindow = TurnSettings.DefaultToolStartWindow;
        turns.ApprovalLifetime = TurnSettings.DefaultApprovalLifetime;
        var engagement = Host.Services.GetRequiredService<Meshstead.Addressing.EngagementSettings>();
        engagement.Idle = Meshstead.Addressing.EngagementSettings.DefaultIdle;
        engagement.DriftMessages = Meshstead.Addressing.EngagementSettings.DefaultDriftMessages;
        engagement.Debounce = TimeSpan.Zero; // tests that exercise the debounce set it themselves
        var compaction = Host.Services.GetRequiredService<CompactionSettings>();
        var defaults = new CompactionSettings();
        compaction.Threshold = defaults.Threshold;
        compaction.AssumedWindow = defaults.AssumedWindow;
        compaction.TailShare = defaults.TailShare;
        compaction.MaxSummaryTokens = defaults.MaxSummaryTokens;
        compaction.MaxInputChars = defaults.MaxInputChars;
        compaction.Provider = defaults.Provider;
        compaction.Model = defaults.Model;
        // What an overflow taught about a model's window lasts until restart; one test's lesson must not reach the next.
        Host.Services.GetRequiredService<ContextWindows>().Clear();
        // An earlier test's background work (a watchdog, a tool finishing) can still be writing while this wipes
        // every table, and Postgres then picks one side as a deadlock (40P01). Only this reset retries; app code never
        // runs it.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Host.CleanAllMartenDataAsync();
                break;
            }
            catch (Npgsql.PostgresException e) when (e.SqlState == Npgsql.PostgresErrorCodes.DeadlockDetected && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
        // And Wolverine's persisted envelopes: a watchdog or backstop scheduled by an earlier test must not
        // come due inside a later test's tracked session.
        await Host.GetRuntime().Storage.Admin.ClearAllAsync();

        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var tables = db.Model.GetEntityTypes()
            .Select(t => $"\"{t.GetSchema()}\".\"{t.GetTableName()}\"")
            .Distinct();
#pragma warning disable EF1002 // table names come from our own EF model, not input
        await db.Database.ExecuteSqlRawAsync($"TRUNCATE {string.Join(", ", tables)} CASCADE");
#pragma warning restore EF1002
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
        await WebFetch.DisposeAsync();
        if (_container is not null) await _container.DisposeAsync();
    }
}
