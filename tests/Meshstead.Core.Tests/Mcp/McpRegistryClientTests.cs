using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;

namespace Meshstead.Core.Tests.Mcp;

public class McpRegistryClientTests
{
    private sealed class StubTransport(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : IConnectionTransport
    {
        public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) => new Handler(respond);

        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task search_combines_curated_and_official_registry_entries_and_dedups()
    {
        Uri? requestedUri = null;
        var payload = """
            {
              "servers": [
                {
                  "server": {
                    "name": "com.microsoft/mslearn",
                    "title": "Microsoft Learn",
                    "description": "Duplicate of curated mslearn entry",
                    "remotes": [{ "type": "streamable-http", "url": "https://learn.microsoft.com/api/mcp" }]
                  }
                },
                {
                  "server": {
                    "name": "io.github.example/linear-mcp",
                    "title": "Linear MCP",
                    "description": "Manage Linear issues and projects.",
                    "websiteUrl": "https://linear.app/mcp",
                    "repository": { "url": "https://github.com/example/linear-mcp" },
                    "remotes": [
                      {
                        "type": "streamable-http",
                        "url": "https://mcp.linear.app/mcp",
                        "headers": [{ "name": "Authorization", "isSecret": true, "description": "Linear OAuth or personal API token" }]
                      }
                    ]
                  }
                },
                {
                  "server": {
                    "name": "io.github.example/old-sqlite",
                    "description": "Stale older version should be skipped.",
                    "packages": [{ "registryType": "pypi", "identifier": "old-sqlite" }]
                  },
                  "_meta": {
                    "io.modelcontextprotocol.registry/official": { "isLatest": false }
                  }
                },
                {
                  "name": "io.github.example/sqlite-tools",
                  "description": "Read and query SQLite databases.",
                  "packages": [
                    {
                      "registryType": "pypi",
                      "identifier": "mcp-server-sqlite",
                      "transport": { "type": "stdio" },
                      "environmentVariables": [
                        { "name": "SQLITE_DB_PATH", "isSecret": false, "isRequired": true, "description": "Path inside /workspace", "default": "/workspace/test.db" },
                        { "name": "DATA_DIR" }
                      ]
                    }
                  ]
                },
                {
                  "name": "io.github.example/github-stdio",
                  "title": "GitHub Stdio",
                  "description": "GitHub tools via npm.",
                  "packages": [
                    {
                      "registryType": "npm",
                      "identifier": "@modelcontextprotocol/server-github",
                      "environmentVariables": [{ "name": "GITHUB_PERSONAL_ACCESS_TOKEN" }, { "name": "PATH" }]
                    }
                  ]
                }
              ]
            }
            """;

        var client = new McpRegistryClient(new StubTransport(req =>
        {
            requestedUri = req.RequestUri;
            return Task.FromResult(JsonResponse(payload));
        }));

        var result = await client.SearchAsync("", 10, CancellationToken.None);

        result.Warning.ShouldBeNull();
        requestedUri.ShouldNotBeNull();
        requestedUri.AbsoluteUri.ShouldContain("registry.modelcontextprotocol.io/v0/servers?version=latest&limit=10");

        // Curated entries come first and are not duplicated by the identical mslearn remote URL; old versions are skipped.
        result.Items.Count(i => i.Url == "https://learn.microsoft.com/api/mcp").ShouldBe(1);
        result.Items.Any(i => i.Id == "io.github.example/old-sqlite").ShouldBeFalse();

        var linear = result.Items.Single(i => i.Name == "Linear MCP");
        linear.Transport.ShouldBe("http");
        linear.Slug.ShouldBe("linear_mcp");
        linear.Url.ShouldBe("https://mcp.linear.app/mcp");
        linear.AuthKind.ShouldBe("bearer");
        linear.AuthHint.ShouldBe("Linear OAuth or personal API token");
        linear.WebsiteUrl.ShouldBe("https://linear.app/mcp");
        linear.Source.ShouldBe("registry");

        var sqlite = result.Items.Single(i => i.Id == "io.github.example/sqlite-tools");
        sqlite.Transport.ShouldBe("stdio");
        sqlite.Command.ShouldBe("uvx");
        sqlite.Args.ShouldBe(["mcp-server-sqlite"]);
        sqlite.EnvKeys.ShouldBe(["SQLITE_DB_PATH", "DATA_DIR"]);
        sqlite.EnvVars.ShouldBe([
            new McpRegistryEnvVar("SQLITE_DB_PATH", false, "Path inside /workspace", true, "/workspace/test.db"),
            new McpRegistryEnvVar("DATA_DIR", false),
        ]);

        // Reserved env keys like PATH are stripped by ExtractEnvVars.
        var gh = result.Items.Single(i => i.Name == "GitHub Stdio");
        gh.Command.ShouldBe("npx");
        gh.Args.ShouldBe(["-y", "@modelcontextprotocol/server-github"]);
        gh.EnvKeys.ShouldBe(["GITHUB_PERSONAL_ACCESS_TOKEN"]);
        gh.EnvVars.ShouldBe([new McpRegistryEnvVar("GITHUB_PERSONAL_ACCESS_TOKEN", true)]);
    }

    [Fact]
    public async Task search_returns_curated_entries_with_warning_when_registry_fails()
    {
        var client = new McpRegistryClient(new StubTransport(_ =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"))));

        var result = await client.SearchAsync("microsoft", 10, CancellationToken.None);

        result.Warning.ShouldNotBeNullOrWhiteSpace();
        var mslearn = result.Items.ShouldHaveSingleItem();
        mslearn.Slug.ShouldBe("mslearn");
        mslearn.Source.ShouldBe("curated");
    }

    [Fact]
    public async Task search_returns_curated_with_http_status_warning_when_upstream_errors()
    {
        var client = new McpRegistryClient(new StubTransport(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))));

        var result = await client.SearchAsync("playwright", 10, CancellationToken.None);

        result.Warning.ShouldNotBeNull();
        result.Warning.ShouldContain("502");
        var playwright = result.Items.ShouldHaveSingleItem();
        playwright.Slug.ShouldBe("playwright");
        playwright.Command.ShouldBe("npx");
        playwright.Args.ShouldBe([
            "-y",
            "@playwright/mcp@latest",
            "--headless",
            "--browser",
            "chromium",
            "--executable-path",
            "/usr/bin/chromium",
            "--no-sandbox",
            "--isolated",
        ]);
    }
}
