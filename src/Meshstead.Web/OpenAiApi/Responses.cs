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
    public static Task<(IResult, OpenAiTurnTarget?)> LoadAsync(
        ResponsesRequest req,
        [NotBody] Person caller,
        HttpContext httpContext,
        IQuerySession session,
        ISpendCapEnforcer spendCaps,
        CancellationToken ct)
    {
        var defaultAgent = httpContext.User.FindFirstValue(ApiKeyAuthenticationHandler.DefaultAgentClaim);
        return OpenAiTurnBridge.LoadTargetAsync(
            session, caller, req.Model, defaultAgent, sessionKey: null, previousResponseId: req.PreviousResponseId, spendCaps, ct);
    }

    public static (IResult, ValidatedPrompt?) Validate(ResponsesRequest req, [NotBody] OpenAiTurnTarget target)
    {
        var prompt = OpenAiInputFormat.BuildResponsesPrompt(req.Input, req.Instructions, target.IsNewThread);
        return OpenAiTurnBridge.ValidatePrompt(prompt, "input must not be empty.");
    }

    [Authorize(Policy = Policies.ApiChat)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Auth.PasswordRateLimit.ApiV1Policy)]
    [WolverinePost("/v1/responses")]
    public static async Task<IResult> Post(
        ResponsesRequest req,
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
        var responseId = $"resp_{turnId:N}";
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
                    new ResponseObject(responseId, "response", createdAt, "in_progress", target.Agent.Id, [], "", req.PreviousResponseId)),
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
                        var finalText = !string.IsNullOrEmpty(c.FinalText) ? c.FinalText : sb.ToString();
                        if (!streamedAnyDelta && !string.IsNullOrEmpty(finalText))
                        {
                            await OpenAiInputFormat.WriteSseEventAsync(
                                httpContext.Response,
                                "response.output_text.delta",
                                new ResponseOutputTextDeltaEvent("response.output_text.delta", itemId, 0, 0, finalText),
                                ct);
                        }

                        var completedObj = BuildCompletedResponse(responseId, itemId, createdAt, target.Agent.Id, finalText, req.PreviousResponseId);
                        await OpenAiInputFormat.WriteSseEventAsync(
                            httpContext.Response,
                            "response.completed",
                            new ResponseCompletedEvent("response.completed", completedObj),
                            ct);
                        return Results.Empty;

                    case OpenAiStreamEvent.Failed f:
                        if (SpendCapMessages.IsSpendCapReason(f.Detail))
                        {
                            await OpenAiInputFormat.WriteSseEventAsync(
                                httpContext.Response,
                                "error",
                                new { type = "insufficient_quota", code = "spend_cap_exceeded", message = f.UserMessage },
                                ct);
                        }
                        else
                        {
                            await OpenAiInputFormat.WriteSseEventAsync(
                                httpContext.Response,
                                "error",
                                new { type = "error", message = f.UserMessage },
                                ct);
                        }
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
            BuildCompletedResponse(responseId, itemId, createdAt, target.Agent.Id, text, req.PreviousResponseId),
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
}
