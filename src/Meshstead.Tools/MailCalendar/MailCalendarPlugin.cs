using Meshstead.MailCalendar.Providers;
using Meshstead.Plugins;
using Meshstead.Tools;

namespace Meshstead.MailCalendar;

/// <summary>
/// Opt-in first-party module for standards-first JMAP, IMAP, CalDAV, and Google Gmail/Calendar accounts,
/// agent tools, and arrival-triggered jobs.
/// </summary>
public sealed class MailCalendarPlugin : IMeshsteadPlugin
{
    public const string PluginId = "mail_calendar";

    public string Id => PluginId;

    public string Name => "Mail & Calendar";

    public string Description => "Standards-first JMAP, IMAP, CalDAV, and Google Gmail/Calendar accounts, agent tools, and arrival-triggered jobs.";

    public string Category => "Productivity";

    public bool DefaultEnabled => false;

    public IReadOnlyList<Type> Tools =>
    [
        typeof(RequestMailCalConfigTool),
        typeof(MailListAccountsTool),
        typeof(MailSearchTool),
        typeof(MailReadTool),
        typeof(MailDraftTool),
        typeof(MailSendTool),
        typeof(CalendarListEventsTool),
        typeof(CalendarCreateEventTool),
        typeof(CalendarUpdateEventTool),
    ];

    public IReadOnlyList<Type> ConnectionKinds => [];

    public IReadOnlyList<string> OAuthAppIds => [GoogleMailCalOAuth.ProviderId];
}
