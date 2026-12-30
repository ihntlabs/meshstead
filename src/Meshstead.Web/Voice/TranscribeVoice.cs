using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Voice;

public sealed record TranscribeVoiceResponse(string Text);

public static class TranscribeVoiceEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    public static async Task<(IResult, VoiceResolution?)> ValidateAsync(
        HttpRequest request,
        [NotBody] VoiceSettings? settings,
        VoiceService voice,
        CancellationToken ct)
    {
        var (failure, error, resolution) = await voice.ResolveSttAsync(settings, ct);
        if (resolution is null)
            return (ToProblem(failure!.Value, error!), null);

        if (!request.HasFormContentType)
            return (TypedResults.Problem(Refusals.BadRequest("Multipart form data with an audio file is required.")), null);

        if (request.ContentLength is { } contentLength && contentLength > resolution.MaxAudioBytes + 65_536)
            return (ToProblem(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes."), null);

        return (WolverineContinue.Result(), resolution);
    }

    [WolverinePost("/api/voice/transcribe")]
    [RequestSizeLimit(VoiceSettings.MaxAllowedAudioBytes + 65_536)]
    [RequestFormLimits(MultipartBodyLengthLimit = VoiceSettings.MaxAllowedAudioBytes + 65_536)]
    public static async Task<IResult> Post(
        HttpRequest request,
        [NotBody] Person caller,
        [NotBody] VoiceResolution resolution,
        VoiceService voice,
        CancellationToken ct)
    {
        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ToProblem(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("length", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
        {
            return ToProblem(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes.");
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return TypedResults.Problem(Refusals.BadRequest("Invalid multipart form data."));
        }

        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return TypedResults.Problem(Refusals.BadRequest("An audio file is required."));

        if (file.Length > resolution.MaxAudioBytes)
            return ToProblem(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes.");

        var language = form["language"].FirstOrDefault();
        var prompt = form["prompt"].FirstOrDefault();

        await using var stream = file.OpenReadStream();
        var result = await voice.TranscribeAsync(
            resolution,
            caller.OrgId,
            caller.Id,
            stream,
            file.Length,
            file.FileName,
            file.ContentType ?? "application/octet-stream",
            modelOverride: null,
            language: language,
            prompt: prompt,
            responseFormat: "json",
            ct);

        if (result.Succeeded)
            return TypedResults.Ok(new TranscribeVoiceResponse(result.Value!.Text));

        return ToProblem(result.FailureKind!.Value, result.ErrorMessage ?? "Voice transcription failed.");
    }

    private static IResult ToProblem(VoiceFailureKind failure, string message) => failure switch
    {
        VoiceFailureKind.NotEnabled => TypedResults.Problem(Refusals.BadRequest(message)),
        VoiceFailureKind.AudioTooLarge => TypedResults.Problem(new ProblemDetails
        {
            Status = StatusCodes.Status413PayloadTooLarge,
            Title = message,
        }),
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
