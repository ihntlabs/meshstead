using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <see cref="SandboxClient.ExportAsync"/> against a stubbed sandbox: no network, no Podman. The seal's own end-to-end
/// proof is in <c>SandboxEndToEndTests</c>; these pin what the core does with each answer the export route can give.
/// </summary>
public class SandboxClientExportTests
{
    private const string Token = "export-test-token-0123456789abcdef0123456789";

    [Fact]
    public async Task an_export_streams_the_body_and_its_size()
    {
        var bytes = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var stub = new Stub((_, _) => Task.FromResult(Bytes(bytes)));
        var client = Client(stub);

        await using var export = (await client.ExportAsync("w1", "sub dir/report #1.pdf", 1000, default)).ShouldNotBeNull();

        export.Size.ShouldBe(300);
        using var copy = new MemoryStream();
        await export.Content.CopyToAsync(copy);
        copy.ToArray().ShouldBe(bytes);

        // The path's segments are escaped as data, and the most is a query parameter of its own.
        var request = stub.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Uri.AbsolutePath.ShouldBe("/v1/workspaces/w1/exports");
        request.Uri.Query.ShouldBe("?path=sub%20dir%2Freport%20%231.pdf&max=1000");
        request.Authorization.ShouldBe("Bearer " + Token);
    }

    [Fact]
    public async Task the_body_is_read_after_the_headers_as_it_arrives()
    {
        var gate = new TaskCompletionSource();
        var client = Client(new Stub((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Gated(gate.Task, [1, 2, 3, 4])) };
            response.Content.Headers.ContentLength = 4;
            return Task.FromResult(response);
        }));

        // With the whole body buffered first this would wait for the gate, which only opens below.
        var call = client.ExportAsync("w1", "a.bin", 1000, default);
        await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));
        call.IsCompletedSuccessfully.ShouldBeTrue("the export waited for the whole body");

        await using var export = await call;
        gate.SetResult();
        using var copy = new MemoryStream();
        await export!.Content.CopyToAsync(copy);
        copy.ToArray().ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task nothing_there_is_null()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.NotFound, ExportProblems.NothingThere))));

        (await client.ExportAsync("w1", "missing.txt", 1000, default)).ShouldBeNull();
    }

    [Theory]
    [InlineData(ExportProblems.NotAFile)]
    [InlineData(ExportProblems.IsALink)]
    [InlineData(ExportProblems.CantBeRead)]
    [InlineData(ExportProblems.TooLarge)]
    [InlineData(ExportProblems.Changed)]
    public async Task a_refusal_carries_the_sandboxs_title_and_never_the_token(string title)
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.BadRequest, title))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.txt", 1000, default));

        refused.Message.ShouldBe($"{SandboxClient.Refused} {title}");
        refused.Message.ShouldNotContain(Token);
    }

    [Fact]
    public async Task a_title_that_carries_the_token_is_not_passed_on()
    {
        // Not the sandbox's own words: dropped, and the fixed refusal stands alone.
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.BadRequest, $"bad {Token} here"))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.txt", 1000, default));

        refused.Message.ShouldBe(SandboxClient.Refused);
        refused.Message.ShouldNotContain(Token);
    }

    [Fact]
    public async Task a_transport_failure_never_carries_the_token()
    {
        var client = Client(new Stub((_, _) => throw new HttpRequestException($"connect failed, sent Bearer {Token}")));

        var unreachable = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.txt", 1000, default));

        unreachable.Message.ShouldBe(SandboxClient.CantBeReached);
        unreachable.InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task a_sandbox_without_export_says_it_is_older_than_the_core()
    {
        // A sandbox from before the route answers 404 with no problem naming "nothing there": not "no such file".
        foreach (var answer in new Func<HttpResponseMessage>[]
        {
            () => new HttpResponseMessage(HttpStatusCode.NotFound),
            () => Problem(HttpStatusCode.NotFound, "Not Found"),
            () => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>nope</html>", Encoding.UTF8, "text/html") },
        })
        {
            var client = Client(new Stub((_, _) => Task.FromResult(answer())));

            var older = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.txt", 1000, default));

            older.Message.ShouldBe(SandboxClient.ExportUnsupported);
        }
        SandboxClient.ExportUnsupported.ShouldBe("The sandbox is older than the core: update it to share files.");
    }

    [Fact]
    public async Task a_server_error_is_the_fixed_refusal()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.InternalServerError, "The file operation took too long."))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.txt", 1000, default));

        refused.Message.ShouldBe(SandboxClient.Refused);
    }

    [Fact]
    public async Task a_body_larger_than_asked_for_is_refused_before_it_is_read()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Bytes(new byte[2000]))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.bin", 1000, default));

        refused.Message.ShouldBe(SandboxClient.Refused);
    }

    [Fact]
    public async Task an_answer_without_a_size_is_refused()
    {
        var client = Client(new Stub((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NoLength(new byte[10])) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(response);
        }));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ExportAsync("w1", "a.bin", 1000, default));

        refused.Message.ShouldBe(SandboxClient.Refused);
    }

    [Fact]
    public async Task the_core_waits_fifty_seconds_for_the_headers()
    {
        var time = new ManualTime();
        var asked = new TaskCompletionSource();
        var client = Client(new Stub(async (_, ct) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Bytes([]);
        }), time);

        var call = client.ExportAsync("w1", "a.txt", 1000, default);
        await asked.Task;
        var deadline = time.Timers.ShouldHaveSingleItem();
        deadline.Due.ShouldBe(TimeSpan.FromSeconds(50));
        deadline.Fire();

        var slow = await Should.ThrowAsync<SandboxUnavailableException>(() => call);
        slow.Message.ShouldBe(SandboxClient.TookTooLong);
    }

    [Fact]
    public async Task giving_up_is_a_cancellation_not_an_unavailable_sandbox()
    {
        var asked = new TaskCompletionSource();
        var client = Client(new Stub(async (_, ct) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Bytes([]);
        }));
        using var cancel = new CancellationTokenSource();

        var call = client.ExportAsync("w1", "a.txt", 1000, cancel.Token);
        await asked.Task;
        cancel.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
    }

    [Theory]
    [InlineData("nothing there", HttpStatusCode.NotFound)]
    [InlineData("older sandbox", HttpStatusCode.NotFound)]
    [InlineData("refused", HttpStatusCode.BadRequest)]
    [InlineData("server error", HttpStatusCode.InternalServerError)]
    [InlineData("over the most", HttpStatusCode.OK)]
    [InlineData("no size", HttpStatusCode.OK)]
    public async Task a_refused_export_releases_the_response(string case_, HttpStatusCode status)
    {
        // An unread body held open would keep a pooled connection: every way out but a good export disposes the response.
        var body = Encoding.UTF8.GetBytes($$"""{"title":"{{(case_ == "nothing there" ? ExportProblems.NothingThere : "x")}}"}""");
        var content = case_ switch
        {
            "over the most" => new Tracked(new byte[2000], "application/octet-stream"),
            "no size" => new Tracked(new NoLength(new byte[10]), "application/octet-stream"),
            _ => new Tracked(body, "application/problem+json"),
        };
        var client = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = content })));

        try
        {
            var export = await client.ExportAsync("w1", "a.bin", 1000, default);
            export.ShouldBeNull();
            case_.ShouldBe("nothing there");
        }
        catch (SandboxUnavailableException)
        {
            case_.ShouldNotBe("nothing there");
        }

        content.Disposed.ShouldBeTrue($"'{case_}' left the response open");
    }

    [Fact]
    public async Task a_good_export_keeps_the_response_until_it_is_disposed()
    {
        var content = new Tracked(new byte[10], "application/octet-stream");
        var client = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content })));

        var export = (await client.ExportAsync("w1", "a.bin", 1000, default)).ShouldNotBeNull();
        content.Disposed.ShouldBeFalse("the body is still to be read");
        (await ReadAll(export.Content)).Length.ShouldBe(10);
        content.Disposed.ShouldBeFalse("reading it to the end is not disposing it");

        await export.DisposeAsync();
        content.Disposed.ShouldBeTrue();
    }

    private static async Task<byte[]> ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    /// <summary>A body that records being disposed (the response disposes its content).</summary>
    private sealed class Tracked : StreamContent
    {
        public Tracked(byte[] bytes, string type) : this(new MemoryStream(bytes), type) { }

        public Tracked(Stream stream, string type) : base(stream) => Headers.ContentType = new MediaTypeHeaderValue(type);

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static SandboxClient Client(Stub stub, TimeProvider? time = null)
    {
        var http = new HttpClient(stub, disposeHandler: false)
        {
            BaseAddress = new Uri("http://sandbox.test/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new SandboxClient(http, Options.Create(new SandboxOptions { Url = "http://sandbox.test/", Token = Token }), time ?? TimeProvider.System);
    }

    private static HttpResponseMessage Bytes(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return response;
    }

    private static HttpResponseMessage Problem(HttpStatusCode status, string title) =>
        new(status)
        {
            Content = new StringContent($$"""{"title":"{{title}}","status":{{(int)status}}}""", Encoding.UTF8, "application/problem+json"),
        };

    private sealed record Seen(HttpMethod Method, Uri Uri, string? Authorization);

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new Seen(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            return answer(request, ct);
        }
    }

    /// <summary>A body that has nothing to give until the gate opens.</summary>
    private sealed class Gated(Task gate, byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            return await base.ReadAsync(buffer, ct);
        }
    }

    /// <summary>A body whose length is unknown, as a chunked answer's is.</summary>
    private sealed class NoLength(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    /// <summary>A clock whose timers fire only when the test says so.</summary>
    private sealed class ManualTime : TimeProvider
    {
        public List<ManualTimer> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
    {
        public TimeSpan Due { get; } = due;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
