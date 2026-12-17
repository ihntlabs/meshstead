using System.IO.Compression;
using System.Text;
using Meshstead.Extensions;
using Meshstead.Mcp;
using Shouldly;

namespace Meshstead.Core.Tests.Extensions;

public class ExtensionPackCodecTests
{
    private static MemoryStream BuildZip(params (string Path, string Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void parse_zip_extracts_plugin_metadata_http_and_stdio_servers_skills_and_capabilities()
    {
        using var zip = BuildZip(
            ("my-pack-main/.claude-plugin/plugin.json", """
                {
                  "id": "acme-ops",
                  "name": "Acme Ops",
                  "version": "1.2.0",
                  "description": "Ops tools and runbooks",
                  "author": { "name": "Acme" },
                  "homepage": "https://acme.example.test/pack",
                  "category": "Operations"
                }
                """),
            ("my-pack-main/.mcp.json", """
                {
                  "mcpServers": {
                    "acme_api": {
                      "url": "https://mcp.acme.example.test/mcp",
                      "headers": { "Authorization": "Bearer ${ACME_TOKEN}" }
                    },
                    "acme_cli": {
                      "command": "npx",
                      "args": ["-y", "@acme/mcp@latest"],
                      "env": {
                        "ACME_ENV": "prod",
                        "ACME_API_KEY": "${ACME_API_KEY}"
                      }
                    }
                  }
                }
                """),
            ("my-pack-main/__MACOSX/._plugin.json", "ignored"),
            ("my-pack-main/skills/incident-triage/SKILL.md", """
                ---
                name: incident-triage
                description: Triage production alerts step by step.
                ---

                Always check recent deploys before escalating.
                """),
            ("my-pack-main/skills/incident-triage/scripts/check.sh", "#!/bin/sh\necho ok\n"));

        var res = ExtensionPackCodec.ParseZip(zip);
        res.Ok.ShouldBeTrue(res.Error);
        var pack = res.Pack!;

        pack.Slug.ShouldBe("acme-ops");
        pack.Name.ShouldBe("Acme Ops");
        pack.PackVersion.ShouldBe("1.2.0");
        pack.Author.ShouldBe("Acme");
        pack.Homepage.ShouldBe("https://acme.example.test/pack");
        pack.Category.ShouldBe("Operations");

        pack.McpServers.Count.ShouldBe(2);
        var httpSrv = pack.McpServers.Single(s => s.Slug == "acme_api");
        httpSrv.Transport.ShouldBe(McpTransportKind.Http);
        httpSrv.AuthKind.ShouldBe(McpAuthKind.Bearer);
        httpSrv.RequiresAuthSecret.ShouldBeTrue();

        var stdioSrv = pack.McpServers.Single(s => s.Slug == "acme_cli");
        stdioSrv.Transport.ShouldBe(McpTransportKind.Stdio);
        stdioSrv.Command.ShouldBe("npx");
        stdioSrv.Args.ShouldBe(["-y", "@acme/mcp@latest"]);
        stdioSrv.PlainEnv["ACME_ENV"].ShouldBe("prod");
        stdioSrv.SecretEnvKeys.ShouldBe(["ACME_API_KEY"]);

        pack.Skills.Count.ShouldBe(1);
        pack.Skills[0].Name.ShouldBe("incident-triage");
        pack.Skills[0].Files.Select(f => f.Path).ShouldBe(["scripts/check.sh"]);

        pack.Capabilities.HasStdioCommands.ShouldBeTrue();
        pack.Capabilities.HasSkillScripts.ShouldBeTrue();
        pack.Capabilities.NetworkHosts.ShouldBe(["mcp.acme.example.test"]);
        pack.Capabilities.RequiredSecretKeys.ShouldBe(["acme_api:token", "acme_cli:ACME_API_KEY"]);
        pack.Capabilities.ScriptPaths.ShouldBe(["incident-triage/scripts/check.sh"]);
        pack.Warnings.Count.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void parse_zip_rejects_zip_slip_and_empty_packs()
    {
        using var traversal = BuildZip(("../evil.json", "{}"));
        var r1 = ExtensionPackCodec.ParseZip(traversal);
        r1.Ok.ShouldBeFalse();
        r1.Error!.ShouldContain("unsafe");

        using var empty = BuildZip(("plugin.json", """{ "name": "Empty Pack" }"""));
        var r2 = ExtensionPackCodec.ParseZip(empty);
        r2.Ok.ShouldBeFalse();
        r2.Error!.ShouldContain("at least one");
    }

    [Fact]
    public void parse_manifest_json_validates_and_normalizes_inline_pack()
    {
        var json = """
        {
          "name": "Linear Custom",
          "version": "2.0.0",
          "mcpServers": {
            "linear_custom": { "url": "https://mcp.linear.app/mcp", "authKind": "oauth" }
          },
          "skills": [
            { "markdown": "---\nname: linear-helper\ndescription: Helps with Linear.\n---\n\nSearch before creating." }
          ]
        }
        """;

        var res = ExtensionPackCodec.ParseManifestJson(json);
        res.Ok.ShouldBeTrue(res.Error);
        res.Pack!.Slug.ShouldBe("linear-custom");
        res.Pack.McpServers.Single().AuthKind.ShouldBe(McpAuthKind.OAuth);
        res.Pack.Skills.Single().Name.ShouldBe("linear-helper");
        res.Pack.Capabilities.NetworkHosts.ShouldBe(["mcp.linear.app"]);
    }

    [Fact]
    public void curated_starter_catalog_entries_are_valid_and_out_of_process()
    {
        ExtensionPackCatalog.All.Count.ShouldBeGreaterThanOrEqualTo(4);
        foreach (var pack in ExtensionPackCatalog.All)
        {
            ExtensionPackRules.TryNormalizeSlug(pack.Slug, out _, out var err).ShouldBeTrue(err);
            pack.Name.ShouldNotBeNullOrWhiteSpace();
            pack.Description.ShouldNotBeNullOrWhiteSpace();
            (pack.McpServers.Count + pack.Skills.Count).ShouldBeGreaterThan(0);
        }
    }
}
