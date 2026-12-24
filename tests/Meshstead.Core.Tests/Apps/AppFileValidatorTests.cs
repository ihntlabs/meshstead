using System.Text;
using Meshstead.Apps;

namespace Meshstead.Core.Tests.Apps;

public sealed class AppFileValidatorTests
{
    [Fact]
    public void accepts_magic_byte_verified_raster_images_and_pdf()
    {
        AppFileValidator.Validate([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00], "pic.bin", "application/octet-stream")
            .ShouldBe(AppFileValidationResult.Ok("image/png"));

        AppFileValidator.Validate([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10], "pic.txt", "text/plain")
            .ShouldBe(AppFileValidationResult.Ok("image/jpeg"));

        AppFileValidator.Validate("GIF89a\x01\x00"u8, "anim.bin")
            .ShouldBe(AppFileValidationResult.Ok("image/gif"));

        AppFileValidator.Validate("RIFF\x24\x00\x00\x00WEBPVP8 "u8, "photo.webp")
            .ShouldBe(AppFileValidationResult.Ok("image/webp"));

        AppFileValidator.Validate("%PDF-1.7\n%âãÏÓ"u8, "receipt.dat")
            .ShouldBe(AppFileValidationResult.Ok("application/pdf"));
    }

    [Fact]
    public void accepts_strict_utf8_text_csv_and_json()
    {
        AppFileValidator.Validate("hello world\nline 2"u8, "notes.txt")
            .ShouldBe(AppFileValidationResult.Ok("text/plain"));

        AppFileValidator.Validate("date,amount\n2026-01-01,42.00"u8, "budget.csv")
            .ShouldBe(AppFileValidationResult.Ok("text/csv"));

        AppFileValidator.Validate("a,b\n1,2"u8, "data.dat", "text/csv")
            .ShouldBe(AppFileValidationResult.Ok("text/csv"));

        AppFileValidator.Validate("""{"ok":true,"items":[1,2]}"""u8, "state.txt")
            .ShouldBe(AppFileValidationResult.Ok("application/json"));
    }

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>")]
    [InlineData("  \n\t <SVG width='10'></SVG>")]
    [InlineData("<?xml version=\"1.0\"?><svg></svg>")]
    [InlineData("<!DOCTYPE html><html><body>hi</body></html>")]
    [InlineData("<html><head></head></html>")]
    [InlineData("<SCRIPT>alert(1)</SCRIPT>")]
    public void rejects_svg_html_xml_and_script_even_when_disguised_as_text_or_png(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        AppFileValidator.Validate(bytes, "photo.png", "image/png").IsValid.ShouldBeFalse();

        // Also rejected with leading UTF-8 BOM.
        var withBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bytes).ToArray();
        AppFileValidator.Validate(withBom, "note.txt", "text/plain").IsValid.ShouldBeFalse();
    }

    [Fact]
    public void rejects_empty_oversized_invalid_utf8_and_binary_payloads()
    {
        AppFileValidator.Validate([], "empty.txt").IsValid.ShouldBeFalse();
        AppFileValidator.Validate(new byte[AppStorageSettings.DefaultMaxFileBytes + 1], "big.png").IsValid.ShouldBeFalse();
        AppFileValidator.Validate(new byte[129], "custom.txt", "text/plain", maxFileBytes: 128).IsValid.ShouldBeFalse();
        AppFileValidator.Validate(Enumerable.Repeat((byte)'a', 128).ToArray(), "custom.txt", "text/plain", maxFileBytes: 128).IsValid.ShouldBeTrue();
        AppFileValidator.Validate("hello\0world"u8, "nul.txt").IsValid.ShouldBeFalse();
        AppFileValidator.Validate([0xFF, 0xFE, 0xFD], "bad.bin").IsValid.ShouldBeFalse();
        AppFileValidator.Validate("MZ\x90\x00\x03\x00"u8, "evil.exe", "image/png").IsValid.ShouldBeFalse();
    }

    [Fact]
    public void sanitize_file_name_strips_paths_control_chars_and_clamps_length()
    {
        AppFileDocument.SanitizeFileName("../../etc/passwd").ShouldBe("passwd");
        AppFileDocument.SanitizeFileName(@"C:\temp\my:photo?.png").ShouldBe("my_photo_.png");
        AppFileDocument.SanitizeFileName("   \u202E\u200B  ").ShouldBe("file");
        AppFileDocument.SanitizeFileName(".").ShouldBe("file");
        AppFileDocument.SanitizeFileName("..").ShouldBe("file");

        var veryLong = new string('a', 200) + ".webp";
        var sanitized = AppFileDocument.SanitizeFileName(veryLong);
        sanitized.Length.ShouldBeLessThanOrEqualTo(AppFileDocument.MaxFileNameLength);
        sanitized.ShouldEndWith(".webp");
    }
}
