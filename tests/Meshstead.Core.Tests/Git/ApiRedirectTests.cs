using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests.Git;

/// <summary>
/// The redirects of an API download (gh in the workspace, Task 5), through the real gate, the real dialer and its floor: the broker follows
/// up to three for a GET or a HEAD, each hop a connection of the workspace of its own. A hop to a host that is not signed carries no
/// credential and no workspace header but three, and passes the ordinary egress decision; one to a signed host is checked, admitted and
/// signed afresh, unless the chain has left the signed hosts. A hop counts for its own request's commands alone and dies with it. A hop that may not be made is one fixed 502 with nothing sent, every hop leaves its row, and the command's end cuts the
/// download.
/// </summary>
public sealed class ApiRedirectTests
{
    private const string GitHost = "git.hop.test";
    private const string ApiHost = "api.hop.test";
    private const string UploadsHost = "uploads.hop.test";
    private const string LogsHost = "logs.hop.test";
    private const string Account = "octocat";
    private const string Secret = "hop-secret-0123456789abcd";
    private const string Held = "held-secret-value-0123456789";
    private static readonly ApiKind Kind = new();
    private static readonly Uri Current = new("https://api.hop.test/repos/o/r/actions/jobs/1/logs?x=1");

    // ---------------------------------------------------------------- Next

    private static HttpResponseMessage Redirect(int status, params string[] locations)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent([]) };
        foreach (var location in locations) response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public void a_redirect_of_a_get_or_a_head_is_followed(int status)
    {
        ApiRedirects.Next(HttpMethod.Get, Redirect(status, "https://logs.hop.test/a?b=c"), Current)!.OriginalString.ShouldBe("https://logs.hop.test/a?b=c");
        ApiRedirects.Next(HttpMethod.Head, Redirect(status, "https://logs.hop.test/a?b=c"), Current)!.OriginalString.ShouldBe("https://logs.hop.test/a?b=c");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public void a_redirect_of_another_method_is_passed_on(string method) =>
        ApiRedirects.Next(new HttpMethod(method), Redirect(302, "https://logs.hop.test/a"), Current).ShouldBeNull();

    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(300)]
    [InlineData(304)]
    [InlineData(305)]
    [InlineData(306)]
    [InlineData(404)]
    public void another_status_is_passed_on(int status) =>
        ApiRedirects.Next(HttpMethod.Get, Redirect(status, "https://logs.hop.test/a"), Current).ShouldBeNull();

    [Fact]
    public void a_redirect_with_no_one_location_is_passed_on()
    {
        ApiRedirects.Next(HttpMethod.Get, Redirect(302), Current).ShouldBeNull();
        ApiRedirects.Next(HttpMethod.Get, Redirect(302, "https://a.test/x", "https://b.test/x"), Current).ShouldBeNull();
        ApiRedirects.Next(HttpMethod.Get, Redirect(302, "https://"), Current).ShouldBeNull();
        ApiRedirects.Next(HttpMethod.Get, Redirect(302, ""), Current).ShouldBeNull();
    }

    [Theory]
    [InlineData("/other?y=2", "https://api.hop.test/other?y=2")]
    [InlineData("//logs.hop.test/a", "https://logs.hop.test/a")]
    [InlineData("2/logs", "https://api.hop.test/repos/o/r/actions/jobs/1/2/logs")]
    [InlineData("?y=2", "https://api.hop.test/repos/o/r/actions/jobs/1/logs?y=2")]
    [InlineData("https://logs.hop.test", "https://logs.hop.test/")]
    [InlineData("http://logs.hop.test/a", "http://logs.hop.test/a")]
    [InlineData("https://logs.hop.test:8443/a", "https://logs.hop.test:8443/a")]
    public void a_location_is_read_against_the_request_it_answers(string location, string next) =>
        ApiRedirects.Next(HttpMethod.Get, Redirect(302, location), Current)!.AbsoluteUri.ShouldBe(next);

    [Theory]
    [InlineData("https://logs.hop.test/a%2Fb%7ec?sig=x%2By%3D&t=%41", "/a%2Fb%7ec?sig=x%2By%3D&t=%41")]
    [InlineData("https://logs.hop.test/a?sig=x#part", "/a?sig=x")]
    public void a_signed_address_is_kept_as_the_provider_wrote_it(string location, string pathAndQuery) =>
        ApiRedirects.Next(HttpMethod.Get, Redirect(302, location), Current)!.PathAndQuery.ShouldBe(pathAndQuery);

    // ---------------------------------------------------------------- Followed

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task the_workspace_gets_the_final_answer_and_never_sees_a_location(string method)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x?sig=a%2Bb"));
        rig.Hops.Answer(LogsHost, _ => Text("the log"));

        var answer = await rig.ExchangeAsync(method, "/repos/o/r/actions/jobs/1/logs");

        answer.ShouldStartWith("HTTP/1.1 200 OK\r\n");
        answer.ShouldNotContain("Location");
        answer.ShouldEndWith(method == "HEAD" ? "\r\n\r\n" : "\r\n\r\nthe log");
        var hop = rig.Hops.Seen.ShouldHaveSingleItem();
        (hop.Method, hop.Uri).ShouldBe((method, $"https://{LogsHost}/x?sig=a%2Bb"));
        rig.Upstream.Requests.ShouldHaveSingleItem().Authorization.ShouldBe($"Bearer {Secret}");
        window.Record.GitUses.ShouldHaveSingleItem().Requests.ShouldBe(1);
    }

    [Fact]
    public async Task the_final_status_is_the_final_answers_whatever_it_is()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/gone"));
        rig.Hops.Answer(LogsHost, _ => new HttpResponseMessage(HttpStatusCode.Gone) { Content = new StringContent("expired", Encoding.ASCII) });

        (await rig.ExchangeAsync("GET", "/x")).ShouldStartWith("HTTP/1.1 410 Gone\r\n");
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task three_hops_pass_and_a_fourth_is_refused(int redirects, bool passes)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/1"));
        for (var i = 2; i <= redirects; i++)
        {
            var next = i;
            rig.Hops.Answer(LogsHost, _ => Redirect(302, $"https://{LogsHost}/{next}"));
        }
        rig.Hops.Answer(LogsHost, _ => Text("the log"));

        var answer = await rig.ExchangeAsync("GET", "/x");

        if (passes) answer.ShouldEndWith("\r\n\r\nthe log");
        else answer.ShouldBe(BadGateway);
        rig.Hops.Seen.Count.ShouldBe(3);
        ApiRedirects.Max.ShouldBe(3);
    }

    [Fact]
    public async Task another_methods_redirect_comes_back_unfollowed()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(307, $"https://{LogsHost}/x"));

        var answer = await rig.ExchangeAsync("POST", "/x", "Content-Length: 0\r\n");

        answer.ShouldStartWith("HTTP/1.1 307 ");
        answer.ShouldContain($"\r\nLocation: https://{LogsHost}/x\r\n");
        rig.Hops.Seen.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(LogsHost)]
    [InlineData(GitHost)]
    public async Task a_hop_to_a_host_that_is_not_signed_carries_no_credential_and_three_workspace_headers(string host)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{host}/x"));
        rig.Hops.Answer(host, _ => Text("ok"));

        var answer = await rig.ExchangeAsync("GET", "/x",
            "Accept: application/zip\r\nAccept-Encoding: gzip\r\nRange: bytes=0-9\r\nAuthorization: token workspace\r\nUser-Agent: gh\r\nReferer: https://x.test/\r\n" +
            "X-GitHub-Api-Version: 2022-11-28\r\nIf-None-Match: \"a\"\r\nContent-Type: text/plain\r\n");

        answer.ShouldEndWith("ok");
        rig.Hops.Seen.ShouldHaveSingleItem().Headers.ShouldBe(["Accept-Encoding: gzip", "Accept: application/zip", "Range: bytes=0-9"]);
        rig.Upstream.Sends.ShouldBe(1);
    }

    [Fact]
    public async Task a_hop_to_a_signed_host_is_checked_admitted_and_signed_afresh_with_the_workspaces_own_headers()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(301, $"https://{UploadsHost}/repos/O/R/x?y=%2f"));
        rig.Upstream.Answer(Text("there"));

        var answer = await rig.ExchangeAsync("GET", "/repos/o/r/x", "Accept: a/b\r\nX-GitHub-Api-Version: 2022-11-28\r\nAuthorization: token workspace\r\n");

        answer.ShouldEndWith("there");
        rig.Hops.Seen.ShouldBeEmpty();
        rig.Upstream.Requests.Count.ShouldBe(2);
        var second = rig.Upstream.Requests[1];
        second.Uri.ShouldBe($"https://{UploadsHost}/repos/O/R/x?y=%2f");
        second.Authorization.ShouldBe($"Bearer {Secret}");
        second.Headers.ShouldContain("X-GitHub-Api-Version: 2022-11-28");
        second.Headers.ShouldContain("Accept: a/b");
        window.Record.GitUses.ShouldBe([new GitUse(Kind.Id, rig.Id, Account, "o/r", GitOperation.ApiRead, 2)]);
    }

    [Theory]
    [InlineData("a dot segment", $"https://{UploadsHost}/a%2f..%2fb")]
    [InlineData("a backslash", $"https://{UploadsHost}/a\\b")]
    public async Task a_hop_to_a_signed_host_whose_target_the_signed_route_does_not_take_is_refused(string situation, string location)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, location));

        (await rig.ExchangeAsync("GET", "/x")).ShouldBe(BadGateway, situation);
        rig.Upstream.Sends.ShouldBe(1);
        rig.Hops.Seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_hop_never_signs_with_the_credential_of_a_command_that_opened_after_its_own_ended()
    {
        // Another person's command opens in the same workspace, and this one's ends, between the answer and the hop.
        await using var rig = new Rig();
        var mine = await rig.WindowAsync();
        EgressWindow? theirs = null;
        rig.Upstream.Answer(async (_, _) =>
        {
            theirs = await rig.WindowAsync(Guid.NewGuid());
            mine.Dispose();
            return Redirect(302, $"https://{UploadsHost}/repos/o/r/x");
        });
        rig.Upstream.Answer(Text("signed as someone else"));

        await rig.ExchangeAsync("GET", "/x");

        rig.Upstream.Sends.ShouldBe(1, "a second request was sent");
        theirs!.Record.GitUses.ShouldBeEmpty("another person's command was recorded as having used their credential");
        theirs.Record.Rows.ShouldBeEmpty("another person's command was given the hop's row");
        theirs.Dispose();
    }

    [Theory]
    [InlineData(UploadsHost)]
    [InlineData(LogsHost)]
    public async Task a_command_that_opened_meanwhile_neither_breaks_a_hop_nor_is_given_its_row(string host)
    {
        await using var rig = new Rig();
        using var mine = await rig.WindowAsync();
        EgressWindow? theirs = null;
        rig.Upstream.Answer(async (_, _) =>
        {
            theirs = await rig.WindowAsync(Guid.NewGuid());
            return Redirect(302, $"https://{host}/x");
        });
        rig.Upstream.Answer(Text("there"));
        rig.Hops.Answer(LogsHost, _ => Text("there"));

        (await rig.ExchangeAsync("GET", "/x")).ShouldEndWith("there");

        rig.Upstream.Requests.ShouldAllBe(r => r.Authorization == $"Bearer {Secret}");
        mine.Record.Rows.ShouldContain(r => r.Host == host && r.Verdict == EgressAnswer.Ok);
        theirs!.Record.Rows.ShouldBeEmpty();
        theirs.Record.GitUses.ShouldBeEmpty();
        theirs.Dispose();
    }

    [Theory]
    [InlineData("the command ended", UploadsHost)]
    [InlineData("the command ended", LogsHost)]
    [InlineData("the connection removed", UploadsHost)]
    [InlineData("the connection removed", LogsHost)]
    [InlineData("the switch off", UploadsHost)]
    [InlineData("the switch off", LogsHost)]
    public async Task a_hop_whose_own_request_was_cut_is_never_made(string cut, string host)
    {
        await using var rig = new Rig();
        var window = await rig.WindowAsync();
        rig.Upstream.Answer((_, _) =>
        {
            switch (cut)
            {
                case "the command ended": window.Dispose(); break;
                case "the connection removed": rig.Windows.CutConnection(rig.Id); break;
                default: rig.Windows.CutOrg(Egress.EgressHarness.Org); break;
            }
            return Task.FromResult(Redirect(302, $"https://{host}/x"));
        });
        rig.Upstream.Answer(Text("never"));
        rig.Hops.Answer(LogsHost, _ => Text("never"));

        // Ended unanswered, as any exchange that was cut is, with no row for a hop that never was.
        (await rig.ExchangeAsync("GET", "/x")).ShouldBe("");

        rig.Upstream.Sends.ShouldBe(1);
        rig.Hops.Seen.ShouldBeEmpty();
        rig.Dial.Calls.ShouldBeEmpty();
        window.Record.Rows.ShouldHaveSingleItem().Host.ShouldBe(ApiHost);
        window.Record.GitUses.Sum(u => u.Requests).ShouldBe(1);
        window.Dispose();
    }

    [Fact]
    public async Task a_chain_that_left_the_signed_hosts_is_never_signed_again()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ => Redirect(302, $"https://{ApiHost}/back"));
        rig.Upstream.Answer(Text("signed again"));

        (await rig.ExchangeAsync("GET", "/x")).ShouldBe(BadGateway);

        rig.Upstream.Sends.ShouldBe(1);
        rig.Hops.Seen.ShouldHaveSingleItem();
        window.Record.GitUses.ShouldHaveSingleItem().Requests.ShouldBe(1);
    }

    // ---------------------------------------------------------------- Refused

    [Theory]
    [InlineData("plain http", $"http://{LogsHost}/x", null)]
    [InlineData("plain http to a signed host", $"http://{UploadsHost}/x", null)]
    [InlineData("plain http to a signed host on 443", $"http://{UploadsHost}:443/x", null)]
    [InlineData("another port", $"https://{LogsHost}:8443/x", null)]
    [InlineData("another port of a signed host", $"https://{UploadsHost}:8443/x", null)]
    [InlineData("userinfo", $"https://user@{LogsHost}/x", null)]
    [InlineData("userinfo at a signed host", $"https://user@{UploadsHost}/x", null)]
    [InlineData("another scheme", "ftp://logs.hop.test/x", null)]
    [InlineData("a private address", "https://lan.hop.test/x", "lan.hop.test NO Local")]
    [InlineData("a literal private address", "https://192.168.1.5/x", "192.168.1.5 NO Local")]
    [InlineData("loopback", "https://127.0.0.1/x", "127.0.0.1 NO Local")]
    [InlineData("an IPv6 literal", "https://[2001:db8::1]/x", null)]
    [InlineData("a name with no address", "https://nowhere.hop.test/x", "nowhere.hop.test NO NoAddress")]
    [InlineData("a host carrying a held secret", $"https://{Held}.hop.test/x", " NO CarriesKey")]
    [InlineData("over the attempt rate", $"https://{LogsHost}/x", $"{LogsHost} NO TooFast")]
    [InlineData("over the attempt rate, a signed host", $"https://{UploadsHost}/x", $"{UploadsHost} NO TooFast")]
    [InlineData("over the open limit", $"https://{LogsHost}/x", $"{LogsHost} NO TooMany 1")]
    [InlineData("over the open limit, a signed host", $"https://{UploadsHost}/x", $"{UploadsHost} NO TooMany 1")]
    public async Task a_hop_that_may_not_be_made_is_a_fixed_502_and_nothing_is_sent(string situation, string location, string? row)
    {
        await using var rig = new Rig(
            open: situation.StartsWith("over the open limit", StringComparison.Ordinal) ? 1 : 64,
            burst: situation.StartsWith("over the attempt rate", StringComparison.Ordinal) ? 1 : 100);
        using var window = await rig.WindowAsync();
        if (situation.StartsWith("over the attempt rate", StringComparison.Ordinal)) rig.Dialer.TryTake(Egress.EgressHarness.Person).ShouldBeTrue();
        rig.Upstream.Answer(Redirect(302, location));

        var answer = await rig.ExchangeAsync("GET", "/x");

        answer.ShouldBe(BadGateway, situation);
        rig.Upstream.Sends.ShouldBe(1, situation);
        rig.Hops.Seen.ShouldBeEmpty(situation);
        rig.Dial.Calls.ShouldBeEmpty(situation);
        window.Record.Rows.Where(r => r.Verdict.Refused is not null).Select(r => $"{r.Host} {Wire(r.Verdict)}").ShouldBe(row is null ? [] : [row], situation);
    }

    private static string Wire(EgressAnswer answer) => Encoding.ASCII.GetString(EgressWire.FormatAnswer(answer)).TrimEnd('\n');

    [Fact]
    public async Task a_hop_that_cannot_be_dialled_or_answered_is_the_same_502()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ => throw new HttpRequestException("the certificate is not valid"));

        (await rig.ExchangeAsync("GET", "/x")).ShouldBe(BadGateway);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_hop_leaves_nothing_registered_on_the_hosts_stop_once_it_is_over(bool answered)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        if (answered) rig.Hops.Answer(LogsHost, _ => Text("ok"));
        else rig.Hops.FailsBeforeDial = true;

        await rig.ExchangeAsync("GET", "/x");

        // A linked source that is disposed has let go of the token it was linked to; its own token can no longer be waited on.
        Should.Throw<ObjectDisposedException>(() => rig.Hops.Stopping.ShouldHaveSingleItem().WaitHandle);
    }

    [Fact]
    public async Task a_hop_let_through_that_fails_before_its_dial_leaves_its_row()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.FailsBeforeDial = true;

        (await rig.ExchangeAsync("GET", "/x")).ShouldBe(BadGateway);

        window.Record.Rows.Select(r => $"{r.Host} {Wire(r.Verdict)}").ShouldBe([$"{ApiHost} OK", $"{LogsHost} NO Unreachable 10"]);
    }

    // ---------------------------------------------------------------- Recorded

    [Fact]
    public async Task every_hop_leaves_one_row_with_no_bytes_and_the_bytes_are_counted_once_on_the_first_connection()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{UploadsHost}/1"));
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/2"));
        rig.Hops.Answer(LogsHost, _ => Redirect(302, $"https://{GitHost}/3"));
        rig.Hops.Answer(GitHost, _ => Text(new string('x', 5000)));

        var answer = await rig.ExchangeAsync("GET", "/x");

        answer.Length.ShouldBeGreaterThan(5000);
        window.Record.Rows.Select(r => (r.Host, r.Port, r.Verdict, r.Count, r.Up > 0, r.Down)).ShouldBe(
        [
            (ApiHost, 443, EgressAnswer.Ok, 1, true, answer.Length),
            (UploadsHost, 443, EgressAnswer.Ok, 1, false, 0),
            (LogsHost, 443, EgressAnswer.Ok, 1, false, 0),
            (GitHost, 443, EgressAnswer.Ok, 1, false, 0),
        ]);
        window.Record.Down.ShouldBe(answer.Length);
        rig.Hops.Made.ShouldAllBe(h => h.Stage == EgressWindows.Stage.Ended);
    }

    // ---------------------------------------------------------------- Cut

    [Theory]
    [InlineData("the command ended")]
    [InlineData("the connection removed")]
    [InlineData("the switch off")]
    [InlineData("the hop itself cut")]
    public async Task a_cut_mid_download_ends_it_incomplete_and_the_hop_is_gone(string cut)
    {
        await using var rig = new Rig();
        var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FirstThenWaits("first part"u8.ToArray())) };
            response.Content.Headers.ContentLength = 1000;
            return response;
        });
        using var connection = rig.Admit();
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = rig.ServeAsync(pair.Served, connection);
        await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes($"GET /x HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n"));
        var seen = new StringBuilder();
        var buffer = new byte[4096];
        while (!seen.ToString().EndsWith("first part", StringComparison.Ordinal))
        {
            var read = await pair.Peer.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            read.ShouldBeGreaterThan(0, $"the answer ended before its first part: {seen}");
            seen.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        var hop = rig.Hops.Made.ShouldHaveSingleItem();
        hop.Stage.ShouldBe(EgressWindows.Stage.Open);

        switch (cut)
        {
            case "the command ended": window.Dispose(); break;
            case "the connection removed": rig.Windows.CutConnection(rig.Id); break;
            case "the switch off": rig.Windows.CutOrg(Egress.EgressHarness.Org); break;
            default: hop.CutSource.Cancel(); break;
        }

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        (await ReadToEndAsync(pair.Peer)).ShouldBe("");
        hop.Stage.ShouldBe(EgressWindows.Stage.Ended);
        rig.Hops.Closed.ShouldBe(1);
        window.Dispose();
    }

    [Fact]
    public async Task a_cut_while_a_hop_dials_ends_it_with_nothing_sent()
    {
        await using var rig = new Rig();
        var window = await rig.WindowAsync();
        rig.Dial.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Answer(LogsHost, _ => Text("never"));
        using var connection = rig.Admit();
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = rig.ServeAsync(pair.Served, connection);
        await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes($"GET /x HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n"));
        await Egress.Eventually.TrueAsync(() => rig.Dial.Calls.Count == 1, "the hop dials");

        rig.Windows.CutOrg(Egress.EgressHarness.Org);
        rig.Dial.Hold.SetResult();

        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Hops.Seen.ShouldBeEmpty();
        window.Record.Rows.ShouldContain(r => r.Host == LogsHost && r.Verdict == EgressAnswer.No(EgressRefusal.Off));
        window.Dispose();
    }

    [Fact]
    public async Task a_hop_whose_host_stays_silent_past_the_idle_limit_ends_the_exchange_as_idle()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        rig.Upstream.Answer(Redirect(302, $"https://{LogsHost}/x"));
        rig.Hops.Silent = true;
        using var connection = rig.Admit();
        using var pair = await Egress.LoopbackPair.StartAsync();
        var serving = rig.ServeAsync(pair.Served, connection, TimeSpan.FromMilliseconds(300));
        await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes($"GET /x HTTP/1.1\r\nHost: {ApiHost}\r\n\r\n"));

        await serving.WaitAsync(TimeSpan.FromSeconds(10));

        (await ReadToEndAsync(pair.Peer)).ShouldBe("");
        connection.End.ShouldBe(EgressEnd.Idle);
        rig.Hops.Made.ShouldHaveSingleItem().Stage.ShouldBe(EgressWindows.Stage.Ended);
        rig.Hops.Closed.ShouldBe(1);
    }

    // ---------------------------------------------------------------- The production hop transport

    [Fact]
    public async Task the_production_hop_handler_follows_nothing_reuses_nothing_and_dials_through_the_gate()
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        using var hop = rig.Windows.Register(Egress.EgressHarness.Person);
        hop.Admit(EgressKind.Connect, "lan.hop.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();

        using var handler = new EgressHopTransport(rig.Dialer).CreateHandler(hop, CancellationToken.None);

        handler.UseProxy.ShouldBeFalse();
        handler.Proxy.ShouldBeNull();
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseCookies.ShouldBeFalse();
        handler.AutomaticDecompression.ShouldBe(DecompressionMethods.None);
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.Zero);
        handler.Credentials.ShouldBeNull();
        handler.PreAuthenticate.ShouldBeFalse();
        handler.SslOptions.RemoteCertificateValidationCallback.ShouldBeNull();
        handler.ActivityHeadersPropagator.ShouldBeNull();
        handler.MaxResponseDrainSize.ShouldBe(0);
        handler.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(10));
        using var client = new HttpClient(handler, disposeHandler: false);
        await Should.ThrowAsync<HttpRequestException>(() => client.GetAsync("https://lan.hop.test/x"));
        window.Record.Rows.ShouldHaveSingleItem().Verdict.ShouldBe(EgressAnswer.No(EgressRefusal.Local));
        rig.Dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_dial_that_outlives_its_connection_is_a_refusal_and_its_upstream_is_closed(bool connects)
    {
        await using var rig = new Rig();
        using var window = await rig.WindowAsync();
        var hop = rig.Windows.Register(Egress.EgressHarness.Person);
        hop.Admit(EgressKind.Connect, connects ? LogsHost : "nowhere.hop.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        rig.Dial.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialling = connects ? rig.Dialer.DialAsync(hop, LogsHost, 443, CancellationToken.None) : null;
        if (connects) await Egress.Eventually.TrueAsync(() => rig.Dial.Calls.Count == 1, "the hop dials");

        hop.Dispose();
        rig.Dial.Hold.SetResult();

        var (upstream, answer) = await (dialling ?? rig.Dialer.DialAsync(hop, "nowhere.hop.test", 443, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(10));
        upstream.ShouldBeNull();
        answer.Refused.ShouldNotBeNull();
        if (connects) await Egress.Eventually.TrueAsync(() => rig.Dial.Closed == 1, "the upstream is closed");
    }

    // ---------------------------------------------------------------- Mechanics

    private static readonly string BadGateway =
        "HTTP/1.1 502 Bad Gateway\r\nContent-Type: text/plain; charset=utf-8\r\n" +
        $"Content-Length: {"the provider's redirect could not be followed\n".Length}\r\nConnection: close\r\n\r\nthe provider's redirect could not be followed\n";

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.ASCII) };

    private static async Task<string> ReadToEndAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var into = new MemoryStream();
        try
        {
            await stream.CopyToAsync(into, timeout.Token);
        }
        catch (IOException)
        {
            // A cut exchange closes how it closes; the bytes before the close are the evidence.
        }
        return Encoding.ASCII.GetString(into.ToArray());
    }

    /// <summary>The gate, the dialer and the broker, with a fake provider and fake hosts behind the hops' real dial.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public Rig(int open = 64, int burst = 100)
        {
            var options = Options.Create(new EgressOptions { MaxOpenPerWorkspace = open, AttemptBurst = burst, AttemptsPerSecond = 1 });
            foreach (var host in new[] { LogsHost, GitHost, UploadsHost, ApiHost }) Resolver.Seed(host, Egress.EgressHarness.Public);
            Resolver.Seed($"{Held}.hop.test", Egress.EgressHarness.Public);
            Resolver.Seed("lan.hop.test", IPAddress.Parse("192.168.1.5"));
            Windows = new EgressWindows(Policies, [new HeldSecret()], null, null, new GitProviderCatalog([Kind]));
            // A clock that does not move: an attempt taken is not given back while the row runs.
            Dialer = new EgressDialer(Resolver, Egress.EgressHarness.ComposeFloor, new EgressDial(Dial.DialAsync), options, new FixedTime());
            Hops = new StubHops(Dialer);
            _broker = new GitHttpBroker(Upstream, TimeProvider.System, Dialer, Hops);
            Dial.StartAsync().GetAwaiter().GetResult();
        }

        private readonly GitHttpBroker _broker;

        public Guid Id { get; } = Guid.NewGuid();
        public Egress.Policies Policies { get; } = new();
        public Egress.StrictResolver Resolver { get; } = new();
        public Egress.LoopbackDial Dial { get; } = new();
        public Egress.StubGitUpstream Upstream { get; } = new();
        public EgressWindows Windows { get; }
        public EgressDialer Dialer { get; }
        public StubHops Hops { get; }

        public Task<EgressWindow> WindowAsync(Guid? id = null)
        {
            var connection = id ?? Id;
            return Windows.OpenAsync(Egress.EgressHarness.Person, Egress.EgressHarness.Org, Egress.EgressHarness.Private,
                _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([new(new(Kind.Id, GitHost), Kind, connection,
                    new GitConnectionLease(Kind, connection, Account, id is null ? Secret : "another-persons-" + Secret), [ApiHost, UploadsHost])]), CancellationToken.None);
        }

        public EgressConnection Admit()
        {
            var connection = Windows.Register(Egress.EgressHarness.Person);
            connection.Admit(EgressKind.Http, ApiHost, 443, overRate: false, maxOpen: 64).ShouldBeNull();
            return connection;
        }

        public Task ServeAsync(Stream workspace, EgressConnection connection, TimeSpan? idle = null) =>
            _broker.ServeAsync(workspace, connection, idle ?? TimeSpan.FromMinutes(1), CancellationToken.None);

        public async Task<string> ExchangeAsync(string method, string path, string headers = "")
        {
            using var connection = Admit();
            using var pair = await Egress.LoopbackPair.StartAsync();
            var serving = ServeAsync(pair.Served, connection);
            await pair.Peer.WriteAsync(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: {ApiHost}\r\n{headers}\r\n"));
            pair.PeerDone();
            var answer = await ReadToEndAsync(pair.Peer);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
            return answer;
        }

        public ValueTask DisposeAsync() => Dial.DisposeAsync();
    }

    private sealed class HeldSecret : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([Held]);
    }

    private sealed class FixedTime : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(50);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// The hops' hosts: each request dials through the real dialer, as the production transport's does, and is then answered from the host's
    /// queue in place of TLS. Nothing is recorded as seen unless the gate let the dial through.
    /// </summary>
    internal sealed class StubHops(EgressDialer dialer) : IApiHopTransport
    {
        public sealed record Request(string Method, string Uri, IReadOnlyList<string> Headers);

        private readonly Dictionary<string, Queue<Func<HttpRequestMessage, HttpResponseMessage>>> _answers = new(StringComparer.Ordinal);
        private int _closed;

        public List<Request> Seen { get; } = [];
        public List<EgressConnection> Made { get; } = [];

        /// <summary>The stop each hop was made with.</summary>
        public List<CancellationToken> Stopping { get; } = [];
        public int Closed => Volatile.Read(ref _closed);

        /// <summary>Each request fails before anything is dialled.</summary>
        public bool FailsBeforeDial { get; set; }

        /// <summary>Each request waits for its own cancellation in place of an answer.</summary>
        public bool Silent { get; set; }

        public void Answer(string host, Func<HttpRequestMessage, HttpResponseMessage> answer)
        {
            if (!_answers.TryGetValue(host, out var queue)) _answers[host] = queue = new();
            queue.Enqueue(answer);
        }

        public HttpMessageHandler Create(EgressConnection hop, CancellationToken stopping)
        {
            lock (Made)
            {
                Made.Add(hop);
                Stopping.Add(stopping);
            }
            return new Handler(this, hop, stopping);
        }

        private sealed class Handler(StubHops owner, EgressConnection hop, CancellationToken stopping) : HttpMessageHandler
        {
            private Stream? _upstream;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var uri = request.RequestUri!;
                if (owner.FailsBeforeDial) throw new HttpRequestException("before the dial");
                var (upstream, answer) = await owner.Dialer.DialAsync(hop, uri.IdnHost, uri.Port, stopping);
                if (upstream is null) throw new HttpRequestException($"refused: {answer.Refused}");
                _upstream = upstream;
                var headers = request.Headers.NonValidated.Concat(request.Content?.Headers.NonValidated.AsEnumerable() ?? [])
                    .SelectMany(h => h.Value.Select(v => $"{h.Key}: {v}")).Order(StringComparer.Ordinal).ToList();
                if (owner.Silent) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                lock (owner.Seen) owner.Seen.Add(new(request.Method.Method, uri.OriginalString, headers));
                return owner._answers[uri.Host].Dequeue()(request);
            }

            protected override void Dispose(bool disposing)
            {
                if (_upstream is not null)
                {
                    _upstream.Dispose();
                    _upstream = null;
                    Interlocked.Increment(ref owner._closed);
                }
                base.Dispose(disposing);
            }
        }

        private EgressDialer Dialer { get; } = dialer;
    }

    /// <summary>A body that gives its first bytes and then waits for as long as it is let.</summary>
    private sealed class FirstThenWaits(byte[] first) : Stream
    {
        private bool _given;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_given)
            {
                _given = true;
                first.CopyTo(buffer);
                return first.Length;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A Git provider that signs for two API hosts.</summary>
    private sealed class ApiKind : IGitConnectionKind
    {
        public string Id => "api-git";
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [ApiRedirectTests.GitHost, ApiHost, UploadsHost];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => ApiRedirectTests.GitHost;
        public string HttpsRemotePrefix => $"https://{ApiRedirectTests.GitHost}/";
        public IReadOnlyList<string> ApiHosts => [ApiHost, UploadsHost];
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }
}
