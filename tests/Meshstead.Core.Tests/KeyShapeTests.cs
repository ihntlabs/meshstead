using System.Net;
using System.Text;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests;

/// <summary>
/// What <c>web_fetch</c> counts as an address that carries a key: something shaped like one, or a secret this install
/// holds, raw or encoded. The examples are made up; each is split in the source so that it is not itself a key in the
/// repository.
/// </summary>
public class KeyShapeTests
{
    private const string Refusal = "web_fetch won't fetch an address that carries something shaped like a key or token.";

    /// <summary>Every shape the address check knows; a tool's result has each masked too (<c>KeyShapeMaskTests</c>).</summary>
    public static TheoryData<string> AddressShapes() =>
    [
        "s" + "k-abcdefghijklmnopqrstuvwx1234",
        "s" + "k-proj-Ab_cd-EFghIJklMNopQRst",
        "gh" + "p_abcdefghijklmnopqrstuvwxyz0123456789",
        "gh" + "s_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ab",
        "github" + "_pat_11ABCDEFG0123456789_abcdefghij",
        "xo" + "xb-1234567890-abcdefghij",
        "AK" + "IAIOSFODNN7EXAMPLE",
        "AI" + "zaSyA-abcdefghijklmnopqrstuvwxyz_0123",
        "gl" + "pat-abcdefghij0123456789",
        "h" + "f_abcdefghijklmnopqrstuvwxyz0123",
        "ey" + "JhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJl",
        // Glued onto a letter or digit: only "sk-" needs a word start, so one character in front hides no other shape.
        "xAK" + "IAIOSFODNN7EXAMPLE",
        "xgh" + "p_abcdefghijklmnopqrstuvwxyz0123456789",
        "0gh" + "p_abcdefghijklmnopqrstuvwxyz0123456789",
        "aey" + "JhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJl",
    ];

    [Theory]
    [MemberData(nameof(AddressShapes))]
    public void key_shapes_are_recognised(string key)
    {
        var url = $"https://x.example/?t={key}";

        KeyShapes.LooksLikeAKey(key).ShouldBeTrue();
        KeyShapes.Carries(url, []).ShouldBeTrue();
    }

    [Theory]
    [InlineData("https://example.org/a?b=c")]
    [InlineData("https://github.com/org/repo/pull/12")]
    [InlineData("https://x.example/sk-short")]
    [InlineData("https://github.com/org/repo/commit/0123456789abcdef0123456789abcdef01234567")]
    [InlineData("https://x.example/?q=skeleton+key")]
    // A slug that has "sk-" inside a word, followed by a long run of letters and hyphens.
    [InlineData("https://blog.example/how-to-mask-your-data-with-something-simple")]
    [InlineData("https://x.example/task-management-for-small-teams")]
    [InlineData("https://x.example/risk-assessment-template-2024")]
    [InlineData("https://shop.example/standing-desk-converter-reviews")]
    public void ordinary_addresses_are_not(string url)
    {
        KeyShapes.Carries(url, []).ShouldBeFalse();
    }

    // '~' and '>' make the base64 differ from base64url ('+' against '-'), and '?' and '>' must be %-encoded.
    private const string Stored = "zq9~~~>?PLAIN-key-0001";

    public static TheoryData<string, string> StoredForms()
    {
        var bytes = Encoding.UTF8.GetBytes(Stored);
        var b64 = Convert.ToBase64String(bytes);
        var b64url = b64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return new()
        {
            { "raw", $"https://x.example/?t={Stored}" },
            { "percent-encoded", $"https://x.example/?t={Uri.EscapeDataString(Stored)}" },
            { "twice-encoded", $"https://x.example/?t={Uri.EscapeDataString(Uri.EscapeDataString(Stored))}" },
            { "base64", $"https://x.example/?t={b64}" },
            { "base64, %-encoded", $"https://x.example/?t={Uri.EscapeDataString(b64)}" },
            { "base64url", $"https://x.example/{b64url}" },
            { "hex", $"https://x.example/?t={Convert.ToHexStringLower(bytes)}" },
            { "upper-case hex", $"https://x.example/?t={Convert.ToHexString(bytes)}" },
        };
    }

    [Theory]
    [MemberData(nameof(StoredForms))]
    public void a_stored_key_is_found_raw_percent_encoded_twice_encoded_base64_base64url_and_hex(string form, string url)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Stored));
        b64.ShouldContain("+", customMessage: "the example must tell base64 from base64url");
        KeyShapes.LooksLikeAKey(url).ShouldBeFalse($"the {form} example must be found as the stored key, not by its shape");

        KeyShapes.Carries(url, [Stored]).ShouldBeTrue($"the stored key, {form}");
        KeyShapes.Carries(url, ["another-key-entirely"]).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void a_stored_key_inside_a_longer_base64_string_is_found_at_each_alignment(int before, int after)
    {
        var bytes = Encoding.ASCII.GetBytes(new string('{', before))
            .Concat(Encoding.UTF8.GetBytes(Stored))
            .Concat(Encoding.ASCII.GetBytes(new string('}', after)))
            .Concat(Encoding.ASCII.GetBytes("\"user\":\"jeff\"}"))
            .ToArray();
        var b64 = Convert.ToBase64String(bytes);
        var url = $"https://x.example/?state={Uri.EscapeDataString(b64)}";
        var url64 = $"https://x.example/{b64.Replace('+', '-').Replace('/', '_').TrimEnd('=')}";

        KeyShapes.Carries(url, [Stored]).ShouldBeTrue($"base64 after {before} other bytes");
        KeyShapes.Carries(url64, [Stored]).ShouldBeTrue($"base64url after {before} other bytes");
    }

    [Theory]
    [InlineData("https://x.example/?k=[removed: a key]")]
    [InlineData("https://x.example/?k=%5Bremoved%3A%20a%20key%5D")]
    [InlineData("https://x.example/[removed: could not be checked for keys]")]
    public void an_address_whose_key_the_agent_module_took_out_still_carries_one(string url) =>
        KeyShapes.Carries(url, []).ShouldBeTrue();

    [Fact]
    public void a_secret_shorter_than_eight_characters_is_not_matched_exactly()
    {
        KeyShapes.MinSecretLength.ShouldBe(8);
        KeyShapes.Carries("https://x.example/?t=abc1234", ["abc1234"]).ShouldBeFalse();
        KeyShapes.Carries("https://x.example/?t=abc12345", ["abc12345"]).ShouldBeTrue();
    }

    [Fact]
    public async Task every_registered_source_of_secrets_is_asked()
    {
        var transport = new RecordingTransport();
        var tool = new WebFetchTool(transport, [new FixedSecrets("first-key-AAAA-0001"), new FixedSecrets("second-key-BBBB-0002")]);
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
        var services = new ServiceCollection().BuildServiceProvider();

        foreach (var key in new[] { "first-key-AAAA-0001", "second-key-BBBB-0002" })
        {
            var call = new ToolCall("c1", "web_fetch", $$"""{"url":"https://x.example/?t={{key}}"}""");

            var need = (await tool.ApprovalNeededAsync(call, ctx, services, CancellationToken.None)).ShouldNotBeNull();
            need.Failure.ShouldBe(Refusal);

            // Checked again when it runs, in case it is run without being asked.
            var result = await tool.InvokeAsync(call, ctx, services, CancellationToken.None);
            result.Outcome.ShouldBe(ToolOutcome.Failed);
            result.Content.ShouldBe(Refusal);
        }

        transport.Sent.ShouldBe(0);
        // A clean address needs nothing, once the turn has seen it (Task 17: one it composed would ask).
        var seen = new ServiceCollection().AddSingleton(new ToolCallScope { SeenUrls = ["https://x.example/?t=nothing"] }).BuildServiceProvider();
        (await tool.ApprovalNeededAsync(new ToolCall("c2", "web_fetch", """{"url":"https://x.example/?t=nothing"}"""), ctx, seen,
            CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task a_source_that_cannot_answer_stops_the_fetch()
    {
        var transport = new RecordingTransport();
        var tool = new WebFetchTool(transport, [new FixedSecrets("first-key-AAAA-0001"), new BrokenSecrets()]);
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));

        var result = await tool.InvokeAsync(new ToolCall("c1", "web_fetch", """{"url":"https://x.example/?t=nothing"}"""), ctx,
            new ServiceCollection().BuildServiceProvider(), CancellationToken.None);

        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldBe("web_fetch couldn't check the address, so it didn't fetch it.");
        transport.Sent.ShouldBe(0);
    }

    [Fact]
    public async Task a_source_that_cannot_answer_fails_the_call_before_approval()
    {
        var transport = new RecordingTransport();
        var tool = new WebFetchTool(transport, [new FixedSecrets("first-key-AAAA-0001"), new BrokenSecrets()]);
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));

        var need = await tool.ApprovalNeededAsync(new ToolCall("c1", "web_fetch", """{"url":"https://x.example/?t=nothing"}"""), ctx,
            new ServiceCollection().BuildServiceProvider(), CancellationToken.None);

        // A need with a Failure is answered as failed by ExecuteToolHandler: the tool is not run and nobody is asked.
        need.ShouldNotBeNull().Failure.ShouldBe("web_fetch couldn't check the address, so it didn't fetch it.");
        transport.Sent.ShouldBe(0);
    }

    private sealed class BrokenSecrets : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => throw new InvalidOperationException("the store is down");
    }

    private sealed class FixedSecrets(params string[] secrets) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(secrets);
    }

    private sealed class RecordingTransport : IWebFetchTransport
    {
        private int _sent;
        public int Sent => _sent;

        public HttpMessageInvoker Create() => new(new Handler(this));

        private sealed class Handler(RecordingTransport owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner._sent);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("page") });
            }
        }
    }
}
