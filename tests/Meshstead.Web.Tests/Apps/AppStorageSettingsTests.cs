using System.Text.Json;
using Meshstead.Apps;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Web.Tests.Apps;

/// <summary>What <c>Meshstead:Apps:*</c> does to the host: defaults, overrides, startup validation, and <c>/api/apps/limits</c>.</summary>
[Collection("meshstead")]
public class AppStorageSettingsTests(MeshsteadFixture fixture)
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
    public async Task default_host_registers_raised_app_storage_defaults()
    {
        await using var host = await StartHost();
        var settings = host.Services.GetRequiredService<AppStorageSettings>();

        settings.MaxDatabaseBytes.ShouldBe(AppStorageSettings.DefaultMaxDatabaseBytes);
        settings.MaxFileBytes.ShouldBe(AppStorageSettings.DefaultMaxFileBytes);
        settings.MaxFilesPerApp.ShouldBe(AppStorageSettings.DefaultMaxFilesPerApp);
        settings.MaxTotalFileBytesPerApp.ShouldBe(AppStorageSettings.DefaultMaxTotalFileBytesPerApp);
    }

    [Fact]
    public async Task limits_are_read_from_configuration_and_served_by_endpoint()
    {
        await using var host = await StartHost(
            ("Meshstead:Apps:MaxDatabaseBytes", "536870912"),
            ("Meshstead:Apps:MaxFileBytes", "20971520"),
            ("Meshstead:Apps:MaxFilesPerApp", "400"),
            ("Meshstead:Apps:MaxTotalFileBytesPerApp", "1073741824"));

        var settings = host.Services.GetRequiredService<AppStorageSettings>();
        settings.MaxDatabaseBytes.ShouldBe(536_870_912);
        settings.MaxFileBytes.ShouldBe(20_971_520);
        settings.MaxFilesPerApp.ShouldBe(400);
        settings.MaxTotalFileBytesPerApp.ShouldBe(1_073_741_824);

        await fixture.ResetAsync();
        var person = (await fixture.SetupOrgAsync("Limits Checker")).PersonId;
        var res = await fixture.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url("/api/apps/limits");
            s.StatusCodeShouldBe(200);
        });
        using var doc = JsonDocument.Parse(res.ReadAsText());
        doc.RootElement.GetProperty("maxDatabaseBytes").GetInt64().ShouldBe(AppStorageSettings.DefaultMaxDatabaseBytes);
        doc.RootElement.GetProperty("maxFileBytes").GetInt32().ShouldBe(AppStorageSettings.DefaultMaxFileBytes);
        doc.RootElement.GetProperty("maxFilesPerApp").GetInt32().ShouldBe(AppStorageSettings.DefaultMaxFilesPerApp);
        doc.RootElement.GetProperty("maxTotalFileBytesPerApp").GetInt64().ShouldBe(AppStorageSettings.DefaultMaxTotalFileBytesPerApp);
    }

    [Theory]
    [InlineData("MaxDatabaseBytes", "1024")]
    [InlineData("MaxDatabaseBytes", "4294967297")]
    [InlineData("MaxFileBytes", "1024")]
    [InlineData("MaxFileBytes", "52428801")]
    [InlineData("MaxFilesPerApp", "0")]
    [InlineData("MaxFilesPerApp", "10001")]
    [InlineData("MaxTotalFileBytesPerApp", "1048576")]
    public async Task limit_out_of_range_stops_startup_naming_it(string setting, string value)
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartHost(($"Meshstead:Apps:{setting}", value));
        });
        ex.Message.ShouldContain(setting);
    }
}
