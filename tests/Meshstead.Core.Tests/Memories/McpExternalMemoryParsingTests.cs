using Meshstead.Memories;
using Shouldly;

namespace Meshstead.Core.Tests.Memories;

public class McpExternalMemoryParsingTests
{
    [Fact]
    public void parse_text_or_json_handles_mem0_json_and_plain_markdown()
    {
        var mem0Json = """{"results":[{"id":"m1","memory":"Lives in Tennessee"},{"id":"m2","memory":"Prefers dark roast"}]}""";
        var mem0Entries = HttpExternalMemoryProvider.ParseTextOrJson(mem0Json, 10);
        mem0Entries.Count.ShouldBe(2);
        mem0Entries[0].Text.ShouldBe("Lives in Tennessee");
        mem0Entries[0].ExternalId.ShouldBe("m1");
        mem0Entries[1].Text.ShouldBe("Prefers dark roast");

        var emptyJson = """{"results":[]}""";
        HttpExternalMemoryProvider.ParseTextOrJson(emptyJson, 10).ShouldBeEmpty();

        var markdown = "- User likes hiking\n- User prefers TypeScript";
        var mdEntries = HttpExternalMemoryProvider.ParseTextOrJson(markdown, 10);
        mdEntries.ShouldHaveSingleItem().Text.ShouldBe(markdown);

        HttpExternalMemoryProvider.ParseTextOrJson("   ", 10).ShouldBeEmpty();
    }
}
