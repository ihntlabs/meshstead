using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// <c>generate_image</c>: generates an image from a text prompt using the org's configured <see cref="ImageGenSetting"/>,
/// persists the bytes into <see cref="IArtifactFileStore"/>, and attaches a <see cref="FileOutput"/> so it renders inline
/// in chat with tap-to-zoom. <see cref="ToolEffect.Write"/> ensures a call is claimed once and never billed twice.
/// </summary>
public sealed class GenerateImageTool(
    IEnumerable<IImageGenProvider> providers,
    IImageGenProviderResolver providerResolver,
    IImageGenTransport transport,
    IEnumerable<IKnownSecrets> secrets,
    ISecretProtector protector,
    IChatGptImageGenAccess? chatGptAccess = null,
    TimeProvider? time = null) : ITool
{
    public const string Name = ImageGenSetting.ToolName;

    public const int MaxPromptChars = 4_000;

    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(65);

    private const string Description =
        "Generate an image from a text prompt and attach it in chat.";

    private const string Schema =
        """{"type":"object","properties":{"prompt":{"type":"string"},"size":{"type":"string","enum":["auto","1024x1024","1536x1024","1024x1536"]},"quality":{"type":"string","enum":["auto","low","medium","high"]},"title":{"type":"string"}},"required":["prompt"]}""";

    private const string NoPrompt = "generate_image needs a prompt describing the image to generate.";
    private const string TooLong = "generate_image won't send a prompt over 4,000 characters.";
    private const string CarriesAKey = "generate_image won't send a prompt that carries something shaped like a key or token.";
    private const string CantCheck = "generate_image couldn't check the prompt for keys, so it didn't send it.";
    private const string NotSetUp = "Image generation isn't set up on this server. An admin can set it up on the Providers page.";
    private const string KeyUnreadable = "The image generation service's key can't be read. An admin needs to enter it again on the Providers page.";

    private static string Sentence(ImageGenFault fault) => fault switch
    {
        ImageGenFault.KeyRefused => "The image generation service refused this server's key. An admin needs to check it on the Providers page.",
        ImageGenFault.Limit => "The image generation service's rate or quota limit has been reached. Try again later.",
        ImageGenFault.ContentFiltered => "The image generation service refused that prompt under its safety policy.",
        ImageGenFault.BadRequest => "The image generation service rejected the request. Check the prompt, model, or settings.",
        ImageGenFault.Down => "The image generation service didn't answer in time. Try again in a moment.",
        _ => "The image generation service returned an answer generate_image couldn't read.",
    };

    public ToolDefinition Definition { get; } = new(
        Name,
        Description,
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(70),
        Group: ToolGroups.Media);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        await RefusalAsync(Read(call.ArgumentsJson).Prompt, ct) is { } refusal ? ApprovalNeed.Fails(refusal) : null;

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var room = Visibility.Of(Scope.Room(ctx.Room));
        var (prompt, requestedSize, requestedQuality, requestedTitle) = Read(call.ArgumentsJson);
        if (await RefusalAsync(prompt, ct) is { } refusal)
            return ToolResult.Fail(refusal, room);

        var artifactSettings = services.GetRequiredService<ArtifactSettings>();
        var chatArtifacts = services.GetRequiredService<ChatArtifactStore>();
        var (sharedThisTurn, used) = await chatArtifacts.UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct);
        if (sharedThisTurn >= artifactSettings.MaxFilesPerTurn)
            return ToolResult.Fail($"This reply has already shared {FileRun.Number(artifactSettings.MaxFilesPerTurn)} files, the most one reply may share.", room);

        var remainingBytes = artifactSettings.MaxThreadBytes - used;
        if (remainingBytes <= 0)
            return ToolResult.Fail($"This conversation has reached its {FileSizes.Text(artifactSettings.MaxThreadBytes)} shared-file limit.", room);

        ImageGenSetting? setting;
        await using (var q = services.GetRequiredService<IDocumentStore>().QuerySession())
            setting = await q.LoadAsync<ImageGenSetting>(ctx.Org.Value, ct);

        if (setting is { Disabled: true })
            return ToolResult.Fail(NotSetUp, room);

        if (setting is null)
        {
            if (chatGptAccess is null || !await chatGptAccess.IsAvailableAsync(ctx.Org.Value, ct))
                return ToolResult.Fail(NotSetUp, room);

            setting = new ImageGenSetting
            {
                Id = ctx.Org.Value,
                Kind = ImageGenSetting.ChatGptAccount,
                Model = ImageGenSetting.DefaultChatGptModel,
                DefaultSize = ImageGenSetting.DefaultSizeValue,
                DefaultQuality = ImageGenSetting.DefaultQualityValue,
            };
        }

        if (providers.FirstOrDefault(p => p.Handles(setting.Kind)) is not { } provider)
            return ToolResult.Fail(NotSetUp, room);

        var (access, accessError) = await ResolveAccessAsync(setting, ct);
        if (access is null)
            return ToolResult.Fail(accessError!, room);

        var model = string.IsNullOrWhiteSpace(setting.Model)
            ? ImageGenSetting.DefaultModelFor(setting.Kind)
            : setting.Model.Trim();
        var spendCaps = services.GetService<ISpendCapEnforcer>() ?? NoSpendCapEnforcer.Instance;
        var providerName = setting.Kind == ImageGenSetting.Provider
            ? (setting.ProviderName ?? setting.Kind)
            : setting.Kind;
        var personId = ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : (Guid?)null;
        var capVerdict = await spendCaps.CheckAsync(
            ctx.Org.Value, personId, providerName, model, ct,
            providerKind: setting.Kind,
            providerBaseUrl: access.BaseUrl);
        if (capVerdict.Blocked)
            return ToolResult.Fail(capVerdict.UserMessage!, room);

        var size = requestedSize is not null && ImageGenSetting.SupportedSizes.Contains(requestedSize)
            ? requestedSize
            : (ImageGenSetting.SupportedSizes.Contains(setting.DefaultSize) ? setting.DefaultSize : ImageGenSetting.DefaultSizeValue);
        var quality = requestedQuality is not null && ImageGenSetting.SupportedQualities.Contains(requestedQuality)
            ? requestedQuality
            : (ImageGenSetting.SupportedQualities.Contains(setting.DefaultQuality) ? setting.DefaultQuality : ImageGenSetting.DefaultQualityValue);

        var logger = services.GetRequiredService<ILogger<GenerateImageTool>>();
        var answer = await GenerateAsync(provider, new ImageGenRequest(prompt!, model, size, quality), access, ct);
        if (answer.Fault is { } fault || answer.ImageBytes is not { Length: > 0 } imageBytes || answer.MediaType is null)
        {
            var effectiveFault = answer.Fault ?? ImageGenFault.InvalidResponse;
            logger.LogInformation("generate_image call {CallId} to {Kind} ({Model}) failed: {Fault}", call.CallId, setting.Kind, model, effectiveFault);
            return ToolResult.Fail(Sentence(effectiveFault), room);
        }

        var maxAllowed = Math.Min(artifactSettings.MaxFileBytes, remainingBytes);
        if (imageBytes.Length > maxAllowed)
        {
            return ToolResult.Fail(
                $"The generated image ({FileSizes.Text(imageBytes.Length)}) exceeds the remaining {FileSizes.Text(maxAllowed)} limit.",
                room);
        }

        var ext = ExtensionForMediaType(answer.MediaType);
        var id = ArtifactIds.New();
        var files = services.GetRequiredService<IArtifactFileStore>();
        try
        {
            await using var ms = new MemoryStream(imageBytes, writable: false);
            var stored = await files.WriteAsync(ctx.Thread.Value, id, ms, maxAllowed, ct);
            if (stored is null)
                return ToolResult.Fail("The generated image could not be stored within the file size limit.", room);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("generate_image call {CallId} could not persist image for thread {ThreadId}: {Error}",
                call.CallId, ctx.Thread.Value, ex.GetType().Name);
            return ToolResult.Fail("The generated image could not be saved.", room);
        }

        var shownTitle = BuildTitle(requestedTitle, prompt!, ext);
        logger.LogInformation("generate_image call {CallId} to {Kind} ({Model}): {Bytes} bytes ({MediaType})",
            call.CallId, setting.Kind, model, imageBytes.Length, answer.MediaType);

        var summary = new StringBuilder()
            .Append("Generated image '").Append(shownTitle).Append("' (")
            .Append(FileSizes.Text(imageBytes.Length)).Append(", ").Append(answer.MediaType).Append("). ")
            .Append("It renders automatically inline in the chat; do not link it.");
        if (!string.IsNullOrWhiteSpace(answer.RevisedPrompt))
            summary.Append("\nRevised prompt: ").Append(answer.RevisedPrompt.Trim());

        return ToolResult.Ok(summary.ToString(), room) with
        {
            Outputs = [new FileOutput(id, shownTitle, ext)],
        };
    }

    private async Task<(ImageGenAccess? Access, string? Error)> ResolveAccessAsync(ImageGenSetting setting, CancellationToken ct)
    {
        switch (setting.Kind)
        {
            case ImageGenSetting.Provider:
                if (string.IsNullOrWhiteSpace(setting.ProviderName))
                    return (null, NotSetUp);
                var resolved = await providerResolver.ResolveAsync(setting.ProviderName, ct);
                if (!resolved.Found)
                    return (null, $"The configured image generation provider '{setting.ProviderName}' was not found. An admin can update it on the Providers page.");
                if (!resolved.SupportedKind || string.IsNullOrWhiteSpace(resolved.BaseUrl))
                    return (null, $"Provider '{setting.ProviderName}' cannot be used for image generation. An admin can update it on the Providers page.");
                if (resolved.KeyUnreadable)
                    return (null, KeyUnreadable);
                return (new ImageGenAccess(resolved.BaseUrl, resolved.ApiKey), null);

            case ImageGenSetting.OpenAi:
                return TryUnprotectRequired(setting.ProtectedKey, out var openAiKey)
                    ? (new ImageGenAccess(ImageGenSetting.DefaultOpenAiBaseUrl, openAiKey), null)
                    : (null, KeyUnreadable);

            case ImageGenSetting.Gemini:
                return TryUnprotectRequired(setting.ProtectedKey, out var geminiKey)
                    ? (new ImageGenAccess(ImageGenSetting.DefaultGeminiBaseUrl, geminiKey), null)
                    : (null, KeyUnreadable);

            case ImageGenSetting.OpenAiCustom:
                if (string.IsNullOrWhiteSpace(setting.Url))
                    return (null, NotSetUp);
                string? customKey = null;
                if (!string.IsNullOrEmpty(setting.ProtectedKey) && (!protector.TryUnprotect(setting.ProtectedKey, out customKey) || string.IsNullOrEmpty(customKey)))
                    return (null, KeyUnreadable);
                return (new ImageGenAccess(setting.Url, customKey), null);

            case ImageGenSetting.ChatGptAccount:
                if (chatGptAccess is null || !await chatGptAccess.IsAvailableAsync(setting.Id, ct))
                    return (null, NotSetUp);
                return (new ImageGenAccess(ImageGenSetting.DefaultChatGptImagesUrl, null, setting.Id), null);

            default:
                return (null, NotSetUp);
        }
    }

    private bool TryUnprotectRequired(string? protectedKey, out string key)
    {
        key = "";
        return !string.IsNullOrEmpty(protectedKey)
            && protector.TryUnprotect(protectedKey, out var plain)
            && !string.IsNullOrEmpty(plain)
            && (key = plain) is not null;
    }

    private async Task<ImageGenAnswer> GenerateAsync(IImageGenProvider provider, ImageGenRequest request, ImageGenAccess access, CancellationToken ct)
    {
        using var stalled = new CancellationTokenSource(AnswerWithin, time ?? TimeProvider.System);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stalled.Token);
        try
        {
            return await provider.GenerateAsync(request, access, transport.Create(), either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stalled.IsCancellationRequested)
        {
            return ImageGenAnswer.Failed(ImageGenFault.Down);
        }
    }

    private async Task<string?> RefusalAsync(string? prompt, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(prompt)) return NoPrompt;
        if (prompt.Length > MaxPromptChars) return TooLong;
        var known = new List<string>();
        try
        {
            foreach (var source in secrets)
                known.AddRange(await source.ListAsync(ct));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return CantCheck;
        }
        return KeyShapes.Carries(prompt, known) ? CarriesAKey : null;
    }

    private static string ExtensionForMediaType(string mediaType) => mediaType switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => "png",
    };

    private static string BuildTitle(string? requestedTitle, string prompt, string ext)
    {
        var fallback = $"generated-image.{ext}";
        if (!string.IsNullOrWhiteSpace(requestedTitle))
        {
            var cleaned = ArtifactTitles.Clean(requestedTitle, fallback);
            return cleaned.Contains('.') ? cleaned : $"{cleaned}.{ext}";
        }

        var slug = new StringBuilder(48);
        var lastHyphen = false;
        foreach (var ch in prompt)
        {
            if (slug.Length >= 40) break;
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                slug.Append(ch);
                lastHyphen = false;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                slug.Append((char)(ch + 32));
                lastHyphen = false;
            }
            else if (slug.Length > 0 && !lastHyphen)
            {
                slug.Append('-');
                lastHyphen = true;
            }
        }

        var stem = slug.ToString().Trim('-');
        var candidate = string.IsNullOrEmpty(stem) ? fallback : $"{stem}.{ext}";
        return ArtifactTitles.Clean(candidate, fallback);
    }

    private static (string? Prompt, string? Size, string? Quality, string? Title) Read(string argumentsJson)
    {
        try
        {
            using var args = JsonDocument.Parse(argumentsJson);
            var root = args.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, null, null, null);

            var prompt = root.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()?.Trim() : null;
            var size = root.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()?.Trim() : null;
            var quality = root.TryGetProperty("quality", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString()?.Trim() : null;
            var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
            return (prompt, size, quality, title);
        }
        catch (JsonException)
        {
            return (null, null, null, null);
        }
    }
}
