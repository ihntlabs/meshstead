using System.Text;
using PdfLexer;

namespace Meshstead.Knowledge;

/// <summary>Result of extracting Markdown text from a PDF file.</summary>
public sealed record PdfExtractResult(bool Success, string Markdown, int PageCount, string? Error);

/// <summary>
/// Extracts page-delimited Markdown (<c>## Page N</c>) from PDF bytes using <see cref="PdfDocument"/>,
/// enforcing a 25 MB size cap and returning a clean error for corrupt or encrypted PDFs.
/// </summary>
public static class PdfTextExtractor
{
    public const int MaxPdfBytes = 25 * 1024 * 1024;

    public static PdfExtractResult TryExtract(byte[] pdfBytes)
    {
        if (pdfBytes is null || pdfBytes.Length == 0)
            return new PdfExtractResult(false, "", 0, "PDF content is empty.");

        if (pdfBytes.Length > MaxPdfBytes)
            return new PdfExtractResult(false, "", 0, $"PDF exceeds the {MaxPdfBytes / (1024 * 1024)} MB size limit.");

        if (!HasPdfHeader(pdfBytes))
            return new PdfExtractResult(false, "", 0, "Invalid PDF file: missing %PDF- header.");

        try
        {
            using var doc = PdfDocument.Open(pdfBytes);
            if (doc.Trailer.ContainsKey(PdfName.Encrypt))
                return new PdfExtractResult(false, "", 0, "Encrypted or password-protected PDFs are not supported.");

            var pageCount = doc.Pages.Count;
            if (pageCount == 0)
                return new PdfExtractResult(false, "", 0, "PDF contains no pages or could not be parsed.");

            var sb = new StringBuilder();
            for (var i = 0; i < pageCount; i++)
            {
                var text = doc.Pages[i].GetStructuredText().GetText()?.Trim() ?? "";
                if (i > 0) sb.AppendLine();
                sb.Append("## Page ").Append(i + 1).AppendLine();
                if (text.Length > 0)
                    sb.AppendLine(text);
            }

            return new PdfExtractResult(true, sb.ToString().TrimEnd(), pageCount, null);
        }
        catch (PdfLexerPasswordException)
        {
            return new PdfExtractResult(false, "", 0, "Encrypted or password-protected PDFs are not supported.");
        }
        catch (Exception ex) when (ex is PdfLexerException or InvalidOperationException or FormatException or EndOfStreamException)
        {
            return new PdfExtractResult(false, "", 0, $"Unable to read PDF: {ex.Message}");
        }
    }

    public static string Extract(byte[] pdfBytes)
    {
        var result = TryExtract(pdfBytes);
        if (!result.Success)
            throw new InvalidOperationException(result.Error ?? "Failed to extract PDF text.");
        return result.Markdown;
    }

    private static bool HasPdfHeader(byte[] bytes)
    {
        ReadOnlySpan<byte> magic = "%PDF-"u8;
        var limit = Math.Min(bytes.Length, 1024);
        return bytes.AsSpan(0, limit).IndexOf(magic) >= 0;
    }
}
