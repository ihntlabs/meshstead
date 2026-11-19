using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// Puts <see cref="MachineHeader"/> on every request for a workspace (<c>v1/workspaces/{key}</c>, whatever follows) whose key has a
/// flag (<see cref="IMachineFlags"/>), so no route of <see cref="ISandboxClient"/> can leave it out. A request that names no workspace
/// (the status) goes as it is. When the flag cannot be read the request is not sent at all: it fails with
/// <see cref="CouldNotRead"/>, because a request sent without the header would leave the machine as it was, and one sent with a guess
/// would replace it. A cancellation is passed on as one. A failed lookup is logged by the workspace key and the exception's type, never
/// its message.
/// </summary>
public sealed class MachineHeaderHandler(IMachineFlags flags, ILogger<MachineHeaderHandler>? log = null) : DelegatingHandler
{
    public const string CouldNotRead = "The agent's settings could not be read; nothing was run.";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (KeyOf(request.RequestUri) is { } key)
        {
            bool? containers;
            try
            {
                containers = await flags.ForKeyAsync(key, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                // Whatever the store said is dropped, not copied or logged: the key and the type tell an operator where to look.
                log?.LogWarning("Could not read the machine flag for {Workspace}: {ExceptionType}", key, e.GetType().Name);
                throw new SandboxUnavailableException(CouldNotRead);
            }
            request.Headers.Remove(MachineHeader.Name);
            if (containers is { } flag) request.Headers.TryAddWithoutValidation(MachineHeader.Name, MachineHeader.Format(flag));
        }
        return await base.SendAsync(request, ct);
    }

    /// <summary>The key in <c>.../v1/workspaces/{key}[/...]</c> (the client's base address may carry a path before it), or null.</summary>
    private static string? KeyOf(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri) return null;
        var segments = uri.AbsolutePath.Split('/');
        for (var i = segments.Length - 3; i >= 0; i--)
            if (segments[i] == "v1" && segments[i + 1] == "workspaces" && WorkspaceKey.IsValid(segments[i + 2])) return segments[i + 2];
        return null;
    }
}
