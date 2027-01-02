using System.Text.Json.Serialization;
using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.OpenAiApi;

public sealed record OpenAiSpeechRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("input")] string? Input,
    [property: JsonPropertyName("voice")] string? Voice = null,
    [property: JsonPropertyName("response_format")] string? ResponseFormat = null,
    [property: JsonPropertyName("speed")] double? Speed = null);

public static class AudioSpeechEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    public static async Task<(IResult, VoiceResolution?)> ValidateAsync(
        OpenAiSpeechRequest? req,
        [NotBody] VoiceSettings? settings,
        VoiceService voice,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Input))
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "input is required.", "invalid_request_error"), null);

        if (req.Input.Trim().Length > VoiceSettings.MaxTtsInputLength)
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, $"input must be at most {VoiceSettings.MaxTtsInputLength} characters.", "invalid_request_error"), null);

        if (req.Speed is { } speed && (speed < 0.25 || speed > 4.0))
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "speed must be between 0.25 and 4.0.", "invalid_request_error"), null);

        if (!string.IsNullOrWhiteSpace(req.ResponseFormat) && !VoiceSettings.SupportedSpeechFormats.Contains(req.ResponseFormat.Trim()))
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "Unsupported response_format.", "invalid_request_error"), null);

        var (failure, error, resolution) = await voice.ResolveTtsAsync(settings, ct);
        if (resolution is null)
            return (ToOpenAiError(failure!.Value, error!), null);

        return (WolverineContinue.Result(), resolution);
    }

    [Authorize(Policy = Policies.ApiChat)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Auth.PasswordRateLimit.ApiV1Policy)]
    [WolverinePost("/v1/audio/speech")]
    public static async Task<IResult> Post(
        OpenAiSpeechRequest req,
        [NotBody] Person caller,
        [NotBody] VoiceResolution resolution,
        VoiceService voice,
        CancellationToken ct)
    {
        var result = await voice.SpeakAsync(
            resolution,
            caller.OrgId,
            caller.Id,
            req.Input!.Trim(),
            modelOverride: req.Model,
            voiceOverride: req.Voice,
            responseFormat: req.ResponseFormat,
            speed: req.Speed,
            ct);

        if (result.Succeeded)
            return TypedResults.File(result.Value!.Audio, result.Value.ContentType);

        return ToOpenAiError(result.FailureKind!.Value, result.ErrorMessage ?? "Speech synthesis failed.");
    }

    private static IResult ToOpenAiError(VoiceFailureKind failure, string message) => failure switch
    {
        VoiceFailureKind.NotEnabled => OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, message, "invalid_request_error"),
        VoiceFailureKind.SpendCapExceeded => OpenAiInputFormat.Error(StatusCodes.Status429TooManyRequests, message, "insufficient_quota", "spend_cap_exceeded"),
        VoiceFailureKind.ProviderUnavailable => OpenAiInputFormat.Error(StatusCodes.Status503ServiceUnavailable, message, "server_error"),
        _ => OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, message, "server_error"),
    };
}
