using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Connections;
using Meshstead.Tools;

namespace Meshstead.MailCalendar;

/// <summary>
/// Standards-first RFC 3501 IMAP4rev1 client using <see cref="System.Net.Sockets.TcpClient"/> and
/// <see cref="System.Net.Security.SslStream"/> (via <see cref="IMailCalTransport"/>), supporting implicit TLS (993),
/// STARTTLS (143), UID SEARCH/FETCH, APPEND drafts, and optional SMTP submission for sending.
/// </summary>
public sealed partial class ImapMailProvider : IMailProvider
{
    private readonly IMailCalTransport _transport;
    private readonly string _host;
    private readonly int _port;
    private readonly bool _useTls;
    private readonly string _username;
    private readonly string _password;
    private readonly string? _smtpHost;
    private readonly int _smtpPort;
    private readonly bool _smtpUseTls;
    private readonly IReadOnlyList<ApprovedDestination> _destinations;

    public ImapMailProvider(
        IMailCalTransport transport,
        string host,
        int port,
        bool useTls,
        string username,
        string password,
        IReadOnlyList<ApprovedDestination> destinations,
        string? smtpHost = null,
        int smtpPort = 465,
        bool smtpUseTls = true)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _port = port;
        _useTls = useTls;
        _username = username ?? throw new ArgumentNullException(nameof(username));
        _password = password ?? throw new ArgumentNullException(nameof(password));
        _destinations = destinations ?? [];
        _smtpHost = smtpHost;
        _smtpPort = smtpPort;
        _smtpUseTls = smtpUseTls;
    }

    public async Task<ProviderVerifyResult> VerifyAsync(CancellationToken ct)
    {
        try
        {
            await using var session = await ConnectAndLoginAsync(ct);
            await session.LogoutAsync(ct);
            return new ProviderVerifyResult(true, _username, null);
        }
        catch (MailCalProviderException ex)
        {
            return new ProviderVerifyResult(false, null, ex.Message);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ProviderVerifyResult(false, null, $"Could not connect to IMAP server {_host}:{_port}.");
        }
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListMessagesAsync(MailSearchQuery query, CancellationToken ct)
    {
        var limit = Math.Clamp(query.Limit, 1, 100);
        await using var session = await ConnectAndLoginAsync(ct);

        var folder = string.IsNullOrWhiteSpace(query.Folder) ? "INBOX" : query.Folder.Trim();
        await session.ExamineAsync(folder, ct);

        var criteria = BuildSearchCriteria(query);
        var uids = await session.UidSearchAsync(criteria, ct);
        if (uids.Count == 0)
        {
            await session.LogoutAsync(ct);
            return [];
        }

        // Most recent UIDs first.
        var selected = uids.OrderByDescending(u => u).Take(limit).ToList();
        var fetched = await session.UidFetchAsync(
            selected,
            "(UID FLAGS INTERNALDATE BODY.PEEK[HEADER.FIELDS (FROM TO CC SUBJECT DATE MESSAGE-ID)])",
            ct);
        await session.LogoutAsync(ct);

        return [.. fetched
            .OrderByDescending(f => f.Uid)
            .Select(f => ToSummary(f, folder))];
    }

    public async Task<MailMessageDetail> ReadMessageAsync(string messageId, string? folder, CancellationToken ct)
    {
        if (!uint.TryParse(messageId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid) || uid == 0)
            throw new MailCalProviderException("IMAP message_id must be a positive numeric UID.");

        await using var session = await ConnectAndLoginAsync(ct);
        var mailbox = string.IsNullOrWhiteSpace(folder) ? "INBOX" : folder.Trim();
        await session.ExamineAsync(mailbox, ct);

        var fetched = await session.UidFetchAsync([uid], "(UID FLAGS INTERNALDATE BODY.PEEK[])", ct);
        await session.LogoutAsync(ct);

        if (fetched.Count == 0)
            throw new MailCalProviderException($"Email UID {uid} was not found in '{mailbox}'.");

        var item = fetched[0];
        var parsed = Rfc5322Helper.Parse(item.BodyText ?? "");
        return new MailMessageDetail(
            item.Uid.ToString(CultureInfo.InvariantCulture),
            null,
            string.IsNullOrEmpty(parsed.Subject) ? "(no subject)" : parsed.Subject,
            parsed.From,
            parsed.To,
            parsed.Cc,
            parsed.ReplyTo,
            parsed.Date ?? item.InternalDate,
            parsed.BodyText,
            parsed.BodyHtml,
            item.Flags.Contains(@"\Seen", StringComparer.OrdinalIgnoreCase),
            item.Flags.Contains(@"\Flagged", StringComparer.OrdinalIgnoreCase),
            [mailbox],
            parsed.Attachments);
    }

    public async Task<MailSendResult> CreateDraftAsync(MailDraftRequest draft, CancellationToken ct)
    {
        await using var session = await ConnectAndLoginAsync(ct);
        var draftsFolder = await session.FindSpecialMailboxAsync(@"\Drafts", ["Drafts", "INBOX.Drafts"], ct) ?? "Drafts";
        var raw = Rfc5322Helper.BuildMessage(_username, draft);
        await session.AppendAsync(draftsFolder, @"(\Draft \Seen)", raw, ct);
        await session.LogoutAsync(ct);
        return new MailSendResult($"draft:{Guid.NewGuid():N}", null, IsDraft: true);
    }

    public async Task<MailSendResult> SendMessageAsync(MailDraftRequest message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_smtpHost))
            throw new MailCalProviderException("Sending email on this IMAP account requires an SMTP server configured on the account. You can save a draft with mail_draft instead.");

        var msgId = $"<{Guid.NewGuid():N}@{_host}>";
        var raw = Rfc5322Helper.BuildMessage(_username, message, msgId);
        await SendViaSmtpAsync(_smtpHost, _smtpPort, _smtpUseTls, _username, _password, message, raw, ct);

        // Best-effort copy into Sent folder via IMAP APPEND.
        try
        {
            await using var session = await ConnectAndLoginAsync(ct);
            var sentFolder = await session.FindSpecialMailboxAsync(@"\Sent", ["Sent", "Sent Items", "INBOX.Sent"], ct);
            if (sentFolder is not null)
                await session.AppendAsync(sentFolder, @"(\Seen)", raw, ct);
            await session.LogoutAsync(ct);
        }
        catch
        {
            // Sending succeeded via SMTP; Sent copy is best-effort.
        }

        return new MailSendResult(msgId, null, IsDraft: false);
    }

    public async Task<MailArrivalBatch> ListNewSinceAsync(
        string? folder,
        DateTimeOffset? since,
        string? cursor,
        string? fromFilter,
        string? subjectFilter,
        bool unreadOnly,
        int limit,
        CancellationToken ct)
    {
        var mailbox = string.IsNullOrWhiteSpace(folder) ? "INBOX" : folder.Trim();
        await using var session = await ConnectAndLoginAsync(ct);
        var state = await session.ExamineAsync(mailbox, ct);

        uint lastUid = 0;
        var sameValidity = false;
        if (TryParseCursor(cursor, out var curValidity, out var curUid) && curValidity == state.UidValidity && state.UidValidity != 0)
        {
            sameValidity = true;
            lastUid = curUid;
        }

        var parts = new List<string>();
        if (sameValidity && lastUid > 0)
            parts.Add($"UID {lastUid + 1}:*");
        else if (since is { } dt)
            parts.Add($"SINCE {dt.ToUniversalTime().ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)}");

        if (unreadOnly) parts.Add("UNSEEN");
        if (!string.IsNullOrWhiteSpace(fromFilter)) parts.Add($"FROM {QuoteImap(fromFilter)}");
        if (!string.IsNullOrWhiteSpace(subjectFilter)) parts.Add($"SUBJECT {QuoteImap(subjectFilter)}");
        if (parts.Count == 0) parts.Add("ALL");

        var uids = await session.UidSearchAsync(string.Join(' ', parts), ct);
        if (sameValidity && lastUid > 0)
            uids = [.. uids.Where(u => u > lastUid)];

        if (uids.Count == 0)
        {
            var emptyCursor = state.UidValidity > 0
                ? FormatCursor(state.UidValidity, Math.Max(lastUid, state.UidNext > 0 ? state.UidNext - 1 : 0))
                : cursor;
            await session.LogoutAsync(ct);
            return new MailArrivalBatch([], emptyCursor);
        }

        var selected = uids.OrderByDescending(u => u).Take(Math.Clamp(limit, 1, 50)).ToList();
        var fetched = await session.UidFetchAsync(
            selected,
            "(UID FLAGS INTERNALDATE BODY.PEEK[HEADER.FIELDS (FROM TO CC SUBJECT DATE MESSAGE-ID)])",
            ct);
        await session.LogoutAsync(ct);

        var maxUid = Math.Max(lastUid, uids.Max());
        var nextCursor = state.UidValidity > 0 ? FormatCursor(state.UidValidity, maxUid) : cursor;
        var summaries = fetched.OrderByDescending(f => f.Uid).Select(f => ToSummary(f, mailbox)).ToList();
        return new MailArrivalBatch(summaries, nextCursor);
    }

    private async Task<ImapSession> ConnectAndLoginAsync(CancellationToken ct)
    {
        var stream = await _transport.ConnectTcpAsync(_host, _port, _useTls, _destinations, ct);
        var session = new ImapSession(stream, _transport, _host);
        try
        {
            await session.ReadGreetingAsync(ct);
            if (!_useTls)
            {
                await session.StartTlsAsync(ct);
            }
            await session.LoginAsync(_username, _password, ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private async Task SendViaSmtpAsync(
        string smtpHost,
        int smtpPort,
        bool smtpUseTls,
        string user,
        string pass,
        MailDraftRequest msg,
        string rawMessage,
        CancellationToken ct)
    {
        await using var stream = await _transport.ConnectTcpAsync(smtpHost, smtpPort, smtpUseTls, _destinations, ct);
        var client = new SmtpSession(stream, _transport, smtpHost);
        try
        {
            await client.ReadGreetingAsync(ct);
            await client.EhloAsync(ct);
            if (!smtpUseTls)
            {
                await client.StartTlsAsync(ct);
                await client.EhloAsync(ct);
            }
            await client.AuthPlainAsync(user, pass, ct);
            await client.SendMailAsync(user, msg.To, msg.Cc ?? [], rawMessage, ct);
            await client.QuitAsync(ct);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    private static string BuildSearchCriteria(MailSearchQuery query)
    {
        var parts = new List<string>();
        if (query.UnreadOnly == true) parts.Add("UNSEEN");
        if (!string.IsNullOrWhiteSpace(query.From)) parts.Add($"FROM {QuoteImap(query.From)}");
        if (!string.IsNullOrWhiteSpace(query.Subject)) parts.Add($"SUBJECT {QuoteImap(query.Subject)}");
        if (!string.IsNullOrWhiteSpace(query.Query)) parts.Add($"TEXT {QuoteImap(query.Query)}");
        if (query.Since is { } since) parts.Add($"SINCE {since.ToUniversalTime().ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)}");
        if (query.Before is { } before) parts.Add($"BEFORE {before.ToUniversalTime().ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)}");
        return parts.Count == 0 ? "ALL" : string.Join(' ', parts);
    }

    private static string QuoteImap(string text)
    {
        var clean = text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{clean}\"";
    }

    private static bool TryParseCursor(string? cursor, out uint uidValidity, out uint uid)
    {
        uidValidity = 0;
        uid = 0;
        if (string.IsNullOrWhiteSpace(cursor)) return false;
        var parts = cursor.Split(':');
        return parts.Length == 2
            && uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out uidValidity)
            && uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out uid);
    }

    private static string FormatCursor(uint uidValidity, uint uid) =>
        $"{uidValidity.ToString(CultureInfo.InvariantCulture)}:{uid.ToString(CultureInfo.InvariantCulture)}";

    private static MailMessageSummary ToSummary(ImapFetchItem item, string folder)
    {
        var headers = Rfc5322Helper.ParseHeadersOnly(item.HeaderText ?? "");
        var subject = headers.TryGetValue("Subject", out var s) ? Rfc5322Helper.DecodeRfc2047(s) : "(no subject)";
        var from = headers.TryGetValue("From", out var f) ? Rfc5322Helper.DecodeRfc2047(f) : "";
        var to = headers.TryGetValue("To", out var t) ? Rfc5322Helper.SplitAddresses(Rfc5322Helper.DecodeRfc2047(t)) : [];
        var date = (headers.TryGetValue("Date", out var d) ? Rfc5322Helper.ParseDate(d) : null) ?? item.InternalDate;

        return new MailMessageSummary(
            item.Uid.ToString(CultureInfo.InvariantCulture),
            null,
            string.IsNullOrWhiteSpace(subject) ? "(no subject)" : subject,
            from,
            to,
            date,
            null,
            item.Flags.Contains(@"\Seen", StringComparer.OrdinalIgnoreCase),
            item.Flags.Contains(@"\Flagged", StringComparer.OrdinalIgnoreCase),
            [folder]);
    }

    private sealed record ImapMailboxState(uint UidValidity, uint UidNext);
    private sealed record ImapFetchItem(uint Uid, HashSet<string> Flags, DateTimeOffset? InternalDate, string? HeaderText, string? BodyText);
    private sealed record ImapResponse(string Tag, string Status, string Rest, List<ImapUntagged> Untagged);
    private sealed record ImapUntagged(string Line, List<string> Literals);

    private sealed class ImapSession : IAsyncDisposable
    {
        private Stream _stream;
        private readonly IMailCalTransport _transport;
        private readonly string _host;
        private readonly ByteLineReader _reader;
        private int _tagSeq;

        public ImapSession(Stream stream, IMailCalTransport transport, string host)
        {
            _stream = stream;
            _transport = transport;
            _host = host;
            _reader = new ByteLineReader(stream);
        }

        public async Task ReadGreetingAsync(CancellationToken ct)
        {
            var line = await _reader.ReadLineAsync(ct)
                ?? throw new MailCalProviderException($"IMAP server {_host} closed the connection without a greeting.");
            if (!line.StartsWith("* OK", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("* PREAUTH", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException($"IMAP server {_host} refused the connection.");
        }

        public async Task StartTlsAsync(CancellationToken ct)
        {
            var res = await CommandAsync("STARTTLS", ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException($"IMAP server {_host} rejected STARTTLS.");
            _stream = await _transport.UpgradeToTlsAsync(_stream, _host, ct);
            _reader.ResetStream(_stream);
        }

        public async Task LoginAsync(string username, string password, CancellationToken ct)
        {
            var res = await CommandAsync($"LOGIN {QuoteImap(username)} {QuoteImap(password)}", ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException("IMAP server rejected the username or password.");
        }

        public async Task<ImapMailboxState> ExamineAsync(string mailbox, CancellationToken ct)
        {
            var res = await CommandAsync($"EXAMINE {QuoteImap(mailbox)}", ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException($"IMAP mailbox '{mailbox}' could not be opened.");

            uint uidValidity = 0;
            uint uidNext = 0;
            foreach (var u in res.Untagged)
            {
                var vm = UidValidityRegex().Match(u.Line);
                if (vm.Success && uint.TryParse(vm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var uv))
                    uidValidity = uv;
                var nm = UidNextRegex().Match(u.Line);
                if (nm.Success && uint.TryParse(nm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var un))
                    uidNext = un;
            }
            return new ImapMailboxState(uidValidity, uidNext);
        }

        public async Task<string?> FindSpecialMailboxAsync(string attribute, string[] fallbackNames, CancellationToken ct)
        {
            var res = await CommandAsync("LIST \"\" \"*\"", ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase)) return null;

            string? byAttr = null;
            string? byName = null;
            foreach (var u in res.Untagged)
            {
                if (!u.Line.StartsWith("* LIST ", StringComparison.OrdinalIgnoreCase)) continue;
                var m = ListLineRegex().Match(u.Line);
                if (!m.Success) continue;
                var attrs = m.Groups[1].Value;
                var name = m.Groups[2].Value.Trim().Trim('"');
                if (attrs.Contains(attribute, StringComparison.OrdinalIgnoreCase))
                {
                    byAttr = name;
                    break;
                }
                if (byName is null && fallbackNames.Any(f => string.Equals(name, f, StringComparison.OrdinalIgnoreCase)))
                    byName = name;
            }
            return byAttr ?? byName;
        }

        public async Task<IReadOnlyList<uint>> UidSearchAsync(string criteria, CancellationToken ct)
        {
            var res = await CommandAsync($"UID SEARCH {criteria}", ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException("IMAP UID SEARCH failed.");

            var uids = new List<uint>();
            foreach (var u in res.Untagged)
            {
                if (!u.Line.StartsWith("* SEARCH", StringComparison.OrdinalIgnoreCase)) continue;
                var tokens = u.Line[8..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var tok in tokens)
                {
                    if (uint.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid > 0)
                        uids.Add(uid);
                }
            }
            return uids;
        }

        public async Task<IReadOnlyList<ImapFetchItem>> UidFetchAsync(IReadOnlyList<uint> uids, string items, CancellationToken ct)
        {
            if (uids.Count == 0) return [];
            var set = string.Join(',', uids.Select(u => u.ToString(CultureInfo.InvariantCulture)));
            var res = await CommandAsync($"UID FETCH {set} {items}", ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException("IMAP UID FETCH failed.");

            var result = new List<ImapFetchItem>();
            foreach (var u in res.Untagged)
            {
                if (!FetchLineRegex().IsMatch(u.Line)) continue;

                uint uid = 0;
                var uidMatch = FetchUidRegex().Match(u.Line);
                if (uidMatch.Success) uint.TryParse(uidMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out uid);
                if (uid == 0) continue;

                var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var flagsMatch = FetchFlagsRegex().Match(u.Line);
                if (flagsMatch.Success)
                {
                    foreach (var fl in flagsMatch.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        flags.Add(fl);
                }

                DateTimeOffset? internalDate = null;
                var dateMatch = FetchInternalDateRegex().Match(u.Line);
                if (dateMatch.Success)
                    internalDate = Rfc5322Helper.ParseDate(dateMatch.Groups[1].Value);

                var literalText = u.Literals.Count > 0 ? u.Literals[0] : "";
                var isFullBody = u.Line.Contains("BODY[]", StringComparison.OrdinalIgnoreCase);
                result.Add(new ImapFetchItem(
                    uid,
                    flags,
                    internalDate,
                    isFullBody ? null : literalText,
                    isFullBody ? literalText : null));
            }
            return result;
        }

        public async Task AppendAsync(string mailbox, string flags, string rfc5322Message, CancellationToken ct)
        {
            if (mailbox.IndexOfAny(['\r', '\n', '\0']) >= 0 || flags.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new MailCalProviderException("IMAP mailbox or flags contain invalid control characters.");
            var tag = NextTag();
            var bytes = Encoding.UTF8.GetBytes(rfc5322Message);
            var cmd = Encoding.ASCII.GetBytes($"{tag} APPEND {QuoteImap(mailbox)} {flags} {{{bytes.Length}}}\r\n");
            await _stream.WriteAsync(cmd, ct);
            await _stream.FlushAsync(ct);

            var cont = await _reader.ReadLineAsync(ct)
                ?? throw new MailCalProviderException("IMAP server closed connection during APPEND.");
            if (!cont.StartsWith('+'))
                throw new MailCalProviderException("IMAP server rejected APPEND continuation.");

            await _stream.WriteAsync(bytes, ct);
            await _stream.WriteAsync("\r\n"u8.ToArray(), ct);
            await _stream.FlushAsync(ct);

            var res = await ReadTaggedResponseAsync(tag, ct);
            if (!string.Equals(res.Status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new MailCalProviderException("IMAP server rejected saving the draft/message.");
        }

        public async Task LogoutAsync(CancellationToken ct)
        {
            try { await CommandAsync("LOGOUT", ct); }
            catch { /* best effort */ }
        }

        private string NextTag() => $"A{Interlocked.Increment(ref _tagSeq):D4}";

        private async Task<ImapResponse> CommandAsync(string command, CancellationToken ct)
        {
            if (command.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new MailCalProviderException("IMAP command contains invalid control characters.");
            var tag = NextTag();
            var raw = Encoding.UTF8.GetBytes($"{tag} {command}\r\n");
            await _stream.WriteAsync(raw, ct);
            await _stream.FlushAsync(ct);
            return await ReadTaggedResponseAsync(tag, ct);
        }

        private async Task<ImapResponse> ReadTaggedResponseAsync(string tag, CancellationToken ct)
        {
            var untagged = new List<ImapUntagged>();
            while (true)
            {
                var line = await _reader.ReadLineAsync(ct)
                    ?? throw new MailCalProviderException("IMAP server closed the connection unexpectedly.");

                if (line.StartsWith(tag + " ", StringComparison.Ordinal))
                {
                    var rest = line[(tag.Length + 1)..];
                    var space = rest.IndexOf(' ');
                    var status = space >= 0 ? rest[..space] : rest;
                    var tail = space >= 0 ? rest[(space + 1)..] : "";
                    return new ImapResponse(tag, status, tail, untagged);
                }

                var literals = new List<string>();
                var fullLine = line;
                while (LiteralSuffixRegex().Match(fullLine) is { Success: true } lm
                    && int.TryParse(lm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var octets))
                {
                    var literalBytes = await _reader.ReadExactBytesAsync(octets, ct);
                    literals.Add(Encoding.UTF8.GetString(literalBytes));
                    var trailing = await _reader.ReadLineAsync(ct) ?? "";
                    fullLine += trailing;
                }
                untagged.Add(new ImapUntagged(fullLine, literals));
            }
        }

        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }

    internal sealed class SmtpSession(Stream stream, IMailCalTransport transport, string host) : IAsyncDisposable
    {
        private Stream _stream = stream;
        private ByteLineReader _reader = new(stream);

        public async Task ReadGreetingAsync(CancellationToken ct)
        {
            var (code, _) = await ReadReplyAsync(ct);
            if (code != 220) throw new MailCalProviderException($"SMTP server {host} refused connection.");
        }

        public async Task EhloAsync(CancellationToken ct)
        {
            var (code, _) = await SendCommandAsync("EHLO meshstead.local", ct);
            if (code != 250) throw new MailCalProviderException($"SMTP server {host} rejected EHLO.");
        }

        public async Task StartTlsAsync(CancellationToken ct)
        {
            var (code, _) = await SendCommandAsync("STARTTLS", ct);
            if (code != 220) throw new MailCalProviderException($"SMTP server {host} rejected STARTTLS.");
            _stream = await transport.UpgradeToTlsAsync(_stream, host, ct);
            _reader.ResetStream(_stream);
        }

        public async Task AuthPlainAsync(string username, string password, CancellationToken ct)
        {
            var authStr = $"\0{username}\0{password}";
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(authStr));
            var (code, _) = await SendCommandAsync($"AUTH PLAIN {b64}", ct);
            if (code != 235) throw new MailCalProviderException("SMTP server rejected the username or password.");
        }

        public async Task SendMailAsync(string from, IReadOnlyList<string> to, IReadOnlyList<string> cc, string rawMessage, CancellationToken ct)
        {
            var (mc, _) = await SendCommandAsync($"MAIL FROM:<{ExtractEmail(from)}>", ct);
            if (mc != 250) throw new MailCalProviderException("SMTP server rejected MAIL FROM.");

            foreach (var rcpt in to.Concat(cc))
            {
                var addr = ExtractEmail(rcpt);
                if (string.IsNullOrWhiteSpace(addr)) continue;
                var (rc, _) = await SendCommandAsync($"RCPT TO:<{addr}>", ct);
                if (rc is not (250 or 251))
                    throw new MailCalProviderException($"SMTP server rejected recipient '{addr}'.");
            }

            var (dc, _) = await SendCommandAsync("DATA", ct);
            if (dc != 354) throw new MailCalProviderException("SMTP server rejected DATA.");

            var stuffed = DotStuff(rawMessage);
            await _stream.WriteAsync(Encoding.UTF8.GetBytes(stuffed + "\r\n.\r\n"), ct);
            await _stream.FlushAsync(ct);
            var (endCode, _) = await ReadReplyAsync(ct);
            if (endCode != 250) throw new MailCalProviderException("SMTP server rejected the message body.");
        }

        public async Task QuitAsync(CancellationToken ct)
        {
            try { await SendCommandAsync("QUIT", ct); }
            catch { /* best effort */ }
        }

        private async Task<(int Code, string Text)> SendCommandAsync(string line, CancellationToken ct)
        {
            if (line.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new MailCalProviderException("SMTP command contains invalid line break or control characters.");
            await _stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"), ct);
            await _stream.FlushAsync(ct);
            return await ReadReplyAsync(ct);
        }

        private async Task<(int Code, string Text)> ReadReplyAsync(CancellationToken ct)
        {
            var sb = new StringBuilder();
            while (true)
            {
                var line = await _reader.ReadLineAsync(ct)
                    ?? throw new MailCalProviderException("SMTP server closed connection unexpectedly.");
                sb.AppendLine(line);
                if (line.Length >= 3 && int.TryParse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
                {
                    if (line.Length == 3 || line[3] == ' ')
                        return (code, sb.ToString());
                }
            }
        }

        private static string DotStuff(string raw)
        {
            var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var sb = new StringBuilder();
            for (var i = 0; i < lines.Length; i++)
            {
                var l = lines[i].TrimEnd('\r');
                if (l.StartsWith('.')) sb.Append('.');
                sb.Append(l);
                if (i < lines.Length - 1) sb.Append("\r\n");
            }
            return sb.ToString();
        }

        internal static string ExtractEmail(string addr)
        {
            if (string.IsNullOrWhiteSpace(addr)) return "";
            if (addr.Any(char.IsControl))
                throw new MailCalProviderException("Email address contains invalid control characters.");

            var lt = addr.IndexOf('<');
            var gt = addr.IndexOf('>');
            string candidate;
            if (lt >= 0 || gt >= 0)
            {
                if (lt < 0 || gt <= lt || addr.IndexOf('<', lt + 1) >= 0 || addr.IndexOf('>', gt + 1) >= 0)
                    throw new MailCalProviderException("Email address contains invalid angle brackets.");
                candidate = addr[(lt + 1)..gt].Trim();
            }
            else
            {
                candidate = addr.Trim();
            }

            if (candidate.Any(c => char.IsControl(c) || c is '<' or '>'))
                throw new MailCalProviderException("Email address contains invalid characters.");
            return candidate;
        }

        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }

    private sealed class ByteLineReader(Stream stream)
    {
        private Stream _stream = stream;
        private readonly byte[] _buf = new byte[8192];
        private int _pos;
        private int _len;

        public void ResetStream(Stream newStream)
        {
            _stream = newStream;
            _pos = 0;
            _len = 0;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, ct);
                    if (_len == 0)
                        return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
                }

                var b = _buf[_pos++];
                if (b == (byte)'\n')
                {
                    var arr = ms.ToArray();
                    var len = arr.Length > 0 && arr[^1] == (byte)'\r' ? arr.Length - 1 : arr.Length;
                    return Encoding.UTF8.GetString(arr, 0, len);
                }
                ms.WriteByte(b);
            }
        }

        public async Task<byte[]> ReadExactBytesAsync(int count, CancellationToken ct)
        {
            var output = new byte[count];
            var copied = 0;
            while (copied < count)
            {
                if (_pos < _len)
                {
                    var take = Math.Min(_len - _pos, count - copied);
                    Buffer.BlockCopy(_buf, _pos, output, copied, take);
                    _pos += take;
                    copied += take;
                    continue;
                }
                _pos = 0;
                _len = await _stream.ReadAsync(_buf, ct);
                if (_len == 0)
                    throw new MailCalProviderException("IMAP server closed connection while reading message literal.");
            }
            return output;
        }
    }

    [GeneratedRegex(@"\[UIDVALIDITY\s+(\d+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex UidValidityRegex();

    [GeneratedRegex(@"\[UIDNEXT\s+(\d+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex UidNextRegex();

    [GeneratedRegex(@"^\*\s+LIST\s+\(([^)]*)\)\s+(?:""[^""]*""|NIL)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ListLineRegex();

    [GeneratedRegex(@"^\*\s+\d+\s+FETCH\s+\(", RegexOptions.IgnoreCase)]
    private static partial Regex FetchLineRegex();

    [GeneratedRegex(@"\bUID\s+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex FetchUidRegex();

    [GeneratedRegex(@"\bFLAGS\s+\(([^)]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex FetchFlagsRegex();

    [GeneratedRegex(@"\bINTERNALDATE\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FetchInternalDateRegex();

    [GeneratedRegex(@"\{(\d+)\}\z")]
    private static partial Regex LiteralSuffixRegex();
}
