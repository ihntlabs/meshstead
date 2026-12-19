using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>What <c>AddMeshsteadTools(config)</c> registers for <c>Meshstead:Sandbox</c>.</summary>
public class SandboxRegistrationTests
{
    private const string Token = "registration-token-0123456789-abcdefghij";

    private static ServiceProvider Build(params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();
        return new ServiceCollection().AddSingleton<IConfiguration>(config).AddMeshsteadTools(config).BuildServiceProvider();
    }

    [Fact]
    public async Task with_no_url_every_call_says_the_sandbox_isnt_set_up()
    {
        await using var provider = Build();
        var client = provider.GetRequiredService<ISandboxClient>();

        (await Should.ThrowAsync<SandboxUnavailableException>(() => client.StatusAsync(default))).Message.ShouldBe("The sandbox isn't set up.");
        (await Should.ThrowAsync<SandboxUnavailableException>(() => client.ReadFileAsync("w", "a", default))).Message.ShouldBe("The sandbox isn't set up.");
    }

    [Fact]
    public async Task with_a_url_the_shipped_client_sends_the_token_to_the_url_and_its_path()
    {
        using var page = new LoopbackPage();
        await using var provider = Build(
            ("Meshstead:Sandbox:Url", $"http://127.0.0.1:{page.Port}/prefix"), ("Meshstead:Sandbox:Token", Token));
        var routing = provider.GetRequiredService<ISandboxClient>().ShouldBeOfType<Meshstead.WorkspaceBindings.RoutingSandboxClient>();
        routing.HasManagedSandbox.ShouldBeTrue();
        var client = routing.Inner.ShouldBeOfType<SandboxClient>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var answering = page.AnswerOneAsync("""{"version":"1.0","imagePresent":true,"warnings":[]}""", cts.Token, "application/json");
        var status = await client.StatusAsync(cts.Token);
        var head = await answering;

        status.Version.ShouldBe("1.0");
        head.ShouldStartWith("GET /prefix/v1/status HTTP/1.1\r\n");
        head.ShouldContain($"Authorization: Bearer {Token}\r\n", Case.Insensitive);
    }
}
