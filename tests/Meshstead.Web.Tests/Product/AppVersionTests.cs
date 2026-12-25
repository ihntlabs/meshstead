using Meshstead.Web.Product;

namespace Meshstead.Web.Tests.Product;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("0.1.0+b3214cd6849685e4ed2a127a7d2a633b6070d905", "v0.1.0 (b3214cd)")]
    [InlineData("0.1.0+ABCDEF1234567890", "v0.1.0 (abcdef1)")]
    [InlineData("0.1.0", "v0.1.0")]
    [InlineData("v0.2.0-rc.1+ABCDEF1234", "v0.2.0-rc.1 (abcdef1)")]
    [InlineData("V0.3.0", "v0.3.0")]
    [InlineData("0.1.0+custom-build-tag-123", "v0.1.0 (custom-build)")]
    [InlineData("0.1.0+", "v0.1.0")]
    [InlineData(null, "dev")]
    [InlineData("", "dev")]
    [InlineData("   ", "dev")]
    [InlineData("+abc1234", "dev")]
    public void formats_informational_version(string? input, string expected)
    {
        AppVersion.Format(input).ShouldBe(expected);
    }

    [Fact]
    public void current_version_starts_with_v_and_is_non_empty()
    {
        AppVersion.Current.ShouldNotBeNullOrWhiteSpace();
        AppVersion.Current.ShouldStartWith("v");
    }
}
