using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Http;
using Wolverine;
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
    [WolverinePost("/v1/chat/completions")]
    public static async Task<IResult> Post(
        ChatCompletionRequest req,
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
        var defaultAgent = httpContext.User.FindFirstValue(ApiKeyAuthenticationHandler.DefaultAgentClaim);
        await using var session = store.LightweightSession();

        var agent = await OpenAiTurnBridge.ResolveAgentAsync(session, caller, req.Model, defaultAgent, ct);
        if (agent is null)
            return OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Model '{req.Model}' not found.", code: "model_not_found");

        var sessionKey = httpContext.Request.Headers["X-Meshstead-Session"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(sessionKey))
            sessionKey = req.User;

        var room = await OpenAiTurnBridge.EnsurePrivateRoomAsync(session, caller, agent, ct);
        var (threadId, isNewThread, _) = await OpenAiTurnBridge.ResolveOrCreateThreadAsync(
            session, caller, room, sessionKey, existingThreadId: null, title: null, ct);

        var prompt = OpenAiInputFormat.BuildChatPrompt(req.Messages, isNewThread);
        if (string.IsNullOrWhiteSpace(prompt))
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "messages must contain at least one non-empty user message.");

        var (turnId, sub) = await OpenAiTurnBridge.DispatchTurnAsync(
            session, scopes, tap, room, threadId, caller, agent, prompt, snapshots, clock, engagement, ct);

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
                    completionId, "chat.completion.chunk", created, agent.Id,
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
                                completionId, "chat.completion.chunk", created, agent.Id,
                                [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(Content: d.Text), null)]),
                            ct);
                        break;

                    case OpenAiStreamEvent.Completed c:
                        if (!streamedAnyDelta && !string.IsNullOrEmpty(c.FinalText))
                        {
                            await OpenAiInputFormat.WriteSseDataAsync(
                                httpContext.Response,
                                new ChatCompletionChunk(
                                    completionId, "chat.completion.chunk", created, agent.Id,
                                    [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(Content: c.FinalText), null)]),
                                ct);
                        }

                        await OpenAiInputFormat.WriteSseDataAsync(
                            httpContext.Response,
                            new ChatCompletionChunk(
                                completionId, "chat.completion.chunk", created, agent.Id,
                                [new ChatCompletionChunkChoice(0, new ChatCompletionDelta(), "stop")]),
                            ct);
                        await httpContext.Response.WriteAsync("data: [DONE]\n\n", ct);
                        await httpContext.Response.Body.FlushAsync(ct);
                        return Results.Empty;

                    case OpenAiStreamEvent.Failed f:
                        await OpenAiInputFormat.WriteSseDataAsync(
                            httpContext.Response,
                            new OpenAiErrorEnvelope(new OpenAiErrorBody(f.UserMessage, "server_error")),
                            ct);
                        await httpContext.Response.WriteAsync("data: [DONE]\n\n", ct);
                        await httpContext.Response.Body.FlushAsync(ct);
                        return Results.Empty;
                }
            }

            return Results.Empty;
        }

        var (ok, text, errorMessage) = await OpenAiTurnBridge.CollectTurnAsync(sub, ct);
        if (!ok)
            return OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, errorMessage ?? "Agent turn failed.", "server_error");

        return TypedResults.Json(
            new ChatCompletionResponse(
                completionId,
                "chat.completion",
                created,
                agent.Id,
                [new ChatCompletionChoice(0, new ChatCompletionAssistantMessage("assistant", text), "stop")],
                new ChatCompletionUsage(0, 0, 0)),
            OpenAiInputFormat.JsonOptions);
    }
}
