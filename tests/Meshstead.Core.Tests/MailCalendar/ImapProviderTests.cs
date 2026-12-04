using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Connections;
using Meshstead.MailCalendar;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.MailCalendar;

public class ImapProviderTests
{
    private sealed class LoopbackMapResolver(IPAddress ip) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult<IPAddress[]>([ip]);
    }

    private sealed class LoopbackPlainTransport : IMailCalTransport
    {
        public HttpClient CreateHttpClient(IReadOnlyList<ApprovedDestination> destinations) => new();

        public async Task<Stream> ConnectTcpAsync(string host, int port, bool useTls, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
            return tcp.GetStream();
        }

        public Task<Stream> UpgradeToTlsAsync(Stream plainStream, string targetHost, CancellationToken ct) =>
            Task.FromResult(plainStream);
    }

    [Fact]
    public async Task guarded_transport_refuses_loopback_and_unlisted_private_ip_on_tcp()
    {
        var floor = GuardFloor.From(new GuardFloorOptions { FloorFromInterfaces = false });
        var transport = new GuardedMailCalTransport(new LoopbackMapResolver(IPAddress.Loopback), floor);

        var ex = await Should.ThrowAsync<FetchRefusedException>(() =>
            transport.ConnectTcpAsync("imap.local", 993, useTls: true, [], CancellationToken.None));
        ex.Floor.ShouldBeTrue();

        var lanTransport = new GuardedMailCalTransport(new LoopbackMapResolver(IPAddress.Parse("192.168.1.50")), floor);
        var exLan = await Should.ThrowAsync<FetchRefusedException>(() =>
            lanTransport.ConnectTcpAsync("imap.lan", 993, useTls: true, [], CancellationToken.None));
        exLan.Floor.ShouldBeFalse();
        exLan.Reason.ShouldBe(FetchRefusal.Local);
    }

    [Fact]
    public async Task imap_and_smtp_work_over_tcp_with_rfc3501_uid_commands_mime_and_arrival_cursor()
    {
        using var imapListener = new TcpListener(IPAddress.Loopback, 0);
        imapListener.Start();
        var imapPort = ((IPEndPoint)imapListener.LocalEndpoint).Port;

        using var smtpListener = new TcpListener(IPAddress.Loopback, 0);
        smtpListener.Start();
        var smtpPort = ((IPEndPoint)smtpListener.LocalEndpoint).Port;

        var appendedDraft = "";
        var smtpData = "";
        var searchMode = 0;

        const string mimeBody =
            "From: =?UTF-8?B?QWxpY2UgU21pdGg=?= <alice@example.com>\r\n" +
            "To: bob@example.com\r\n" +
            "Subject: =?UTF-8?Q?Invoice_=2342?=\r\n" +
            "Date: Thu, 03 Dec 2026 08:30:00 +0000\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/alternative; boundary=\"b1\"\r\n" +
            "\r\n" +
            "--b1\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Content-Transfer-Encoding: quoted-printable\r\n" +
            "\r\n" +
            "Total due: =E2=82=AC50\r\n" +
            "--b1--\r\n";

        const string headerBlock =
            "From: =?UTF-8?B?QWxpY2UgU21pdGg=?= <alice@example.com>\r\n" +
            "To: bob@example.com\r\n" +
            "Subject: =?UTF-8?Q?Invoice_=2342?=\r\n" +
            "Date: Thu, 03 Dec 2026 08:30:00 +0000\r\n\r\n";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var imapTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await imapListener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                    async Task SendAsync(string s)
                    {
                        var b = Encoding.UTF8.GetBytes(s);
                        await stream.WriteAsync(b, cts.Token);
                        await stream.FlushAsync(cts.Token);
                    }

                    await SendAsync("* OK IMAP4rev1 ready\r\n");
                    while (!cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(cts.Token);
                        if (line is null) break;
                        var sp = line.IndexOf(' ');
                        if (sp <= 0) continue;
                        var tag = line[..sp];
                        var cmd = line[(sp + 1)..];

                        if (cmd.StartsWith("LOGIN ", StringComparison.OrdinalIgnoreCase))
                        {
                            await SendAsync($"{tag} OK LOGIN completed\r\n");
                        }
                        else if (cmd.StartsWith("EXAMINE ", StringComparison.OrdinalIgnoreCase))
                        {
                            await SendAsync("* 2 EXISTS\r\n* OK [UIDVALIDITY 777] UIDs valid\r\n* OK [UIDNEXT 103] Predicted next UID\r\n" +
                                            $"{tag} OK [READ-ONLY] EXAMINE completed\r\n");
                        }
                        else if (cmd.StartsWith("LIST ", StringComparison.OrdinalIgnoreCase))
                        {
                            await SendAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"\r\n" +
                                            "* LIST (\\Drafts) \"/\" \"Drafts\"\r\n" +
                                            "* LIST (\\Sent) \"/\" \"Sent\"\r\n" +
                                            $"{tag} OK LIST completed\r\n");
                        }
                        else if (cmd.StartsWith("UID SEARCH ", StringComparison.OrdinalIgnoreCase))
                        {
                            if (cmd.Contains("UID 103:*", StringComparison.OrdinalIgnoreCase) && searchMode > 0)
                                await SendAsync($"* SEARCH\r\n{tag} OK UID SEARCH completed\r\n");
                            else
                            {
                                searchMode++;
                                await SendAsync($"* SEARCH 101 102\r\n{tag} OK UID SEARCH completed\r\n");
                            }
                        }
                        else if (cmd.StartsWith("UID FETCH ", StringComparison.OrdinalIgnoreCase))
                        {
                            if (cmd.Contains("BODY.PEEK[]", StringComparison.OrdinalIgnoreCase))
                            {
                                var bytes = Encoding.UTF8.GetBytes(mimeBody);
                                await SendAsync($"* 2 FETCH (UID 102 FLAGS (\\Flagged) INTERNALDATE \"03-Dec-2026 08:30:00 +0000\" BODY[] {{{bytes.Length}}}\r\n{mimeBody})\r\n{tag} OK UID FETCH completed\r\n");
                            }
                            else
                            {
                                var hb = Encoding.UTF8.GetBytes(headerBlock);
                                await SendAsync($"* 2 FETCH (UID 102 FLAGS (\\Seen) INTERNALDATE \"03-Dec-2026 08:30:00 +0000\" BODY[HEADER.FIELDS (FROM TO CC SUBJECT DATE MESSAGE-ID)] {{{hb.Length}}}\r\n{headerBlock})\r\n{tag} OK UID FETCH completed\r\n");
                            }
                        }
                        else if (cmd.StartsWith("APPEND ", StringComparison.OrdinalIgnoreCase))
                        {
                            var brace = cmd.LastIndexOf('{');
                            var endBrace = cmd.LastIndexOf('}');
                            var len = int.Parse(cmd[(brace + 1)..endBrace]);
                            await SendAsync("+ Ready for literal data\r\n");
                            var buf = new char[len];
                            var read = 0;
                            while (read < len)
                            {
                                var n = await reader.ReadAsync(buf.AsMemory(read, len - read), cts.Token);
                                if (n == 0) break;
                                read += n;
                            }
                            appendedDraft = new string(buf, 0, read);
                            await reader.ReadLineAsync(cts.Token); // trailing CRLF
                            await SendAsync($"{tag} OK APPEND completed\r\n");
                        }
                        else if (cmd.Equals("LOGOUT", StringComparison.OrdinalIgnoreCase))
                        {
                            await SendAsync($"* BYE logging out\r\n{tag} OK LOGOUT completed\r\n");
                            break;
                        }
                        else
                        {
                            await SendAsync($"{tag} OK\r\n");
                        }
                    }
                });
            }
        });

        var smtpTask = Task.Run(async () =>
        {
            using var client = await smtpListener.AcceptTcpClientAsync(cts.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            async Task SendAsync(string s)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(s), cts.Token);
                await stream.FlushAsync(cts.Token);
            }

            await SendAsync("220 smtp.example.com ESMTP\r\n");
            while (!cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                    await SendAsync("250-smtp.example.com\r\n250 AUTH PLAIN\r\n");
                else if (line.StartsWith("AUTH PLAIN", StringComparison.OrdinalIgnoreCase))
                    await SendAsync("235 Authentication successful\r\n");
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                    await SendAsync("250 OK\r\n");
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await SendAsync("354 End data with <CR><LF>.<CR><LF>\r\n");
                    var sb = new StringBuilder();
                    while (true)
                    {
                        var dl = await reader.ReadLineAsync(cts.Token);
                        if (dl is null || dl == ".") break;
                        sb.AppendLine(dl);
                    }
                    smtpData = sb.ToString();
                    await SendAsync("250 Queued\r\n");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await SendAsync("221 Bye\r\n");
                    break;
                }
            }
        });

        var provider = new ImapMailProvider(
            new LoopbackPlainTransport(),
            "127.0.0.1",
            imapPort,
            useTls: true,
            "bob@example.com",
            "secret-pass",
            [],
            smtpHost: "127.0.0.1",
            smtpPort: smtpPort,
            smtpUseTls: true);

        var verify = await provider.VerifyAsync(cts.Token);
        verify.Ok.ShouldBeTrue();

        var listed = await provider.ListMessagesAsync(new MailSearchQuery(UnreadOnly: true), cts.Token);
        var summary = listed.ShouldHaveSingleItem();
        summary.Id.ShouldBe("102");
        summary.From.ShouldBe("Alice Smith <alice@example.com>");
        summary.Subject.ShouldBe("Invoice #42");

        var full = await provider.ReadMessageAsync("102", null, cts.Token);
        full.BodyText.ShouldContain("Total due: €50");
        full.IsFlagged.ShouldBeTrue();

        var draft = await provider.CreateDraftAsync(new MailDraftRequest(["alice@example.com"], "Draft Subject", "Draft body"), cts.Token);
        draft.IsDraft.ShouldBeTrue();
        appendedDraft.ShouldContain("Subject: Draft Subject");

        var sent = await provider.SendMessageAsync(new MailDraftRequest(["alice@example.com"], "Sent Subject", ".Leading dot test"), cts.Token);
        sent.IsDraft.ShouldBeFalse();
        smtpData.ShouldContain("Subject: Sent Subject");
        var parsedSent = Rfc5322Helper.Parse(smtpData);
        parsedSent.BodyText.ShouldBe(".Leading dot test");

        // Incremental arrival cursor: first call finds UIDs 101..102 -> cursor 777:102; second call sees no new UIDs.
        var batch1 = await provider.ListNewSinceAsync("INBOX", null, null, null, null, unreadOnly: false, 10, cts.Token);
        batch1.Messages.ShouldHaveSingleItem();
        batch1.NextCursor.ShouldBe("777:102");

        var batch2 = await provider.ListNewSinceAsync("INBOX", null, batch1.NextCursor, null, null, unreadOnly: false, 10, cts.Token);
        batch2.Messages.ShouldBeEmpty();

        cts.Cancel();
        await Task.WhenAll(smtpTask, imapTask.ContinueWith(_ => { }));
    }

    [Theory]
    [InlineData("victim@a.test>\r\nRCPT TO:<evil@b.test")]
    [InlineData("alice@example.com\r\nDATA")]
    [InlineData("alice@example.com\nX-Injected: 1")]
    [InlineData("alice@example.com\0")]
    [InlineData("Alice <alice@example.com><evil@b.test>")]
    [InlineData("alice@example.com>")]
    [InlineData("<alice@example.com")]
    public void smtp_extract_email_rejects_crlf_control_chars_and_invalid_brackets(string maliciousAddress)
    {
        Should.Throw<MailCalProviderException>(() => ImapMailProvider.SmtpSession.ExtractEmail(maliciousAddress));
    }

    [Fact]
    public async Task smtp_send_aborts_before_rcpt_command_when_recipient_contains_crlf_injection()
    {
        var smtpCommands = new List<string>();
        var smtpListener = new TcpListener(IPAddress.Loopback, 0);
        smtpListener.Start();
        var smtpPort = ((IPEndPoint)smtpListener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var smtpTask = Task.Run(async () =>
        {
            using var client = await smtpListener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 smtp.test ESMTP");
            while (!cts.Token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null) break;
                smtpCommands.Add(line);
                if (line.StartsWith("EHLO", StringComparison.Ordinal))
                    await writer.WriteLineAsync("250-smtp.test\r\n250 AUTH PLAIN");
                else if (line.StartsWith("AUTH PLAIN", StringComparison.Ordinal))
                    await writer.WriteLineAsync("235 OK");
                else if (line.StartsWith("MAIL FROM:", StringComparison.Ordinal))
                    await writer.WriteLineAsync("250 OK");
                else if (line.StartsWith("QUIT", StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
            }
            smtpListener.Stop();
        }, cts.Token);

        var imapListener = new TcpListener(IPAddress.Loopback, 0);
        imapListener.Start();
        var imapPort = ((IPEndPoint)imapListener.LocalEndpoint).Port;
        var provider = new ImapMailProvider(
            new LoopbackPlainTransport(),
            "127.0.0.1",
            imapPort,
            useTls: true,
            "bob@example.com",
            "app-pass",
            [],
            smtpHost: "127.0.0.1",
            smtpPort: smtpPort,
            smtpUseTls: true);

        await Should.ThrowAsync<MailCalProviderException>(() => provider.SendMessageAsync(
            new MailDraftRequest(["victim@a.test>\r\nRCPT TO:<evil@b.test"], "Test", "Body"),
            cts.Token));

        smtpCommands.ShouldNotContain(c => c.Contains("RCPT TO:", StringComparison.OrdinalIgnoreCase));
        cts.Cancel();
        imapListener.Stop();
        await smtpTask.ContinueWith(_ => { });
    }
}
