using System.Globalization;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.MailCalendar;

/// <summary>
/// Pure-C# RFC 5322 / MIME builder and parser used by IMAP, SMTP, and Gmail REST adapters (zero external dependencies).
/// </summary>
internal static partial class Rfc5322Helper
{
    public static string BuildMessage(string from, MailDraftRequest req, string? messageId = null)
    {
        var sb = new StringBuilder();
        var msgId = messageId ?? $"<{Guid.NewGuid():N}@meshstead.local>";
        sb.Append("From: ").Append(SanitizeHeader(from)).Append("\r\n");
        sb.Append("To: ").Append(string.Join(", ", req.To.Select(SanitizeHeader))).Append("\r\n");
        if (req.Cc is { Count: > 0 })
            sb.Append("Cc: ").Append(string.Join(", ", req.Cc.Select(SanitizeHeader))).Append("\r\n");
        sb.Append("Subject: ").Append(EncodeHeaderValue(SanitizeHeader(req.Subject))).Append("\r\n");
        sb.Append("Date: ").Append(DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Message-ID: ").Append(msgId).Append("\r\n");
        if (!string.IsNullOrWhiteSpace(req.InReplyTo))
        {
            var replyTo = SanitizeHeader(req.InReplyTo);
            sb.Append("In-Reply-To: ").Append(replyTo).Append("\r\n");
            sb.Append("References: ").Append(replyTo).Append("\r\n");
        }
        sb.Append("MIME-Version: 1.0\r\n");
        if (req.CalendarInvite is { } invite)
        {
            var boundary = $"meshstead-{Guid.NewGuid():N}";
            var method = SanitizeHeader(string.IsNullOrWhiteSpace(invite.Method) ? "REQUEST" : invite.Method);
            var filename = SanitizeHeader(string.IsNullOrWhiteSpace(invite.Filename) ? "invite.ics" : invite.Filename);
            sb.Append($"Content-Type: multipart/mixed; boundary=\"{boundary}\"\r\n");
            sb.Append("\r\n");

            sb.Append($"--{boundary}\r\n");
            sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
            sb.Append("Content-Transfer-Encoding: base64\r\n");
            sb.Append("\r\n");
            var textB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(req.BodyText ?? ""), Base64FormattingOptions.InsertLineBreaks);
            sb.Append(textB64);
            if (!textB64.EndsWith("\r\n", StringComparison.Ordinal))
                sb.Append("\r\n");

            sb.Append($"--{boundary}\r\n");
            sb.Append($"Content-Type: text/calendar; charset=utf-8; method={method}; name=\"{filename}\"\r\n");
            sb.Append($"Content-Disposition: attachment; filename=\"{filename}\"\r\n");
            sb.Append("Content-Transfer-Encoding: base64\r\n");
            sb.Append("\r\n");
            var icsB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(invite.IcsContent ?? ""), Base64FormattingOptions.InsertLineBreaks);
            sb.Append(icsB64);
            if (!icsB64.EndsWith("\r\n", StringComparison.Ordinal))
                sb.Append("\r\n");

            sb.Append($"--{boundary}--\r\n");
            return sb.ToString();
        }

        sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n");
        sb.Append("\r\n");

        var bodyBytes = Encoding.UTF8.GetBytes(req.BodyText ?? "");
        var b64 = Convert.ToBase64String(bodyBytes, Base64FormattingOptions.InsertLineBreaks);
        sb.Append(b64);
        if (!b64.EndsWith("\r\n", StringComparison.Ordinal))
            sb.Append("\r\n");
        return sb.ToString();
    }

    public static string SanitizeHeader(string? value) =>
        (value ?? "").Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();

    private static string EncodeHeaderValue(string value)
    {
        if (value.All(c => c is >= ' ' and <= '~')) return value;
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        return $"=?UTF-8?B?{b64}?=";
    }

    public sealed record ParsedMimeMessage(
        string Subject,
        string From,
        IReadOnlyList<string> To,
        IReadOnlyList<string> Cc,
        string? ReplyTo,
        DateTimeOffset? Date,
        string BodyText,
        string? BodyHtml,
        IReadOnlyList<MailAttachmentInfo> Attachments);

    public static ParsedMimeMessage Parse(string raw)
    {
        var (headers, body) = SplitHeadersAndBody(raw);
        var subject = DecodeRfc2047(GetHeader(headers, "Subject"));
        var from = DecodeRfc2047(GetHeader(headers, "From"));
        var to = SplitAddresses(DecodeRfc2047(GetHeader(headers, "To")));
        var cc = SplitAddresses(DecodeRfc2047(GetHeader(headers, "Cc")));
        var replyTo = DecodeRfc2047(GetHeader(headers, "Reply-To"));
        if (string.IsNullOrWhiteSpace(replyTo)) replyTo = null;
        var date = ParseDate(GetHeader(headers, "Date"));

        var textParts = new List<string>();
        var htmlParts = new List<string>();
        var attachments = new List<MailAttachmentInfo>();
        ExtractEntity(headers, body, textParts, htmlParts, attachments, depth: 0);

        var bodyText = string.Join("\n\n", textParts.Where(p => !string.IsNullOrEmpty(p)));
        var bodyHtml = htmlParts.Count > 0 ? string.Join("\n", htmlParts) : null;
        if (string.IsNullOrEmpty(bodyText) && !string.IsNullOrEmpty(bodyHtml))
            bodyText = StripHtmlTags(bodyHtml);

        return new ParsedMimeMessage(subject, from, to, cc, replyTo, date, bodyText, bodyHtml, attachments);
    }

    public static Dictionary<string, string> ParseHeadersOnly(string raw) => SplitHeadersAndBody(raw).Headers;

    private static (Dictionary<string, string> Headers, string Body) SplitHeadersAndBody(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        var splitIdx = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        var headerBlock = splitIdx >= 0 ? normalized[..splitIdx] : normalized;
        var body = splitIdx >= 0 ? normalized[(splitIdx + 2)..] : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentKey = null;
        var currentVal = new StringBuilder();
        foreach (var line in headerBlock.Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && currentKey is not null)
            {
                currentVal.Append(' ').Append(line.Trim());
                continue;
            }
            if (currentKey is not null)
                headers[currentKey] = currentVal.ToString().Trim();
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                currentKey = line[..colon].Trim();
                currentVal.Clear();
                currentVal.Append(line[(colon + 1)..].Trim());
            }
            else
            {
                currentKey = null;
                currentVal.Clear();
            }
        }
        if (currentKey is not null)
            headers[currentKey] = currentVal.ToString().Trim();

        return (headers, body);
    }

    private static void ExtractEntity(
        Dictionary<string, string> headers,
        string body,
        List<string> textParts,
        List<string> htmlParts,
        List<MailAttachmentInfo> attachments,
        int depth)
    {
        if (depth > 8) return;

        var contentTypeRaw = GetHeader(headers, "Content-Type");
        var mediaType = "text/plain";
        string? charset = null;
        string? boundary = null;
        string? name = null;

        if (!string.IsNullOrWhiteSpace(contentTypeRaw))
        {
            try
            {
                var ct = new ContentType(contentTypeRaw);
                mediaType = ct.MediaType.ToLowerInvariant();
                charset = ct.CharSet;
                boundary = ct.Boundary;
                name = ct.Name;
            }
            catch
            {
                var semi = contentTypeRaw.IndexOf(';');
                mediaType = (semi >= 0 ? contentTypeRaw[..semi] : contentTypeRaw).Trim().ToLowerInvariant();
                boundary = ExtractParam(contentTypeRaw, "boundary");
                charset = ExtractParam(contentTypeRaw, "charset");
                name = ExtractParam(contentTypeRaw, "name");
            }
        }

        if (mediaType.StartsWith("multipart/", StringComparison.Ordinal) && !string.IsNullOrEmpty(boundary))
        {
            var marker = "--" + boundary;
            var lines = body.Split('\n');
            var partBuf = new StringBuilder();
            var inPart = false;
            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd('\r');
                if (line == marker || line == marker + "--")
                {
                    if (inPart && partBuf.Length > 0)
                    {
                        var (ph, pb) = SplitHeadersAndBody(partBuf.ToString());
                        ExtractEntity(ph, pb, textParts, htmlParts, attachments, depth + 1);
                        partBuf.Clear();
                    }
                    if (line == marker + "--") break;
                    inPart = true;
                }
                else if (inPart)
                {
                    partBuf.Append(rawLine).Append('\n');
                }
            }
            return;
        }

        var disposition = GetHeader(headers, "Content-Disposition");
        var filename = ExtractParam(disposition, "filename") ?? name;
        var transferEncoding = GetHeader(headers, "Content-Transfer-Encoding").Trim().ToLowerInvariant();

        if (!string.IsNullOrEmpty(disposition) && disposition.StartsWith("attachment", StringComparison.OrdinalIgnoreCase))
        {
            var size = EstimateDecodedSize(body, transferEncoding);
            attachments.Add(new MailAttachmentInfo(DecodeRfc2047(filename ?? "attachment"), mediaType, size));
            return;
        }

        var decoded = DecodeBody(body, transferEncoding, charset);
        if (mediaType == "text/html")
            htmlParts.Add(decoded);
        else if (mediaType.StartsWith("text/", StringComparison.Ordinal))
            textParts.Add(decoded);
        else if (!string.IsNullOrEmpty(filename))
            attachments.Add(new MailAttachmentInfo(DecodeRfc2047(filename), mediaType, EstimateDecodedSize(body, transferEncoding)));
    }

    private static string DecodeBody(string body, string transferEncoding, string? charset)
    {
        var enc = ResolveEncoding(charset);
        if (transferEncoding == "base64")
        {
            try
            {
                var clean = string.Concat(body.Where(c => !char.IsWhiteSpace(c)));
                return enc.GetString(Convert.FromBase64String(clean));
            }
            catch
            {
                return body;
            }
        }
        if (transferEncoding == "quoted-printable")
            return DecodeQuotedPrintable(body, enc);
        return body;
    }

    private static long EstimateDecodedSize(string body, string transferEncoding)
    {
        if (transferEncoding == "base64")
        {
            var count = body.Count(c => !char.IsWhiteSpace(c));
            return (count * 3L) / 4L;
        }
        return Encoding.UTF8.GetByteCount(body);
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try { return Encoding.GetEncoding(charset.Trim().Trim('"')); }
        catch { return Encoding.UTF8; }
    }

    internal static string DecodeQuotedPrintable(string input, Encoding encoding)
    {
        using var ms = new MemoryStream();
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '=')
            {
                if (i + 1 < input.Length && input[i + 1] == '\r')
                {
                    if (i + 2 < input.Length && input[i + 2] == '\n') i += 2;
                    else i += 1;
                    continue;
                }
                if (i + 1 < input.Length && input[i + 1] == '\n')
                {
                    i += 1;
                    continue;
                }
                if (i + 2 < input.Length && TryHex(input[i + 1], out var hi) && TryHex(input[i + 2], out var lo))
                {
                    ms.WriteByte((byte)((hi << 4) | lo));
                    i += 2;
                    continue;
                }
            }
            var bytes = encoding.GetBytes([c]);
            ms.Write(bytes);
        }
        return encoding.GetString(ms.ToArray());
    }

    private static bool TryHex(char c, out int val)
    {
        if (c is >= '0' and <= '9') { val = c - '0'; return true; }
        if (c is >= 'A' and <= 'F') { val = 10 + (c - 'A'); return true; }
        if (c is >= 'a' and <= 'f') { val = 10 + (c - 'a'); return true; }
        val = 0;
        return false;
    }

    public static string DecodeRfc2047(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return Rfc2047Regex().Replace(input, match =>
        {
            var charset = match.Groups[1].Value;
            var mode = match.Groups[2].Value.ToUpperInvariant();
            var payload = match.Groups[3].Value;
            var enc = ResolveEncoding(charset);
            try
            {
                if (mode == "B")
                    return enc.GetString(Convert.FromBase64String(payload));
                if (mode == "Q")
                    return DecodeQuotedPrintable(payload.Replace('_', ' '), enc);
            }
            catch
            {
                // Fall back to raw match if malformed.
            }
            return match.Value;
        });
    }

    public static IReadOnlyList<string> SplitAddresses(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in raw)
        {
            if (ch == '"') inQuotes = !inQuotes;
            if (ch == ',' && !inQuotes)
            {
                var item = sb.ToString().Trim();
                if (item.Length > 0) list.Add(item);
                sb.Clear();
            }
            else
            {
                sb.Append(ch);
            }
        }
        var last = sb.ToString().Trim();
        if (last.Length > 0) list.Add(last);
        return list;
    }

    public static DateTimeOffset? ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = CommentRegex().Replace(raw, "").Trim();
        if (DateTimeOffset.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt))
            return dt.ToUniversalTime();
        return null;
    }

    private static string GetHeader(Dictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var v) ? v : "";

    private static string? ExtractParam(string? header, string key)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var m = Regex.Match(header, $@"(?:^|[;\s]){Regex.Escape(key)}\s*=\s*(?:""([^""]*)""|([^;\s]+))", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }

    private static string StripHtmlTags(string html) =>
        Regex.Replace(html, "<[^>]+>", " ").Trim();

    [GeneratedRegex(@"=\?([^?]+)\?([BQ])\?([^?]*)\?=", RegexOptions.IgnoreCase)]
    private static partial Regex Rfc2047Regex();

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex CommentRegex();
}
