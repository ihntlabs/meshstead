using Meshstead.Web.Auth;

namespace Meshstead.Web.Tests.Auth;

public class DeviceLabelParserTests
{
    [Theory]
    [InlineData(null, "Web browser")]
    [InlineData("", "Web browser")]
    [InlineData("   ", "Web browser")]
    [InlineData("curl/8.5.0", "Web browser")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 Edg/120.0.0.0", "Edge on Windows")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/121.0.0.0 Safari/537.36", "Chrome on macOS")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.2 Mobile/15E148 Safari/604.1", "Safari on iOS")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:122.0) Gecko/20100101 Firefox/122.0", "Firefox on Linux")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Brave Chrome/120.0.0.0 Mobile Safari/537.36", "Brave on Android")]
    [InlineData("Mozilla/5.0 (X11; CrOS x86_64 14541.0.0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 OPR/106.0.0.0", "Opera on ChromeOS")]
    [InlineData("CustomClient/1.0 (X11; Linux x86_64)", "Browser on Linux")]
    [InlineData("Mozilla/5.0 Firefox/122.0", "Firefox")]
    public void parses_user_agent_into_concise_device_label(string? userAgent, string expected)
    {
        var label = DeviceLabelParser.Parse(userAgent);
        label.ShouldBe(expected);
        label.Length.ShouldBeLessThanOrEqualTo(DeviceLabelParser.MaxLength);
    }
}
