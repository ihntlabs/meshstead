using Meshstead.Connections;

namespace Meshstead.MailCalendar.Providers;

/// <summary>
/// Declarative OAuth 2.0 descriptor for Google Mail &amp; Calendar, registered in <see cref="Tools.ToolsServices"/>
/// so Core remains unaware of Google.
/// </summary>
public static class GoogleMailCalOAuth
{
    public const string ProviderId = "google";

    public static OAuthAppDescriptor Descriptor { get; } = new(
        Id: ProviderId,
        DisplayName: "Google OAuth (Gmail & Calendar)",
        SetupHelp: "Create a Web application OAuth client in Google Cloud Console with Gmail API and Google Calendar API enabled, and add the callback URL below as an authorized redirect URI.",
        AuthorizeEndpoint: "https://accounts.google.com/o/oauth2/v2/auth",
        TokenEndpoint: "https://oauth2.googleapis.com/token",
        CallbackPath: "/api/oauth/google/callback",
        UsePkce: true,
        ScopeOptions: null,
        DefaultReturnUrl: "/settings/integrations?tab=mail-cal",
        PluginId: MailCalendarPlugin.PluginId,
        RevocationEndpoint: "https://oauth2.googleapis.com/revoke",
        RevocationProtocol: OAuthRevocationProtocol.Rfc7009,
        ConnectedAppsUrl: "https://myaccount.google.com/permissions");
}
