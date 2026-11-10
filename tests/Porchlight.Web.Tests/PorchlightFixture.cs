using Alba;
using JasperFx.CommandLine;
using Marten;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Porchlight.Providers;
using Porchlight.Turns;
using Porchlight.Web.Admin;
using Porchlight.Web.Auth;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Wolverine;

namespace Porchlight.Web.Tests;

[CollectionDefinition("porchlight")]
public sealed class PorchlightCollection : ICollectionFixture<PorchlightFixture>;

public sealed class PorchlightFixture : IAsyncLifetime
{
    public const string SetupToken = "test-setup-token";
    public const string KnownProxy = "10.0.0.5";

    private PostgreSqlContainer? _container;

    public IAlbaHost Host { get; private set; } = null!;
    public FakeChatClient Model { get; } = new();
    public string ConnectionString { get; private set; } = "";
    public string WebRoot { get; private set; } = "";
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "porchlight-tests-" + Guid.NewGuid().ToString("N"));

    public async ValueTask InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("PORCHLIGHT_TEST_PG");
        if (string.IsNullOrWhiteSpace(external))
        {
            _container = new PostgreSqlBuilder("pgvector/pgvector:pg17")
                .WithDatabase("porchlight_test")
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
        WebRoot = Directory.CreateTempSubdirectory("porchlight-webroot-").FullName;
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "index.html"), "<!doctype html><title>Porchlight</title><div id=\"app\"></div>");
        Directory.CreateDirectory(Path.Combine(WebRoot, "assets"));
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "assets", "app.js"), "console.log('porchlight')");

        Host = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Porchlight", ConnectionString);
            x.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.WebRootKey, WebRoot);
            x.UseSetting("Porchlight:SetupToken", SetupToken);
            x.UseSetting("Porchlight:Providers:echo:Kind", "echo");
            x.UseSetting("Porchlight:Proxy:KnownProxies:0", KnownProxy);
            x.UseSetting("Porchlight:DataDir", DataDir);
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.AddSingleton<IAgentChatClientFactory>(sp => new FakeAwareChatClientFactory(
                    new OpenAiCompatibleClientFactory(ProviderConfiguration.Read(sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>())),
                    Model));
                services.RunWolverineInSoloMode();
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
        Host.Services.GetRequiredService<TurnSettings>().Timeout = TurnSettings.DefaultTimeout;
        var engagement = Host.Services.GetRequiredService<Porchlight.Addressing.EngagementSettings>();
        engagement.Idle = Porchlight.Addressing.EngagementSettings.DefaultIdle;
        engagement.DriftMessages = Porchlight.Addressing.EngagementSettings.DefaultDriftMessages;
        engagement.Debounce = TimeSpan.Zero; // tests that exercise the debounce set it themselves
        await Host.CleanAllMartenDataAsync();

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
        if (_container is not null) await _container.DisposeAsync();
    }
}
