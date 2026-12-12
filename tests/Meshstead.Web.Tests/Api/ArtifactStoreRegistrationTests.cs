using Meshstead.Artifacts;
using Meshstead.Artifacts.S3;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

/// <summary>What <c>Meshstead:Artifacts:*</c> does to the host: the settings and store it registers, and what stops startup.</summary>
[Collection("meshstead")]
public class ArtifactStoreRegistrationTests(MeshsteadFixture fixture)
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
    public void the_test_host_keeps_its_files_in_the_fixtures_temporary_root()
    {
        var settings = fixture.Host.Services.GetRequiredService<ArtifactSettings>();

        settings.Root.ShouldBe(fixture.ArtifactsRoot);
        fixture.ArtifactsRoot.ShouldStartWith(Path.GetTempPath());
        fixture.Host.Services.GetRequiredService<IArtifactFileStore>().ShouldBeOfType<FileSystemArtifactFileStore>();
        fixture.Host.Services.GetRequiredService<IArtifactFileStore>().ShouldBeSameAs(fixture.Host.Services.GetRequiredService<IArtifactFileStore>());
    }

    [Fact]
    public async Task without_a_root_the_files_go_under_the_data_dir_with_the_documented_limits()
    {
        await using var host = await StartHost();

        var settings = host.Services.GetRequiredService<ArtifactSettings>();
        settings.Root.ShouldBe(Path.Combine(fixture.DataDir, "artifacts"));
        settings.MaxFileBytes.ShouldBe(26_214_400);
        settings.MaxFilesPerTurn.ShouldBe(10);
        settings.MaxThreadBytes.ShouldBe(524_288_000);
    }

    [Fact]
    public async Task the_limits_are_read_from_configuration()
    {
        await using var host = await StartHost(
            ("Meshstead:Artifacts:Root", fixture.ArtifactsRoot),
            ("Meshstead:Artifacts:MaxFileBytes", "1000"),
            ("Meshstead:Artifacts:MaxFilesPerTurn", "3"),
            ("Meshstead:Artifacts:MaxThreadBytes", "5000"));

        var settings = host.Services.GetRequiredService<ArtifactSettings>();
        settings.Root.ShouldBe(fixture.ArtifactsRoot);
        settings.MaxFileBytes.ShouldBe(1000);
        settings.MaxFilesPerTurn.ShouldBe(3);
        settings.MaxThreadBytes.ShouldBe(5000);
    }

    [Theory]
    [InlineData("MaxFileBytes", "104857601")]
    [InlineData("MaxFileBytes", "0")]
    [InlineData("MaxFilesPerTurn", "0")]
    [InlineData("MaxThreadBytes", "-5")]
    public async Task a_limit_out_of_range_stops_startup_naming_it(string setting, string value)
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartHost(($"Meshstead:Artifacts:{setting}", value));
        });
        ex.Message.ShouldContain(setting);
    }

    [Fact]
    public async Task configuring_s3_registers_s3_store_and_known_secrets()
    {
        const string secretKey = "s3-test-secret-access-key-0123456789";
        await using var host = await StartHost(
            ("Meshstead:Artifacts:S3:Endpoint", "http://127.0.0.1:9000"),
            ("Meshstead:Artifacts:S3:Bucket", "meshstead-test"),
            ("Meshstead:Artifacts:S3:Region", "us-east-1"),
            ("Meshstead:Artifacts:S3:AccessKeyId", "AKIA_TEST"),
            ("Meshstead:Artifacts:S3:SecretAccessKey", secretKey),
            ("Meshstead:Artifacts:S3:KeyPrefix", "custom-prefix"));

        var settings = host.Services.GetRequiredService<ArtifactSettings>();
        settings.IsS3Configured.ShouldBeTrue();
        settings.S3.Bucket.ShouldBe("meshstead-test");
        settings.S3.KeyPrefix.ShouldBe("custom-prefix");
        settings.S3.ForcePathStyle.ShouldBeTrue();

        host.Services.GetRequiredService<IArtifactFileStore>().ShouldBeOfType<S3ArtifactFileStore>();

        var secretSources = host.Services.GetServices<IKnownSecrets>().ToList();
        secretSources.OfType<S3ArtifactKnownSecrets>().ShouldNotBeEmpty();
        var allSecrets = new List<string>();
        foreach (var src in secretSources.OfType<S3ArtifactKnownSecrets>())
            allSecrets.AddRange(await src.ListAsync(CancellationToken.None));
        allSecrets.ShouldContain(secretKey);
    }

    [Fact]
    public async Task partial_s3_configuration_stops_startup_naming_missing_setting()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartHost(("Meshstead:Artifacts:S3:Endpoint", "http://127.0.0.1:9000"));
        });
        ex.Message.ShouldContain("Bucket");
    }
}
