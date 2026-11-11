namespace Meshstead.Web.Admin;

/// <summary>
/// A model provider as an admin sees it. It never holds the key: only whether one is set, its last four
/// characters (for keys of 12 characters or more), and whether a stored key can no longer be read.
/// <c>Source</c> is <c>"config"</c> (set in the server's configuration, read-only here) or <c>"stored"</c>.
/// </summary>
public sealed record ProviderView(string Name, string Kind, string? BaseUrl, string Source, bool KeySet, string? KeyLast4, bool KeyUnreadable);
