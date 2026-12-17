using Meshstead.Mcp;
using Meshstead.Skills;

namespace Meshstead.Extensions;

/// <summary>
/// Built-in curated starter catalog of Portable Extension Packs (<c>MCP + SKILL.md</c>) that run strictly
/// out-of-process (remote Streamable HTTP / OAuth 2.1 or sandboxed <c>stdio</c>).
/// </summary>
public static class ExtensionPackCatalog
{
    public static IReadOnlyList<ParsedExtensionPack> All { get; } =
    [
        BuildLinear(),
        BuildNotion(),
        BuildPlaywright(),
        BuildContext7(),
    ];

    public static ParsedExtensionPack? Find(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        return All.FirstOrDefault(p => string.Equals(p.Slug, slug.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static ParsedExtensionPack BuildLinear() =>
        ExtensionPackCodec.BuildParsedPack(
            (
                Slug: "linear",
                Name: "Linear",
                PackVersion: "1.0.0",
                Description: "Issue tracking, sprint planning, and project triage via Linear's official remote OAuth 2.1 MCP server and workflow skill.",
                Author: "Meshstead",
                Homepage: "https://linear.app/docs/mcp",
                Category: "Developer"
            ),
            [
                new ParsedExtensionMcpServer(
                    Slug: "linear",
                    Name: "Linear",
                    Transport: McpTransportKind.Http,
                    Url: "https://mcp.linear.app/mcp",
                    AuthKind: McpAuthKind.OAuth,
                    AuthHeaderName: null,
                    OAuthScopes: null,
                    Command: null,
                    Args: [],
                    PlainEnv: new Dictionary<string, string>(StringComparer.Ordinal),
                    SecretEnvKeys: [],
                    RequiresAuthSecret: false),
            ],
            [
                new SkillPack(
                    Name: "linear-triage",
                    Description: "Triage, search, and update Linear issues and cycles cleanly using Linear MCP tools.",
                    Body: """
                    # Linear Workflow

                    Use the connected `mcp_linear_*` tools to inspect, search, and update Linear issues and projects.

                    ## Guidelines
                    - Search existing issues before creating duplicates.
                    - Summarize issue state, priority, assignee, and cycle clearly when reporting status.
                    - Confirm destructive or bulk state updates before applying them unless explicitly requested.
                    """,
                    Files: [],
                    Dropped: []),
            ]);

    private static ParsedExtensionPack BuildNotion() =>
        ExtensionPackCodec.BuildParsedPack(
            (
                Slug: "notion",
                Name: "Notion",
                PackVersion: "1.0.0",
                Description: "Search pages, read specs, and update Notion databases via Notion's remote OAuth 2.1 MCP server and workspace skill.",
                Author: "Meshstead",
                Homepage: "https://developers.notion.com/docs/mcp",
                Category: "Productivity"
            ),
            [
                new ParsedExtensionMcpServer(
                    Slug: "notion",
                    Name: "Notion",
                    Transport: McpTransportKind.Http,
                    Url: "https://mcp.notion.com/mcp",
                    AuthKind: McpAuthKind.OAuth,
                    AuthHeaderName: null,
                    OAuthScopes: null,
                    Command: null,
                    Args: [],
                    PlainEnv: new Dictionary<string, string>(StringComparer.Ordinal),
                    SecretEnvKeys: [],
                    RequiresAuthSecret: false),
            ],
            [
                new SkillPack(
                    Name: "notion-docs",
                    Description: "Search, summarize, and organize Notion pages and databases using Notion MCP tools.",
                    Body: """
                    # Notion Workspace Workflow

                    Use the connected `mcp_notion_*` tools to search pages, read structured specs, and update database entries.

                    ## Guidelines
                    - Search by page title or parent database before creating new pages.
                    - Preserve existing database property schemas when adding or updating records.
                    """,
                    Files: [],
                    Dropped: []),
            ]);

    private static ParsedExtensionPack BuildPlaywright() =>
        ExtensionPackCodec.BuildParsedPack(
            (
                Slug: "playwright",
                Name: "Playwright Browser",
                PackVersion: "1.0.0",
                Description: "Sandboxed browser automation and DOM inspection via @playwright/mcp running inside Meshstead.Sandbox.",
                Author: "Meshstead",
                Homepage: "https://github.com/microsoft/playwright-mcp",
                Category: "Automation"
            ),
            [
                new ParsedExtensionMcpServer(
                    Slug: "playwright",
                    Name: "Playwright",
                    Transport: McpTransportKind.Stdio,
                    Url: null,
                    AuthKind: McpAuthKind.None,
                    AuthHeaderName: null,
                    OAuthScopes: null,
                    Command: "npx",
                    Args: ["-y", "@playwright/mcp@latest"],
                    PlainEnv: new Dictionary<string, string>(StringComparer.Ordinal),
                    SecretEnvKeys: [],
                    RequiresAuthSecret: false),
            ],
            [
                new SkillPack(
                    Name: "playwright-verify",
                    Description: "Drive sandboxed Playwright MCP browser sessions to inspect pages, verify flows, and capture screenshots.",
                    Body: """
                    # Playwright Browser Automation

                    Use `mcp_playwright_*` tools to navigate pages, inspect accessibility snapshots, and verify interactive web flows.

                    ## Guidelines
                    - Prefer accessibility snapshots over raw HTML dumps to keep context concise.
                    - Never enter personal passwords or secrets into untrusted sites; ask the user to complete logins or captchas directly.
                    """,
                    Files: [],
                    Dropped: []),
            ]);

    private static ParsedExtensionPack BuildContext7() =>
        ExtensionPackCodec.BuildParsedPack(
            (
                Slug: "context7",
                Name: "Context7 Docs",
                PackVersion: "1.0.0",
                Description: "Up-to-date framework and library documentation lookup over remote Streamable HTTP MCP.",
                Author: "Meshstead",
                Homepage: "https://context7.com",
                Category: "Developer"
            ),
            [
                new ParsedExtensionMcpServer(
                    Slug: "context7",
                    Name: "Context7",
                    Transport: McpTransportKind.Http,
                    Url: "https://mcp.context7.com/mcp",
                    AuthKind: McpAuthKind.None,
                    AuthHeaderName: null,
                    OAuthScopes: null,
                    Command: null,
                    Args: [],
                    PlainEnv: new Dictionary<string, string>(StringComparer.Ordinal),
                    SecretEnvKeys: [],
                    RequiresAuthSecret: false),
            ],
            [
                new SkillPack(
                    Name: "context7-docs",
                    Description: "Look up current API documentation and version-specific examples via Context7 before coding.",
                    Body: """
                    # Context7 Documentation Lookup

                    Use `mcp_context7_*` tools to resolve library IDs and fetch version-accurate API documentation and examples before implementing unfamiliar APIs.
                    """,
                    Files: [],
                    Dropped: []),
            ]);
}
