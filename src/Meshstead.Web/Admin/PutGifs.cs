using Marten;
using Meshstead.Gifs;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record PutGifs(bool Enabled, string? ApiKey);

public static class PutGifsEndpoint
{
    public const string KeyRequiredTitle = "A KLIPY app key is required to enable GIFs.";
    public const string KeyTooShortTitle = "The KLIPY app key looks too short.";

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/gifs")]
    public static async Task<IResult> Put(PutGifs cmd, [NotBody] Person caller, IDocumentSession session,
        ISecretProtector protector, TimeProvider clock, CancellationToken ct)
    {
        var existing = await session.LoadAsync<GifSetting>(caller.OrgId, ct);
        var trimmedKey = cmd.ApiKey?.Trim();
        var hasNewKey = !string.IsNullOrEmpty(trimmedKey);

        if (hasNewKey && trimmedKey!.Length < SecretForms.MinLength)
            return TypedResults.Problem(Refusals.BadRequest(KeyTooShortTitle));

        if (cmd.Enabled && !hasNewKey && existing?.HasKey != true)
            return TypedResults.Problem(Refusals.BadRequest(KeyRequiredTitle));

        var setting = existing ?? new GifSetting { Id = caller.OrgId };
        setting.Enabled = cmd.Enabled;
        if (hasNewKey)
        {
            setting.ProtectedKey = protector.Protect(trimmedKey!);
            setting.KeyLast4 = ProviderDirectory.Last4(trimmedKey!);
        }
        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;

        session.Store(setting);
        return TypedResults.Ok(new GifAdminView(setting.Enabled, setting.HasKey, setting.KeyLast4));
    }
}
