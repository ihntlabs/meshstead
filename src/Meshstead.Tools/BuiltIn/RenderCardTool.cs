using Meshstead.UiCards;

namespace Meshstead.Tools;

/// <summary>
/// <c>render_card</c>: renders a structured declarative inline UI card (<see cref="UiCardPartData"/>) in chat
/// with metrics, key-value pairs, tables, status lists, callouts, markdown text, and interactive action buttons.
/// </summary>
public sealed class RenderCardTool : ITool
{
    public const string Name = "render_card";

    private const string Schema =
        """{"type":"object","required":["title","blocks"],"properties":{"title":{"type":"string","maxLength":120},"subtitle":{"type":"string","maxLength":200},"tone":{"type":"string","enum":["neutral","info","success","warning","danger"]},"badge":{"type":"string","maxLength":40},"blocks":{"type":"array","minItems":1,"maxItems":12,"items":{"type":"object","required":["type"],"properties":{"type":{"type":"string","enum":["metrics","key_value","table","list","callout","text"]},"items":{"type":"array","description":"metrics(1-6:{label,value,delta?,tone?}), key_value(1-12:{label,value,mono?}), list(1-15:{title,detail?,badge?,tone?,status?:pending|in_progress|done|error})"},"columns":{"type":"array","items":{"type":"string"}},"rows":{"type":"array","items":{"type":"array","items":{"type":"string"}}},"text":{"type":"string","maxLength":1000},"tone":{"type":"string","enum":["neutral","info","success","warning","danger"]},"markdown":{"type":"string","maxLength":4000}}}},"actions":{"type":"array","maxItems":4,"items":{"type":"object","required":["type","label"],"properties":{"type":{"type":"string","enum":["send_prompt","open_url","copy"]},"label":{"type":"string","maxLength":60},"prompt":{"type":"string","maxLength":2000},"url":{"type":"string","description":"https:// or http://localhost URL"},"text":{"type":"string","maxLength":4000},"style":{"type":"string","enum":["primary","secondary","outline"]}}}},"footer":{"type":"string","maxLength":200}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Render a structured inline UI card in chat for KPIs/metrics, key-value summaries, tables, status lists, callouts, or follow-up action buttons.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(10),
        Group: ToolGroups.Basics);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var room = Visibility.Of(Scope.Room(ctx.Room));
        if (!UiCardPartData.TryParse(call.ArgumentsJson, out var card, out var error, forceUntrusted: false))
            return Task.FromResult(ToolResult.Fail($"Invalid card: {error}", room));

        return Task.FromResult(new ToolResult(
            ToolOutcome.Succeeded,
            $"Rendered card: {card.Title}",
            room)
        {
            Outputs = [new UiCardOutput(card.ToJson(), Untrusted: false)],
        });
    }
}
