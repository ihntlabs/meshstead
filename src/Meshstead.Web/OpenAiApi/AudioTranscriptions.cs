using Meshstead.Orgs;
using Meshstead.Voice;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.OpenAiApi;

public static class AudioTranscriptionsEndpoint
{
    [WolverinePost("/v1/audio/transcriptions")]
    [RequestFormLimits(MultipartBodyLengthLimit = VoiceSettings.MaxAllowedAudioBytes + 65_536)]
    public static async Task<IResult> Post(
        HttpRequest request,
        [NotBody] Person caller,
        VoiceService voice,
        CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "Multipart form data with a file field is required.", "invalid_request_error");

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "Invalid multipart form data.", "invalid_request_error");
        }

        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "file is required.", "invalid_request_error");

        var model = form["model"].FirstOrDefault();
        var language = form["language"].FirstOrDefault();
        var prompt = form["prompt"].FirstOrDefault();
        var responseFormat = form["response_format"].FirstOrDefault();

        await using var stream = file.OpenReadStream();
        var result = await voice.TranscribeAsync(
            caller.OrgId,
            stream,
            file.Length,
            file.FileName,
            file.ContentType ?? "application/octet-stream",
            modelOverride: model,
            language: language,
            prompt: prompt,
            responseFormat: responseFormat,
            ct);

        if (!result.Succeeded)
        {
            return result.FailureKind switch
            {
                VoiceFailureKind.NotEnabled => OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, result.ErrorMessage!, "invalid_request_error"),
                VoiceFailureKind.AudioTooLarge => OpenAiInputFormat.Error(StatusCodes.Status413PayloadTooLarge, result.ErrorMessage!, "invalid_request_error"),
                VoiceFailureKind.ProviderUnavailable => OpenAiInputFormat.Error(StatusCodes.Status503ServiceUnavailable, result.ErrorMessage!, "server_error"),
                _ => OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, result.ErrorMessage ?? "Transcription failed.", "server_error"),
            };
        }

        var value = result.Value!;
        if (responseFormat is "text" or "srt" or "vtt")
            return TypedResults.Text(value.RawBody ?? value.Text, value.ContentType ?? "text/plain; charset=utf-8");

        if (string.Equals(responseFormat, "verbose_json", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(value.RawBody))
            return TypedResults.Content(value.RawBody, "application/json");

        return TypedResults.Json(new { text = value.Text });
    }
}
