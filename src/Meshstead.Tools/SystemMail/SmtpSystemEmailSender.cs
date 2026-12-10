using System.Globalization;
using System.Net.Mail;
using System.Text;
using Meshstead.MailCalendar;
using Meshstead.Tools;

namespace Meshstead.Tools.SystemMail;

/// <summary>
/// Minimal, hardened RFC 5321/5322 SMTP sender for system/transactional email.
/// Routes every socket connection through <see cref="IMailCalTransport"/> so egress
/// SSRF and <see cref="ApprovedDestination"/> rules are enforced uniformly.
/// </summary>
public sealed class SmtpSystemEmailSender(IMailCalTransport transport) : ISystemEmailSender
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(20);

    public async Task<SystemEmailSendResult> SendAsync(
        SystemEmailConfig config,
        SystemEmailMessage message,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.Host))
            return new SystemEmailSendResult(false, "SMTP host is required.");
        if (config.Port is < 1 or > 65535)
            return new SystemEmailSendResult(false, "SMTP port must be between 1 and 65535.");
        if (!MailAddress.TryCreate(config.FromAddress?.Trim(), out var fromParsed))
            return new SystemEmailSendResult(false, "SMTP From address is invalid.");
        if (!MailAddress.TryCreate(message.ToEmail?.Trim(), out var toParsed))
            return new SystemEmailSendResult(false, "Recipient email address is invalid.");

        var fromAddr = fromParsed.Address;
        var toAddr = toParsed.Address;

        if (ContainsHeaderInjection(config.Host)
            || ContainsHeaderInjection(fromAddr)
            || ContainsHeaderInjection(toAddr)
            || ContainsHeaderInjection(message.Subject)
            || ContainsHeaderInjection(config.FromName))
        {
            return new SystemEmailSendResult(false, "Email header contains invalid line break or control characters.");
        }

        string? b64Plain = null;
        string? b64User = null;
        string? b64Pass = null;
        if (!string.IsNullOrEmpty(config.Username))
        {
            var pass = config.Password ?? "";
            b64Plain = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{config.Username}\0{pass}"));
            b64User = Convert.ToBase64String(Encoding.UTF8.GetBytes(config.Username));
            b64Pass = Convert.ToBase64String(Encoding.UTF8.GetBytes(pass));
        }

        string Scrub(string text)
        {
            var result = text;
            if (!string.IsNullOrEmpty(config.Password))
                result = result.Replace(config.Password, "[REDACTED]", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(b64Plain))
                result = result.Replace(b64Plain, "[REDACTED]", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(b64Pass))
                result = result.Replace(b64Pass, "[REDACTED]", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(b64User))
                result = result.Replace(b64User, "[REDACTED]", StringComparison.Ordinal);
            return result;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SendTimeout);
        var effectiveCt = timeoutCts.Token;

        try
        {
            await using var stream = await transport.ConnectTcpAsync(
                config.Host.Trim(), config.Port, config.UseImplicitTls, destinations, effectiveCt);
            await using var session = new SmtpSession(stream, transport, config.Host.Trim());

            var greeting = await session.ReadReplyAsync(effectiveCt);
            if (greeting.Code != 220)
                return ClassifyReply(greeting.Code, $"SMTP server {config.Host} refused connection ({greeting.Code}).", Scrub);

            var ehloDomain = ExtractDomain(fromAddr);
            var ehlo = await session.EhloAsync(ehloDomain, effectiveCt);
            if (ehlo.Code != 250)
                return ClassifyReply(ehlo.Code, $"SMTP server rejected EHLO ({ehlo.Code}).", Scrub);

            var capabilities = ParseCapabilities(ehlo.Lines);
            var tlsActive = config.UseImplicitTls;

            if (!config.UseImplicitTls && config.RequireStartTls)
            {
                if (!capabilities.Contains("STARTTLS"))
                    return new SystemEmailSendResult(false, "SMTP server does not advertise STARTTLS.");

                var startTls = await session.SendCommandAsync("STARTTLS", effectiveCt);
                if (startTls.Code != 220)
                    return ClassifyReply(startTls.Code, $"SMTP server rejected STARTTLS ({startTls.Code}).", Scrub);

                await session.UpgradeTlsAsync(effectiveCt);
                tlsActive = true;
                var ehloAfter = await session.EhloAsync(ehloDomain, effectiveCt);
                if (ehloAfter.Code != 250)
                    return ClassifyReply(ehloAfter.Code, $"SMTP server rejected post-STARTTLS EHLO ({ehloAfter.Code}).", Scrub);
                capabilities = ParseCapabilities(ehloAfter.Lines);
            }

            if (!string.IsNullOrEmpty(config.Username))
            {
                if (!tlsActive)
                    return new SystemEmailSendResult(false, "SMTP authentication requires TLS (STARTTLS or implicit TLS).");

                var authResult = await AuthenticateAsync(session, capabilities, b64Plain!, b64User!, b64Pass!, Scrub, effectiveCt);
                if (!authResult.Succeeded)
                    return authResult;
            }

            var mailFrom = await session.SendCommandAsync($"MAIL FROM:<{fromAddr}>", effectiveCt);
            if (mailFrom.Code != 250)
                return ClassifyReply(mailFrom.Code, $"SMTP server rejected MAIL FROM ({mailFrom.Code}).", Scrub);

            var rcptTo = await session.SendCommandAsync($"RCPT TO:<{toAddr}>", effectiveCt);
            if (rcptTo.Code is not (250 or 251))
                return ClassifyReply(rcptTo.Code, $"SMTP server rejected recipient ({rcptTo.Code}).", Scrub);

            var dataCmd = await session.SendCommandAsync("DATA", effectiveCt);
            if (dataCmd.Code != 354)
                return ClassifyReply(dataCmd.Code, $"SMTP server rejected DATA ({dataCmd.Code}).", Scrub);

            var rawMessage = BuildRfc5322Message(config, fromAddr, toAddr, message.Subject, message.Body);
            var stuffed = DotStuff(rawMessage);
            await session.WriteRawAsync(stuffed + "\r\n.\r\n", effectiveCt);
            var dataEnd = await session.ReadReplyAsync(effectiveCt);
            if (dataEnd.Code != 250)
                return ClassifyReply(dataEnd.Code, $"SMTP server rejected message body ({dataEnd.Code}).", Scrub);

            await session.QuitBestEffortAsync(effectiveCt);
            return new SystemEmailSendResult(true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SystemEmailTransientException(Scrub("SMTP connection timed out."), ex);
        }
        catch (SystemEmailTransientException)
        {
            throw;
        }
        catch (IOException ex)
        {
            throw new SystemEmailTransientException(Scrub($"SMTP I/O error: {ex.Message}"), ex);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new SystemEmailTransientException(Scrub($"SMTP network error: {ex.Message}"), ex);
        }
        catch (Exception ex)
        {
            return new SystemEmailSendResult(false, Scrub(ex.Message));
        }
    }

    private static async Task<SystemEmailSendResult> AuthenticateAsync(
        SmtpSession session,
        HashSet<string> capabilities,
        string b64Plain,
        string b64User,
        string b64Pass,
        Func<string, string> scrub,
        CancellationToken ct)
    {
        var authCap = capabilities.FirstOrDefault(c => c.StartsWith("AUTH ", StringComparison.OrdinalIgnoreCase) || c.Equals("AUTH", StringComparison.OrdinalIgnoreCase));
        var methods = authCap is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : authCap.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (methods.Contains("PLAIN") || methods.Count == 0)
        {
            var reply = await session.SendCommandAsync($"AUTH PLAIN {b64Plain}", ct);
            if (reply.Code == 235) return new SystemEmailSendResult(true, null);
            if (!methods.Contains("LOGIN"))
                return ClassifyReply(reply.Code, $"SMTP authentication failed ({reply.Code}).", scrub);
        }

        if (methods.Contains("LOGIN"))
        {
            var login = await session.SendCommandAsync("AUTH LOGIN", ct);
            if (login.Code != 334)
                return ClassifyReply(login.Code, $"SMTP AUTH LOGIN rejected ({login.Code}).", scrub);
            var userReply = await session.SendCommandAsync(b64User, ct);
            if (userReply.Code != 334)
                return ClassifyReply(userReply.Code, $"SMTP AUTH LOGIN username rejected ({userReply.Code}).", scrub);
            var passReply = await session.SendCommandAsync(b64Pass, ct);
            if (passReply.Code != 235)
                return ClassifyReply(passReply.Code, $"SMTP authentication failed ({passReply.Code}).", scrub);
            return new SystemEmailSendResult(true, null);
        }

        return new SystemEmailSendResult(false, "SMTP server does not advertise a supported AUTH mechanism (PLAIN or LOGIN).");
    }

    private static SystemEmailSendResult ClassifyReply(int code, string message, Func<string, string> scrub)
    {
        var scrubbed = scrub(message);
        if (code is >= 400 and < 500)
            throw new SystemEmailTransientException(scrubbed);
        return new SystemEmailSendResult(false, scrubbed);
    }

    private static HashSet<string> ParseCapabilities(IReadOnlyList<string> lines)
    {
        var caps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length > 4)
                caps.Add(line[4..].Trim());
        }
        return caps;
    }

    private static bool ContainsHeaderInjection(string? value) =>
        !string.IsNullOrEmpty(value) && value.IndexOfAny(['\r', '\n', '\0']) >= 0;

    private static string ExtractDomain(string email)
    {
        var at = email.LastIndexOf('@');
        return at >= 0 && at + 1 < email.Length ? email[(at + 1)..] : "meshstead.local";
    }

    private static string BuildRfc5322Message(
        SystemEmailConfig config,
        string fromAddr,
        string toAddr,
        string subject,
        string body)
    {
        var domain = ExtractDomain(fromAddr);
        var date = DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture);
        var messageId = $"<{Guid.NewGuid():N}@{domain}>";
        var fromHeader = string.IsNullOrWhiteSpace(config.FromName)
            ? $"<{fromAddr}>"
            : $"{EncodeHeaderWord(config.FromName.Trim())} <{fromAddr}>";
        var subjectHeader = EncodeHeaderWord(subject);
        var bodyBase64 = WrapBase64(Encoding.UTF8.GetBytes(body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal)));

        var sb = new StringBuilder();
        sb.Append("Date: ").Append(date).Append("\r\n");
        sb.Append("Message-ID: ").Append(messageId).Append("\r\n");
        sb.Append("From: ").Append(fromHeader).Append("\r\n");
        sb.Append("To: <").Append(toAddr).Append(">\r\n");
        sb.Append("Subject: ").Append(subjectHeader).Append("\r\n");
        sb.Append("Auto-Submitted: auto-generated\r\n");
        sb.Append("MIME-Version: 1.0\r\n");
        sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n");
        sb.Append("\r\n");
        sb.Append(bodyBase64);
        return sb.ToString();
    }

    private static string EncodeHeaderWord(string value)
    {
        if (value.All(c => c is >= ' ' and <= '~'))
            return value;
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        return $"=?UTF-8?B?{b64}?=";
    }

    private static string WrapBase64(byte[] bytes)
    {
        var b64 = Convert.ToBase64String(bytes);
        if (b64.Length <= 76) return b64;
        var sb = new StringBuilder(b64.Length + (b64.Length / 76) * 2);
        for (var i = 0; i < b64.Length; i += 76)
        {
            if (i > 0) sb.Append("\r\n");
            var len = Math.Min(76, b64.Length - i);
            sb.Append(b64, i, len);
        }
        return sb.ToString();
    }

    private static string DotStuff(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(raw.Length + 16);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append("\r\n");
            var line = lines[i];
            if (line.StartsWith('.')) sb.Append('.');
            sb.Append(line);
        }
        return sb.ToString();
    }

    private sealed class SmtpSession(Stream stream, IMailCalTransport transport, string host) : IAsyncDisposable
    {
        private Stream _stream = stream;
        private readonly ByteLineReader _reader = new(stream);

        public Task<(int Code, IReadOnlyList<string> Lines)> EhloAsync(string domain, CancellationToken ct) =>
            SendCommandAsync($"EHLO {domain}", ct);

        public async Task UpgradeTlsAsync(CancellationToken ct)
        {
            // Drop any buffered pre-STARTTLS bytes before upgrading to TLS.
            _reader.ResetStream(Stream.Null);
            _stream = await transport.UpgradeToTlsAsync(_stream, host, ct);
            _reader.ResetStream(_stream);
        }

        public async Task<(int Code, IReadOnlyList<string> Lines)> SendCommandAsync(string line, CancellationToken ct)
        {
            if (line.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new InvalidOperationException("SMTP command contains invalid control characters.");
            await WriteRawAsync(line + "\r\n", ct);
            return await ReadReplyAsync(ct);
        }

        public async Task WriteRawAsync(string text, CancellationToken ct)
        {
            await _stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            await _stream.FlushAsync(ct);
        }

        public async Task<(int Code, IReadOnlyList<string> Lines)> ReadReplyAsync(CancellationToken ct)
        {
            var lines = new List<string>();
            while (true)
            {
                var line = await _reader.ReadLineAsync(ct)
                    ?? throw new IOException("SMTP server closed connection unexpectedly.");
                lines.Add(line);
                if (line.Length >= 3 && int.TryParse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
                {
                    if (line.Length == 3 || line[3] == ' ')
                        return (code, lines);
                }
            }
        }

        public async Task QuitBestEffortAsync(CancellationToken ct)
        {
            try { await SendCommandAsync("QUIT", ct); }
            catch { /* best effort */ }
        }

        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }

    private sealed class ByteLineReader(Stream stream)
    {
        private Stream _stream = stream;
        private readonly byte[] _buf = new byte[4096];
        private int _pos;
        private int _len;

        public void ResetStream(Stream stream)
        {
            _stream = stream;
            _pos = 0;
            _len = 0;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var ms = new MemoryStream();
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, ct);
                    if (_len == 0)
                        return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r');
                }
                var b = _buf[_pos++];
                if (b == (byte)'\n')
                    return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r');
                ms.WriteByte(b);
            }
        }
    }
}
