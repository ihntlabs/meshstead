using Meshstead.Artifacts;

namespace Meshstead.Core.Tests;

public class PreviewPartDataTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(5173, true)]
    [InlineData(65535, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(65536, false)]
    [InlineData(3128, false)]
    public void port_validation_allows_valid_non_forwarder_ports(int port, bool expected) =>
        PreviewPartData.IsAllowedPort(port).ShouldBe(expected);

    [Theory]
    [InlineData(null, true, "/")]
    [InlineData("", true, "/")]
    [InlineData("   ", true, "/")]
    [InlineData("/", true, "/")]
    [InlineData("/app?tab=logs", true, "/app?tab=logs")]
    [InlineData("//evil.example/steal", false, "/")]
    [InlineData("/\\evil.example", false, "/")]
    [InlineData("/_meshstead", false, "/")]
    [InlineData("/_meshstead/enter", false, "/")]
    [InlineData("/_MESHSTEAD/enter", false, "/")]
    [InlineData("app/relative", false, "/")]
    [InlineData("/has space", false, "/")]
    [InlineData("/line\nbreak", false, "/")]
    public void path_normalization_rejects_protocol_relative_and_reserved_paths(string? input, bool valid, string expected)
    {
        PreviewPartData.TryNormalizePath(input, out var normalized).ShouldBe(valid);
        normalized.ShouldBe(expected);
    }

    [Fact]
    public void round_trips_valid_data_and_rejects_tampered_json()
    {
        var original = new PreviewPartData("jules", 5173, "/dashboard", "My App");
        var parsed = PreviewPartData.TryParse(original.ToJson());
        parsed.ShouldBe(original);
        original.Summary().ShouldBe("Live preview: My App (port 5173/dashboard)");

        PreviewPartData.TryParse("""{"agent":"jules","port":3128,"path":"/","title":"Bad"}""").ShouldBeNull();
        PreviewPartData.TryParse("""{"agent":"jules","port":5173,"path":"//evil.test","title":"Bad"}""").ShouldBeNull();
        PreviewPartData.TryParse("""{"agent":"jules","port":5173,"path":"/_meshstead/enter","title":"Bad"}""").ShouldBeNull();
        PreviewPartData.TryParse("not-json").ShouldBeNull();
    }
}
