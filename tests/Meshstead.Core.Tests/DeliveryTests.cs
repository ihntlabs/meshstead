using System.Text.Json;
using Meshstead.Delivery;
using Meshstead.Jobs;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class DeliveryTests
{
    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc123", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/abc123", true)]
    [InlineData("https://web.push.apple.com/QAbc123", true)]
    [InlineData("https://wns2-bn2p.notify.windows.com/w/?token=abc", true)]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc123", false)]
    [InlineData("https://fcm.googleapis.com:8443/fcm/send/abc123", false)]
    [InlineData("https://user:pass@fcm.googleapis.com/fcm/send/abc123", false)]
    [InlineData("https://push.apple.com/bare-suffix", false)]
    [InlineData("https://push.services.mozilla.com/bare-suffix", false)]
    [InlineData("https://notify.windows.com/bare-suffix", false)]
    [InlineData("https://127.0.0.1/fcm/send/abc", false)]
    [InlineData("https://evil.example.com/fcm/send/abc", false)]
    [InlineData("https://fcm.googleapis.com.evil.com/push", false)]
    [InlineData("", false)]
    public void endpoint_policy_allows_only_known_push_services_over_https(string endpoint, bool expected)
    {
        PushEndpointPolicy.TryValidate(endpoint, out var uri, out _).ShouldBe(expected);
        if (expected) uri.ShouldNotBeNull();
        else uri.ShouldBeNull();
    }

    [Fact]
    public void delivery_ids_and_topics_are_deterministic_and_rfc_compliant()
    {
        var person = Guid.NewGuid();
        var id1 = DeliveryIds.For(person, "msg:abc");
        var id2 = DeliveryIds.For(person, "msg:abc");
        var other = DeliveryIds.For(Guid.NewGuid(), "msg:abc");

        id1.ShouldBe(id2);
        id1.ShouldNotBe(other);
        DeliveryIds.DeviceId("https://fcm.googleapis.com/1").ShouldBe(DeliveryIds.DeviceId("https://fcm.googleapis.com/1"));

        var topic = DeliveryIds.Topic(id1);
        topic.Length.ShouldBeLessThanOrEqualTo(32);
        topic.ShouldMatch("^[A-Za-z0-9_-]+$");
    }

    [Fact]
    public void plain_preview_strips_markdown_and_cuts_on_a_word_boundary_at_most_200_chars()
    {
        var md = """
                 ## Morning Brief
                 Check **[the report](https://example.com/r)** with `dotnet test`.
                 > Everything looks solid.
                 ```sh
                 echo ignored fence
                 ```
                 """;
        var plain = DeliveryText.PlainPreview(md);
        plain.ShouldContain("Morning Brief");
        plain.ShouldContain("Check the report with dotnet test.");
        plain.ShouldNotContain("**");
        plain.ShouldNotContain("```");
        plain.ShouldNotContain("https://example.com/r");

        var longText = string.Join(" ", Enumerable.Repeat("meshstead", 40)); // 399 chars
        var cut = DeliveryText.PlainPreview(longText, 200);
        cut.Length.ShouldBeLessThanOrEqualTo(200);
        cut.ShouldEndWith("…");
        // No partial "meshst…" word mid-token
        cut[..^1].TrimEnd().Split(' ').ShouldAllBe(w => w == "meshstead");
    }

    [Fact]
    public void job_notify_defaults_to_true_even_for_legacy_documents_missing_the_property()
    {
        new Job().Notify.ShouldBeTrue();

        var legacyJson = """{"Id":"00000000-0000-0000-0000-000000000001","Name":"Morning check"}""";
        var deserialized = JsonSerializer.Deserialize<Job>(legacyJson);
        deserialized.ShouldNotBeNull();
        deserialized.Notify.ShouldBeTrue();
    }

    [Fact]
    public void no_tool_sets_a_jobs_notify()
    {
        var tool = new JobManageTool();
        using var schema = JsonDocument.Parse(tool.Definition.ParametersSchema);
        var props = schema.RootElement.GetProperty("properties");
        var names = props.EnumerateObject().Select(p => p.Name).ToList();

        names.ShouldNotBeEmpty();
        names.ShouldNotContain(n => n.Contains("notify", StringComparison.OrdinalIgnoreCase));
        names.ShouldNotContain(n => n.Contains("urgent", StringComparison.OrdinalIgnoreCase));
    }
}
