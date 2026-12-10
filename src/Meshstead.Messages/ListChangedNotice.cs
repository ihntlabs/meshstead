using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Broadcasts an org-scoped SharedList change over SignalR so connected UIs refetch visible lists.
/// Carries only ids and event kind — never list names or item contents.
/// </summary>
[MessageIdentity("meshstead.list.changed.v1")]
public sealed record ListChangedNotice(Guid OrgId, Guid ListId, string Kind);
