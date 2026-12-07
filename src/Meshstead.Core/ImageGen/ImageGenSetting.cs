namespace Meshstead.ImageGen;

/// <summary>
/// The org's image generation configuration: one document per org, whose <see cref="Id"/> is the org's id.
/// No setting means image generation is off. Keys are stored encrypted (<see cref="Meshstead.Secrets.ISecretProtector"/>)
/// and never returned to any caller.
/// </summary>
public sealed class ImageGenSetting
{
    /// <summary>The name of the tool this setting turns on.</summary>
    public const string ToolName = "generate_image";

    /// <summary>Reuses the org's linked ChatGPT account (OAuth).</summary>
    public const string ChatGptAccount = "chatgpt-account";

    /// <summary>Reuses an OpenAI-compatible provider configured on the Providers page.</summary>
    public const string Provider = "provider";

    /// <summary>OpenAI's Image API (<c>gpt-image-1</c>, <c>dall-e-3</c>, etc.).</summary>
    public const string OpenAi = "openai";

    /// <summary>Google Gemini Image / Imagen API.</summary>
    public const string Gemini = "gemini";

    /// <summary>A custom OpenAI-compatible image endpoint (e.g. local ComfyUI/Flux/LiteLLM).</summary>
    public const string OpenAiCustom = "openai-custom";

    public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
    public const string DefaultGeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    public const string DefaultChatGptImagesUrl = "https://chatgpt.com/backend-api/codex/images/generations";

    public const string DefaultOpenAiModel = "gpt-image-1";
    public const string DefaultGeminiModel = "gemini-2.5-flash-image";
    public const string DefaultCustomModel = "gpt-image-1";
    public const string DefaultChatGptModel = "gpt-image-2.5";

    public const string DefaultSizeValue = "1024x1024";
    public const string DefaultQualityValue = "auto";

    public static readonly IReadOnlySet<string> SupportedSizes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto", "1024x1024", "1536x1024", "1024x1536" };

    public static readonly IReadOnlySet<string> SupportedQualities =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto", "low", "medium", "high" };

    public static string DefaultModelFor(string? kind) =>
        kind?.Trim().ToLowerInvariant() switch
        {
            Gemini => DefaultGeminiModel,
            OpenAiCustom => DefaultCustomModel,
            ChatGptAccount => DefaultChatGptModel,
            _ => DefaultOpenAiModel,
        };

    public static bool IsValidKind(string? kind) =>
        kind is Provider or OpenAi or Gemini or OpenAiCustom or ChatGptAccount;

    /// <summary>The org's id.</summary>
    public Guid Id { get; set; }

    public string Kind { get; set; } = OpenAi;

    /// <summary>Name of the <c>ProviderDirectory</c> entry when <see cref="Kind"/> is <see cref="Provider"/>.</summary>
    public string? ProviderName { get; set; }

    /// <summary>Base URL when <see cref="Kind"/> is <see cref="OpenAiCustom"/>; null otherwise.</summary>
    public string? Url { get; set; }

    /// <summary>API key encrypted by <see cref="Meshstead.Secrets.ISecretProtector"/>; null when <see cref="Kind"/> is <see cref="Provider"/> or keyless custom.</summary>
    public string? ProtectedKey { get; set; }

    /// <summary>The key's last four characters, kept only for keys of 12 characters or more.</summary>
    public string? KeyLast4 { get; set; }

    public string Model { get; set; } = DefaultOpenAiModel;

    public string DefaultSize { get; set; } = DefaultSizeValue;

    public string DefaultQuality { get; set; } = DefaultQualityValue;

    /// <summary>Explicitly turned off by an admin so a linked ChatGPT account does not auto-enable image generation.</summary>
    public bool Disabled { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The person who last saved this setting.</summary>
    public Guid UpdatedBy { get; set; }

    /// <summary>Leaves the encrypted key out.</summary>
    public override string ToString() =>
        $"{nameof(ImageGenSetting)} {{ Id = {Id}, Kind = {Kind}, Disabled = {Disabled}, ProviderName = {ProviderName}, Url = {Url}, Model = {Model}, DefaultSize = {DefaultSize}, DefaultQuality = {DefaultQuality}, KeyLast4 = {KeyLast4}, UpdatedAt = {UpdatedAt}, UpdatedBy = {UpdatedBy} }}";
}
