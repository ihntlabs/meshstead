using System.Text;
using Meshstead.Artifacts;

namespace Meshstead.Core.Tests.Artifacts;

public class MediaSnifferTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 0, 0, 0, 0];
    private static readonly byte[] Gif87 = [.. "GIF87a"u8, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] Gif89 = [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] Webp = [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WEBP"u8, .. "VP8 "u8];

    // A sniff of a whole small file: the head is the file, and the text checks read the same bytes.
    private static Sniffed Sniff(byte[] bytes, long? size = null)
    {
        var strict = new UTF8Encoding(false, true);
        bool IsText()
        {
            try
            {
                var text = strict.GetString(bytes);
                return !text.Contains('\0');
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        bool IsJson()
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(bytes);
                return doc.RootElement.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array;
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        }

        return MediaSniffer.Sniff(bytes.AsSpan(0, Math.Min(bytes.Length, 512)), size ?? bytes.Length, IsText, IsJson);
    }

    public static TheoryData<string, string> Images => new()
    {
        { "png", "image/png" },
        { "jpeg", "image/jpeg" },
        { "gif87", "image/gif" },
        { "gif89", "image/gif" },
        { "webp", "image/webp" },
    };

    private static byte[] Head(string name) => name switch
    {
        "png" => Png,
        "jpeg" => Jpeg,
        "gif87" => Gif87,
        "gif89" => Gif89,
        _ => Webp,
    };

    [Theory]
    [MemberData(nameof(Images))]
    public void the_four_image_types_are_known_by_their_bytes(string name, string type)
    {
        var sniffed = Sniff(Head(name));
        sniffed.MediaType.ShouldBe(type);
        sniffed.Display.ShouldBe(FileDisplay.Image);
        sniffed.Source.ShouldBeFalse();
    }

    [Fact]
    public void an_image_over_ten_mib_is_a_download_row()
    {
        var twoMib = Sniff(Png, 2_097_152);
        twoMib.Display.ShouldBe(FileDisplay.Image);

        var atLimit = Sniff(Png, MediaSniffer.InlineImageBytes);
        atLimit.Display.ShouldBe(FileDisplay.Image);

        var over = Sniff(Png, MediaSniffer.InlineImageBytes + 1);
        over.MediaType.ShouldBe("image/png");
        over.Display.ShouldBe(FileDisplay.Download);
    }

    [Fact]
    public void html_named_like_an_image_is_text()
    {
        // The sniffer never sees a name: HTML saved as plot.png is still HTML, and it is shown as source, not run.
        var sniffed = Sniff(Encoding.UTF8.GetBytes("<!DOCTYPE html><html><script>alert(1)</script></html>"));
        sniffed.MediaType.ShouldBe("text/plain");
        sniffed.Display.ShouldBe(FileDisplay.Text);
        sniffed.Source.ShouldBeTrue();
    }

    [Theory]
    [InlineData("<!doctype html><p>x</p>")]
    [InlineData("<html><body></body></html>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]
    [InlineData("<?xml version=\"1.0\"?><a/>")]
    [InlineData("<SVG xmlns=\"http://www.w3.org/2000/svg\"/>")]
    public void svg_and_xml_are_source_text(string text)
    {
        foreach (var prefix in new[] { "", "\uFEFF", "  \r\n\t", "\uFEFF  \n" })
        {
            var sniffed = Sniff(Encoding.UTF8.GetBytes(prefix + text));
            sniffed.MediaType.ShouldBe("text/plain", $"prefix {prefix.Length}");
            sniffed.Display.ShouldBe(FileDisplay.Text);
            sniffed.Source.ShouldBeTrue($"prefix {prefix.Length}");
        }
    }

    [Fact]
    public void a_png_header_followed_by_html_is_a_png()
    {
        var bytes = new List<byte>(Png);
        bytes.AddRange("<html><script>alert(1)</script></html>"u8.ToArray());
        var sniffed = Sniff([.. bytes]);
        sniffed.MediaType.ShouldBe("image/png");
        sniffed.Display.ShouldBe(FileDisplay.Image);
        sniffed.Source.ShouldBeFalse();
    }

    [Theory]
    [InlineData("GIF89a<html><script>alert(1)</script></html>")]
    [InlineData("GIF87a{\"a\":1}")]
    public void a_header_whose_rest_is_valid_text_is_still_an_image(string text)
    {
        // Valid ASCII throughout, so the text checks would pass if they were asked first: the magic bytes win.
        var sniffed = Sniff(Encoding.UTF8.GetBytes(text));
        sniffed.MediaType.ShouldBe("image/gif");
        sniffed.Display.ShouldBe(FileDisplay.Image);
        sniffed.Source.ShouldBeFalse();
    }

    [Fact]
    public void json_is_known_by_parsing()
    {
        var json = Sniff("""{"a":1}"""u8.ToArray());
        json.MediaType.ShouldBe("application/json");
        json.Display.ShouldBe(FileDisplay.Text);
        json.Source.ShouldBeFalse();

        Sniff("[1,2]"u8.ToArray()).MediaType.ShouldBe("application/json");

        var broken = Sniff("""{"a":"""u8.ToArray());
        broken.MediaType.ShouldBe("text/plain");
        broken.Display.ShouldBe(FileDisplay.Text);

        // A bare scalar parses, but the root is not an object or an array.
        Sniff("42"u8.ToArray()).MediaType.ShouldBe("text/plain");
    }

    [Fact]
    public void invalid_utf8_or_a_nul_is_a_download()
    {
        foreach (var bytes in new[] { new byte[] { 0x68, 0x69, 0xC3, 0x28 }, "a\0b"u8.ToArray() })
        {
            var sniffed = Sniff(bytes);
            sniffed.MediaType.ShouldBe("application/octet-stream");
            sniffed.Display.ShouldBe(FileDisplay.Download);
        }
    }

    [Fact]
    public void text_over_two_mib_is_a_download()
    {
        var atLimit = MediaSniffer.Sniff("hello"u8, MediaSniffer.TextPreviewBytes, () => true, () => false);
        atLimit.MediaType.ShouldBe("text/plain");

        var over = new byte[MediaSniffer.TextPreviewBytes + 1];
        Array.Fill(over, (byte)'a');
        var sniffed = Sniff(over);
        sniffed.MediaType.ShouldBe("application/octet-stream");
        sniffed.Display.ShouldBe(FileDisplay.Download);
    }

    [Fact]
    public void the_whole_file_is_not_read_for_a_download_or_an_image()
    {
        // The whole-file checks cost a full read, so they are not called when the magic bytes or the size already decide.
        var calls = 0;
        MediaSniffer.Sniff(Png, 100, () => { calls++; return true; }, () => { calls++; return true; });
        MediaSniffer.Sniff("x"u8, MediaSniffer.TextPreviewBytes + 1, () => { calls++; return true; }, () => { calls++; return true; });
        calls.ShouldBe(0);
    }
}
