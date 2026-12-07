using Marten;
using Meshstead.ImageGen;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;

namespace Meshstead.Web.ImageGen;

/// <summary>
/// Resolves an org's linked ChatGPT account credentials for native image generation,
/// delegating token lookup and single-flight refresh to <see cref="ChatGptAccounts"/>.
/// </summary>
public sealed class ChatGptAccountImageGenAccess(IDocumentStore store, ChatGptAccounts accounts) : IChatGptImageGenAccess
{
    public async Task<bool> IsAvailableAsync(Guid orgId, CancellationToken ct) =>
        await FindAvailableProviderIdAsync(orgId, ct) is not null;

    public async Task<ChatGptImageCredential?> GetCredentialAsync(Guid orgId, Guid? failedRevision, CancellationToken ct)
    {
        var providerId = await FindAvailableProviderIdAsync(orgId, ct);
        if (providerId is null)
            return null;

        try
        {
            var cred = await accounts.CredentialAsync(providerId, failedRevision, ct);
            return new ChatGptImageCredential(cred.AccessToken, cred.AccountId, cred.Revision);
        }
        catch (ProviderException)
        {
            return null;
        }
    }

    private async Task<string?> FindAvailableProviderIdAsync(Guid orgId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var provider = await q.Query<StoredProvider>()
            .Where(p => p.OrgId == orgId && p.Kind == ProviderKinds.ChatGptAccount)
            .FirstOrDefaultAsync(ct);
        if (provider is null)
            return null;

        var tokens = await q.LoadAsync<ChatGptAccountTokens>(provider.Id, ct);
        return tokens is { NeedsSignIn: false } ? provider.Id : null;
    }
}
