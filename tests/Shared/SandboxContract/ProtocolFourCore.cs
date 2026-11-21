using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// A core from before protocol 5, kept as a test fixture after the fingerprint retired. This is the exact semantics of the
/// deleted production <c>SandboxClient.FingerprintAsync</c> (Meshstead.Tools, protocol 4): GET the workspace's fingerprint
/// route with the bearer token; a 404 - a sandbox without the route - is read as "no fingerprint" (null, never an error);
/// a 200 keeps its value only when it is a lower-case sha256, whatever else came back is not stored. OLD: what such a core
/// sends and how it reads the answer. CURRENT (the thing under test): the protocol-5 host this fixture is driven against.
/// </summary>
public sealed class ProtocolFourCore(HttpClient http, string token)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The answer the protocol-4 fingerprint route returned (<c>{"value":"&lt;sha256&gt;"}</c>).</summary>
    public sealed record WorkspaceFingerprint(string? Value);

    /// <summary>The old call: null when there is no fingerprint (the route's 404), the hash when the sandbox gave a valid one.</summary>
    public async Task<string?> FingerprintAsync(string workspace, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/workspaces/{Uri.EscapeDataString(workspace)}/fingerprint");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        var body = (await response.Content.ReadFromJsonAsync<WorkspaceFingerprint>(Json, ct))
            ?? throw new InvalidOperationException("The sandbox refused the request.");
        return body.Value is { } value && IsSha256(value) ? value : null;
    }

    /// <summary>Only a sha256 in lower-case hex is kept: whatever else came back is not stored.</summary>
    private static bool IsSha256(string value) => value.Length == 64 && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
