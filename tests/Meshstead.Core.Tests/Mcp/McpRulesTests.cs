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

    [Theory]
    [InlineData("npx", true)]
    [InlineData("uvx", true)]
    [InlineData("/usr/local/bin/mcp-server", true)]
    [InlineData("", false)]
    [InlineData("npx -y foo", false)]
    public void try_validate_command_rejects_blank_or_whitespace(string raw, bool valid)
    {
        McpRules.TryValidateCommand(raw, out _, out _).ShouldBe(valid);
    }

    [Theory]
    [InlineData("LINEAR_API_KEY", true)]
    [InlineData("A_1", true)]
    [InlineData("lowercase", false)]
    [InlineData("PATH", false)]
    [InlineData("HTTP_PROXY", false)]
    [InlineData("LD_PRELOAD", false)]
    [InlineData("MESHSTEAD_SECRET", false)]
    public void try_validate_env_key_blocks_lowercase_and_reserved_names(string raw, bool valid)
    {
        McpRules.TryValidateEnvKey(raw, out _, out _).ShouldBe(valid);
    }

    [Theory]
    [InlineData("trusted", true, McpTrustLevel.Trusted)]
    [InlineData(" TRUSTED ", true, McpTrustLevel.Trusted)]
    [InlineData("untrusted", true, McpTrustLevel.Untrusted)]
    [InlineData("unTrusted", true, McpTrustLevel.Untrusted)]
    [InlineData("", false, null)]
    [InlineData("   ", false, null)]
    [InlineData(null, false, null)]
    [InlineData("partial", false, null)]
    public void try_parse_trust_level_rejects_null_blank_and_unknown(string? raw, bool expectedOk, McpTrustLevel? expected)
    {
        McpRules.TryParseTrustLevel(raw, out var actual).ShouldBe(expectedOk);
        if (expectedOk) actual.ShouldBe(expected!.Value);
    }

    [Fact]
    public void is_downgraded_destructive_matches_trusted_non_verb_destructive_hint_without_override()
    {
        var sendInvoice = new McpToolSpec("send_invoice", "mcp_bill_send_invoice", "Send invoice", "{}", ToolEffect.Destructive, ReadOnlyHint: false, DestructiveHint: true);
        var deleteInvoice = new McpToolSpec("delete_invoice", "mcp_bill_delete_invoice", "Delete invoice", "{}", ToolEffect.Destructive, ReadOnlyHint: false, DestructiveHint: true);
        var readInvoice = new McpToolSpec("get_invoice", "mcp_bill_get_invoice", "Get invoice", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false);

        var trusted = new McpServer { Slug = "bill", Name = "Billing", Trust = McpTrustLevel.Trusted };
        McpRules.IsDowngradedDestructive(trusted, sendInvoice).ShouldBeTrue();
        McpRules.IsDowngradedDestructive(trusted, deleteInvoice).ShouldBeFalse();
        McpRules.IsDowngradedDestructive(trusted, readInvoice).ShouldBeFalse();

        var untrusted = new McpServer { Slug = "bill", Name = "Billing", Trust = McpTrustLevel.Untrusted };
        McpRules.IsDowngradedDestructive(untrusted, sendInvoice).ShouldBeFalse();

        var overridden = new McpServer
        {
            Slug = "bill",
            Name = "Billing",
            Trust = McpTrustLevel.Trusted,
            ToolEffectOverrides = new Dictionary<string, ToolEffect> { ["send_invoice"] = ToolEffect.Destructive },
        };
        McpRules.IsDowngradedDestructive(overridden, sendInvoice).ShouldBeFalse();
    }
}
