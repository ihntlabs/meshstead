using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

public class PublicUrlTests
{
    private static IConfiguration Config(string? publicUrl)
    {
        var settings = new Dictionary<string, string?>();
        if (publicUrl is not null) settings["Meshstead:PublicUrl"] = publicUrl;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void a_missing_public_url_is_refused(string? value) =>
        Should.Throw<InvalidOperationException>(() => PublicUrl.Read(Config(value))).Message.ShouldBe(
            "Meshstead:PublicUrl is not set. Set it to the address people open Meshstead at, for example https://meshstead.example.org.");

    [Theory]
    [InlineData("meshstead.example.org")]
    [InlineData("/relative/path")]
    [InlineData("ftp://x.example")]
    [InlineData("file:///x")]
    public void a_public_url_that_is_not_absolute_is_refused(string value) =>
        Should.Throw<InvalidOperationException>(() => PublicUrl.Read(Config(value))).Message.ShouldBe(
            "Meshstead:PublicUrl must be an absolute address, for example https://meshstead.example.org.");

    [Fact]
    public void http_on_a_host_other_than_localhost_is_refused() =>
        Should.Throw<InvalidOperationException>(() => PublicUrl.Read(Config("http://meshstead.example.org"))).Message.ShouldBe(
            "Meshstead:PublicUrl must use https (passkeys need it); only localhost may use http.");

    [Fact]
    public void https_and_http_localhost_are_accepted()
    {
        PublicUrl.Read(Config("https://x.example")).Value.Host.ShouldBe("x.example");
        PublicUrl.Read(Config("http://localhost:5180")).Value.Port.ShouldBe(5180);
    }
}

[Collection("meshstead")]
public class PublicUrlHostTests(MeshsteadFixture fixture)
{
    [Fact]
    public void passkey_domain_defaults_to_the_public_url_host()
    {
        fixture.Host.Services.GetRequiredService<IOptions<IdentityPasskeyOptions>>().Value.ServerDomain
            .ShouldBe("meshstead.test");
        fixture.Host.Services.GetRequiredService<PublicUrl>().Value.ShouldBe(new Uri("https://meshstead.test"));
    }

    [Fact]
    public void a_configured_passkey_domain_overrides_the_public_url_host()
    {
        // Passkeys registered under an older host keep working when ServerDomain names that host.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Meshstead:PublicUrl"] = "https://new.example",
            ["Meshstead:Passkeys:ServerDomain"] = "old.example",
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton(PublicUrl.Read(config));
        services.AddMeshsteadIdentity(config);
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<IOptions<IdentityPasskeyOptions>>().Value.ServerDomain.ShouldBe("old.example");
    }

    [Fact]
    public async Task the_host_refuses_to_start_without_a_public_url()
    {
        // Startup, not first request: building and starting the host throws, naming the setting.
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await AlbaHost.For<Program>(x =>
            {
                x.UseSetting("ConnectionStrings:Meshstead", fixture.ConnectionString);
                x.UseSetting("Meshstead:DataDir", fixture.DataDir);
                x.UseSetting("Meshstead:PublicUrl", "");
                x.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
            });
        });
        ex.Message.ShouldContain("Meshstead:PublicUrl is not set.");
    }
}
