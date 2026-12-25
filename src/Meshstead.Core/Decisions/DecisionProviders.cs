using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Secrets;

namespace Meshstead.Decisions;

internal static class DecisionHttp
{
    public const int MaxResponseJsonBytes = 262_144;
    private const int MaxDiagnosticChars = 300;

    public static async Task<(string? Body, bool TooLarge)> ReadBoundedStringAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > MaxResponseJsonBytes)
            return (null, true);

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxResponseJsonBytes)
                return (null, true);
            ms.Write(buffer, 0, read);
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), false);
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

    public static DecisionResult ClassifyHttpFailure(HttpStatusCode status, string? body, string? apiKey, long latencyMs, string provider, string model)
    {
        var code = (int)status;
        var diag = ScrubKey(body, apiKey);

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return DecisionResult.Failed(DecisionFault.KeyRefused, code, diag, latencyMs, provider, model);

        if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.PaymentRequired)
            return DecisionResult.Failed(DecisionFault.Limit, code, diag, latencyMs, provider, model);

        if (code is >= 400 and < 500)
            return DecisionResult.Failed(DecisionFault.BadRequest, code, diag, latencyMs, provider, model);

        return DecisionResult.Failed(DecisionFault.Down, code, diag, latencyMs, provider, model);
    }

    public static DecisionResult ParseResponse(string body, long latencyMs, string provider, string defaultModel)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response was not a JSON object.", latencyMs, provider, defaultModel);

            var model = root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String
                ? modelEl.GetString() ?? defaultModel
                : defaultModel;

            if (!root.TryGetProperty("answers", out var answersEl) || answersEl.ValueKind != JsonValueKind.Object)
                return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response missing 'answers' object.", latencyMs, provider, model);

            var answers = new Dictionary<string, DecisionQuestionAnswer>(StringComparer.Ordinal);
            foreach (var prop in answersEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var obj = prop.Value;
                var type = obj.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                    ? typeEl.GetString() ?? ""
                    : "";
                double? noul = obj.TryGetProperty("noul", out var noulEl) && noulEl.ValueKind == JsonValueKind.Number
                    ? noulEl.GetDouble()
                    : null;
                if (noul is { } nVal && !IsUnitProbability(nVal))
                    return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response contained an out-of-range 'noul' value.", latencyMs, provider, defaultModel);

                string? choice = obj.TryGetProperty("choice", out var choiceEl) && choiceEl.ValueKind == JsonValueKind.String
                    ? choiceEl.GetString()
                    : null;
                double? score = obj.TryGetProperty("score", out var scoreEl) && scoreEl.ValueKind == JsonValueKind.Number
                    ? scoreEl.GetDouble()
                    : null;
                if (score is { } sVal && !double.IsFinite(sVal))
                    return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response contained a non-finite 'score' value.", latencyMs, provider, defaultModel);

                IReadOnlyDictionary<string, double>? probs = null;
                if (obj.TryGetProperty("probabilities", out var probsEl) && probsEl.ValueKind == JsonValueKind.Object)
                {
                    var dict = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var p in probsEl.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.Number)
                        {
                            var pv = p.Value.GetDouble();
                            if (!IsUnitProbability(pv))
                                return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response contained an out-of-range probability value.", latencyMs, provider, defaultModel);
                            dict[p.Name] = pv;
                        }
                    }
                    probs = dict;
                }

                double confidence;
                if (obj.TryGetProperty("confidence", out var confEl) && confEl.ValueKind == JsonValueKind.Number)
                {
                    confidence = confEl.GetDouble();
                    if (!IsUnitProbability(confidence))
                        return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response contained an out-of-range 'confidence' value.", latencyMs, provider, defaultModel);
                }
                else if (noul is { } n)
                {
                    // TypeSafe Jev omits 'confidence' on noul answers; derive certainty from distance to 0.5.
                    confidence = Math.Abs(2.0 * n - 1.0);
                    if (!IsUnitProbability(confidence))
                        return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response contained an invalid derived confidence value.", latencyMs, provider, defaultModel);
                }
                else if (probs is { Count: > 0 })
                {
                    confidence = probs.Values.Max();
                }
                else
                {
                    confidence = 0.0;
                }

                answers[prop.Name] = new DecisionQuestionAnswer(type, noul, choice, score, confidence, probs);
            }

            long? inputTokens = null;
            if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetLong(usageEl, "total_input_tokens", out var t1)) inputTokens = t1;
                else if (TryGetLong(usageEl, "totalInputTokens", out var t2)) inputTokens = t2;
                else if (TryGetLong(usageEl, "input_tokens", out var t3)) inputTokens = t3;
                else if (TryGetLong(usageEl, "inputTokens", out var t4)) inputTokens = t4;
            }

            return DecisionResult.Ok(answers, latencyMs, provider, model, inputTokens);
        }
        catch (JsonException)
        {
            return DecisionResult.Failed(DecisionFault.InvalidResponse, 200, "Decision response was invalid JSON.", latencyMs, provider, defaultModel);
        }
    }

    private static bool IsUnitProbability(double value) =>
        double.IsFinite(value) && value is >= 0.0 and <= 1.0;

    private static bool TryGetLong(JsonElement obj, string name, out long value)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value))
            return true;
        value = 0;
        return false;
    }
}

/// <summary>
/// Calls Google's Gemini Decisions API (<c>POST /v1beta/decisions</c>).
/// </summary>
public sealed class GeminiDecisionProvider : IDecisionProvider
{
    public bool Handles(string kind) =>
        kind is DecisionClassifierSetting.GeminiProvider or DecisionClassifierSetting.Gemini;

    public async Task<DecisionResult> EvaluateAsync(DecisionRequest request, DecisionAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);

        var url = BuildEndpointUrl(access.BaseUrl);
        var payload = BuildPayload(request, access.Model);

        using var msg = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        msg.Headers.TryAddWithoutValidation("x-goog-api-key", access.ApiKey);

        var sw = Stopwatch.StartNew();
        using var resp = await http.SendAsync(msg, ct);
        var (body, tooLarge) = await DecisionHttp.ReadBoundedStringAsync(resp.Content, ct);
        sw.Stop();

        if (tooLarge)
            return DecisionResult.Failed(DecisionFault.InvalidResponse, (int)resp.StatusCode, "Decision response exceeded size limit.", sw.ElapsedMilliseconds, access.Kind, access.Model);

        if (!resp.IsSuccessStatusCode)
            return DecisionHttp.ClassifyHttpFailure(resp.StatusCode, body, access.ApiKey, sw.ElapsedMilliseconds, access.Kind, access.Model);

        return DecisionHttp.ParseResponse(body ?? "", sw.ElapsedMilliseconds, access.Kind, access.Model);
    }

    internal static string BuildEndpointUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/decisions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{trimmed}/decisions";
        return $"{trimmed}/v1beta/decisions";
    }

    internal static JsonObject BuildPayload(DecisionRequest request, string model)
    {
        var questions = new JsonObject();
        foreach (var (id, q) in request.Questions)
        {
            var qObj = new JsonObject
            {
                ["type"] = q.Type,
                ["instructions"] = q.Instructions,
            };
            switch (q)
            {
                case NoulQuestion noul when !string.IsNullOrWhiteSpace(noul.TrueDescription) || !string.IsNullOrWhiteSpace(noul.FalseDescription):
                    var noulCriteria = new JsonObject();
                    if (!string.IsNullOrWhiteSpace(noul.TrueDescription))
                        noulCriteria["true_description"] = noul.TrueDescription;
                    if (!string.IsNullOrWhiteSpace(noul.FalseDescription))
                        noulCriteria["false_description"] = noul.FalseDescription;
                    qObj["criteria"] = noulCriteria;
                    break;

                case ChoiceQuestion choice:
                    var choiceCriteria = new JsonObject();
                    foreach (var (opt, desc) in choice.Criteria)
                        choiceCriteria[opt] = desc;
                    qObj["criteria"] = choiceCriteria;
                    break;

                case ScoreQuestion score:
                    var arr = new JsonArray();
                    foreach (var item in score.Criteria)
                        arr.Add(item);
                    qObj["criteria"] = arr;
                    break;
            }
            questions[id] = qObj;
        }

        return new JsonObject
        {
            ["model"] = model,
            ["input"] = request.Input,
            ["questions"] = questions,
        };
    }
}

/// <summary>
/// Calls TypeSafe AI's Jev System One API (<c>POST /v1/systemone</c>).
/// </summary>
public sealed class JevDecisionProvider : IDecisionProvider
{
    public bool Handles(string kind) => kind == DecisionClassifierSetting.Jev;

    public async Task<DecisionResult> EvaluateAsync(DecisionRequest request, DecisionAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);

        var url = BuildEndpointUrl(access.BaseUrl);
        var payload = BuildPayload(request, access.Model);

        using var msg = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.ApiKey);

        var sw = Stopwatch.StartNew();
        using var resp = await http.SendAsync(msg, ct);
        var (body, tooLarge) = await DecisionHttp.ReadBoundedStringAsync(resp.Content, ct);
        sw.Stop();

        if (tooLarge)
            return DecisionResult.Failed(DecisionFault.InvalidResponse, (int)resp.StatusCode, "Decision response exceeded size limit.", sw.ElapsedMilliseconds, access.Kind, access.Model);

        if (!resp.IsSuccessStatusCode)
            return DecisionHttp.ClassifyHttpFailure(resp.StatusCode, body, access.ApiKey, sw.ElapsedMilliseconds, access.Kind, access.Model);

        return DecisionHttp.ParseResponse(body ?? "", sw.ElapsedMilliseconds, access.Kind, access.Model);
    }

    internal static string BuildEndpointUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/systemone", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{trimmed}/systemone";
        return $"{trimmed}/v1/systemone";
    }

    internal static JsonObject BuildPayload(DecisionRequest request, string model)
    {
        var questions = new JsonObject();
        foreach (var (id, q) in request.Questions)
        {
            var qObj = new JsonObject
            {
                ["type"] = q.Type,
                ["instructions"] = q.Instructions,
            };
            switch (q)
            {
                case NoulQuestion noul when !string.IsNullOrWhiteSpace(noul.TrueDescription) || !string.IsNullOrWhiteSpace(noul.FalseDescription):
                    var noulCriteria = new JsonObject();
                    if (!string.IsNullOrWhiteSpace(noul.TrueDescription))
                        noulCriteria["true"] = noul.TrueDescription;
                    if (!string.IsNullOrWhiteSpace(noul.FalseDescription))
                        noulCriteria["false"] = noul.FalseDescription;
                    qObj["criteria"] = noulCriteria;
                    break;

                case ChoiceQuestion choice:
                    var choiceCriteria = new JsonObject();
                    foreach (var (opt, desc) in choice.Criteria)
                        choiceCriteria[opt] = desc;
                    qObj["criteria"] = choiceCriteria;
                    break;

                case ScoreQuestion score:
                    var arr = new JsonArray();
                    foreach (var item in score.Criteria)
                        arr.Add(item);
                    qObj["criteria"] = arr;
                    break;
            }
            questions[id] = qObj;
        }

        return new JsonObject
        {
            ["model"] = model,
            ["state"] = request.Input,
            ["questions"] = questions,
        };
    }
}
