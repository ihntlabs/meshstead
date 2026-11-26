using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Memories;

/// <summary>What to change: each is left as it is when absent.</summary>
public sealed record MemoryInput(string? Text = null, bool? AllAgents = null);

public static class PutMyMemoryEndpoint
{
    public static async Task<(ProblemDetails, Memory?)> LoadAsync(Guid id, MemoryInput input, [NotBody] Person caller, MemoryStore memories, CancellationToken ct)
    {
        // By id, not through the list: a note far down a long list is as much the caller's to change.
        if (await memories.FindForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct) is not { } memory) return (Refusals.NotFound(), null);
        if (input.Text is null && input.AllAgents is null) return (Refusals.BadRequest("Say what to change."), null);
        return input.Text is { } text && MemoryStore.Line(text).Length is 0 or > MemoryStore.MaxChars
            ? (Refusals.BadRequest($"A memory is 1 to {MemoryStore.MaxChars} characters."), null)
            : (WolverineContinue.NoProblems, memory);
    }

    /// <summary>Changes the words of one of the caller's own memories, or which of their agents use it. Whose it is and its tags stay.</summary>
    [WolverinePut("/api/me/memories/{id}")]
    public static (MemoryView, IMartenOp) Put(MemoryInput input, [NotBody] Memory memory)
    {
        if (input.Text is { } text) memory.Text = MemoryStore.Line(text);
        if (input.AllAgents is { } all) memory.AllAgents = all;
        return (MemoryView.Of(memory), MartenOps.Update(memory));
    }
}
