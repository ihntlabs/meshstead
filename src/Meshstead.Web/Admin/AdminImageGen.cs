using Marten;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's image generation setting for an admin. Never returns the API key or its encrypted form.
/// </summary>
public sealed record ImageGenView(
    string Kind,
    string? Provider,
    string? Url,
    string? Model,
    string DefaultSize,
    string DefaultQuality,
    bool KeySet,
    string? KeyLast4,
    DateTimeOffset? UpdatedAt,
    bool ChatGptAvailable,
    bool UsingChatGptDefault)
{
    public const string Off = "off";
}

public sealed record AdminImageGenData(ImageGenSetting? Setting, bool ChatGptAvailable);

public static class AdminImageGenEndpoint
{
    public static async Task<AdminImageGenData> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        IChatGptImageGenAccess chatGptAccess,
        CancellationToken ct)
    {
        var setting = await session.LoadAsync<ImageGenSetting>(caller.OrgId, ct);
        var chatGptAvailable = await chatGptAccess.IsAvailableAsync(caller.OrgId, ct);
        return new AdminImageGenData(setting, chatGptAvailable);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/image-gen")]
    public static ImageGenView Get([NotBody] AdminImageGenData data)
    {
        if (data.Setting is null && data.ChatGptAvailable)
        {
            return new ImageGenView(
                ImageGenSetting.ChatGptAccount,
                null,
                null,
                ImageGenSetting.DefaultChatGptModel,
                ImageGenSetting.DefaultSizeValue,
                ImageGenSetting.DefaultQualityValue,
                false,
                null,
                null,
                ChatGptAvailable: true,
                UsingChatGptDefault: true);
        }

        if (data.Setting is null || data.Setting.Disabled)
        {
            return new ImageGenView(
                ImageGenView.Off,
                null,
                null,
                null,
                ImageGenSetting.DefaultSizeValue,
                ImageGenSetting.DefaultQualityValue,
                false,
                null,
                data.Setting?.UpdatedAt,
                ChatGptAvailable: data.ChatGptAvailable,
                UsingChatGptDefault: false);
        }

        var setting = data.Setting;
        return new ImageGenView(
            setting.Kind,
            setting.ProviderName,
            setting.Url,
            setting.Model,
            setting.DefaultSize,
            setting.DefaultQuality,
            !string.IsNullOrEmpty(setting.ProtectedKey),
            setting.KeyLast4,
            setting.UpdatedAt,
            ChatGptAvailable: data.ChatGptAvailable,
            UsingChatGptDefault: false);
    }
}
