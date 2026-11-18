using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// A shared room's commands and the internet, through the real turn, the real windows (<see cref="EgressWindows"/>, the host's own) and
/// the policy the host reads from the stored org and room. One switch, the org's, governs a shared room's commands exactly as it governs a
/// private chat's (owner ruling, 2026-11-18): in the room's own workspace when the turn is heard by several people, and in a person's own
/// workspace when the room has only that person. While a command runs, a connection arrives on its workspace's socket as the gate's
/// listener takes one. Sudo and the read-only system stay a person's own workspace's alone; that is the seal's, not the gate's.
/// </summary>
[BobcatFeature("A shared room's workspace network")]
public class SharedRoomNetworkSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Connected = "Network: pypi.test:443 ↓ 2.5 MB ↑ 4 KB";

    private Family _fam = null!;
    private Guid _thread;
    private Guid _asker;
    private string? _key;
    private EgressAnswer? _verdict;

    /// <summary>
    /// Floor: the answer is the org's switch, whichever workspace the room's command runs in, and a refused connection's line names the
    /// switch and where an admin turns it on.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | heardBy        | network | workspace          | answer      |
        | both members   | on      | the room's own     | let through |
        | both members   | off     | the room's own     | NO Off      |
        | its one member | on      | the member's own   | let through |
        """)]
    public async Task a_shared_rooms_command_reaches_the_internet_exactly_when_the_orgs_workspace_network_is_on(
        string heardBy, string network, string workspace, string answer)
    {
        // Given an agent that may run commands, in an org whose workspace network is {network}
        await AnAgentThatMayRunCommands();
        await TheOrgsWorkspaceNetworkIs(network == "on");
        // And a shared room heard by {heardBy}
        await ASharedRoomHeardBy(heardBy);
        // And the agent will run a command that connects to pypi.test:443
        TheAgentWillRunACommandThatConnects();

        // When a member asks the agent in the shared room
        await AMemberAsksTheAgentInTheSharedRoom();

        // Then the command ran in {workspace} workspace
        TheCommandRanIn(workspace);
        // And its connection was {answer}, and the result's Network line says so
        await ItsConnectionWas(answer);
    }

    [Given("an agent that may run commands")]
    public async Task AnAgentThatMayRunCommands() => _fam = await F.FamilyAsync(provider: "fake", tools: ["terminal"]);

    [Given("the org's workspace network is on: {on}")]
    public async Task TheOrgsWorkspaceNetworkIs(bool on)
    {
        await using var session = F.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var org = (await session.LoadAsync<Organization>(await F.OrgOfAsync(_fam.Jeff))).ShouldNotBeNull();
        org.WorkspaceNetworkOff = !on;
        session.Store(org);
        await session.SaveChangesAsync();
    }

    /// <summary><c>both members</c>: the family's room, Amanda asking. <c>its one member</c>: a room with Jeff alone, Jeff asking.</summary>
    [Given("a shared room heard by {heardBy}")]
    public async Task ASharedRoomHeardBy(string heardBy)
    {
        if (heardBy == "both members")
        {
            (_thread, _asker) = (_fam.GThread, _fam.Amanda);
            return;
        }
        var room = await F.CreateSharedRoomAsync(_fam.Jeff, "Workbench", [_fam.Jeff], ["jules"]);
        (_thread, _asker) = (await F.StartThreadAsync(_fam.Jeff, room), _fam.Jeff);
    }

    /// <summary>The connection is the gate's own steps as its listener takes them: registered, decided, and when let through, opened and relayed.</summary>
    [Given("the agent will run a command that connects to pypi.test:443")]
    public void TheAgentWillRunACommandThatConnects()
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = "pip download requests" }))]));
        F.Model.Reply = _ => "done";
        F.Sandbox.BeforeCommand = (key, _) =>
        {
            _key = key;
            using var c = F.Host.Services.GetRequiredService<EgressWindows>().Register(key);
            _verdict = c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64);
            if (_verdict is null)
            {
                Claim(c.Open() == EgressAnswer.Ok, "the let-through connection opened");
                c.Moved(4_000, 2_500_000);
                c.Ended(EgressEnd.Closed);
            }
            return Task.CompletedTask;
        };
    }

    [When("a member asks the agent in the shared room")]
    public Task AMemberAsksTheAgentInTheSharedRoom() =>
        WhenRequested("the member posts in the shared room's chat", _asker,
            s => s.Post.Json(new { text = "@jules please fetch it" }).ToUrl($"/api/threads/{_thread}/messages"), answers: 202);

    [Then("the command ran in {workspace} workspace")]
    public void TheCommandRanIn(string workspace)
    {
        var runs = F.Sandbox.Runs;
        ClaimEqual("commands run", runs.Count, 1);
        var expected = workspace == "the room's own"
            ? WorkspaceKey.ForRoom(_fam.G)
            : WorkspaceKey.ForPerson(_fam.Jeff, "jules");
        ClaimEqual("the workspace the connection arrived on", _key, expected);
        if (runs.Count == 1) ClaimEqual("the workspace", runs[0].Workspace, expected);
    }

    [Then("its connection was {answer}, and the result's Network line says so")]
    public async Task ItsConnectionWas(string answer)
    {
        var said = _verdict is null ? "let through" : System.Text.Encoding.ASCII.GetString(EgressWire.FormatAnswer(_verdict)).TrimEnd('\n');
        ClaimEqual("the connection's answer", said, answer);
        var result = (await F.ThreadEventsAsync(_thread)).OfType<ToolCallCompleted>().ToList();
        ClaimEqual("tool results", result.Count, 1);
        if (result.Count != 1) return;
        ClaimEqual("the result", result[0].Content, answer == "let through"
            ? "exit 0\n" + Connected
            : "exit 0\nNetwork: pypi.test:443 refused: workspace network is off; an admin can turn it on in Admin → Sandbox");
    }
}
