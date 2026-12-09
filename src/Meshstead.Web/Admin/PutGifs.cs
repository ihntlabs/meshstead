using Marten;
using Meshstead.Gifs;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutGifs(bool Enabled, string? ApiKey)
{
    /// <summary>Leaves the key out, so logging or diagnostics never print it.</summary>
    public override string ToString() => $"{nameof(PutGifs)} {{ Enabled = {Enabled} }}";
}

public static class PutGifsEndpoint
{
    public const string KeyRequiredTitle = "A KLIPY app key is required to enable GIFs.";
    public const string KeyTooShortTitle = "The KLIPY app key looks too short.";

    public static Task<GifSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<GifSetting>(caller.OrgId, ct);

    public static ProblemDetails Validate(PutGifs cmd, [NotBody] GifSetting? existing)
    {
        var trimmedKey = cmd.ApiKey?.Trim();
        var hasNewKey = !string.IsNullOrEmpty(trimmedKey);

        if (hasNewKey && trimmedKey!.Length < SecretForms.MinLength)
            return Refusals.BadRequest(KeyTooShortTitle);

        if (cmd.Enabled && !hasNewKey && existing?.HasKey != true)
            return Refusals.BadRequest(KeyRequiredTitle);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/gifs")]
    public static (GifAdminView, IStorageAction<GifSetting>) Put(
        PutGifs cmd,
        [NotBody] GifSetting? existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var trimmedKey = cmd.ApiKey?.Trim();
        var hasNewKey = !string.IsNullOrEmpty(trimmedKey);

        var setting = existing ?? new GifSetting { Id = caller.OrgId };
        setting.Enabled = cmd.Enabled;
        if (hasNewKey)
        {
            setting.ProtectedKey = protector.Protect(trimmedKey!);
            setting.KeyLast4 = ProviderDirectory.Last4(trimmedKey!);
        }
        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;

        return (new GifAdminView(setting.Enabled, setting.HasKey, setting.KeyLast4), Storage.Store(setting));
    }
}
