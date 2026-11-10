using Alba;
using JasperFx.CommandLine;
using Marten;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Wolverine;

namespace Porchlight.Web.Tests;

[CollectionDefinition("porchlight")]
public sealed class PorchlightCollection : ICollectionFixture<PorchlightFixture>;

public sealed class PorchlightFixture : IAsyncLifetime
{
    public const string SetupToken = "test-setup-token";

    private PostgreSqlContainer? _container;

    public IAlbaHost Host { get; private set; } = null!;
    public FakeChatClient Model { get; } = new();
    public string ConnectionString { get; private set; } = "";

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

        Host = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Porchlight", ConnectionString);
            x.UseSetting("Porchlight:SetupToken", SetupToken);
            x.UseSetting("Porchlight:DataDir", Path.Combine(Path.GetTempPath(), "porchlight-tests-" + Guid.NewGuid().ToString("N")));
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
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
        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
        if (_container is not null) await _container.DisposeAsync();
    }
}
