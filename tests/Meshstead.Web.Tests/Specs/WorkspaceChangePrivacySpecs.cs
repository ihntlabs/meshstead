using System.Text.Json;
using System.Text.Json.Serialization;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The card's details are judged against the workspace as it is now, not only the checkpoint's scope as it was recorded: a
/// member who may see the checkpoint (they are in the room) but may not read the workspace's current taint gets the generic
/// card - no filenames, no count - while the undo affordance they always had is untouched. Someone who may read it gets the
/// names. Through the real list endpoint, the real visibility read and the real store.
/// </summary>
[BobcatFeature("The card's details and the workspace's taint")]
public class WorkspaceChangePrivacySpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Family _people = null!;
    private Guid _org;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly Guid _turn = Guid.NewGuid();

    /// <summary>
    /// Amanda is in the room, so the checkpoint's recorded scope lets her see the card; but the workspace was since given
    /// something only Jeff may read. What the turn changed is then described to nobody: no filenames, no count - and her own
    /// undo button is exactly where it was. Jeff, who may read the workspace, gets the names.
    /// </summary>
    [BobcatSpec]
    public async Task a_member_who_cannot_read_the_workspace_now_gets_the_card_but_not_its_filenames()
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();
        // And Amanda's whole turn wrote notes.txt and ended, so the card holds a measured change
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file",
            JsonSerializer.Serialize(new { path = "notes.txt", content = "one" }))]));
        F.Model.Reply = _ => "done";
        await WhenRequested("Amanda asks in the room chat", _people.Amanda,
            s => s.Post.Json(new { text = "@jules write it" }).ToUrl($"/api/threads/{_people.GThread}/messages"), answers: 202);
        var turn = (await F.ThreadEventsAsync(_people.GThread)).OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId;
        // And the workspace was since given something only Jeff may read
        await TheWorkspaceIsTaintedForJeffAlone();

        // When Amanda reads the card
        await WhenRequested("Amanda reads the card", _people.Amanda,
            s => s.Get.Url($"/api/threads/{_people.GThread}/checkpoints"), answers: 200);

        // Then she gets the generic card: no filenames, no count, and her undo untouched
        var card = TheCards().ShouldHaveSingleItem();
        ClaimEqual("the change count", card.ChangeCount, 0);
        ThenNone("the filenames", card.Changes.Select(c => c.Path));
        ClaimEqual("undo offered", card.CanUndo, true);
        // And Jeff, who may read the workspace, reads the filename and the count
        await WhenRequested("Jeff reads the card", _people.Jeff,
            s => s.Get.Url($"/api/threads/{_people.GThread}/checkpoints"), answers: 200);
        var jeffs = TheCards().ShouldHaveSingleItem();
        ClaimEqual("the change count", jeffs.ChangeCount, 1);
        ThenExactly("the filenames", jeffs.Changes.Select(c => $"{c.Path}:{c.Kind}"), "notes.txt:Added");
    }

    [Given("a family room whose agent can change the workspace")]
    public async Task AFamilyRoom()
    {
        _people = await F.CheckpointFamilyAsync();
        await using var q = F.Query();
        _org = (await q.LoadAsync<Person>(_people.Jeff)).ShouldNotBeNull().OrgId;
    }

    [Given("the workspace was since given something only Jeff may read")]
    public async Task TheWorkspaceIsTaintedForJeffAlone()
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        var org = (await session.LoadAsync<Organization>(_org)).ShouldNotBeNull();
        org.TagRules.Add(new TagRuleDoc { Tag = "secret-project", VisibleOnlyTo = [_people.Jeff] });
        session.Store(org);
        var key = CheckpointTestData.RoomKey(_people.G);
        var taint = await session.LoadAsync<WorkspaceTaint>(key) ?? new WorkspaceTaint { Id = key };
        taint.Tags = [.. taint.Tags, "secret-project"];
        session.Store(taint);
        await session.SaveChangesAsync();
    }

    private List<ShownCheckpoint> TheCards()
    {
        var body = (Answered ?? throw new ClaimFailedException("no card was read")).ReadAsTextAsync().GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<List<ShownCheckpoint>>(body, Json)!;
    }
}
