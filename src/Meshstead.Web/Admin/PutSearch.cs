using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// The body of PUT /api/admin/search. <c>Kind</c> is <c>off</c>, <c>brave</c> or <c>searxng</c>. <c>ApiKey</c> is Brave's: an empty
/// or missing one keeps the stored key. <c>Url</c> is the SearXNG server's address.
/// </summary>
public sealed record PutSearch(string Kind, string? Url, string? ApiKey)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() => $"{nameof(PutSearch)} {{ Kind = {Kind}, Url = {Url} }}";
}

public static class PutSearchEndpoint
{
    public const string KindRefused = "Choose Brave, SearXNG or off.";
    public const string NoKey = "Brave needs an API key.";
    public static readonly string ShortKey = $"A key is at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "A key holds only letters, digits and symbols, with no spaces.";
    public const string BadAddress = "A SearXNG server's address is a full http or https address, with no name, password, query or fragment in it.";

    /// <summary>The caller's org's setting, or null when search is off (the caller is the caller middleware's, <c>[NotBody] Person caller</c>).</summary>
    public static Task<SearchSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SearchSetting>(caller.OrgId, ct);

    /// <summary>
    /// A 400 with one plain sentence for a body that can't be saved (skill wolverine-handlers-railway-programming, "ProblemDetails as flow
    /// control"). The kinds are named here, with no flags on a provider. A key shorter than 8 characters could not be taken out of a call's
    /// arguments (<see cref="SecretForms.MinLength"/>). A key with a space or a character outside printable ASCII can't be sent as a
    /// header's value, so the Brave adapter would refuse every search with it; it is refused here, when it is saved. A SearXNG address the GET shows back may hold no name, password, query or fragment,
    /// so nothing secret can hide in it, and must pass the SSRF floor check.
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(
        PutSearch cmd,
        [NotBody] SearchSetting? existing,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        switch (cmd?.Kind)
        {
            case SearchView.Off:
                return WolverineContinue.NoProblems;
            case SearchSetting.Brave:
                if (Key(cmd) is null && !HasKey(existing)) return Refusals.BadRequest(NoKey);
                if (Key(cmd) is { Length: < SecretForms.MinLength }) return Refusals.BadRequest(ShortKey);
                if (Key(cmd) is { } key && !key.All(c => c is > ' ' and < '\u007f')) return Refusals.BadRequest(KeyCharacters);
                return WolverineContinue.NoProblems;
            case SearchSetting.Searxng:
            {
                if (!ValidServerAddress(cmd.Url))
                    return Refusals.BadRequest(BadAddress);
                var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(cmd.Url, resolver, floor, allowQuery: false, ct);
                return urlErr is not null ? Refusals.BadRequest(urlErr) : WolverineContinue.NoProblems;
            }
            default:
                return Refusals.BadRequest(KindRefused);
        }
    }

    /// <summary>
    /// Saves the org's search setting, encrypting Brave's key as a model provider's is, or deletes it for <c>off</c>, in the endpoint's one
    /// commit (skill wolverine-handlers-declarative-persistence, "<c>IStorageAction&lt;T&gt;</c> return types"). An empty key keeps the
    /// stored one; SearXNG keeps no key, so a change to it clears the key. Who and when are on the setting; there is no audit row, as for
    /// model keys. The key is never echoed back: the answer is an empty 204, and the GET shows only whether a key is set. Admin only.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/search"), EmptyResponse]
    public static IStorageAction<SearchSetting> Put(PutSearch cmd, [NotBody] SearchSetting? existing, [NotBody] Person caller,
        ISecretProtector protector, TimeProvider clock)
    {
        if (cmd.Kind == SearchView.Off)
            return existing is null ? Storage.Nothing<SearchSetting>() : Storage.Delete(existing);

        var setting = existing ?? new SearchSetting { Id = caller.OrgId };
        setting.Kind = cmd.Kind;
        if (cmd.Kind == SearchSetting.Searxng)
        {
            setting.Url = cmd.Url!.Trim();
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }
        else
        {
            setting.Url = null;
            if (Key(cmd) is { } key)
            {
                setting.ProtectedKey = protector.Protect(key);
                setting.KeyLast4 = ProviderDirectory.Last4(key);
            }
        }
        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;
        return Storage.Store(setting);
    }

    /// <summary>The key to save, or null to keep the stored one.</summary>
    private static string? Key(PutSearch cmd) => string.IsNullOrWhiteSpace(cmd.ApiKey) ? null : cmd.ApiKey.Trim();

    private static bool HasKey(SearchSetting? existing) =>
        existing is { Kind: SearchSetting.Brave, ProtectedKey.Length: > 0 };

    /// <summary>
    /// An absolute http or https address with no name or password, query or fragment. Any <c>@</c>, <c>?</c> or <c>#</c> refuses it, even an
    /// empty query or name (<c>http://x/?</c>, <c>http://@x</c>), so the check never depends on how the address is parsed. The <c>@</c>
    /// refusal is what refuses a name or password: a name needs an <c>@</c> in the text, so a separate <c>UserInfo</c> check could never
    /// refuse anything this one lets through.
    /// </summary>
    private static bool ValidServerAddress(string? url) =>
        url is not null
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && url.IndexOfAny(['@', '?', '#']) < 0;
}
