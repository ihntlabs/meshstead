using Meshstead.Artifacts;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Artifacts;

public class FilePartDataTests
{
    private static FilePartData Part(string title = "plot.png", long size = 86_016, FileProvenance? provenance = null) => new(
        ArtifactIds.New(), title, "image/png", size, new string('a', 64), FileDisplay.Image, false,
        provenance ?? FileProvenance.Workspace());

    private static string OldShapeJson(string id) =>
        "{\"artifactId\":\"" + id + "\",\"title\":\"Headlines\",\"mediaType\":\"text/plain\",\"size\":12,\"sha256\":\"" + new string('a', 64) +
        "\",\"display\":\"text\",\"source\":true,\"provenance\":{\"class\":\"supplied\",\"by\":\"workspace\",\"tool\":null,\"label\":\"From the agent's workspace\"}}";

    [Fact]
    public void data_stored_before_the_extension_existed_still_loads_with_none()
    {
        var id = ArtifactIds.New();

        var data = FilePartData.TryParse(OldShapeJson(id)).ShouldNotBeNull();

        data.Title.ShouldBe("Headlines");
        data.FileExtension.ShouldBeNull();
    }

    [Fact]
    public void an_extension_survives_the_round_trip_and_none_adds_no_field()
    {
        var with = Part() with { FileExtension = "html" };

        FilePartData.TryParse(with.ToJson()).ShouldNotBeNull().FileExtension.ShouldBe("html");
        with.ToJson().ShouldContain("\"fileExtension\":\"html\"");
        Part().ToJson().ShouldNotContain("fileExtension");
    }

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
        FileProvenance.GeneratedBy("generate_image").ShouldBe(new FileProvenance("supplied", "tool", "generate_image", "Generated image"));
        Part(provenance: FileProvenance.GeneratedBy("generate_image")).Summary().ShouldBe("File: plot.png, 84 KB, generated image");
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
        var part = Part(provenance: FileProvenance.FromTool("web_fetch")) with { MediaType = "text/plain", Display = FileDisplay.Text, Source = true };
        var json = part.ToJson();

        FilePartData.TryParse(json).ShouldBe(part);

        using (var doc = System.Text.Json.JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            root.GetProperty("artifactId").GetString().ShouldBe(part.ArtifactId);
            root.GetProperty("display").GetString().ShouldBe("text");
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
    public void a_part_is_accepted_only_as_the_sniffer_could_have_made_it()
    {
        var png = Part();

        // Controls: what the sniffer emits round-trips, for every type it can produce.
        FilePartData.TryParse(png.ToJson()).ShouldBe(png);
        FilePartData.TryParse((png with { Display = FileDisplay.Download }).ToJson()).ShouldNotBeNull();
        foreach (var type in new[] { "image/jpeg", "image/gif", "image/webp" })
        {
            FilePartData.TryParse((png with { MediaType = type }).ToJson()).ShouldNotBeNull(type);
        }

        var text = png with { MediaType = "text/plain", Display = FileDisplay.Text, Source = true };
        FilePartData.TryParse(text.ToJson()).ShouldBe(text);
        var json = png with { MediaType = "application/json", Display = FileDisplay.Text };
        FilePartData.TryParse(json.ToJson()).ShouldBe(json);
        var binary = png with { MediaType = "application/octet-stream", Display = FileDisplay.Download };
        FilePartData.TryParse(binary.ToJson()).ShouldBe(binary);

        // A type the sniffer never emits, however it is shown.
        foreach (var display in Enum.GetValues<FileDisplay>())
        {
            FilePartData.TryParse((png with { MediaType = "text/html", Display = display }).ToJson()).ShouldBeNull($"text/html {display}");
            FilePartData.TryParse((png with { MediaType = "image/svg+xml", Display = display }).ToJson()).ShouldBeNull($"svg {display}");
        }

        // A display the type could not have, and a source flag where it does not belong.
        FilePartData.TryParse((png with { Display = FileDisplay.Text }).ToJson()).ShouldBeNull("png as text");
        FilePartData.TryParse((png with { MediaType = "text/plain" }).ToJson()).ShouldBeNull("text as image");
        FilePartData.TryParse((text with { Display = FileDisplay.Download }).ToJson()).ShouldBeNull("text as download");
        FilePartData.TryParse((json with { Display = FileDisplay.Image }).ToJson()).ShouldBeNull("json as image");
        FilePartData.TryParse((binary with { Display = FileDisplay.Text }).ToJson()).ShouldBeNull("binary as text");
        FilePartData.TryParse((png with { Source = true }).ToJson()).ShouldBeNull("png as source");
        FilePartData.TryParse((json with { Source = true }).ToJson()).ShouldBeNull("json as source");
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void a_part_with_a_bad_hash_is_null(string sha) =>
        FilePartData.TryParse((Part() with { Sha256 = sha }).ToJson()).ShouldBeNull();

    [Fact]
    public void a_part_needs_a_title_of_at_most_120_characters()
    {
        FilePartData.TryParse(Part(title: new string('t', 120)).ToJson()).ShouldNotBeNull();
        FilePartData.TryParse(Part(title: new string('t', 121)).ToJson()).ShouldBeNull();
        FilePartData.TryParse(Part(title: "").ToJson()).ShouldBeNull();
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
