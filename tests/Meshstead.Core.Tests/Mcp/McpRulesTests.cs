using Meshstead.Mcp;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Mcp;

public class McpRulesTests
{
    [Theory]
    [InlineData("playwright", true)]
    [InlineData("Linear", true)]
    [InlineData("my_server_2", true)]
    [InlineData("a", false)]
    [InlineData("1bad", false)]
    [InlineData("bad-slug", false)]
    [InlineData("toolong_slug_over_twenty_chars", false)]
    [InlineData(" ", false)]
    public void try_normalize_slug_enforces_rules(string raw, bool valid)
    {
        McpRules.TryNormalizeSlug(raw, out var slug, out var error).ShouldBe(valid);
        if (valid)
        {
            slug.ShouldBe(raw.Trim().ToLowerInvariant());
            error.ShouldBeNull();
        }
        else
        {
            error.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Theory]
    [InlineData("https://mcp.example.com/mcp", true)]
    [InlineData("http://playwright:8931/mcp", true)]
    [InlineData("ftp://example.com/mcp", false)]
    [InlineData("https://user:pass@example.com/mcp", false)]
    [InlineData("https://example.com/mcp#frag", false)]
    [InlineData("not-a-url", false)]
    public void try_normalize_url_rejects_unsafe_or_invalid_urls(string raw, bool valid)
    {
        McpRules.TryNormalizeUrl(raw, out var uri, out _).ShouldBe(valid);
        if (valid) uri.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("X-API-Key", true)]
    [InlineData("X-Custom-Auth-1", true)]
    [InlineData("Authorization", true)]
    [InlineData("Host", false)]
    [InlineData("MCP-Session-Id", false)]
    [InlineData("Cookie", false)]
    [InlineData("Bad Header", false)]
    [InlineData("", false)]
    public void try_validate_header_name_blocks_reserved_and_invalid(string raw, bool valid)
    {
        McpRules.TryValidateHeaderName(raw, out var normalized, out _).ShouldBe(valid);
        if (valid) normalized.ShouldBe(raw.Trim());
    }

    [Fact]
    public void build_tool_name_sanitizes_caps_and_dedupes()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var a = McpRules.BuildToolName("pw", "browser.navigate-url!", used);
        a.ShouldBe("mcp_pw_browser_navigate_url");

        var dup = McpRules.BuildToolName("pw", "browser.navigate-url!", used);
        dup.ShouldBe("mcp_pw_browser_navigate_url_2");

        var longName = McpRules.BuildToolName("myserver", new string('x', 80), used);
        longName.Length.ShouldBeLessThanOrEqualTo(McpRules.MaxToolNameLength);
        longName.ShouldStartWith("mcp_myserver_");
    }
}
