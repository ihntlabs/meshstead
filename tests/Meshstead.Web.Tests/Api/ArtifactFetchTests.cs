using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// How a shared file is served (GET /api/threads/{threadId}/artifacts/{id}) and how a thread's files are listed
/// (GET /api/threads/{threadId}/files). Only the four picture types are shown inline; everything else is an attachment,
/// served as plain text or as bytes, and every answer is sandboxed and never cached. Who may fetch is FileLeakTests'.
/// </summary>
[Collection("meshstead")]
public class ArtifactFetchTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string? Header(IScenarioResult r, string name) =>
        r.Context.Response.Headers.TryGetValue(name, out var v) ? v.ToString() : null;

    private static async Task<byte[]> BodyAsync(IScenarioResult r)
    {
        var body = r.Context.Response.Body;
        if (body.CanSeek) body.Position = 0;
        using var copy = new MemoryStream();
        await body.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static void ShouldHaveTheFixedHeaders(IScenarioResult r)
    {
        Header(r, "X-Content-Type-Options").ShouldBe("nosniff");
        Header(r, "Cache-Control").ShouldBe("private, no-store");
        Header(r, "Cross-Origin-Resource-Policy").ShouldBe("same-origin");
        Header(r, "Content-Security-Policy").ShouldBe("sandbox; default-src 'none'");
    }

    [Fact]
    public async Task a_png_is_served_inline_with_exactly_the_listed_headers()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Png());

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        (await BodyAsync(r)).ShouldBe(SeedFile.PngBytes);
        Header(r, "Content-Type").ShouldBe("image/png");
        Header(r, "Content-Length").ShouldBe(SeedFile.PngBytes.Length.ToString());
        ShouldHaveTheFixedHeaders(r);
        // A picture is shown inline, and its filename is only what a Download click saves it as.
        Header(r, "Content-Disposition").ShouldBe("inline; filename*=UTF-8''chart.png");
        // Nothing else: no Accept-Ranges, ETag or Last-Modified (range requests and revalidation are not offered).
        r.Context.Response.Headers.Keys.Where(k => k != "Date").Order(StringComparer.OrdinalIgnoreCase)
            .ShouldBe(new[] { "Cache-Control", "Content-Disposition", "Content-Length", "Content-Security-Policy", "Content-Security-Policy-Report-Only", "Content-Type",
                "Cross-Origin-Resource-Policy", "Permissions-Policy", "Referrer-Policy", "Strict-Transport-Security",
                "X-Content-Type-Options", "X-Frame-Options" }, ignoreOrder: false, customMessage: "a header beyond the listed ones");
    }

    [Fact]
    public async Task an_image_type_that_is_not_one_of_the_four_is_a_text_attachment()
    {
        // The parser refuses image/svg+xml, so no part can project it: the record is stored directly, as a store that let it
        // through would leave it. The route must still decide by its own four-type list, not by "image/".
        var fam = await f.FamilyAsync();
        var bytes = "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray();
        var id = await f.SeedArtifactRecordAsync(fam.GThread, $"room:{fam.G}", bytes, "image/svg+xml", "text", "drawing.svg");

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        Header(r, "Content-Type").ShouldBe("text/plain; charset=utf-8");
        Header(r, "Content-Disposition").ShouldBe("attachment; filename*=UTF-8''drawing.svg");
        ShouldHaveTheFixedHeaders(r);
    }

    [Fact]
    public async Task a_head_request_never_returns_the_file()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("the words", "notes.txt"));

        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Head.Url($"/api/threads/{fam.GThread}/artifacts/{id}");
            s.IgnoreStatusCode();
        });

        // Only GET is routed, so HEAD matches no endpoint: ASP.NET's bare 404 (not a refusal of ours, so not the problem body one
        // carries), with nothing about the file.
        r.Status().ShouldBe(404);
        (await r.ReadAsTextAsync()).ShouldBeEmpty();
        r.Context.Response.Headers.Keys.Where(k => k != "Date").Order(StringComparer.OrdinalIgnoreCase)
            .ShouldBe(new[] { "Content-Security-Policy", "Content-Security-Policy-Report-Only", "Permissions-Policy", "Referrer-Policy", "Strict-Transport-Security", "X-Content-Type-Options", "X-Frame-Options" });

        // Control: a GET of the same id by the same person is served, so the 404 is the method's, not the file's.
        var get = await f.FetchAsync(fam.Amanda, fam.GThread, id);
        get.Status().ShouldBe(200);
        (await get.ReadAsTextAsync()).ShouldBe("the words");
    }

    public static TheoryData<string, FileDisplay, string, string> NotPictures => new()
    {
        { "text/plain", FileDisplay.Text, "plain words\n", "text/plain; charset=utf-8" },
        { "application/json", FileDisplay.Text, "{\"a\":1}", "text/plain; charset=utf-8" },
        { "application/octet-stream", FileDisplay.Download, "\u0001\u0002 not text", "application/octet-stream" },
    };

    [Theory]
    [MemberData(nameof(NotPictures))]
    public async Task everything_else_is_an_attachment(string mediaType, FileDisplay display, string content, string served)
    {
        var fam = await f.FamilyAsync();
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", new SeedFile(bytes, mediaType, display, Title: "report.dat"));

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        (await BodyAsync(r)).ShouldBe(bytes);
        Header(r, "Content-Type").ShouldBe(served);
        Header(r, "Content-Length").ShouldBe(bytes.Length.ToString());
        ShouldHaveTheFixedHeaders(r);
        Header(r, "Content-Disposition").ShouldBe("attachment; filename*=UTF-8''report.dat");
    }

    [Fact]
    public async Task an_svg_is_served_as_a_text_attachment()
    {
        var fam = await f.FamilyAsync();
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>";
        var bytes = System.Text.Encoding.UTF8.GetBytes(svg);
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}",
            new SeedFile(bytes, "text/plain", FileDisplay.Text, Source: true, Title: "drawing.svg"));

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        (await BodyAsync(r)).ShouldBe(bytes);
        Header(r, "Content-Type").ShouldBe("text/plain; charset=utf-8");
        Header(r, "Content-Disposition").ShouldBe("attachment; filename*=UTF-8''drawing.svg");
        ShouldHaveTheFixedHeaders(r);
    }

    private static string DownloadedAs(IScenarioResult r)
    {
        const string prefix = "attachment; filename*=UTF-8''";
        var header = Header(r, "Content-Disposition").ShouldNotBeNull();
        header.ShouldStartWith(prefix);
        return Uri.UnescapeDataString(header[prefix.Length..]);
    }

    [Fact]
    public async Task an_attachment_is_named_by_its_title_and_the_files_extension()
    {
        var fam = await f.FamilyAsync();
        var file = SeedFile.Text("<h1>Headlines</h1>\n", "Headlines \u2014 Tuesday 17 November 2026") with { FileExtension = "html" };
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", file);

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        DownloadedAs(r).ShouldBe("Headlines \u2014 Tuesday 17 November 2026.html");
        Header(r, "Content-Type").ShouldBe("text/plain; charset=utf-8");
    }

    [Fact]
    public async Task a_title_already_ending_in_the_extension_is_downloaded_as_it_is()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("a,b\n", "Report.CSV") with { FileExtension = "csv" });

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        DownloadedAs(r).ShouldBe("Report.CSV");
    }

    [Fact]
    public async Task a_file_shared_before_extensions_were_kept_downloads_by_its_title_alone()
    {
        var fam = await f.FamilyAsync();
        var id = ArtifactIds.New();
        var bytes = System.Text.Encoding.UTF8.GetBytes("<h1>old</h1>\n");
        await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .WriteAsync(fam.GThread, id, new MemoryStream(bytes), 1_000_000, CancellationToken.None);
        // The part's data exactly as it was stored then: no fileExtension field at all.
        var oldJson = "{\"artifactId\":\"" + id + "\",\"title\":\"Headlines\",\"mediaType\":\"text/plain\",\"size\":" + bytes.Length + ",\"sha256\":\""
            + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))
            + "\",\"display\":\"text\",\"source\":true,\"provenance\":{\"class\":\"supplied\",\"by\":\"workspace\",\"tool\":null,\"label\":\"From the agent's workspace\"}}";
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(fam.GThread, new Meshstead.Rooms.TurnPartAdded(Guid.NewGuid(), 1, id, Meshstead.Rooms.TurnPartKinds.File,
                Meshstead.Rooms.TurnPartKinds.FileVersion, "c1", "File: Headlines", oldJson, $"room:{fam.G}", DateTimeOffset.UtcNow));
            await session.SaveChangesAsync();
        }
        await using (var q = f.Query())
            (await q.LoadAsync<ChatArtifact>(id)).ShouldNotBeNull().FileExtension.ShouldBeNull();

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        DownloadedAs(r).ShouldBe("Headlines");
    }

    [Fact]
    public async Task a_stored_extension_that_is_not_plain_is_left_off_and_cannot_add_a_header()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedArtifactRecordAsync(fam.GThread, $"room:{fam.G}", System.Text.Encoding.UTF8.GetBytes("x"), "text/plain", "text", "Notes",
            fileExtension: "txt\r\nSet-Cookie: stolen=1");

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        r.Context.Response.Headers["Content-Disposition"].Count.ShouldBe(1);
        foreach (var (name, values) in r.Context.Response.Headers)
            foreach (var v in values)
                v!.IndexOfAny(['\r', '\n']).ShouldBe(-1, $"header {name} carries a line break");
        DownloadedAs(r).ShouldBe("Notes");
    }

    private static string InlineAs(IScenarioResult r)
    {
        const string prefix = "inline; filename*=UTF-8''";
        var header = Header(r, "Content-Disposition").ShouldNotBeNull();
        header.ShouldStartWith(prefix);
        return Uri.UnescapeDataString(header[prefix.Length..]);
    }

    private static void ShouldBeShownInline(IScenarioResult r)
    {
        r.Status().ShouldBe(200);
        Header(r, "Content-Type").ShouldBe("image/png");
        ShouldHaveTheFixedHeaders(r);
        Header(r, "Content-Disposition").ShouldStartWith("inline;");
    }

    [Fact]
    public async Task a_picture_shared_with_a_title_without_an_extension_is_still_inline_and_is_named_with_its_extension()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Png("Sales chart \u2014 Q3") with { FileExtension = "png" });

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        ShouldBeShownInline(r);
        (await BodyAsync(r)).ShouldBe(SeedFile.PngBytes);
        InlineAs(r).ShouldBe("Sales chart \u2014 Q3.png");
    }

    [Fact]
    public async Task a_picture_title_already_ending_in_the_extension_is_not_doubled()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Png("Chart.PNG") with { FileExtension = "png" });

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        ShouldBeShownInline(r);
        InlineAs(r).ShouldBe("Chart.PNG");
    }

    [Fact]
    public async Task a_picture_shared_before_extensions_were_kept_keeps_its_title_alone()
    {
        var fam = await f.FamilyAsync();
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Png("Old chart"));

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        ShouldBeShownInline(r);
        InlineAs(r).ShouldBe("Old chart");
    }

    [Fact]
    public async Task a_picture_over_the_inline_size_is_marked_download_but_is_served_inline_with_its_name()
    {
        var fam = await f.FamilyAsync();
        var big = new SeedFile(SeedFile.PngBytes, "image/png", FileDisplay.Download, Title: "Big scan") with { FileExtension = "png" };
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", big);
        await using (var q = f.Query())
            (await q.LoadAsync<ChatArtifact>(id))!.Display.ShouldBe("download");

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        ShouldBeShownInline(r);
        InlineAs(r).ShouldBe("Big scan.png");
    }

    [Fact]
    public async Task a_picture_title_with_a_newline_or_a_stored_odd_extension_cannot_add_a_header()
    {
        var fam = await f.FamilyAsync();
        const string title = "x.png\r\nSet-Cookie: stolen=1";
        var seeded = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Png(title) with { FileExtension = "png" });
        var record = await f.SeedArtifactRecordAsync(fam.GThread, $"room:{fam.G}", SeedFile.PngBytes, "image/png", "image", "Chart",
            fileExtension: "png\r\nSet-Cookie: stolen=1");

        foreach (var id in new[] { seeded, record })
        {
            var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

            ShouldBeShownInline(r);
            r.Context.Response.Headers.ContainsKey("Set-Cookie").ShouldBeFalse();
            r.Context.Response.Headers["Content-Disposition"].Count.ShouldBe(1);
            foreach (var (name, values) in r.Context.Response.Headers)
                foreach (var v in values)
                    v!.IndexOfAny(['\r', '\n']).ShouldBe(-1, $"header {name} carries a line break");
        }
        var plain = await f.FetchAsync(fam.Amanda, fam.GThread, record);
        InlineAs(plain).ShouldBe("Chart");
    }

    [Fact]
    public async Task a_title_with_a_newline_cannot_add_a_header()
    {
        var fam = await f.FamilyAsync();
        const string title = "a.txt\r\nSet-Cookie: stolen=1";
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text(title: title));
        await using (var q = f.Query())
            (await q.LoadAsync<ChatArtifact>(id))!.Title.ShouldBe(title); // the stored title really carries the line break

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(200);
        r.Context.Response.Headers.ContainsKey("Set-Cookie").ShouldBeFalse();
        r.Context.Response.Headers["Content-Disposition"].Count.ShouldBe(1);
        foreach (var (name, values) in r.Context.Response.Headers)
            foreach (var v in values)
                v!.IndexOfAny(['\r', '\n']).ShouldBe(-1, $"header {name} carries a line break");
        Header(r, "Content-Disposition").ShouldBe("attachment; filename*=UTF-8''a.txt%0D%0ASet-Cookie%3A%20stolen%3D1");
    }

    [Fact]
    public async Task the_listing_is_oldest_first_with_seq()
    {
        var fam = await f.FamilyAsync();
        var first = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("one"));
        var second = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Png());
        var third = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("three"));

        var listed = (await f.ListFilesAsync(fam.Amanda, fam.GThread))!;

        listed.Select(i => i.PartIdOf()).ShouldBe([first, second, third]);
        var seqs = listed.Select(i => i.GetProperty("seq").GetInt64()).ToList();
        seqs.ShouldBe(seqs.Order().Distinct().ToList());
        seqs[0].ShouldBeGreaterThan(0);

        // Each item is TurnPartView.From of its stored file: what the hub sends for it (FileLeakTests compares the two live).
        await using var q = f.Query();
        foreach (var item in listed)
        {
            var stored = (await q.LoadAsync<ChatArtifact>(item.PartIdOf()))!;
            FileFetchTestData.Normalized(item).ShouldBe(FileFetchTestData.Normalized(TurnPartView.From(stored)));
        }
    }

    [Fact]
    public async Task missing_bytes_are_a_404_and_are_logged_by_id_only()
    {
        var fam = await f.FamilyAsync();
        const string title = "secret-plans.txt";
        var id = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("the hidden words", title), writeBytes: false);
        var control = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("the hidden words", title));
        (await f.FetchAsync(fam.Amanda, fam.GThread, control)).Status().ShouldBe(200);
        f.Logs.Clear();

        var r = await f.FetchAsync(fam.Amanda, fam.GThread, id);

        r.Status().ShouldBe(404);
        // The same answer as every other refusal of a file (the loader's): the fixed RFC body, nothing about the file. Decided in the
        // method once the bytes are opened, it is written by TypedResults.Problem, and must not differ from the gate's in a byte or a header.
        (await r.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
        r.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        static async Task<string> ShapeAsync(IScenarioResult x) =>
            string.Join(";", x.Context.Response.Headers.Where(h => h.Key != "Date").OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => $"{h.Key}: {h.Value}"))
            + "|" + await x.ReadAsTextAsync();
        var refusedAtTheGate = await f.FetchAsync(fam.Gus, fam.GThread, id); // Gus is not in the shared room
        refusedAtTheGate.Status().ShouldBe(404);
        (await ShapeAsync(r)).ShouldBe(await ShapeAsync(refusedAtTheGate));
        var logs = f.Logs.Entries;
        logs.ShouldContain(e => e.Contains(id) && e.Contains(fam.GThread.ToString()));
        logs.ShouldNotContain(e => e.Contains(title) || e.Contains("the hidden words") || e.Contains("secret-plans"));
    }
}
