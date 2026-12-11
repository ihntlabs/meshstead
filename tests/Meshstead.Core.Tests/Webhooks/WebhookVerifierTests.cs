using System.Security.Cryptography;
using System.Text;
using Meshstead.Jobs;
using Meshstead.Webhooks;
using Shouldly;

namespace Meshstead.Core.Tests.Webhooks;

public class WebhookVerifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public void generic_meshstead_and_standard_webhooks_verify_and_reject_skew_bad_sig_and_dual_scheme()
    {
        var secret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var rawBody = Encoding.UTF8.GetBytes("""{"event":"deploy","ok":true}""");
        var ts = Now.ToUnixTimeSeconds().ToString();

        // Meshstead HMAC
        var meshPayload = Encoding.ASCII.GetBytes($"{ts}.").Concat(rawBody).ToArray();
        var meshSig = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), meshPayload));
        var meshHeaders = new Dictionary<string, string?>
        {
            ["X-Meshstead-Timestamp"] = ts,
            ["X-Meshstead-Signature"] = meshSig,
            ["X-Meshstead-Event"] = "Deploy.Finished",
        };
        var ok = WebhookVerifier.Verify(WebhookProviderKind.Generic, meshHeaders, rawBody, [secret], 300, Now);
        ok.Verified.ShouldBeTrue();
        ok.EventType.ShouldBe("deploy.finished");

        // Expired skew rejected
        var oldHeaders = new Dictionary<string, string?>(meshHeaders)
        {
            ["X-Meshstead-Timestamp"] = Now.AddMinutes(-10).ToUnixTimeSeconds().ToString(),
        };
        WebhookVerifier.Verify(WebhookProviderKind.Generic, oldHeaders, rawBody, [secret], 300, Now).Verified.ShouldBeFalse();

        // Out-of-range timestamp returns Verified=false (no ArgumentOutOfRangeException)
        var hugeHeaders = new Dictionary<string, string?>(meshHeaders)
        {
            ["X-Meshstead-Timestamp"] = "999999999999999",
        };
        WebhookVerifier.Verify(WebhookProviderKind.Generic, hugeHeaders, rawBody, [secret], 300, Now).Verified.ShouldBeFalse();

        // Standard Webhooks multi-signature (2nd sig valid)
        var msgId = "msg_123";
        var stdKey = Convert.FromBase64String(secret["whsec_".Length..]);
        var stdPayload = Encoding.UTF8.GetBytes($"{msgId}.{ts}.").Concat(rawBody).ToArray();
        var validV1 = "v1," + Convert.ToBase64String(HMACSHA256.HashData(stdKey, stdPayload));
        var stdHeaders = new Dictionary<string, string?>
        {
            ["webhook-id"] = msgId,
            ["webhook-timestamp"] = ts,
            ["webhook-signature"] = $"v1,{Convert.ToBase64String(new byte[32])} {validV1}",
            ["webhook-event"] = "invoice.paid",
        };
        var stdOk = WebhookVerifier.Verify(WebhookProviderKind.Generic, stdHeaders, rawBody, [secret], 300, Now);
        stdOk.Verified.ShouldBeTrue();
        stdOk.EventType.ShouldBe("invoice.paid");

        // Dual-scheme headers rejected
        var dualHeaders = new Dictionary<string, string?>(meshHeaders) { ["webhook-id"] = msgId };
        WebhookVerifier.Verify(WebhookProviderKind.Generic, dualHeaders, rawBody, [secret], 300, Now).Verified.ShouldBeFalse();
    }

    [Fact]
    public void github_and_linear_verify_over_raw_bytes_before_json_and_ping()
    {
        var secret = "gh_secret_123";
        var pingBody = Encoding.UTF8.GetBytes("""{"zen":"Keep it logically awesome."}""");
        var ghSig = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), pingBody));

        // Bad sig + X-GitHub-Event: ping -> MUST fail verification (IsPing not honored before HMAC)
        var badPing = WebhookVerifier.Verify(
            WebhookProviderKind.GitHub,
            new Dictionary<string, string?> { ["X-Hub-Signature-256"] = "sha256=" + new string('0', 64), ["X-GitHub-Event"] = "ping" },
            pingBody,
            [secret],
            300,
            Now);
        badPing.Verified.ShouldBeFalse();
        badPing.IsPing.ShouldBeFalse();

        // Valid GitHub ping
        var goodPing = WebhookVerifier.Verify(
            WebhookProviderKind.GitHub,
            new Dictionary<string, string?> { ["X-Hub-Signature-256"] = ghSig, ["X-GitHub-Event"] = "ping", ["X-GitHub-Delivery"] = "d1" },
            pingBody,
            [secret],
            300,
            Now);
        goodPing.Verified.ShouldBeTrue();
        goodPing.IsPing.ShouldBeTrue();

        // Linear valid + expired timestamp
        var linearBody = Encoding.UTF8.GetBytes($$"""{"type":"Issue","action":"Create","webhookTimestamp":{{Now.ToUnixTimeMilliseconds()}}}""");
        var linearSig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), linearBody));
        var linearOk = WebhookVerifier.Verify(
            WebhookProviderKind.Linear,
            new Dictionary<string, string?> { ["Linear-Signature"] = linearSig },
            linearBody,
            [secret],
            300,
            Now);
        linearOk.Verified.ShouldBeTrue();
        linearOk.EventType.ShouldBe("issue.create");

        var staleLinear = Encoding.UTF8.GetBytes($$"""{"type":"Issue","action":"Create","webhookTimestamp":{{Now.AddMinutes(-20).ToUnixTimeMilliseconds()}}}""");
        var staleSig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), staleLinear));
        WebhookVerifier.Verify(
            WebhookProviderKind.Linear,
            new Dictionary<string, string?> { ["Linear-Signature"] = staleSig },
            staleLinear,
            [secret],
            300,
            Now).Verified.ShouldBeFalse();
    }

    [Fact]
    public void webhook_job_schedule_lifecycle_helpers_are_push_only()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Owner = Guid.NewGuid(),
            Agent = "jules",
            Name = "GH Watcher",
            Schedule = new JobSchedule(null, null),
            TimeZone = "UTC",
            Arrival = new JobArrivalTrigger(JobArrivalSource.Webhook, WebhookId: Guid.NewGuid(), EventFilter: "push"),
            State = JobState.Paused,
        };

        JobTimes.Next(job, Now).ShouldBeNull();
        JobTimes.Describe(job).ShouldContain("On inbound webhook (push)");

        var (resumed, refusal) = JobChanges.Resume(job, Now);
        refusal.ShouldBeNull();
        resumed!.State.ShouldBe(JobState.On);
        resumed.NextRunAt.ShouldBeNull();

        var (_, runNowRefusal) = JobChanges.RunNow(resumed, Now, orgPaused: false);
        runNowRefusal.ShouldNotBeNullOrWhiteSpace();
    }
}
