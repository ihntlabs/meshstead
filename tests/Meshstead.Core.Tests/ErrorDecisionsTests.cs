using System.ClientModel;
using Meshstead.Providers;

namespace Meshstead.Core.Tests;

public class ErrorDecisionsTests
{
    [Theory]
    [InlineData(429, "rate limited", ErrorDecision.Retry)]
    [InlineData(500, "oops", ErrorDecision.Retry)]
    [InlineData(502, "bad gateway", ErrorDecision.Retry)]
    [InlineData(503, "busy", ErrorDecision.Retry)]
    [InlineData(504, "timeout", ErrorDecision.Retry)]
    [InlineData(529, "overloaded", ErrorDecision.Retry)]
    [InlineData(408, "request timeout", ErrorDecision.Retry)]
    [InlineData(413, "payload too large", ErrorDecision.Compress)]
    [InlineData(400, "This model's maximum context length is 65536 tokens", ErrorDecision.Compress)]
    // llama.cpp's server (tools/server/server-context.cpp): HTTP 400, type exceed_context_size_error, and a decode failure.
    [InlineData(400, "request (9000 tokens) exceeds the available context size (8192 tokens), try increasing it", ErrorDecision.Compress)]
    [InlineData(400, "input (9000 tokens) is larger than the max context size (8192 tokens). skipping", ErrorDecision.Compress)]
    [InlineData(500, "Context size has been exceeded.", ErrorDecision.Compress)]
    [InlineData(400, "context_length_exceeded", ErrorDecision.Compress)]
    [InlineData(400, "Prompt is too long", ErrorDecision.Compress)]
    [InlineData(429, "too many tokens in the context window", ErrorDecision.Compress)]
    [InlineData(400, "The supported API model names are deepseek-flash", ErrorDecision.Fail)]
    [InlineData(401, "Your api key is invalid", ErrorDecision.Fail)]
    [InlineData(402, "Insufficient balance", ErrorDecision.Fail)]
    [InlineData(404, "no such model", ErrorDecision.Fail)]
    [InlineData(null, "something else", ErrorDecision.Fail)]
    public void status_and_message_decide(int? status, string message, ErrorDecision expected) =>
        ErrorDecisions.Decide(status, message).ShouldBe(expected);

    [Fact]
    public void transport_errors_are_retried_and_everything_else_fails()
    {
        ErrorDecisions.Decide(new HttpRequestException("connection reset")).ShouldBe(ErrorDecision.Retry);
        ErrorDecisions.Decide(new IOException("stream closed")).ShouldBe(ErrorDecision.Retry);
        ErrorDecisions.Decide(new OperationCanceledException()).ShouldBe(ErrorDecision.Fail);
        ErrorDecisions.Decide(new InvalidOperationException("The model returned an empty reply.")).ShouldBe(ErrorDecision.Fail);
    }

    [Fact]
    public void a_provider_exception_carries_its_own_decision()
    {
        // Already decided from the original error by ScrubbingChatClient, which keeps only the scrubbed message.
        ErrorDecisions.Decide(new ProviderException("HTTP 503: overloaded", ErrorDecision.Retry, 503)).ShouldBe(ErrorDecision.Retry);
        ErrorDecisions.Decide(new ProviderException("context length exceeded", ErrorDecision.Fail, 400)).ShouldBe(ErrorDecision.Fail);
        ErrorDecisions.Decide(new ProviderException("HTTP 401: bad key", ErrorDecision.Compress, 401)).ShouldBe(ErrorDecision.Compress);
    }

    [Fact]
    public void a_network_failure_wrapped_by_the_sdk_is_retried()
    {
        ErrorDecisions.Decide(new ClientResultException("network down", null, new HttpRequestException("connection refused"))).ShouldBe(ErrorDecision.Retry);
        ErrorDecisions.Decide(new ClientResultException("network down", null, new IOException("reset"))).ShouldBe(ErrorDecision.Retry);
    }

    [Fact]
    public void an_sdk_error_without_a_status_is_judged_by_its_message()
    {
        ErrorDecisions.Decide(new ClientResultException("This model's maximum context length is 1000 tokens")).ShouldBe(ErrorDecision.Compress);
        ErrorDecisions.Decide(new ClientResultException("something odd")).ShouldBe(ErrorDecision.Fail);
        ErrorDecisions.Decide(new ClientResultException("something odd", null, new InvalidOperationException("x"))).ShouldBe(ErrorDecision.Fail);
    }

    [Fact]
    public void production_delays_are_two_eight_and_thirty_seconds() =>
        ErrorDecisions.ProductionRetryDelays.ShouldBe([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30)]);
}
