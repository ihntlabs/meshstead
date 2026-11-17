using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Search;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's web search setting for an admin: the service's kind (<see cref="Off"/> when none is chosen), the SearXNG server's address,
/// whether a key is set and its last four characters (for keys of 12 or more). Never the key, nor its encrypted form.
/// </summary>
public sealed record SearchView(string Kind, string? Url, bool KeySet, string? KeyLast4)
{
    /// <summary>The kind for no setting: search is off. The PUT takes it to turn search off.</summary>
    public const string Off = "off";
}

public static class AdminSearchEndpoint
{
    /// <summary>The caller's org's setting, or null when search is off (the caller is the caller middleware's, <c>[NotBody] Person caller</c>).</summary>
    public static Task<SearchSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SearchSetting>(caller.OrgId, ct);

    /// <summary>The setting as the record itself (skill wolverine-http-return-types, "Data: the record itself"). Admin only.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/search")]
    public static SearchView Get([NotBody] SearchSetting? setting) =>
        setting is null
            ? new SearchView(SearchView.Off, null, false, null)
            : new SearchView(setting.Kind, setting.Url, !string.IsNullOrEmpty(setting.ProtectedKey), setting.KeyLast4);
}
