using Meshstead.Providers.ChatGpt;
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
    public static async Task<IReadOnlyList<ProviderView>> Get(ProviderDirectory directory, ChatGptAccounts accounts, CancellationToken ct)
    {
        var views = new List<ProviderView>();
        foreach (var p in await directory.ListAsync(ct))
        {
            var account = p is { Kind: ProviderKinds.ChatGptAccount, Source: ProviderDirectory.FromStore }
                ? await accounts.ViewAsync(p.Name, ct) ?? new ChatGptAccountView(null, null, true)
                : null;
            views.Add(new ProviderView(p.Name, p.Kind, p.BaseUrl, p.Source, p.KeySet, p.KeyLast4, p.KeyUnreadable, account));
        }
        return views;
    }
}
