using System.Net;

namespace Meshstead.ImageGen;

public enum ImageGenFault
{
    KeyRefused,
    Limit,
    Down,
    BadRequest,
    ContentFiltered,
    InvalidResponse,
}

public sealed record ImageGenRequest(string Prompt, string Model, string Size, string Quality);

public sealed record ImageGenAccess(string BaseUrl, string? ApiKey, Guid? OrgId = null)
{
    /// <summary>Leaves the key out so logs and debuggers never print it.</summary>
    public override string ToString() => $"{nameof(ImageGenAccess)} {{ BaseUrl = {BaseUrl}, OrgId = {OrgId} }}";
}

public sealed record ImageGenAnswer(
    byte[]? ImageBytes,
    string? MediaType,
    string? RevisedPrompt,
    ImageGenFault? Fault,
    int? StatusCode = null,
    string? Diagnostic = null)
{
    public static ImageGenAnswer Ok(byte[] bytes, string mediaType, string? revisedPrompt = null) =>
        new(bytes, mediaType, revisedPrompt, null);

    public static ImageGenAnswer Failed(ImageGenFault fault, int? statusCode = null, string? diagnostic = null) =>
        new(null, null, null, fault, statusCode, diagnostic);
}

/// <summary>Gives <c>generate_image</c> and the admin test route their HTTP invoker. Tests replace it.</summary>
public interface IImageGenTransport
{
    HttpMessageInvoker Create();
}

/// <summary>
/// Production transport for image generation: one shared <see cref="HttpMessageInvoker"/> over <see cref="SocketsHttpHandler"/>
/// with redirects disabled so auth headers never leak on 3xx, no cookies, and no response draining past caps.
/// </summary>
public sealed class ImageGenTransport : IImageGenTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler = new(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PreAuthenticate = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseDrainSize = 0,
    });

    private readonly Lazy<HttpMessageInvoker> _invoker;

    public ImageGenTransport()
    {
        _invoker = new(() => new HttpMessageInvoker(_handler.Value, disposeHandler: true));
    }

    public HttpMessageInvoker Create() => _invoker.Value;

    public void Dispose()
    {
        if (_invoker.IsValueCreated) _invoker.Value.Dispose();
        else if (_handler.IsValueCreated) _handler.Value.Dispose();
    }
}

public interface IImageGenProvider
{
    bool Handles(string kind);
    Task<ImageGenAnswer> GenerateAsync(ImageGenRequest request, ImageGenAccess access, HttpMessageInvoker http, CancellationToken ct);
}

public sealed record ResolvedImageGenProvider(string? BaseUrl, string? ApiKey, bool Found, bool SupportedKind, bool KeyUnreadable)
{
    /// <summary>Leaves the key out so logs and debuggers never print it.</summary>
    public override string ToString() =>
        $"{nameof(ResolvedImageGenProvider)} {{ BaseUrl = {BaseUrl}, Found = {Found}, SupportedKind = {SupportedKind}, KeyUnreadable = {KeyUnreadable} }}";
}

/// <summary>Resolves a named model provider for image generation without coupling Core/Tools to Agent's <c>ProviderDirectory</c>.</summary>
public interface IImageGenProviderResolver
{
    Task<ResolvedImageGenProvider> ResolveAsync(string providerName, CancellationToken ct);
}

public sealed class NoImageGenProviderResolver : IImageGenProviderResolver
{
    public Task<ResolvedImageGenProvider> ResolveAsync(string providerName, CancellationToken ct) =>
        Task.FromResult(new ResolvedImageGenProvider(null, null, Found: false, SupportedKind: false, KeyUnreadable: false));
}

public sealed record ChatGptImageCredential(string AccessToken, string AccountId, Guid Revision)
{
    /// <summary>Leaves the access token out so logs and debuggers never print it.</summary>
    public override string ToString() => $"{nameof(ChatGptImageCredential)} {{ AccountId = {AccountId}, Revision = {Revision} }}";
}

/// <summary>Resolves and refreshes an org's linked ChatGPT account credentials for image generation.</summary>
public interface IChatGptImageGenAccess
{
    Task<bool> IsAvailableAsync(Guid orgId, CancellationToken ct);
    Task<ChatGptImageCredential?> GetCredentialAsync(Guid orgId, Guid? failedRevision, CancellationToken ct);
}

public sealed class NoChatGptImageGenAccess : IChatGptImageGenAccess
{
    public Task<bool> IsAvailableAsync(Guid orgId, CancellationToken ct) => Task.FromResult(false);
    public Task<ChatGptImageCredential?> GetCredentialAsync(Guid orgId, Guid? failedRevision, CancellationToken ct) =>
        Task.FromResult<ChatGptImageCredential?>(null);
}
