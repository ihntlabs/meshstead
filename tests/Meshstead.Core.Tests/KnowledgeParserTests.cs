using System.Text;
using Meshstead.Knowledge;
using PdfLexer;
using PdfLexer.DOM;
using PdfLexer.Fonts;
using PdfLexer.Writing;

namespace Meshstead.Core.Tests;

public class KnowledgeParserTests
{
    [Fact]
    public void obsidian_parser_extracts_frontmatter_tags_aliases_and_wikilinks()
    {
        var md = """
            ---
            title: Architecture Overview
            tags:
              - "#architecture"
              - design/v2
            aliases: [Arch Overview, System Design]
            ---
            See [[Runbook|the runbook]], [[Deployment#Prod]], and ![[diagram.png]].

            Inline #backend and #ops/k8s tags here.
            Ignore https://example.com/docs#section and `code #not-a-tag [[not-a-link]]`.

            ```csharp
            // #also-not-a-tag [[also-not-a-link]]
            ```
            """;

        var parsed = ObsidianMarkdownParser.Parse(md, fallbackTitle: "fallback");

        parsed.Title.ShouldBe("Architecture Overview");
        parsed.Tags.ShouldBe(["architecture", "design/v2", "backend", "ops/k8s"], ignoreOrder: true);
        parsed.Aliases.ShouldBe(["Arch Overview", "System Design"]);
        parsed.Links.ShouldBe(["Runbook", "Deployment", "diagram.png"]);
        parsed.Body.ShouldNotContain("aliases:");
    }

    [Fact]
    public void obsidian_parser_falls_back_gracefully_on_malformed_yaml()
    {
        var md = """
            ---
            title: [unclosed bracket
            tags: : :
            ---
            # Fallback Heading

            Body with #valid-tag and [[SomeNote]].
            """;

        var parsed = ObsidianMarkdownParser.Parse(md, fallbackTitle: "file-name");

        parsed.Title.ShouldBe("Fallback Heading");
        parsed.Tags.ShouldContain("valid-tag");
        parsed.Links.ShouldContain("SomeNote");
    }

    [Fact]
    public void chunker_tracks_heading_hierarchy_and_splits_large_sections_with_overlap()
    {
        var para1 = string.Join(" ", Enumerable.Repeat("Alpha sentence one.", 35)); // ~700 chars
        var para2 = string.Join(" ", Enumerable.Repeat("Beta sentence two.", 35));  // ~665 chars
        var md = $"""
            # Root
            ## Section A
            ### Deep
            ```bash
            # Not a heading inside code
            ```
            {para1}

            {para2}

            ## Section B
            Short body.
            """;

        var chunks = KnowledgeChunker.Chunk(md, targetChars: 800, overlapChars: 120);

        chunks.Count.ShouldBeGreaterThanOrEqualTo(3);
        chunks[0].HeadingPath.ShouldBe("Root > Section A > Deep");
        chunks[1].HeadingPath.ShouldBe("Root > Section A > Deep");
        chunks[^1].HeadingPath.ShouldBe("Root > Section B");
        chunks[^1].Text.ShouldContain("Short body.");
    }

    [Fact]
    public void pdf_extractor_extracts_page_delimited_markdown_and_rejects_corrupt_or_oversized()
    {
        // Build a minimal 2-page PDF in memory using PdfLexer.
        byte[] pdfBytes;
        using (var doc = PdfDocument.Create())
        {
            var page1 = doc.AddPage();
            using (var writer = page1.GetWriter())
            {
                writer.Font(Standard14Font.GetHelvetica(), 12)
                    .TextMove(72, 720)
                    .Text("Hello Page One");
            }
            var page2 = doc.AddPage();
            using (var writer = page2.GetWriter())
            {
                writer.Font(Standard14Font.GetHelvetica(), 12)
                    .TextMove(72, 720)
                    .Text("Hello Page Two");
            }
            pdfBytes = doc.Save();
        }

        var ok = PdfTextExtractor.TryExtract(pdfBytes);
        ok.Success.ShouldBeTrue(ok.Error);
        ok.PageCount.ShouldBe(2);
        ok.Markdown.ShouldContain("## Page 1");
        ok.Markdown.ShouldContain("Hello Page One");
        ok.Markdown.ShouldContain("## Page 2");
        ok.Markdown.ShouldContain("Hello Page Two");

        var corrupt = PdfTextExtractor.TryExtract(Encoding.UTF8.GetBytes("not a pdf"));
        corrupt.Success.ShouldBeFalse();
        corrupt.Error.ShouldNotBeNullOrWhiteSpace();

        var empty = PdfTextExtractor.TryExtract([]);
        empty.Success.ShouldBeFalse();

        var oversized = PdfTextExtractor.TryExtract(new byte[PdfTextExtractor.MaxPdfBytes + 1]);
        oversized.Success.ShouldBeFalse();
        oversized.Error!.ShouldContain("25 MB");
    }

    [Fact]
    public void document_path_normalization_rejects_traversal_and_leading_slash()
    {
        KnowledgeDocument.TryNormalizePath(@"docs\guide\intro.md", out var norm, out _).ShouldBeTrue();
        norm.ShouldBe("docs/guide/intro.md");

        KnowledgeDocument.TryNormalizePath("/etc/passwd", out _, out _).ShouldBeFalse();
        KnowledgeDocument.TryNormalizePath("../secret.md", out _, out _).ShouldBeFalse();
        KnowledgeDocument.TryNormalizePath("a/../b.md", out _, out _).ShouldBeFalse();
        KnowledgeDocument.TryNormalizePath(new string('a', 301), out _, out _).ShouldBeFalse();
    }
}
