using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>workspace_preview</c>: verifies that a loopback web server is listening inside the conversation's running
/// workspace and attaches an interactive live-preview card to the chat turn.
/// </summary>
public sealed class WorkspacePreviewTool : ITool
{
    public const string Name = "workspace_preview";

    private const string PortProperty = "port";
    private const string PathProperty = "path";
    private const string TitleProperty = "title";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Attaches a live web preview card to this conversation for an HTTP server listening inside the workspace "
        + "(such as Vite, Next.js, Flask, or python -m http.server). Start your server in the background first with "
        + "terminal (`nohup ... </dev/null >/tmp/app.log 2>&1 &`) so the terminal call returns, then pass its TCP port.",
        """{"type":"object","properties":{"port":{"type":"integer","minimum":1,"maximum":65535,"description":"TCP port the server listens on inside the workspace (not 3128)."},"path":{"type":"string","description":"Initial URL path on that server, starting with '/'. Defaults to '/'."},"title":{"type":"string","description":"Short label for the preview card, e.g. 'App Preview'."}},"required":["port"]}""",
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: ToolGroups.Workspace);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
            return await CommandRun.FailAsync(ctx, services, "The arguments were not a JSON object.", ct);

        if (!root.TryGetProperty(PortProperty, out var portEl)
            || portEl.ValueKind != JsonValueKind.Number
            || !portEl.TryGetInt32(out var port)
            || !PreviewPort.IsAllowed(port))
        {
            return await CommandRun.FailAsync(ctx, services, "Give an integer TCP \"port\" between 1 and 65535 (not 3128).", ct);
        }

        var rawPath = root.TryGetProperty(PathProperty, out var pathEl) && pathEl.ValueKind == JsonValueKind.String
            ? pathEl.GetString()
            : null;
        if (!PreviewPartData.TryNormalizePath(rawPath, out var path))
            return await CommandRun.FailAsync(ctx, services, "The preview \"path\" must start with '/' and not be '/_meshstead'.", ct);

        var rawTitle = root.TryGetProperty(TitleProperty, out var titleEl) && titleEl.ValueKind == JsonValueKind.String
            ? titleEl.GetString()
            : null;
        var title = PreviewPartData.CleanTitle(rawTitle, port);

        var workspace = Workspaces.For(ctx);
        var visibility = Visibility.Of(workspace.Scope);
        Task<ToolResult> Fail(string message) => Task.FromResult(ToolResult.Fail(message, visibility));

        var sandbox = services.GetRequiredService<ISandboxClient>();
        ListeningPorts listed;
        try
        {
            listed = await sandbox.ListPortsAsync(workspace.Key, ct);
        }
        catch (SandboxUnavailableException e)
        {
            return await Fail(e.Message);
        }

        var listening = listed.Running && listed.Ports.Contains(port);
        if (!listening)
        {
            // Fallback probe: useful when procfs lagged right after start or with test doubles without procfs.
            try
            {
                await using var probe = await sandbox.OpenTcpAsync(workspace.Key, port, ct);
                listening = true;
            }
            catch (SandboxUnavailableException e) when (e is not PreviewPortClosedException)
            {
                return await Fail(e.Message);
            }
            catch (Exception)
            {
                listening = false;
            }
        }

        if (!listening)
        {
            return await Fail(
                $"Nothing is listening on port {port} in this workspace yet. Start the web server in the background "
                + "(redirecting stdin/stdout/stderr so `terminal` finishes) and try again.");
        }

        var previewAgent = WorkspaceKey.AgentOf(workspace.Key) ?? ctx.Agent.Value;
        return ToolResult.Ok($"Live preview ready for '{title}' on port {port} ({path}). It shows automatically; don't paste a URL.", visibility)
            with { Outputs = [new PreviewOutput(port, path, title, previewAgent)] };
    }
}
