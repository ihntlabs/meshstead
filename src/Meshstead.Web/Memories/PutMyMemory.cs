using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Memories;

public sealed record MemoryInput(string Text);

public static class PutMyMemoryEndpoint
{
    public static async Task<(ProblemDetails, Memory?)> LoadAsync(Guid id, MemoryInput input, [NotBody] Person caller, MemoryStore memories, CancellationToken ct)
    {
        var mine = await memories.ListForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        if (mine.FirstOrDefault(m => m.Id == id) is not { } memory) return (Refusals.NotFound(), null);
        var text = MemoryStore.Line(input.Text ?? "");
        return text.Length is 0 or > MemoryStore.MaxChars
            ? (Refusals.BadRequest($"A memory is 1 to {MemoryStore.MaxChars} characters."), null)
            : (WolverineContinue.NoProblems, memory);
    }

    /// <summary>Changes the words of one of the caller's own memories. Whose it is and its tags stay.</summary>
    [WolverinePut("/api/me/memories/{id}")]
    public static (MemoryView, IMartenOp) Put(MemoryInput input, [NotBody] Memory memory)
    {
        memory.Text = MemoryStore.Line(input.Text);
        return (MemoryView.Of(memory), MartenOps.Update(memory));
    }
}
