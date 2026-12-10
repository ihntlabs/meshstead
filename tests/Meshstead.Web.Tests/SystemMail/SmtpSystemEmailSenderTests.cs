using System.Text;
using Meshstead.MailCalendar;
using Meshstead.Tools;
using Meshstead.Tools.SystemMail;

namespace Meshstead.Web.Tests.SystemMail;

public sealed class SmtpSystemEmailSenderTests
{
    private static SystemEmailConfig BaseConfig(
        bool useImplicitTls = false,
        bool requireStartTls = true,
        string? username = "mailer",
        string? password = "super-secret-password") =>
        new(
            Host: "smtp.example.test",
            Port: useImplicitTls ? 465 : 587,
            UseImplicitTls: useImplicitTls,
            RequireStartTls: requireStartTls,
            Username: username,
            Password: password,
            FromAddress: "noreply@example.test",
            FromName: "Meshstead");

    [Fact]
    public async Task sends_with_starttls_and_auth_plain_and_dot_stuffs_body()
    {
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250-STARTTLS\r\n250 AUTH PLAIN LOGIN\r\n",
            "220 Ready to start TLS\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN LOGIN\r\n",
            "235 Authentication successful\r\n",
            "250 OK\r\n",
            "250 OK\r\n",
            "354 End data with <CR><LF>.<CR><LF>\r\n",
            "250 Queued\r\n",
            "221 Bye\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        var result = await sender.SendAsync(
            BaseConfig(),
            new SystemEmailMessage("alice@example.test", "Hello", "Line 1\n.Leading dot"),
            [],
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        result.Error.ShouldBeNull();
        transport.UpgradedToTls.ShouldBeTrue();
        transport.ConnectUseTls.ShouldBeFalse();
        var transcript = transport.WrittenText;
        transcript.ShouldContain("STARTTLS\r\n");
        transcript.ShouldContain("AUTH PLAIN ");
        transcript.ShouldContain("MAIL FROM:<noreply@example.test>\r\n");
        transcript.ShouldContain("RCPT TO:<alice@example.test>\r\n");
        transcript.ShouldContain("Content-Transfer-Encoding: base64");
        transcript.ShouldContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("Line 1\r\n.Leading dot")));
        transcript.ShouldContain("\r\n.\r\n");
    }

    [Fact]
    public async Task sends_with_implicit_tls_without_starttls()
    {
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN\r\n",
            "235 Authentication successful\r\n",
            "250 OK\r\n",
            "250 OK\r\n",
            "354 End data\r\n",
            "250 Queued\r\n",
            "221 Bye\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        var result = await sender.SendAsync(
            BaseConfig(useImplicitTls: true, requireStartTls: false),
            new SystemEmailMessage("alice@example.test", "Hi", "Body"),
            [],
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        transport.ConnectUseTls.ShouldBeTrue();
        transport.UpgradedToTls.ShouldBeFalse();
        transport.WrittenText.ShouldNotContain("STARTTLS");
    }

    [Fact]
    public async Task rejects_header_injection_and_invalid_inputs_before_connecting()
    {
        var transport = new ScriptedSmtpTransport([]);
        var sender = new SmtpSystemEmailSender(transport);

        var injected = await sender.SendAsync(
            BaseConfig(),
            new SystemEmailMessage("alice@example.test", "Bad\r\nBcc: evil@example.test", "Body"),
            [],
            CancellationToken.None);

        injected.Succeeded.ShouldBeFalse();
        transport.Connected.ShouldBeFalse();

        var badPort = await sender.SendAsync(
            BaseConfig() with { Port = 0 },
            new SystemEmailMessage("alice@example.test", "Ok", "Body"),
            [],
            CancellationToken.None);

        badPort.Succeeded.ShouldBeFalse();
        transport.Connected.ShouldBeFalse();
    }

    [Fact]
    public async Task permanent_5xx_failure_returns_error_without_leaking_password()
    {
        var secret = "my-ultra-secret-pass";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0mailer\0{secret}"));
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250-STARTTLS\r\n250 AUTH PLAIN\r\n",
            "220 Ready\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN\r\n",
            $"535 Authentication failed for {secret} ({b64})\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        var result = await sender.SendAsync(
            BaseConfig(password: secret),
            new SystemEmailMessage("alice@example.test", "Test", "Body"),
            [],
            CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldNotContain(secret);
        result.Error.ShouldNotContain(b64);
    }

    [Fact]
    public async Task transient_4xx_failure_throws_transient_exception_for_retry()
    {
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250-STARTTLS\r\n250 AUTH PLAIN\r\n",
            "220 Ready\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN\r\n",
            "235 OK\r\n",
            "250 OK\r\n",
            "451 4.7.1 Try again later\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        await Should.ThrowAsync<SystemEmailTransientException>(() => sender.SendAsync(
            BaseConfig(),
            new SystemEmailMessage("alice@example.test", "Test", "Body"),
            [],
            CancellationToken.None));
    }

    [Fact]
    public async Task refuses_when_starttls_required_but_not_advertised()
    {
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        var result = await sender.SendAsync(
            BaseConfig(),
            new SystemEmailMessage("alice@example.test", "Test", "Body"),
            [],
            CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("STARTTLS");
        transport.UpgradedToTls.ShouldBeFalse();
    }

    [Fact]
    public async Task refuses_auth_in_plain_mode_without_tls()
    {
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        var result = await sender.SendAsync(
            BaseConfig() with { UseImplicitTls = false, RequireStartTls = false },
            new SystemEmailMessage("alice@example.test", "Test", "Body"),
            [],
            CancellationToken.None);

        result.Succeeded.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("TLS");
        transport.WrittenText.ShouldNotContain("AUTH");
    }

    [Fact]
    public async Task drops_injected_plaintext_bytes_after_starttls_220()
    {
        // Server pipelines a fake response in the same TCP read as "220 Ready" before TLS upgrade;
        // ByteLineReader.ResetStream must discard those buffered bytes so post-TLS EHLO sees the TLS stream.
        var transport = new ScriptedSmtpTransport([
            "220 smtp.example.test ESMTP\r\n",
            "250-smtp.example.test\r\n250-STARTTLS\r\n250 AUTH PLAIN\r\n",
            "220 Ready\r\n550 INJECTED PLAINTEXT\r\n",
            "250-smtp.example.test\r\n250 AUTH PLAIN\r\n",
            "235 OK\r\n",
            "250 OK\r\n",
            "250 OK\r\n",
            "354 End data with <CR><LF>.<CR><LF>\r\n",
            "250 2.0.0 Ok\r\n",
            "221 Bye\r\n",
        ]);
        var sender = new SmtpSystemEmailSender(transport);

        var result = await sender.SendAsync(
            BaseConfig(),
            new SystemEmailMessage("alice@example.test", "Test", "Body"),
            [],
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue(result.Error);
        transport.UpgradedToTls.ShouldBeTrue();
    }

    private sealed class ScriptedSmtpTransport(IEnumerable<string> serverResponses) : IMailCalTransport
    {
        private readonly Queue<byte[]> _responses = new(serverResponses.Select(Encoding.ASCII.GetBytes));
        private readonly MemoryStream _written = new();

        public bool Connected { get; private set; }
        public bool ConnectUseTls { get; private set; }
        public bool UpgradedToTls { get; private set; }
        public string WrittenText => Encoding.UTF8.GetString(_written.ToArray());

        public HttpClient CreateHttpClient(IReadOnlyList<ApprovedDestination> destinations) =>
            throw new NotSupportedException();

        public Task<Stream> ConnectTcpAsync(string host, int port, bool useTls, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct)
        {
            Connected = true;
            ConnectUseTls = useTls;
            return Task.FromResult<Stream>(new ScriptedStream(_responses, _written));
        }

        public Task<Stream> UpgradeToTlsAsync(Stream plainStream, string targetHost, CancellationToken ct)
        {
            UpgradedToTls = true;
            return Task.FromResult(plainStream);
        }
    }

    private sealed class ScriptedStream(Queue<byte[]> responses, MemoryStream written) : Stream
    {
        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => written.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            written.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current is null || _offset >= _current.Length)
            {
                if (!responses.TryDequeue(out _current))
                    return ValueTask.FromResult(0);
                _offset = 0;
            }

            var toCopy = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }
    }
}
