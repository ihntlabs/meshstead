using System.Net;
using Meshstead.Connections;

namespace Meshstead.Plugins.HomeAssistant;

/// <summary>
/// A Home Assistant the person connects: at the address they type (often on their own network), with a long-lived access token made in
/// their Home Assistant profile.
/// </summary>
public sealed class HomeAssistantKind : IConnectionKind
{
    /// <summary>The account shown for a home whose configuration gives no name.</summary>
    internal const string Unnamed = "Home Assistant";

    /// <summary>The longest home name kept as the account.</summary>
    internal const int MaxAccount = 100;

    internal const string TokenRefused = "Home Assistant didn't accept that token. Make a new long-lived access token and try again.";
    internal const string NotHomeAssistant = "That address doesn't answer like Home Assistant. Check the address and the port.";
    internal const string Unreachable = "Home Assistant couldn't be reached at that address. Check the address and that Home Assistant is running.";

    public string Id => "home_assistant";

    public string DisplayName => "Home Assistant";

    public string SecretLabel => "Long-lived access token";

    public string SecretHelp =>
        "In Home Assistant, open your profile (bottom left), choose the Security tab, and under Long-lived access tokens choose Create token. Copy it straight away: Home Assistant shows it once.";

    public string? HelpUrl => "https://www.home-assistant.io/docs/authentication/";

    public IReadOnlyList<string> Hosts => [];

    public string? AddressLabel => "Address";

    public string? AddressHelp =>
        "The address you open Home Assistant at, such as http://192.168.1.20:8123. Use its IP address: names ending in .local may not work here.";

    public ConnectionAuth Auth => ConnectionAuth.Bearer;

    /// <summary>
    /// Asks <c>api/</c> whether the API is running for this token: a refused token (401 or 403) says so; any other answer that is not
    /// Home Assistant's "API running." (another status, another body) says the address doesn't answer like Home Assistant; no answer at
    /// all (the request failed or timed out) says it couldn't be reached. Then it names the home from <c>api/config</c>'s <c>location_name</c>, flattened to one
    /// line of at most 100 characters, or <c>Home Assistant</c> when it gives none. Nothing Home Assistant sent is put in a problem.
    /// </summary>
    public async Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct)
    {
        HaAnswer running;
        try
        {
            running = await HaApi.GetAsync(http, HaApi.Root, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ConnectionCheck(null, Unreachable);
        }

        if (running.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new ConnectionCheck(null, TokenRefused);
        if (HaApi.Text(running.Json, "message") != "API running.") return new ConnectionCheck(null, NotHomeAssistant);
        return new ConnectionCheck(await HomeNameAsync(http, ct), null);
    }

    // The token was accepted and the API is Home Assistant's, so a configuration that can't be read only leaves the home unnamed.
    private static async Task<string> HomeNameAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            var config = await HaApi.GetAsync(http, HaApi.Config, ct);
            var name = HaText.Flat(HaApi.Text(config.Json, "location_name"), MaxAccount);
            return name.Length > 0 ? name : Unnamed;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Unnamed;
        }
    }
}
