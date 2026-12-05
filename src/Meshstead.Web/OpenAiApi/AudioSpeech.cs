using System.Text.Json.Serialization;
using Meshstead.Orgs;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Http;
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
    public static IResult Validate(OpenAiSpeechRequest? req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Input))
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "input is required.", "invalid_request_error");

        if (req.Speed is { } speed && (speed < 0.25 || speed > 4.0))
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "speed must be between 0.25 and 4.0.", "invalid_request_error");

        return WolverineContinue.Result();
    }

    [WolverinePost("/v1/audio/speech")]
    public static async Task<IResult> Post(
        OpenAiSpeechRequest req,
        [NotBody] Person caller,
        VoiceService voice,
        CancellationToken ct)
    {
        var result = await voice.SpeakAsync(
            caller.OrgId,
            req.Input!.Trim(),
            modelOverride: req.Model,
            voiceOverride: req.Voice,
            responseFormat: req.ResponseFormat,
            speed: req.Speed,
            ct);

        if (result.Succeeded)
            return TypedResults.File(result.Value!.Audio, result.Value.ContentType);

        return result.FailureKind switch
        {
            VoiceFailureKind.NotEnabled => OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, result.ErrorMessage!, "invalid_request_error"),
            VoiceFailureKind.ProviderUnavailable => OpenAiInputFormat.Error(StatusCodes.Status503ServiceUnavailable, result.ErrorMessage!, "server_error"),
            _ => OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, result.ErrorMessage ?? "Speech synthesis failed.", "server_error"),
        };
    }
}
