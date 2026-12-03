using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class SessionSearchTests
{
    [Fact]
    public void parse_terms_splits_quoted_phrases_and_words_deduplicates_and_caps()
    {
        SessionSearchTool.ParseTerms("""  "deploy 48"  yolo  "Deploy 48"  YOLO  migrations  """).ShouldBe(
            ["deploy 48", "yolo", "migrations"]);

        SessionSearchTool.ParseTerms(""" "unclosed phrase  """).ShouldBe(["unclosed phrase"]);
        SessionSearchTool.ParseTerms("   ").ShouldBeEmpty();

        var eleven = "one two three four five six seven eight nine ten eleven";
        SessionSearchTool.ParseTerms(eleven).Count.ShouldBe(SessionSearchTool.MaxTerms);
    }

    [Fact]
    public void excerpt_collapses_whitespace_and_centers_around_match()
    {
        SessionSearchTool.Excerpt("  hello\n\n  world   from\tmeshstead ", ["world"], 100)
            .ShouldBe("hello world from meshstead");

        var prefix = new string('a', 200);
        var suffix = new string('z', 200);
        var excerpt = SessionSearchTool.Excerpt($"{prefix} needle-marker {suffix}", ["needle-marker"], 60);
        excerpt.Length.ShouldBeLessThanOrEqualTo(60);
        excerpt.ShouldContain("needle-marker");
        excerpt.ShouldStartWith("...");
        excerpt.ShouldEndWith("...");
    }

    [Fact]
    public void tool_definition_is_read_only_and_in_memory_group()
    {
        var def = new SessionSearchTool().Definition;
        def.Name.ShouldBe("session_search");
        def.Effect.ShouldBe(ToolEffect.Read);
        def.Group.ShouldBe(ToolGroups.Memory);
    }
}
