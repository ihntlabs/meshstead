using System.Security.Cryptography;
using System.Text;
using Meshstead.Secrets;

namespace Meshstead.Apps;

/// <summary>Result of validating (and optionally secret-scrubbing) a Meshstead App HTML bundle.</summary>
public sealed record AppHtmlValidationResult(
    bool IsValid,
    string? Error,
    string? Html,
    byte[]? Bytes,
    string? Sha256,
    int SecretsScrubbed = 0)
{
    public static AppHtmlValidationResult Fail(string error) => new(false, error, null, null, null);
}

/// <summary>Validates self-contained UTF-8 HTML bundles for Meshstead Apps.</summary>
public static class AppHtmlValidator
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static AppHtmlValidationResult Validate(byte[]? rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
            return AppHtmlValidationResult.Fail("App HTML bundle must not be empty.");

        if (rawBytes.Length > AppBundleLimits.MaxBundleBytes)
            return AppHtmlValidationResult.Fail($"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");

        if (Array.IndexOf(rawBytes, (byte)0) >= 0)
            return AppHtmlValidationResult.Fail("App HTML bundle must not contain NUL bytes.");

        string html;
        try
        {
            html = StrictUtf8.GetString(rawBytes);
        }
        catch (DecoderFallbackException)
        {
            return AppHtmlValidationResult.Fail("App HTML bundle must be valid UTF-8.");
        }

        if (string.IsNullOrWhiteSpace(html))
            return AppHtmlValidationResult.Fail("App HTML bundle must not be empty.");

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
        return new AppHtmlValidationResult(true, null, html, rawBytes, sha256);
    }

    public static AppHtmlValidationResult Validate(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return AppHtmlValidationResult.Fail("App HTML bundle must not be empty.");

        if (html.Contains('\0', StringComparison.Ordinal))
            return AppHtmlValidationResult.Fail("App HTML bundle must not contain NUL bytes.");

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(html);
        }
        catch (EncoderFallbackException)
        {
            return AppHtmlValidationResult.Fail("App HTML bundle must be valid UTF-8.");
        }

        if (bytes.Length == 0)
            return AppHtmlValidationResult.Fail("App HTML bundle must not be empty.");

        if (bytes.Length > AppBundleLimits.MaxBundleBytes)
            return AppHtmlValidationResult.Fail($"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new AppHtmlValidationResult(true, null, html, bytes, sha256);
    }

    public static async Task<AppHtmlValidationResult> ValidateAndScrubAsync(
        string? html,
        IEnumerable<IKnownSecrets>? secretSources,
        CancellationToken ct)
    {
        var initial = Validate(html);
        if (!initial.IsValid || secretSources is null)
            return initial;

        HeldSecrets held;
        try
        {
            var listed = new List<string>();
            foreach (var source in secretSources)
            {
                var items = await source.ListAsync(ct);
                listed.AddRange(source.ForContent(items));
            }
            held = HeldSecrets.Of(listed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return AppHtmlValidationResult.Fail("App HTML bundle could not be checked for secrets. Please try again.");
        }

        var cleaned = SecretForms.ScrubContent(initial.Html!, held, out var removed);
        if (removed == 0)
            return initial;

        var res = Validate(cleaned);
        return res.IsValid
            ? res with { SecretsScrubbed = removed }
            : res;
    }
}
