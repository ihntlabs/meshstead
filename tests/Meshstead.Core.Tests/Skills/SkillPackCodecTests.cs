using System.IO.Compression;
using System.Text;
using Meshstead.Skills;

namespace Meshstead.Core.Tests.Skills;

public class SkillPackCodecTests
{
    [Fact]
    public void markdown_round_trips_with_yaml_special_characters()
    {
        const string name = "deploy-notes";
        const string description = "How to deploy: check logs, \"verify\" health #1";
        const string body = "# Steps\n\n1. Check the logs.\n2. Verify health.";

        var md = SkillPackCodec.SerializeMarkdown(name, description, body);
        var parsed = SkillPackCodec.ParseMarkdown(md);

        parsed.Ok.ShouldBeTrue(parsed.Error);
        parsed.Value!.Name.ShouldBe(name);
        parsed.Value.Description.ShouldBe(description);
        parsed.Value.Body.ShouldBe(body);
        parsed.Value.Files.ShouldBeEmpty();
        parsed.Value.Dropped.ShouldBeEmpty();
    }

    [Fact]
    public void markdown_strips_bom_normalizes_crlf_and_records_extra_frontmatter_in_dropped()
    {
        var md = "\uFEFF---\r\nname: my-skill\r\ndescription: A short description\r\nlicense: MIT\r\nallowed-tools: bash\r\n---\r\n\r\nHello world.\r\n";
        var parsed = SkillPackCodec.ParseMarkdown(md);

        parsed.Ok.ShouldBeTrue(parsed.Error);
        parsed.Value!.Name.ShouldBe("my-skill");
        parsed.Value.Description.ShouldBe("A short description");
        parsed.Value.Body.ShouldBe("Hello world.\n");
        parsed.Value.Dropped.ShouldBe(["frontmatter:license", "frontmatter:allowed-tools"]);
    }

    [Theory]
    [InlineData("no frontmatter here")]
    [InlineData("---\nname: [unclosed\n---\n\nBody")]
    [InlineData("---\ndescription: Missing name\n---\n\nBody")]
    [InlineData("---\nname: valid-name\n---\n\nBody")]
    [InlineData("---\nname: Invalid_Name\ndescription: Good desc\n---\n\nBody")]
    [InlineData("---\nname: a\ndescription: Too short name\n---\n\nBody")]
    [InlineData("---\nname: valid-name\ndescription: Good desc\n---\n\n   \n")]
    public void markdown_rejects_invalid_frontmatter_or_empty_body(string markdown)
    {
        var parsed = SkillPackCodec.ParseMarkdown(markdown);
        parsed.Ok.ShouldBeFalse();
        parsed.Error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void markdown_rejects_invalid_utf8_nul_and_oversized_body()
    {
        var badUtf8 = new byte[] { 0xFF, 0xFE, 0x00 };
        SkillPackCodec.ParseMarkdown(badUtf8).Ok.ShouldBeFalse();

        var withNul = "---\nname: valid-name\ndescription: Desc\n---\n\nHello\0World";
        SkillPackCodec.ParseMarkdown(withNul).Ok.ShouldBeFalse();

        var tooLongBody = new string('a', SkillLimits.MaxBodyBytes + 1);
        var oversized = $"---\nname: valid-name\ndescription: Desc\n---\n\n{tooLongBody}";
        SkillPackCodec.ParseMarkdown(oversized).Ok.ShouldBeFalse();

        // Oversized frontmatter on string overload must also be rejected before YAML parsing
        var hugeFm = new string('a', SkillPackCodec.MaxMarkdownBytes + 1);
        var oversizedFm = $"---\nname: valid-name\ndescription: {hugeFm}\n---\n\nBody";
        SkillPackCodec.ParseMarkdown(oversizedFm).Ok.ShouldBeFalse();

        // Duplicate YAML keys throw ArgumentException in YamlStream.Load; must fail cleanly
        const string duplicateKeys = "---\nname: valid-name\nname: other-name\ndescription: Desc\n---\n\nBody";
        SkillPackCodec.ParseMarkdown(duplicateKeys).Ok.ShouldBeFalse();
    }

    [Fact]
    public void zip_round_trips_skill_md_and_resource_files()
    {
        const string name = "zip-skill";
        const string description = "Packaged skill with files";
        const string body = "Use references/guide.md.";
        SkillFile[] files =
        [
            new("references/guide.md", "# Guide\nRead carefully."),
            new("scripts/check.sh", "#!/bin/sh\necho ok\n"),
            new("templates/issue.md", "## Issue\n"),
        ];

        var zipBytes = SkillPackCodec.SerializeZip(name, description, body, files);
        using var ms = new MemoryStream(zipBytes);
        var parsed = SkillPackCodec.ParseZip(ms);

        parsed.Ok.ShouldBeTrue(parsed.Error);
        parsed.Value!.Name.ShouldBe(name);
        parsed.Value.Description.ShouldBe(description);
        parsed.Value.Body.ShouldBe(body);
        parsed.Value.Files.ShouldBe(files);
    }

    [Theory]
    [InlineData("../evil.md")]
    [InlineData("zip-skill/../../evil.md")]
    [InlineData("zip-skill/references/./notes.md")]
    [InlineData("zip-skill\\references\\notes.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:evil.md")]
    public void zip_rejects_zip_slip_and_unsafe_paths(string maliciousEntry)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "zip-skill/SKILL.md", "---\nname: zip-skill\ndescription: Desc\n---\n\nBody");
            WriteEntry(archive, maliciousEntry, "pwned");
        }
        ms.Position = 0;

        var parsed = SkillPackCodec.ParseZip(ms);
        parsed.Ok.ShouldBeFalse();
    }

    [Fact]
    public void zip_rejects_files_outside_allowed_directories_or_over_limits()
    {
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteEntry(archive, "zip-skill/SKILL.md", "---\nname: zip-skill\ndescription: Desc\n---\n\nBody");
                WriteEntry(archive, "zip-skill/assets/bad.txt", "nope");
            }
            ms.Position = 0;
            SkillPackCodec.ParseZip(ms).Ok.ShouldBeFalse();
        }

        // Too many files (> MaxFiles = 50)
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteEntry(archive, "zip-skill/SKILL.md", "---\nname: zip-skill\ndescription: Desc\n---\n\nBody");
                for (var i = 0; i < SkillLimits.MaxFiles + 1; i++)
                    WriteEntry(archive, $"zip-skill/references/f{i}.md", "x");
            }
            ms.Position = 0;
            SkillPackCodec.ParseZip(ms).Ok.ShouldBeFalse();
        }

        // Total file bytes > MaxFilesBytes (2 MB)
        var huge = new string('x', SkillLimits.MaxFilesBytes + 10);
        SkillPackCodec.ValidateFiles([new SkillFile("references/huge.txt", huge)]).Ok.ShouldBeFalse();
    }

    [Fact]
    public void zip_rejects_non_utf8_and_nul_in_resource_files()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "zip-skill/SKILL.md", "---\nname: zip-skill\ndescription: Desc\n---\n\nBody");
            var entry = archive.CreateEntry("zip-skill/references/bin.dat");
            using var s = entry.Open();
            s.Write([0xFF, 0xFE, 0x00, 0x01]);
        }
        ms.Position = 0;

        SkillPackCodec.ParseZip(ms).Ok.ShouldBeFalse();
    }

    [Fact]
    public void zip_rejects_corrupted_deflate_entry_without_throwing()
    {
        var validZip = SkillPackCodec.SerializeZip("zip-skill", "Desc", "Body", [new SkillFile("references/a.md", new string('a', 128))]);
        // Corrupt a byte inside the compressed payload / CRC area near the end of the first/second entry
        var corrupted = (byte[])validZip.Clone();
        for (var i = 40; i < Math.Min(corrupted.Length, 90); i++)
            corrupted[i] ^= 0xFF;

        using var ms = new MemoryStream(corrupted);
        var parsed = SkillPackCodec.ParseZip(ms);
        parsed.Ok.ShouldBeFalse();
    }

    private static void WriteEntry(ZipArchive archive, string path, string text)
    {
        var entry = archive.CreateEntry(path);
        using var s = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }
}
