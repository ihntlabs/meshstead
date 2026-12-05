using Meshstead.Orgs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Voice;

public sealed record SpeakVoiceRequest(
    string Text,
    string? Voice = null,
    string? ResponseFormat = null,
    double? Speed = null);

public static class SpeakVoiceEndpoint
{
    public static ProblemDetails Validate(SpeakVoiceRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Text))
            return Refusals.BadRequest("Text is required.");

        if (req.Speed is { } speed && (speed < 0.25 || speed > 4.0))
            return Refusals.BadRequest("Speed must be between 0.25 and 4.0.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/voice/speak")]
    public static async Task<IResult> Post(
        SpeakVoiceRequest req,
        [NotBody] Person caller,
        VoiceService voice,
        CancellationToken ct)
    {
        var result = await voice.SpeakAsync(
            caller.OrgId,
            req.Text.Trim(),
            modelOverride: null,
            voiceOverride: req.Voice,
            responseFormat: req.ResponseFormat,
            speed: req.Speed,
            ct);

        if (result.Succeeded)
            return TypedResults.File(result.Value!.Audio, result.Value.ContentType);

        return result.FailureKind switch
        {
            VoiceFailureKind.NotEnabled => TypedResults.Problem(Refusals.BadRequest(result.ErrorMessage!)),
            VoiceFailureKind.ProviderUnavailable => TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = result.ErrorMessage,
            }),
            _ => TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status502BadGateway,
                Title = result.ErrorMessage ?? "Speech synthesis failed.",
            }),
        };
    }
}
