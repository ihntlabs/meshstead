using Marten;
using Meshstead.Orgs;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TestVoiceRequest(
    string Mode,
    string? Kind,
    string? Provider,
    string? BaseUrl,
    string? ApiKey,
    string? Model,
    string? Voice)
{
    public override string ToString() =>
        $"{nameof(TestVoiceRequest)} {{ Mode = {Mode}, Kind = {Kind}, Provider = {Provider}, BaseUrl = {BaseUrl} }}";
}

public sealed record VoiceTestView(
    bool Ok,
    int? StatusCode,
    long LatencyMs,
    int? AudioBytes,
    string? Error);

public static class TestVoiceEndpoint
{
    public static Task<VoiceSettings?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);

    public static ProblemDetails Validate(TestVoiceRequest? req)
    {
        if (req is null)
            return Refusals.BadRequest("Voice test payload is required.");

        if (!string.Equals(req.Mode, "stt", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(req.Mode, "tts", StringComparison.OrdinalIgnoreCase))
        {
            return Refusals.BadRequest("Mode must be 'stt' or 'tts'.");
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/voice/test")]
    public static Task<VoiceTestView> Post(
        TestVoiceRequest req,
        [NotBody] VoiceSettings? existing,
        VoiceService voice,
        CancellationToken ct) =>
        voice.TestAsync(req, existing, ct);
}
