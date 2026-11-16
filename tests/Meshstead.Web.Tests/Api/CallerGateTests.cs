using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The room gates that take the caller the caller middleware loaded (<see cref="Person"/>, not a principal) and answer with a
/// <see cref="ProblemDetails"/> first: called directly, against the database. Allowed is <see cref="WolverineContinue.NoProblems"/>
/// by reference (Wolverine recognises nothing else) with what the endpoint needs; a refusal is a new 403 or 404 whose bytes are
/// the fixed RFC body, with nothing loaded handed on, and no gate reads the caller again.
/// </summary>
[Collection("meshstead")]
public class CallerGateTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string PersonTable = "mt_doc_person";
    private const string RoomTable = "mt_doc_room";
    private const string ChatTable = "mt_doc_conversationthread";

    /// <summary>An admin who is not in the room, its owner, a member, an outsider; a shared room with one chat; the member's private room.</summary>
    private sealed record Org(Person Admin, Person Owner, Person Member, Person Outsider, Guid Room, Guid Thread, Guid Private);

    private async Task<Person> PersonAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(id)).ShouldNotBeNull();
    }

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room display name", [owner, member], ["jules"]);
        var thread = await f.StartThreadAsync(owner, room, "Chat title");
        var mine = await f.PrivateRoomAsync(member);
        return new Org(await PersonAsync(admin), await PersonAsync(owner), await PersonAsync(member), await PersonAsync(outsider), room, thread, mine);
    }

    /// <summary>A gate's answer and every command it ran.</summary>
    private async Task<(T Answer, QueryCounter Reads)> GateAsync<T>(Func<Marten.IQuerySession, Task<T>> gate)
    {
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        return (await gate(q), reads);
    }

    /// <summary>A refusal: a new instance (never the shared continue), with the status, and on the wire the fixed body for it.</summary>
    private async Task ShouldRefuseAsync(ProblemDetails problem, int status, string because)
    {
        problem.ShouldNotBeSameAs(WolverineContinue.NoProblems, because);
        problem.Status.ShouldBe(status, because);
        var wire = await ProblemWire.WriteAsync(f, problem);
        wire.Status.ShouldBe(status, because);
        wire.ContentType.ShouldBe(ProblemBodies.ContentType, because);
        wire.Body.ShouldBe(ProblemBodies.For(status), because + ": the fixed RFC body, nothing about the room");
    }

    [Fact]
    public async Task managed_gate_lets_the_owner_and_any_admin_through_refuses_a_member_403_and_everyone_else_404()
    {
        var org = await OrgAsync();

        foreach (var (who, caller) in new[] { ("owner", org.Owner), ("admin not in the room", org.Admin) })
        {
            var ((problem, room), reads) = await GateAsync(q => q.ManagedAsync(org.Room, caller, CancellationToken.None));
            problem.ShouldBeSameAs(WolverineContinue.NoProblems, who);
            room.ShouldNotBeNull(who).Id.ShouldBe(org.Room);
            reads.Commands.ShouldBe(1, $"{who}: the room only; the caller came in as a Person");
            reads.StatementsTouching(PersonTable).ShouldBe(0, who);
        }

        var ((forbidden, none403), forbiddenReads) = await GateAsync(q => q.ManagedAsync(org.Room, org.Member, CancellationToken.None));
        await ShouldRefuseAsync(forbidden, 403, "a member who neither owns the room nor is an admin");
        none403.ShouldBeNull("a refusal is not handed the room");
        forbiddenReads.Commands.ShouldBe(1);
        forbiddenReads.StatementsTouching(PersonTable).ShouldBe(0);

        var ((missing, none404), _) = await GateAsync(q => q.ManagedAsync(org.Room, org.Outsider, CancellationToken.None));
        await ShouldRefuseAsync(missing, 404, "someone not in the room");
        none404.ShouldBeNull();

        // A private room is managed by no one, its own person and an admin included.
        foreach (var caller in new[] { org.Member, org.Admin })
        {
            var ((privateAnswer, privateRoom), _) = await GateAsync(q => q.ManagedAsync(org.Private, caller, CancellationToken.None));
            await ShouldRefuseAsync(privateAnswer, 404, $"a private room, asked by {caller.DisplayName}");
            privateRoom.ShouldBeNull();
        }

        var ((nowhere, noRoom), _) = await GateAsync(q => q.ManagedAsync(Guid.NewGuid(), org.Owner, CancellationToken.None));
        await ShouldRefuseAsync(nowhere, 404, "a room that does not exist");
        noRoom.ShouldBeNull();
    }

    [Fact]
    public async Task member_gate_lets_anyone_in_the_room_through_and_answers_404_for_everyone_else()
    {
        var org = await OrgAsync();

        foreach (var (who, caller, roomId) in new[] { ("owner", org.Owner, org.Room), ("member", org.Member, org.Room), ("private room's person", org.Member, org.Private) })
        {
            var ((problem, room), reads) = await GateAsync(q => q.MemberAsync(roomId, caller, CancellationToken.None));
            problem.ShouldBeSameAs(WolverineContinue.NoProblems, who);
            room.ShouldNotBeNull(who).Id.ShouldBe(roomId);
            reads.Commands.ShouldBe(1, $"{who}: the room only");
            reads.StatementsTouching(PersonTable).ShouldBe(0, who);
        }

        // Being an admin does not put you in a room: reading is for its members.
        foreach (var (who, caller, roomId) in new[] { ("outsider", org.Outsider, org.Room), ("admin not in the room", org.Admin, org.Room), ("someone else's private room", org.Owner, org.Private), ("no such room", org.Owner, Guid.NewGuid()) })
        {
            var ((problem, room), reads) = await GateAsync(q => q.MemberAsync(roomId, caller, CancellationToken.None));
            await ShouldRefuseAsync(problem, 404, who);
            room.ShouldBeNull(who);
            reads.StatementsTouching(PersonTable).ShouldBe(0, who);
        }
    }

    [Fact]
    public async Task member_of_thread_gate_hands_on_the_chat_and_its_room_and_answers_404_for_everyone_else()
    {
        var org = await OrgAsync();

        foreach (var (who, caller) in new[] { ("owner", org.Owner), ("member", org.Member) })
        {
            var ((problem, thread, room), reads) = await GateAsync(q => q.MemberOfThreadAsync(org.Thread, caller, CancellationToken.None));
            problem.ShouldBeSameAs(WolverineContinue.NoProblems, who);
            thread.ShouldNotBeNull(who).Id.ShouldBe(org.Thread);
            room.ShouldNotBeNull(who).Id.ShouldBe(org.Room);
            thread.RoomId.ShouldBe(room.Id, "the room is the chat's own");
            reads.Commands.ShouldBe(2, $"{who}: the chat, then its room");
            reads.Touched(ChatTable).ShouldBeTrue();
            reads.Touched(RoomTable).ShouldBeTrue();
            reads.StatementsTouching(PersonTable).ShouldBe(0, who);
        }

        foreach (var (who, caller, threadId) in new[] { ("outsider", org.Outsider, org.Thread), ("admin not in the room", org.Admin, org.Thread), ("no such chat", org.Owner, Guid.NewGuid()) })
        {
            var ((problem, thread, room), reads) = await GateAsync(q => q.MemberOfThreadAsync(threadId, caller, CancellationToken.None));
            await ShouldRefuseAsync(problem, 404, who);
            thread.ShouldBeNull($"{who}: a refusal is not handed the chat");
            room.ShouldBeNull($"{who}: a refusal is not handed the room");
            reads.StatementsTouching(PersonTable).ShouldBe(0, who);
        }
    }

    [Fact]
    public async Task a_gate_verdict_is_the_continue_by_reference_or_a_new_fixed_refusal()
    {
        RoomGate.Allowed.Problem().ShouldBeSameAs(WolverineContinue.NoProblems);
        await ShouldRefuseAsync(RoomGate.Forbidden.Problem(), 403, "Forbidden");
        await ShouldRefuseAsync(RoomGate.NotFound.Problem(), 404, "NotFound");
        // Fail closed: a verdict the switch does not name refuses, as if the room did not exist.
        await ShouldRefuseAsync(((RoomGate)99).Problem(), 404, "an unnamed verdict");

        // A new instance each time: the writer fills in Type and Title on the object it is given, so a shared one would carry
        // whatever the last request wrote into it.
        RoomGate.Forbidden.Problem().ShouldNotBeSameAs(RoomGate.Forbidden.Problem());
        RoomGate.NotFound.Problem().ShouldNotBeSameAs(RoomGate.NotFound.Problem());
    }

    [Fact]
    public async Task refusals_are_new_problems_with_their_status_and_the_fixed_bodies_on_the_wire()
    {
        await ShouldRefuseAsync(Refusals.Forbidden(), 403, "Refusals.Forbidden");
        await ShouldRefuseAsync(Refusals.NotFound(), 404, "Refusals.NotFound");
        Refusals.Forbidden().ShouldNotBeSameAs(Refusals.Forbidden());
        Refusals.NotFound().ShouldNotBeSameAs(Refusals.NotFound());

        var conflict = Refusals.Conflict(RoomAccess.ArchivedTitle);
        conflict.ShouldNotBeSameAs(Refusals.Conflict(RoomAccess.ArchivedTitle));
        var conflictWire = await ProblemWire.WriteAsync(f, conflict);
        conflictWire.Status.ShouldBe(409);
        conflictWire.ContentType.ShouldBe(ProblemBodies.ContentType);
        conflictWire.Body.ShouldBe("{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.10\",\"title\":\"This room is archived\",\"status\":409}");

        var bad = Refusals.BadRequest("A room name is required.");
        var badWire = await ProblemWire.WriteAsync(f, bad);
        badWire.Status.ShouldBe(400);
        badWire.Body.ShouldBe("{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.1\",\"title\":\"A room name is required.\",\"status\":400}");

        // Control: the writer is the one that turns an unset Status into a 500, so a refusal without one could not pass above.
        (await ProblemWire.WriteAsync(f, new ProblemDetails())).Status.ShouldBe(500);
    }
}
