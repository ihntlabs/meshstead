using Meshstead.Artifacts;

namespace Meshstead.Core.Tests.Artifacts;

/// <summary>
/// The extension a shared file keeps and the download name made from the title and that extension. The title is the agent's
/// words for the file, so on its own it can lose the extension a download needs.
/// </summary>
public class ArtifactFileNamesTests
{
    [Theory]
    [InlineData("outputs/x.html", "html")]
    [InlineData("outputs/headlines-2026-11-17.html", "html")]
    [InlineData("outputs/REPORT.CSV", "csv")]
    [InlineData("outputs/Plot.PnG", "png")]
    [InlineData("outputs/clip.mp4", "mp4")]
    [InlineData("outputs/archive.tar.gz", "gz")]
    [InlineData("outputs/sub.dir/deep/x.json", "json")]
    [InlineData("outputs/x.0123456789", "0123456789")]
    public void the_extension_is_the_last_segments_text_after_the_final_dot_in_lower_case(string path, string expected) =>
        ArtifactFileNames.Extension(path).ShouldBe(expected);

    [Theory]
    [InlineData("outputs/Makefile")]
    [InlineData("outputs/.env")]
    [InlineData("outputs/.gitignore")]
    [InlineData("outputs/report.")]
    [InlineData("outputs/...")]
    [InlineData("outputs/x.01234567890")]
    [InlineData("outputs/x.ht ml")]
    [InlineData("outputs/x.hé")]
    [InlineData("outputs/x.рф")]
    [InlineData("outputs/x.ht\u200Bml")]
    [InlineData("outputs/x.html\u202E")]
    [InlineData("outputs/x.html\n")]
    [InlineData("outputs/x.ht\0ml")]
    [InlineData("outputs/x.ht\\ml")]
    [InlineData("outputs/x.h-t")]
    [InlineData("outputs/x.h_t")]
    [InlineData("outputs/dir.d/c")]
    [InlineData("outputs/a.b/c")]
    [InlineData("outputs/dir.d/")]
    [InlineData("")]
    [InlineData("x")]
    public void a_name_without_a_plain_extension_has_none(string path) => ArtifactFileNames.Extension(path).ShouldBeNull();

    [Theory]
    [InlineData("html", "html")]
    [InlineData("HTML", "html")]
    [InlineData("mp4", "mp4")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(".html", null)]
    [InlineData("ht/ml", null)]
    [InlineData("html\r\nSet-Cookie: x=1", null)]
    [InlineData("html\u200B", null)]
    [InlineData("hé", null)]
    [InlineData("01234567890", null)]
    public void a_stored_extension_is_kept_only_when_it_is_plain(string? stored, string? expected) =>
        ArtifactFileNames.Normalize(stored).ShouldBe(expected);

    [Theory]
    [InlineData("Headlines — Tuesday 17 November 2026", "html", "Headlines — Tuesday 17 November 2026.html")]
    [InlineData("report", "csv", "report.csv")]
    [InlineData("report.csv", "csv", "report.csv")]
    [InlineData("REPORT.CSV", "csv", "REPORT.CSV")]
    [InlineData("Report.Csv", "csv", "Report.Csv")]
    [InlineData("notes.v2", "txt", "notes.v2.txt")]
    [InlineData("report.csv", "txt", "report.csv.txt")]
    [InlineData("csv", "csv", "csv.csv")]
    [InlineData("data", null, "data")]
    [InlineData("data.html", null, "data.html")]
    [InlineData("report", "h/t", "report")]
    [InlineData("report", "csv\r\nSet-Cookie: x=1", "report")]
    public void the_download_name_is_the_title_with_the_extension_once(string title, string? extension, string expected) =>
        ArtifactFileNames.DownloadName(title, extension).ShouldBe(expected);
}
