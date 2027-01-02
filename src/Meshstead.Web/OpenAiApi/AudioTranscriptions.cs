using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.OpenAiApi;

public static class AudioTranscriptionsEndpoint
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
            return (ToOpenAiError(failure!.Value, error!), null);

        if (!request.HasFormContentType)
            return (OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "Multipart form data with a file field is required.", "invalid_request_error"), null);

        if (request.ContentLength is { } contentLength && contentLength > resolution.MaxAudioBytes + 65_536)
            return (ToOpenAiError(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes."), null);

        return (WolverineContinue.Result(), resolution);
    }

    [Authorize(Policy = Policies.ApiChat)]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Auth.PasswordRateLimit.ApiV1Policy)]
    [WolverinePost("/v1/audio/transcriptions")]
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
            return ToOpenAiError(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("length", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
        {
            return ToOpenAiError(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes.");
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "Invalid multipart form data.", "invalid_request_error");
        }

        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, "file is required.", "invalid_request_error");

        if (file.Length > resolution.MaxAudioBytes)
            return ToOpenAiError(VoiceFailureKind.AudioTooLarge, $"Audio exceeds maximum allowed size of {resolution.MaxAudioBytes} bytes.");

        var model = form["model"].FirstOrDefault();
        var language = form["language"].FirstOrDefault();
        var prompt = form["prompt"].FirstOrDefault();
        var responseFormat = form["response_format"].FirstOrDefault();

        await using var stream = file.OpenReadStream();
        var result = await voice.TranscribeAsync(
            resolution,
            caller.OrgId,
            caller.Id,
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
            return ToOpenAiError(result.FailureKind!.Value, result.ErrorMessage ?? "Transcription failed.");

        var value = result.Value!;
        if (responseFormat is "text" or "srt" or "vtt")
            return TypedResults.Text(value.RawBody ?? value.Text, value.ContentType ?? "text/plain; charset=utf-8");

        if (string.Equals(responseFormat, "verbose_json", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(value.RawBody))
            return TypedResults.Content(value.RawBody, "application/json");

        return TypedResults.Json(new { text = value.Text });
    }

    private static IResult ToOpenAiError(VoiceFailureKind failure, string message) => failure switch
    {
        VoiceFailureKind.NotEnabled => OpenAiInputFormat.Error(StatusCodes.Status400BadRequest, message, "invalid_request_error"),
        VoiceFailureKind.AudioTooLarge => OpenAiInputFormat.Error(StatusCodes.Status413PayloadTooLarge, message, "invalid_request_error"),
        VoiceFailureKind.SpendCapExceeded => OpenAiInputFormat.Error(StatusCodes.Status429TooManyRequests, message, "insufficient_quota", "spend_cap_exceeded"),
        VoiceFailureKind.ProviderUnavailable => OpenAiInputFormat.Error(StatusCodes.Status503ServiceUnavailable, message, "server_error"),
        _ => OpenAiInputFormat.Error(StatusCodes.Status502BadGateway, message, "server_error"),
    };
}
