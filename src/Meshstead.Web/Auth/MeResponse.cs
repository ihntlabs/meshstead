using Meshstead.Orgs;

namespace Meshstead.Web.Auth;

public sealed record MeResponse(
    Guid PersonId,
    string DisplayName,
    OrgRole Role,
    string OrgName,
    IReadOnlyList<string>? EnabledPlugins = null,
    string? AppVersion = null,
    IReadOnlyList<Meshstead.Web.Chat.ChatFolderView>? ChatFolders = null);
