using Microsoft.AspNetCore.Authorization;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminProviderSettingsEndpoint
{
    /// <summary>Every model provider, configured and stored, in name order. Never a key.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/provider-settings")]
    public static async Task<IReadOnlyList<ProviderView>> Get(ProviderDirectory directory, CancellationToken ct) =>
        (await directory.ListAsync(ct))
            .Select(p => new ProviderView(p.Name, p.Kind, p.BaseUrl, p.Source, p.KeySet, p.KeyLast4, p.KeyUnreadable))
            .ToList();
}
