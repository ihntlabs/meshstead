using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Artifacts;
using Meshstead.Secrets;

namespace Meshstead.ImageGen;

internal static class ImageGenHttp
{
    /// <summary>Upper bound for JSON response payloads (base64 of a 10 MiB image is ~13.4 MB).</summary>
    public const int MaxResponseJsonBytes = 32 * 1024 * 1024;

    /// <summary>Upper bound for downloaded image bytes (matches inline display ceiling).</summary>
    public const long MaxImageBytes = MediaSniffer.InlineImageBytes;

    private const int MaxDiagnosticChars = 300;

    public static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            return (null, true);

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81_920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return (null, true);
            ms.Write(buffer, 0, read);
        }

        return (ms.ToArray(), false);
    }

    public static string? SniffImageMediaType(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
            return null;

        var sniffed = MediaSniffer.Sniff(bytes.AsSpan(0, Math.Min(bytes.Length, 512)), bytes.Length, () => false, () => false);
        return sniffed.MediaType is "image/png" or "image/jpeg" or "image/webp" or "image/gif"
            ? sniffed.MediaType
            : null;
    }

    public static string? ScrubKey(string? text, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var cleaned = text.Trim();
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= SecretForms.MinLength)
            cleaned = cleaned.Replace(apiKey, "[redacted]", StringComparison.Ordinal);

        return cleaned.Length <= MaxDiagnosticChars ? cleaned : cleaned[..MaxDiagnosticChars];
    }

    public static ImageGenAnswer ClassifyHttpFailure(HttpStatusCode status, string body, string? apiKey)
    {
        var code = (int)status;
        var diag = ScrubKey(body, apiKey);

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return ImageGenAnswer.Failed(ImageGenFault.KeyRefused, code, diag);

        if (status == HttpStatusCode.TooManyRequests)
            return ImageGenAnswer.Failed(ImageGenFault.Limit, code, diag);

        if (status == HttpStatusCode.BadRequest && LooksContentFiltered(body))
            return ImageGenAnswer.Failed(ImageGenFault.ContentFiltered, code, diag);

        if (code is >= 400 and < 500)
            return ImageGenAnswer.Failed(ImageGenFault.BadRequest, code, diag);

        return ImageGenAnswer.Failed(ImageGenFault.Down, code, diag);
    }

    private static bool LooksContentFiltered(string body) =>
        body.Contains("content_policy", StringComparison.OrdinalIgnoreCase)
        || body.Contains("safety", StringComparison.OrdinalIgnoreCase)
        || body.Contains("blocked", StringComparison.OrdinalIgnoreCase)
        || body.Contains("PROHIBITED", StringComparison.OrdinalIgnoreCase);

    public static byte[]? TryDecodeBase64(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            return Convert.FromBase64String(value.Trim());
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// Calls OpenAI and OpenAI-compatible <c>/images/generations</c> endpoints.
/// </summary>
public sealed class OpenAiImageGenProvider : IImageGenProvider
{
    public bool Handles(string kind) =>
        kind is ImageGenSetting.OpenAi or ImageGenSetting.Provider or ImageGenSetting.OpenAiCustom;

    public async Task<ImageGenAnswer> GenerateAsync(ImageGenRequest request, ImageGenAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);

        var baseUrl = access.BaseUrl.Trim().TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/images/generations", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/images/generations";

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri))
            return ImageGenAnswer.Failed(ImageGenFault.BadRequest, diagnostic: "Invalid base URL.");

        var payload = BuildPayload(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(access.ApiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ImageGenAnswer.Failed(ImageGenFault.Down, diagnostic: ImageGenHttp.ScrubKey(ex.Message, access.ApiKey));
        }

        using (response)
        {
            var (rawBytes, tooLarge) = await ImageGenHttp.ReadBoundedBytesAsync(response.Content, ImageGenHttp.MaxResponseJsonBytes, ct);
            if (tooLarge || rawBytes is null)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, (int)response.StatusCode, "Response exceeded size limit.");

            var bodyText = Encoding.UTF8.GetString(rawBytes);
            if (!response.IsSuccessStatusCode)
                return ImageGenHttp.ClassifyHttpFailure(response.StatusCode, bodyText, access.ApiKey);

            return await ParseSuccessAsync(bodyText, access, http, ct);
        }
    }

    private static JsonObject BuildPayload(ImageGenRequest request)
    {
        var model = request.Model.Trim();
        var size = string.IsNullOrWhiteSpace(request.Size) ? "auto" : request.Size.Trim().ToLowerInvariant();
        var quality = string.IsNullOrWhiteSpace(request.Quality) ? "auto" : request.Quality.Trim().ToLowerInvariant();

        var isGptImage = model.StartsWith("gpt-image-", StringComparison.OrdinalIgnoreCase);
        var isDalle3 = model.StartsWith("dall-e-3", StringComparison.OrdinalIgnoreCase);
        var isDalle2 = model.StartsWith("dall-e-2", StringComparison.OrdinalIgnoreCase);

        var obj = new JsonObject
        {
            ["model"] = model,
            ["prompt"] = request.Prompt,
            ["n"] = 1,
        };

        // OpenAI rejects response_format on gpt-image-* models (they always return b64_json).
        if (!isGptImage)
            obj["response_format"] = "b64_json";

        if (size != "auto")
        {
            var mappedSize = isDalle3
                ? size switch
                {
                    "1536x1024" => "1792x1024",
                    "1024x1536" => "1024x1792",
                    _ => "1024x1024",
                }
                : isDalle2
                    ? "1024x1024"
                    : size;
            obj["size"] = mappedSize;
        }

        if (quality != "auto")
        {
            if (isGptImage)
                obj["quality"] = quality;
            else if (isDalle3)
                obj["quality"] = quality == "high" ? "hd" : "standard";
        }

        return obj;
    }

    private static async Task<ImageGenAnswer> ParseSuccessAsync(string bodyText, ImageGenAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() == 0)
            {
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Missing image data.");
            }

            var first = data[0];
            if (first.ValueKind != JsonValueKind.Object)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid image data item.");

            var revisedPrompt = first.TryGetProperty("revised_prompt", out var rp) && rp.ValueKind == JsonValueKind.String
                ? rp.GetString()
                : null;

            byte[]? imageBytes = null;
            if (first.TryGetProperty("b64_json", out var b64) && b64.ValueKind == JsonValueKind.String)
            {
                imageBytes = ImageGenHttp.TryDecodeBase64(b64.GetString());
            }
            else if (first.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
            {
                var url = urlEl.GetString();
                if (!string.IsNullOrWhiteSpace(url))
                    imageBytes = await FetchImageUrlAsync(url.Trim(), access.BaseUrl, http, ct);
            }

            if (imageBytes is null)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "No valid image payload returned.");

            var mediaType = ImageGenHttp.SniffImageMediaType(imageBytes);
            return mediaType is null
                ? ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Returned bytes are not a supported image.")
                : ImageGenAnswer.Ok(imageBytes, mediaType, revisedPrompt);
        }
        catch (JsonException)
        {
            return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid JSON response.");
        }
    }

    private static async Task<byte[]?> FetchImageUrlAsync(string url, string baseUrl, HttpMessageInvoker http, CancellationToken ct)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var marker = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            return marker >= 0 ? ImageGenHttp.TryDecodeBase64(url[(marker + ";base64,".Length)..]) : null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var imgUri))
            return null;

        var isHttps = imgUri.Scheme == Uri.UriSchemeHttps;
        var isSameHttpHost = imgUri.Scheme == Uri.UriSchemeHttp
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            && string.Equals(imgUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !isSameHttpHost)
            return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, imgUri);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var (bytes, tooLarge) = await ImageGenHttp.ReadBoundedBytesAsync(resp.Content, ImageGenHttp.MaxImageBytes, ct);
            return tooLarge ? null : bytes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Calls Google Gemini native image generation (<c>:generateContent</c>) and Imagen (<c>:predict</c>) endpoints.
/// </summary>
public sealed class GeminiImageGenProvider : IImageGenProvider
{
    public bool Handles(string kind) => kind == ImageGenSetting.Gemini;

    public async Task<ImageGenAnswer> GenerateAsync(ImageGenRequest request, ImageGenAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);

        if (string.IsNullOrWhiteSpace(access.ApiKey))
            return ImageGenAnswer.Failed(ImageGenFault.KeyRefused);

        var model = request.Model.Trim();
        if (string.IsNullOrEmpty(model)
            || model.Contains('/')
            || model.Contains('?')
            || model.Contains('#')
            || model.Contains("..", StringComparison.Ordinal))
        {
            return ImageGenAnswer.Failed(ImageGenFault.BadRequest, diagnostic: "Invalid Gemini model identifier.");
        }

        var baseUrl = access.BaseUrl.Trim().TrimEnd('/');
        var isImagen = model.StartsWith("imagen-", StringComparison.OrdinalIgnoreCase);
        var action = isImagen ? "predict" : "generateContent";
        var endpoint = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:{action}";

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri))
            return ImageGenAnswer.Failed(ImageGenFault.BadRequest, diagnostic: "Invalid Gemini base URL.");

        var aspectRatio = request.Size.Trim().ToLowerInvariant() switch
        {
            "1024x1024" => "1:1",
            "1536x1024" => "3:2",
            "1024x1536" => "2:3",
            _ => null,
        };

        var payload = isImagen
            ? BuildImagenPayload(request.Prompt, aspectRatio)
            : BuildGeminiPayload(request.Prompt, aspectRatio);

        using var message = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.TryAddWithoutValidation("x-goog-api-key", access.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ImageGenAnswer.Failed(ImageGenFault.Down, diagnostic: ImageGenHttp.ScrubKey(ex.Message, access.ApiKey));
        }

        using (response)
        {
            var (rawBytes, tooLarge) = await ImageGenHttp.ReadBoundedBytesAsync(response.Content, ImageGenHttp.MaxResponseJsonBytes, ct);
            if (tooLarge || rawBytes is null)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, (int)response.StatusCode, "Response exceeded size limit.");

            var bodyText = Encoding.UTF8.GetString(rawBytes);
            if (!response.IsSuccessStatusCode)
                return ImageGenHttp.ClassifyHttpFailure(response.StatusCode, bodyText, access.ApiKey);

            return isImagen ? ParseImagenSuccess(bodyText) : ParseGeminiSuccess(bodyText);
        }
    }

    private static JsonObject BuildImagenPayload(string prompt, string? aspectRatio)
    {
        var parameters = new JsonObject
        {
            ["sampleCount"] = 1,
        };
        if (aspectRatio is not null)
            parameters["aspectRatio"] = aspectRatio;

        return new JsonObject
        {
            ["instances"] = new JsonArray(new JsonObject { ["prompt"] = prompt }),
            ["parameters"] = parameters,
        };
    }

    private static JsonObject BuildGeminiPayload(string prompt, string? aspectRatio)
    {
        var generationConfig = new JsonObject
        {
            ["responseModalities"] = new JsonArray("IMAGE", "TEXT"),
        };
        if (aspectRatio is not null)
        {
            generationConfig["imageConfig"] = new JsonObject
            {
                ["aspectRatio"] = aspectRatio,
            };
        }

        return new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt }),
            }),
            ["generationConfig"] = generationConfig,
        };
    }

    private static ImageGenAnswer ParseImagenSuccess(string bodyText)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("predictions", out var predictions)
                || predictions.ValueKind != JsonValueKind.Array
                || predictions.GetArrayLength() == 0)
            {
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Missing Imagen prediction.");
            }

            var first = predictions[0];
            var b64 = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("bytesBase64Encoded", out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
            var bytes = ImageGenHttp.TryDecodeBase64(b64);
            if (bytes is null)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Missing Imagen image bytes.");

            var mediaType = ImageGenHttp.SniffImageMediaType(bytes);
            return mediaType is null
                ? ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Returned bytes are not a supported image.")
                : ImageGenAnswer.Ok(bytes, mediaType);
        }
        catch (JsonException)
        {
            return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid JSON response.");
        }
    }

    private static ImageGenAnswer ParseGeminiSuccess(string bodyText)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid JSON response.");

            if (root.TryGetProperty("promptFeedback", out var feedback)
                && feedback.ValueKind == JsonValueKind.Object
                && feedback.TryGetProperty("blockReason", out var blockReason)
                && blockReason.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(blockReason.GetString()))
            {
                return ImageGenAnswer.Failed(ImageGenFault.ContentFiltered);
            }

            if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
            {
                foreach (var candidate in candidates.EnumerateArray())
                {
                    if (candidate.ValueKind != JsonValueKind.Object)
                        continue;

                    if (candidate.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.Object
                        && content.TryGetProperty("parts", out var parts)
                        && parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object)
                                continue;

                            if ((part.TryGetProperty("inlineData", out var inlineData) || part.TryGetProperty("inline_data", out inlineData))
                                && inlineData.ValueKind == JsonValueKind.Object
                                && inlineData.TryGetProperty("data", out var dataEl)
                                && dataEl.ValueKind == JsonValueKind.String)
                            {
                                var bytes = ImageGenHttp.TryDecodeBase64(dataEl.GetString());
                                if (bytes is null)
                                    return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid base64 image data.");

                                var mediaType = ImageGenHttp.SniffImageMediaType(bytes);
                                return mediaType is null
                                    ? ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Returned bytes are not a supported image.")
                                    : ImageGenAnswer.Ok(bytes, mediaType);
                            }
                        }
                    }

                    if (candidate.TryGetProperty("finishReason", out var fr)
                        && fr.ValueKind == JsonValueKind.String
                        && fr.GetString() is "SAFETY" or "IMAGE_SAFETY" or "PROHIBITED_CONTENT")
                    {
                        return ImageGenAnswer.Failed(ImageGenFault.ContentFiltered);
                    }
                }
            }

            return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "No image returned by Gemini.");
        }
        catch (JsonException)
        {
            return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid JSON response.");
        }
    }
}

/// <summary>
/// Calls ChatGPT's native Codex <c>/images/generations</c> endpoint using a linked ChatGPT account's OAuth token,
/// retrying once on HTTP 401 via <see cref="IChatGptImageGenAccess.GetCredentialAsync"/>.
/// </summary>
public sealed class ChatGptAccountImageGenProvider(IChatGptImageGenAccess? chatGptAccess = null) : IImageGenProvider
{
    private readonly IChatGptImageGenAccess _chatGptAccess = chatGptAccess ?? new NoChatGptImageGenAccess();

    public bool Handles(string kind) => kind == ImageGenSetting.ChatGptAccount;

    public async Task<ImageGenAnswer> GenerateAsync(ImageGenRequest request, ImageGenAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);

        if (access.OrgId is not { } orgId)
            return ImageGenAnswer.Failed(ImageGenFault.KeyRefused, diagnostic: "No linked ChatGPT account is available.");

        var endpoint = string.IsNullOrWhiteSpace(access.BaseUrl)
            ? ImageGenSetting.DefaultChatGptImagesUrl
            : access.BaseUrl.Trim();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri))
            return ImageGenAnswer.Failed(ImageGenFault.BadRequest, diagnostic: "Invalid ChatGPT images URL.");

        var cred = await _chatGptAccess.GetCredentialAsync(orgId, failedRevision: null, ct);
        if (cred is null)
            return ImageGenAnswer.Failed(ImageGenFault.KeyRefused, diagnostic: "No linked ChatGPT account is available.");

        var payloadJson = BuildPayload(request).ToJsonString();

        var (answer, unauthorized) = await SendOnceAsync(endpointUri, payloadJson, cred, http, ct);
        if (!unauthorized)
            return answer;

        var refreshed = await _chatGptAccess.GetCredentialAsync(orgId, cred.Revision, ct);
        if (refreshed is null)
            return answer;

        var (retryAnswer, _) = await SendOnceAsync(endpointUri, payloadJson, refreshed, http, ct);
        return retryAnswer;
    }

    private static async Task<(ImageGenAnswer Answer, bool Unauthorized)> SendOnceAsync(
        Uri endpointUri,
        string payloadJson,
        ChatGptImageCredential cred,
        HttpMessageInvoker http,
        CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cred.AccessToken);
        message.Headers.TryAddWithoutValidation("chatgpt-account-id", cred.AccountId);
        message.Headers.TryAddWithoutValidation("OpenAI-Beta", "responses=experimental");
        message.Headers.TryAddWithoutValidation("originator", "codex_cli_rs");

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (ImageGenAnswer.Failed(ImageGenFault.Down, diagnostic: ImageGenHttp.ScrubKey(ex.Message, cred.AccessToken)), false);
        }

        using (response)
        {
            var (rawBytes, tooLarge) = await ImageGenHttp.ReadBoundedBytesAsync(response.Content, ImageGenHttp.MaxResponseJsonBytes, ct);
            if (tooLarge || rawBytes is null)
                return (ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, (int)response.StatusCode, "Response exceeded size limit."), false);

            var bodyText = Encoding.UTF8.GetString(rawBytes);
            if (!response.IsSuccessStatusCode)
            {
                var failed = ImageGenHttp.ClassifyHttpFailure(response.StatusCode, bodyText, cred.AccessToken);
                return (failed, response.StatusCode == HttpStatusCode.Unauthorized);
            }

            return (ParseSuccess(bodyText), false);
        }
    }

    private static JsonObject BuildPayload(ImageGenRequest request)
    {
        var model = string.IsNullOrWhiteSpace(request.Model)
            ? ImageGenSetting.DefaultChatGptModel
            : request.Model.Trim();
        var size = string.IsNullOrWhiteSpace(request.Size) ? "auto" : request.Size.Trim().ToLowerInvariant();
        var quality = string.IsNullOrWhiteSpace(request.Quality) ? "auto" : request.Quality.Trim().ToLowerInvariant();

        var obj = new JsonObject
        {
            ["model"] = model,
            ["prompt"] = request.Prompt,
            ["n"] = 1,
        };
        if (size != "auto")
            obj["size"] = size;
        if (quality != "auto")
            obj["quality"] = quality;

        return obj;
    }

    private static ImageGenAnswer ParseSuccess(string bodyText)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() == 0)
            {
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Missing image data.");
            }

            var first = data[0];
            if (first.ValueKind != JsonValueKind.Object)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid image data item.");

            var revisedPrompt = first.TryGetProperty("revised_prompt", out var rp) && rp.ValueKind == JsonValueKind.String
                ? rp.GetString()
                : null;

            byte[]? imageBytes = null;
            if (first.TryGetProperty("b64_json", out var b64) && b64.ValueKind == JsonValueKind.String)
                imageBytes = ImageGenHttp.TryDecodeBase64(b64.GetString());

            if (imageBytes is null)
                return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "No valid image payload returned.");

            var mediaType = ImageGenHttp.SniffImageMediaType(imageBytes);
            return mediaType is null
                ? ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Returned bytes are not a supported image.")
                : ImageGenAnswer.Ok(imageBytes, mediaType, revisedPrompt);
        }
        catch (JsonException)
        {
            return ImageGenAnswer.Failed(ImageGenFault.InvalidResponse, diagnostic: "Invalid JSON response.");
        }
    }
}
