using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.OpenAiApi;

public sealed record OpenAiChatMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] JsonElement? Content);

public sealed record ChatCompletionRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("messages")] List<OpenAiChatMessage>? Messages,
    [property: JsonPropertyName("stream")] bool? Stream = false,
    [property: JsonPropertyName("user")] string? User = null);

public sealed record ChatCompletionResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created")] long Created,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("choices")] IReadOnlyList<ChatCompletionChoice> Choices,
    [property: JsonPropertyName("usage")] ChatCompletionUsage Usage);

public sealed record ChatCompletionChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("message")] ChatCompletionAssistantMessage Message,
    [property: JsonPropertyName("finish_reason")] string FinishReason);

public sealed record ChatCompletionAssistantMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

public sealed record ChatCompletionUsage(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens);

public sealed record ChatCompletionChunk(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created")] long Created,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("choices")] IReadOnlyList<ChatCompletionChunkChoice> Choices);

public sealed record ChatCompletionChunkChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("delta")] ChatCompletionDelta Delta,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

public sealed record ChatCompletionDelta(
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("content")] string? Content = null);

public static class ChatCompletionsEndpoint
{
    public static Task<(IResult, OpenAiTurnTarget?)> LoadAsync(
        ChatCompletionRequest req,
        [NotBody] Person caller,
        HttpContext httpContext,
        IQuerySession session,
        ISpendCapEnforcer spendCaps,
        CancellationToken ct)
    {
        var defaultAgent = httpContext.User.FindFirstValue(ApiKeyAuthenticationHandler.DefaultAgentClaim);
        var sessionKey = httpContext.Request.Headers["X-Meshstead-Session"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(sessionKey))
            sessionKey = req.User;

        return OpenAiTurnBridge.LoadTargetAsync(
            session, caller, req.Model, defaultAgent, sessionKey, previousResponseId: null, spendCaps, ct);
    }

    public static (IResult, ValidatedPrompt?) Validate(ChatCompletionRequest req, [NotBody] OpenAiTurnTarget target)
    {
        var prompt = OpenAiInputFormat.BuildChatPrompt(req.Messages, target.IsNewThread);
        return OpenAiTurnBridge.ValidatePrompt(prompt, "messages must contain at least one non-empty user message.");
    }

    [Authorize(Policy = Policies.ApiChat)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Auth.PasswordRateLimit.ApiV1Policy)]
    [WolverinePost("/v1/chat/completions")]
    public static async Task<IResult> Post(
        ChatCompletionRequest req,
        [NotBody] OpenAiTurnTarget target,
        [NotBody] ValidatedPrompt prompt,
        [NotBody] Person caller,
        HttpContext httpContext,
        IDocumentStore store,
        IServiceScopeFactory scopes,
        OpenAiTurnTap tap,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var (turnId, sub) = await OpenAiTurnBridge.DispatchTurnAsync(
            store, scopes, tap, target, caller, prompt.Text, snapshots, clock, engagement, ct);

        if (sub is null)
            return OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, "No turn was queued for this message.", "server_error");

        using var _ = sub;
        var completionId = $"chatcmpl-{turnId:N}";
        var created = clock.GetUtcNow().ToUnixTimeSeconds();

        if (req.Stream == true)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "text/event-stream; charset=utf-8";
            httpContext.Response.Headers.CacheControl = "no-cache";

            await OpenAiInputFormat.WriteSseDataAsync(
                httpContext.Response,
                new ChatCompletionChunk(
                    completionId, "chat.completion.chunk", created, target.Agent.Id,
                    [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(Role: "assistant"), null)]),
                ct);

            var streamedAnyDelta = false;
            await foreach (var evt in sub.Reader.ReadAllAsync(ct))
            {
                switch (evt)
                {
                    case OpenAiStreamEvent.Delta d:
                        streamedAnyDelta = true;
                        await OpenAiInputFormat.WriteSseDataAsync(
                            httpContext.Response,
                            new ChatCompletionChunk(
                                completionId, "chat.completion.chunk", created, target.Agent.Id,
                                [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(Content: d.Text), null)]),
                            ct);
                        break;

                    case OpenAiStreamEvent.Completed c:
                        if (!streamedAnyDelta && !string.IsNullOrEmpty(c.FinalText))
                        {
                            await OpenAiInputFormat.WriteSseDataAsync(
                                httpContext.Response,
                                new ChatCompletionChunk(
                                    completionId, "chat.completion.chunk", created, target.Agent.Id,
                                    [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(Content: c.FinalText), null)]),
                                ct);
                        }

                        await OpenAiInputFormat.WriteSseDataAsync(
                            httpContext.Response,
                            new ChatCompletionChunk(
                                completionId, "chat.completion.chunk", created, target.Agent.Id,
                                [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(), "stop")]),
                            ct);
                        await httpContext.Response.WriteAsync("data: [DONE]\n\n", ct);
                        await httpContext.Response.Body.FlushAsync(ct);
                        return Results.Empty;

                    case OpenAiStreamEvent.Failed f:
                        var isCap = SpendCapMessages.IsSpendCapReason(f.Detail);
                        await OpenAiInputFormat.WriteSseDataAsync(
                            httpContext.Response,
                            new OpenAiErrorEnvelope(new OpenAiErrorBody(
                                f.UserMessage,
                                isCap ? "insufficient_quota" : "server_error",
                                isCap ? "spend_cap_exceeded" : null)),
                            ct);
                        await httpContext.Response.WriteAsync("data: [DONE]\n\n", ct);
                        await httpContext.Response.Body.FlushAsync(ct);
                        return Results.Empty;
                }
            }

            return Results.Empty;
        }

        var (ok, text, errorMessage, errorDetail) = await OpenAiTurnBridge.CollectTurnAsync(sub, ct);
        if (!ok)
        {
            if (SpendCapMessages.IsSpendCapReason(errorDetail))
            {
                return OpenAiInputFormat.Error(
                    StatusCodes.Status429TooManyRequests,
                    errorMessage ?? SpendCapMessages.StripPrefix(errorDetail!),
                    "insufficient_quota",
                    "spend_cap_exceeded");
            }
            return OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, errorMessage ?? "Agent turn failed.", "server_error");
        }

        return TypedResults.Json(
            new ChatCompletionResponse(
                completionId,
                "chat.completion",
                created,
                target.Agent.Id,
                [new ChatCompletionChoice(0, new ChatCompletionAssistantMessage("assistant", text), "stop")],
                new ChatCompletionUsage(0, 0, 0)),
            OpenAiInputFormat.JsonOptions);
    }
}
