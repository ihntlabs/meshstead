using System.Text.Json;
using Marten;
using Meshstead.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_discover_local_providers</c>: probes loopback, <c>host.docker.internal</c>, or an explicit private LAN URL
/// for local Ollama / LM Studio / OpenAI-compatible LLM runtimes and their available models. Admin-only, read-only.
/// </summary>
public sealed class AdminDiscoverLocalProvidersTool : ITool
{
    public const string Name = "admin_discover_local_providers";
    public const string Group = AdminManageAgentTool.Group;

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "custom_base_url": {
              "type": ["string", "null"],
              "description": "Optional local http/https URL (localhost, host.docker.internal, or private RFC1918 LAN IP) to probe in addition to default Ollama (:11434) and LM Studio (:1234) endpoints."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Probe local Ollama, LM Studio, or private LAN OpenAI-compatible LLM runtimes and list their installed models. Admin-only.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(15),
        Group: Group);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        if (!AdminToolHelpers.TryParseObject(call.ArgumentsJson, out var root, out var parseErr))
            return ToolResult.Fail(parseErr!, vis);

        if (!AdminToolHelpers.TryGetOptionalString(root, "custom_base_url", out _, out var customUrl, out var urlArgErr))
            return ToolResult.Fail(urlArgErr!, vis);

        var trimmedUrl = string.IsNullOrWhiteSpace(customUrl) ? null : customUrl.Trim();
        if (trimmedUrl is not null)
        {
            if (!LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(trimmedUrl))
                return ToolResult.Fail("Address must be a local http or https URL (localhost, host.docker.internal, or a private LAN IP; link-local metadata addresses are not allowed).", vis);
            var resolver = services.GetRequiredService<IHostResolver>();
            var floor = services.GetRequiredService<GuardFloor>();
            var (_, guardErr) = await AdminUrlGuard.ValidateCustomUrlAsync(trimmedUrl, resolver, floor, allowQuery: false, ct);
            if (guardErr is not null)
                return ToolResult.Fail(guardErr, vis);
        }

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (_, authError) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "discover local model providers", ct);
        if (authError is not null)
            return ToolResult.Fail(authError, vis);

        var discovery = services.GetRequiredService<ILocalProviderDiscovery>();
        var response = await discovery.DiscoverAsync(trimmedUrl, ct);

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            runtimes = response.Runtimes.Select(r => new
            {
                kind = r.Kind,
                suggested_slug = r.SuggestedSlug,
                base_url = r.BaseUrl,
                models = r.Models,
            }).ToList(),
        }, AdminToolHelpers.JsonOptions), vis);
    }
}
