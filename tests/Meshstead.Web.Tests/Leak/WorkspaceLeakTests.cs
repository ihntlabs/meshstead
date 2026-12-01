using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, workspaces: a step run in a private room does not leak into a later shared prompt when the room expands.
/// </summary>
[Collection("meshstead")]
public class WorkspaceLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["list_files", "read_file", "write_file", "terminal", "execute_code"];

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private static string JeffsKey(Family fam) => WorkspaceKey.ForPerson(fam.Jeff, "jules");

    private static string CommandArgs(string command) => JsonSerializer.Serialize(new { command });

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    private async Task<Guid> OrgAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.OrgId;
    }

    private async Task<ToolCallCompleted> CompletedAsync(Guid thread, string callId = "c1") =>
        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Last(c => c.CallId == callId);

    [Fact]
    public async Task a_private_steps_arguments_never_reach_a_later_shared_room_prompt()
    {
        var fam = await FamilyAsync();
        // A room that holds only Jeff, so his command runs in his own workspace. The token is only in the command.
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", CommandArgs("echo token-5150 > notes.txt"))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules write my notes");
        f.Sandbox.Runs.ShouldHaveSingleItem().Workspace.ShouldBe(JeffsKey(fam));
        (await CompletedAsync(thread)).Scope.ShouldBe($"person:{fam.Jeff}");

        // Amanda joins: the step is in the history of the next turn, and neither what it ran nor what came back is.
        await SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda);
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Amanda, thread, "@jules what did you do?");

        var sharedPrompt = f.Model.Calls[before].Everything().ToList();
        sharedPrompt.ShouldContain(PromptBuilder.WithheldResult);
        sharedPrompt.ShouldNotContain(t => t.Contains("token-5150"));

        // Nor does the reader hand it to anything else that reads the history for this audience (a summary, say).
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(await OrgAsync(thread)), default);
        var context = await new MartenConversationReader(session).ReadContextAsync(new ThreadId(thread),
            new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) }, org, default);
        var call = context.Steps.ShouldHaveSingleItem().Calls.ShouldHaveSingleItem();
        call.Withheld.ShouldBeTrue();
        call.ArgumentsJson.ShouldNotContain("token-5150");
    }
}
