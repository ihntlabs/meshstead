using Meshstead.Orgs;
using Meshstead.Voice;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Voice;

public sealed record TranscribeVoiceResponse(string Text);

public static class TranscribeVoiceEndpoint
{
    [WolverinePost("/api/voice/transcribe")]
    [RequestFormLimits(MultipartBodyLengthLimit = VoiceSettings.MaxAllowedAudioBytes + 65_536)]
    public static async Task<IResult> Post(
        HttpRequest request,
        [NotBody] Person caller,
        VoiceService voice,
        CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return TypedResults.Problem(Refusals.BadRequest("Multipart form data with an audio file is required."));

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return TypedResults.Problem(Refusals.BadRequest("Invalid multipart form data."));
        }

        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return TypedResults.Problem(Refusals.BadRequest("An audio file is required."));

        var language = form["language"].FirstOrDefault();
        var prompt = form["prompt"].FirstOrDefault();

        await using var stream = file.OpenReadStream();
        var result = await voice.TranscribeAsync(
            caller.OrgId,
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

        return result.FailureKind switch
        {
            VoiceFailureKind.NotEnabled => TypedResults.Problem(Refusals.BadRequest(result.ErrorMessage!)),
            VoiceFailureKind.AudioTooLarge => TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status413PayloadTooLarge,
                Title = result.ErrorMessage,
            }),
            VoiceFailureKind.ProviderUnavailable => TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = result.ErrorMessage,
            }),
            _ => TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status502BadGateway,
                Title = result.ErrorMessage ?? "Voice transcription failed.",
            }),
        };
    }
}
