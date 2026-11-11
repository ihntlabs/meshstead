using Meshstead.Tools;
using Microsoft.Extensions.Options;

namespace Meshstead.Web;

/// <summary>
/// Checks <c>Meshstead:Sandbox</c> when the host starts: a URL needs a token of at least
/// <see cref="SandboxOptions.MinTokenLength"/> characters and must be an absolute http(s) address. The message names the
/// setting and never the token. With no URL there is no sandbox and nothing to check. Commands that build the host
/// without starting it (such as codegen) are not blocked, as with <see cref="TurnSettingsCheck"/>.
/// </summary>
public sealed class SandboxSettingsCheck(IOptions<SandboxOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Validate(options.Value);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public static void Validate(SandboxOptions sandbox)
    {
        if (string.IsNullOrWhiteSpace(sandbox.Url)) return;

        var url = $"{SandboxOptions.Section}:{nameof(SandboxOptions.Url)}";
        var token = $"{SandboxOptions.Section}:{nameof(SandboxOptions.Token)}";
        if (!Uri.TryCreate(sandbox.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{url} must be an absolute http or https address.");
        if (sandbox.Token is not { Length: >= SandboxOptions.MinTokenLength })
            throw new InvalidOperationException(
                $"{token} is required when {url} is set, and must be at least {SandboxOptions.MinTokenLength} characters.");
    }
}
