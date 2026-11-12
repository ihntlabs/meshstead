using Meshstead.Artifacts;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Artifacts;

public class FilePartDataTests
{
    private static FilePartData Part(string title = "plot.png", long size = 86_016, FileProvenance? provenance = null) => new(
        ArtifactIds.New(), title, "image/png", size, new string('a', 64), FileDisplay.Image, false,
        provenance ?? FileProvenance.Workspace());

    [Fact]
    public void the_summary_reads_as_the_spec_says() =>
        Part().Summary().ShouldBe("File: plot.png, 84 KB, from the agent's workspace");

    [Fact]
    public void a_tool_label_is_lower_cased_in_the_summary() =>
        Part(provenance: FileProvenance.FromTool("web_fetch")).Summary().ShouldBe("File: plot.png, 84 KB, fetched by web_fetch");

    [Fact]
    public void a_summary_is_cut_at_500_characters_without_splitting_a_pair()
    {
        // "File: " is 6 chars, so 493 'a' puts the emoji across the cut at 500.
        var summary = Part(title: new string('a', 493) + "\U0001F600" + "xyz").Summary();
        summary.Length.ShouldBeLessThanOrEqualTo(500);
        summary.Length.ShouldBe(499);
        char.IsHighSurrogate(summary[^1]).ShouldBeFalse();
    }

    [Fact]
    public void provenance_has_the_fixed_labels()
    {
        FileProvenance.Workspace().ShouldBe(new FileProvenance("supplied", "workspace", null, "From the agent's workspace"));
        FileProvenance.FromTool("web_fetch").ShouldBe(new FileProvenance("supplied", "tool", "web_fetch", "Fetched by web_fetch"));
    }

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(500, "500 bytes")]
    [InlineData(1_023, "1023 bytes")]
    [InlineData(1_024, "1 KB")]
    [InlineData(86_016, "84 KB")]
    [InlineData(1_048_575, "1023 KB")]
    [InlineData(1_048_576, "1.0 MB")]
    [InlineData(3_355_443, "3.2 MB")]
    public void sizes_read_as_people_say_them(long bytes, string text) => FileSizes.Text(bytes).ShouldBe(text);

    [Fact]
    public void sizes_use_the_invariant_culture()
    {
        var before = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            FileSizes.Text(3_355_443).ShouldBe("3.2 MB");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    [Fact]
    public void json_round_trips_and_garbage_is_null()
    {
        var part = Part(provenance: FileProvenance.FromTool("web_fetch")) with { Display = FileDisplay.Download, Source = true };
        var json = part.ToJson();

        FilePartData.TryParse(json).ShouldBe(part);

        using (var doc = System.Text.Json.JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            root.GetProperty("artifactId").GetString().ShouldBe(part.ArtifactId);
            root.GetProperty("display").GetString().ShouldBe("download");
            root.GetProperty("source").GetBoolean().ShouldBeTrue();
            root.GetProperty("provenance").GetProperty("class").GetString().ShouldBe("supplied");
        }

        foreach (var garbage in new[] { "", "   ", "not json", "{", "[]", "null", "42", "{}", """{"artifactId":1}""", """{"display":"sideways"}""" })
        {
            FilePartData.TryParse(garbage).ShouldBeNull(garbage);
        }
    }

    [Fact]
    public void a_part_missing_its_fields_or_with_a_bad_id_is_null()
    {
        var good = Part();
        var json = good.ToJson();
        FilePartData.TryParse(json.Replace(good.ArtifactId, "../x")).ShouldBeNull();
        FilePartData.TryParse(json.Replace("\"display\":\"image\"", "\"display\":\"sideways\"")).ShouldBeNull();
        FilePartData.TryParse(json.Replace("\"display\":\"image\"", "\"display\":0")).ShouldBeNull();
        FilePartData.TryParse(json.Replace("\"provenance\":", "\"other\":")).ShouldBeNull();
        FilePartData.TryParse((good with { Size = -1 }).ToJson()).ShouldBeNull();
    }

    [Fact]
    public void ids_are_32_lowercase_hex_and_random()
    {
        var a = ArtifactIds.New();
        var b = ArtifactIds.New();
        a.ShouldNotBe(b);
        ArtifactIds.IsValid(a).ShouldBeTrue();
        a.Length.ShouldBe(32);

        ArtifactIds.IsValid(a.ToUpperInvariant()).ShouldBeFalse();
        ArtifactIds.IsValid(a[..31]).ShouldBeFalse();
        ArtifactIds.IsValid("../x").ShouldBeFalse();
        ArtifactIds.IsValid(null).ShouldBeFalse();
        ArtifactIds.IsValid(a + "\n").ShouldBeFalse();
    }

    [Fact]
    public void the_file_part_kind_is_fixed_forever()
    {
        TurnPartKinds.File.ShouldBe("file");
        TurnPartKinds.FileVersion.ShouldBe(1);
    }
}
