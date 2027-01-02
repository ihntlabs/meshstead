using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Voice;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Voice;

public sealed record SpeakVoiceRequest(
    string Text,
    string? Voice = null,
    string? ResponseFormat = null,
    double? Speed = null,
    string? AgentId = null);

public static class SpeakVoiceEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    public static async Task<(IResult, VoiceResolution?)> ValidateAsync(
        SpeakVoiceRequest? req,
        [NotBody] VoiceSettings? settings,
        VoiceService voice,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Text))
            return (TypedResults.Problem(Refusals.BadRequest("Text is required.")), null);

        if (req.Text.Trim().Length > VoiceSettings.MaxTtsInputLength)
            return (TypedResults.Problem(Refusals.BadRequest($"Text must be at most {VoiceSettings.MaxTtsInputLength} characters.")), null);

        if (req.Speed is { } speed && (speed < 0.25 || speed > 4.0))
            return (TypedResults.Problem(Refusals.BadRequest("Speed must be between 0.25 and 4.0.")), null);

        if (!string.IsNullOrWhiteSpace(req.ResponseFormat) && !VoiceSettings.SupportedSpeechFormats.Contains(req.ResponseFormat.Trim()))
            return (TypedResults.Problem(Refusals.BadRequest("Unsupported audio response format.")), null);

        var (failure, error, resolution) = await voice.ResolveTtsAsync(settings, ct);
        if (resolution is null)
            return (ToProblem(failure!.Value, error!), null);

        return (WolverineContinue.Result(), resolution);
    }

    [WolverinePost("/api/voice/speak")]
    public static async Task<IResult> Post(
        SpeakVoiceRequest req,
        [NotBody] VoiceResolution resolution,
        [NotBody] Person caller,
        IQuerySession session,
        VoiceService voice,
        CancellationToken ct)
    {
        var voiceOverride = req.Voice;
        if (string.IsNullOrWhiteSpace(voiceOverride) && !string.IsNullOrWhiteSpace(req.AgentId))
        {
            var agent = await session.LoadAsync<AgentDefinition>(req.AgentId.Trim(), ct);
            if (agent is not null && agent.OrgId == caller.OrgId
                && (agent.OwnerPersonId is null || agent.OwnerPersonId == caller.Id)
                && !string.IsNullOrWhiteSpace(agent.TtsVoice))
                voiceOverride = agent.TtsVoice;
        }

        var result = await voice.SpeakAsync(
            resolution,
            caller.OrgId,
            caller.Id,
            req.Text.Trim(),
            modelOverride: null,
            voiceOverride: voiceOverride,
            responseFormat: req.ResponseFormat,
            speed: req.Speed,
            ct);

        if (result.Succeeded)
            return TypedResults.File(result.Value!.Audio, result.Value.ContentType);

        return ToProblem(result.FailureKind!.Value, result.ErrorMessage ?? "Speech synthesis failed.");
    }

    private static IResult ToProblem(VoiceFailureKind failure, string message) => failure switch
    {
        VoiceFailureKind.NotEnabled => TypedResults.Problem(Refusals.BadRequest(message)),
        VoiceFailureKind.SpendCapExceeded => TypedResults.Problem(new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = message,
        }),
        VoiceFailureKind.ProviderUnavailable => TypedResults.Problem(new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = message,
        }),
        _ => TypedResults.Problem(new ProblemDetails
        {
            Status = StatusCodes.Status502BadGateway,
            Title = message,
        }),
    };
}
