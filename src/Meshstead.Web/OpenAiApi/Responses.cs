using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.OpenAiApi;

public sealed record ResponsesRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("input")] JsonElement? Input,
    [property: JsonPropertyName("instructions")] string? Instructions = null,
    [property: JsonPropertyName("previous_response_id")] string? PreviousResponseId = null,
    [property: JsonPropertyName("stream")] bool? Stream = false);

public sealed record ResponseObject(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("output")] IReadOnlyList<ResponseOutputItem> Output,
    [property: JsonPropertyName("output_text")] string OutputText,
    [property: JsonPropertyName("previous_response_id")] string? PreviousResponseId = null);

public sealed record ResponseOutputItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] IReadOnlyList<ResponseContentPart> Content);

public sealed record ResponseContentPart(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("annotations")] IReadOnlyList<object> Annotations);

public sealed record ResponseCreatedEvent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("response")] ResponseObject Response);

public sealed record ResponseOutputTextDeltaEvent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("item_id")] string ItemId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("content_index")] int ContentIndex,
    [property: JsonPropertyName("delta")] string Delta);

public sealed record ResponseCompletedEvent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("response")] ResponseObject Response);

public static class ResponsesEndpoint
{
    private const string ResponseIdPrefix = "resp_";

    [WolverinePost("/v1/responses")]
    public static async Task<IResult> Post(
        ResponsesRequest req,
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

        Guid? existingThreadId = null;
        if (!string.IsNullOrWhiteSpace(req.PreviousResponseId))
        {
            if (!TryParseResponseTurnId(req.PreviousResponseId, out var prevTurnId))
                return OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Previous response '{req.PreviousResponseId}' not found.");

            var prevTurn = await session.LoadAsync<TurnRecord>(prevTurnId, ct);
            if (prevTurn is null)
                return OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Previous response '{req.PreviousResponseId}' not found.");

            existingThreadId = prevTurn.ThreadId;
        }

        var room = await OpenAiTurnBridge.EnsurePrivateRoomAsync(session, caller, agent, ct);
        var (threadId, isNewThread, notFound) = await OpenAiTurnBridge.ResolveOrCreateThreadAsync(
            session, caller, room, sessionKey: null, existingThreadId: existingThreadId, title: null, ct);

        if (notFound)
            return OpenAiInputFormat.Error(StatusCodes.Status404NotFound, $"Previous response '{req.PreviousResponseId}' not found.");

        var prompt = OpenAiInputFormat.BuildResponsesPrompt(req.Input, req.Instructions, isNewThread);
        if (string.IsNullOrWhiteSpace(prompt))
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "input must not be empty.");

        var (turnId, sub) = await OpenAiTurnBridge.DispatchTurnAsync(
            session, scopes, tap, room, threadId, caller, agent, prompt, snapshots, clock, engagement, ct);

        using var _ = sub;
        var responseId = $"{ResponseIdPrefix}{turnId:N}";
        var itemId = $"msg_{turnId:N}";
        var createdAt = clock.GetUtcNow().ToUnixTimeSeconds();

        if (req.Stream == true)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "text/event-stream; charset=utf-8";
            httpContext.Response.Headers.CacheControl = "no-cache";

            await OpenAiInputFormat.WriteSseEventAsync(
                httpContext.Response,
                "response.created",
                new ResponseCreatedEvent(
                    "response.created",
                    new ResponseObject(responseId, "response", createdAt, "in_progress", agent.Id, [], "", req.PreviousResponseId)),
                ct);

            var sb = new System.Text.StringBuilder();
            var streamedAnyDelta = false;
            await foreach (var evt in sub.Reader.ReadAllAsync(ct))
            {
                switch (evt)
                {
                    case OpenAiStreamEvent.Delta d:
                        streamedAnyDelta = true;
                        sb.Append(d.Text);
                        await OpenAiInputFormat.WriteSseEventAsync(
                            httpContext.Response,
                            "response.output_text.delta",
                            new ResponseOutputTextDeltaEvent("response.output_text.delta", itemId, 0, 0, d.Text),
                            ct);
                        break;

                    case OpenAiStreamEvent.Reset:
                        sb.Clear();
                        break;

                    case OpenAiStreamEvent.Completed c:
                        var finalText = sb.Length > 0 ? sb.ToString() : (c.FinalText ?? "");
                        if (!streamedAnyDelta && !string.IsNullOrEmpty(finalText))
                        {
                            await OpenAiInputFormat.WriteSseEventAsync(
                                httpContext.Response,
                                "response.output_text.delta",
                                new ResponseOutputTextDeltaEvent("response.output_text.delta", itemId, 0, 0, finalText),
                                ct);
                        }

                        var completedObj = BuildCompletedResponse(responseId, itemId, createdAt, agent.Id, finalText, req.PreviousResponseId);
                        await OpenAiInputFormat.WriteSseEventAsync(
                            httpContext.Response,
                            "response.completed",
                            new ResponseCompletedEvent("response.completed", completedObj),
                            ct);
                        return Results.Empty;

                    case OpenAiStreamEvent.Failed f:
                        await OpenAiInputFormat.WriteSseEventAsync(
                            httpContext.Response,
                            "error",
                            new { type = "error", message = f.UserMessage },
                            ct);
                        return Results.Empty;
                }
            }

            return Results.Empty;
        }

        var (ok, text, errorMessage) = await OpenAiTurnBridge.CollectTurnAsync(sub, ct);
        if (!ok)
            return OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, errorMessage ?? "Agent turn failed.", "server_error");

        return TypedResults.Json(
            BuildCompletedResponse(responseId, itemId, createdAt, agent.Id, text, req.PreviousResponseId),
            OpenAiInputFormat.JsonOptions);
    }

    private static ResponseObject BuildCompletedResponse(
        string responseId,
        string itemId,
        long createdAt,
        string model,
        string text,
        string? previousResponseId) =>
        new(
            responseId,
            "response",
            createdAt,
            "completed",
            model,
            [
                new ResponseOutputItem(
                    itemId,
                    "message",
                    "completed",
                    "assistant",
                    [new ResponseContentPart("output_text", text, [])]),
            ],
            text,
            previousResponseId);

    private static bool TryParseResponseTurnId(string raw, out Guid turnId)
    {
        turnId = Guid.Empty;
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith(ResponseIdPrefix, StringComparison.Ordinal))
            return false;

        return Guid.TryParseExact(trimmed[ResponseIdPrefix.Length..], "N", out turnId);
    }
}
