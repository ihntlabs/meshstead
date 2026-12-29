using Wolverine;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Api;

/// <summary>What <c>Meshstead:Sandbox:*</c> does to the host: the client it registers, and what stops startup.</summary>
[Collection("meshstead")]
public class ToolRegistrationTests(MeshsteadFixture fixture)
{
    private Task<IAlbaHost> StartHost(params (string Key, string Value)[] settings) =>
        AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", fixture.ConnectionString);
            x.UseSetting("Meshstead:DataDir", fixture.DataDir);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            foreach (var (key, value) in settings) x.UseSetting(key, value);
            x.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
        });

    [Fact]
    public async Task a_short_sandbox_token_stops_startup_without_printing_it()
    {
        const string shortToken = "hunter2-but-short";
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartHost(
                ("Meshstead:Sandbox:Url", "http://sandbox.test"), ("Meshstead:Sandbox:Token", shortToken));
        });
        ex.Message.ShouldContain("Meshstead:Sandbox:Token");
        ex.ToString().ShouldNotContain(shortToken);
    }

    [Fact]
    public async Task a_sandbox_url_without_a_token_stops_startup()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartHost(("Meshstead:Sandbox:Url", "http://sandbox.test"));
        });
        ex.Message.ShouldContain("Meshstead:Sandbox:Token");
    }

    [Fact]
    public async Task a_sandbox_url_that_is_not_an_address_stops_startup()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartHost(
                ("Meshstead:Sandbox:Url", "sandbox.test"), ("Meshstead:Sandbox:Token", new string('t', SandboxOptions.MinTokenLength)));
        });
        ex.Message.ShouldContain("Meshstead:Sandbox:Url");
    }

    [Fact]
    public async Task a_configured_sandbox_starts_with_the_http_client()
    {
        await using var host = await StartHost(
            ("Meshstead:Sandbox:Url", "http://sandbox.test"), ("Meshstead:Sandbox:Token", new string('t', SandboxOptions.MinTokenLength)));
        var client = host.Services.GetRequiredService<ISandboxClient>().ShouldBeOfType<Meshstead.WorkspaceBindings.RoutingSandboxClient>();
        client.Inner.ShouldBeOfType<SandboxClient>();
    }

    /// <summary>
    /// <c>web_search</c> is always registered, so an admin can tick it before search is set up; with its production transport and
    /// both services' adapters.
    /// </summary>
    [Fact]
    public async Task web_search_is_registered_with_its_transport_and_both_services()
    {
        await using var host = await StartHost();

        host.Services.GetRequiredService<IToolCatalog>().All.Select(t => t.Name).ShouldContain(WebSearchTool.Name);
        host.Services.GetRequiredService<ISearchTransport>().ShouldBeOfType<SearchTransport>();
        host.Services.GetServices<ISearchProvider>().Select(p => p.Kind)
            .ShouldBe([Meshstead.Search.SearchSetting.Brave, Meshstead.Search.SearchSetting.Searxng], ignoreOrder: true);
    }

    [Fact]
    public async Task a_bad_host_address_stops_startup_naming_the_setting()
    {
        // Every tool depends on the connector floor through web_fetch: a bad entry stops the boot, not a tool call.
        var ex = await Should.ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>(async () =>
        {
            await using var host = await StartHost(("Meshstead:Egress:HostAddresses", "10.0.0.11,nas.lan"));
        });
        ex.Message.ShouldBe("Meshstead:Egress:HostAddresses must list IP addresses separated by commas, such as 192.168.1.50; entry 2 isn't one.");
    }

    [Fact]
    public async Task good_host_addresses_start_with_the_floor()
    {
        await using var host = await StartHost(("Meshstead:Egress:HostAddresses", "10.0.0.11"));
        host.Services.GetRequiredService<GuardFloor>().HostAddresses.ShouldBe([System.Net.IPAddress.Parse("10.0.0.11")]);
    }

    [Fact]
    public async Task no_sandbox_url_starts_without_a_sandbox()
    {
        await using var host = await StartHost();
        var client = host.Services.GetRequiredService<ISandboxClient>();
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.StatusAsync(default));
        ex.Message.ShouldBe("The sandbox isn't set up.");
    }
}
