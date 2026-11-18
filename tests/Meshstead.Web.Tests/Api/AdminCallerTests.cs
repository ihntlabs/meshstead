using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Events;
using Wolverine;
using Wolverine.Http;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The caller arrives on the Admin routes Task 1.3 converted, through the registration in <c>Program.cs</c> (the caller middleware):
/// the endpoints take a <c>[NotBody] Person caller</c> and read no principal. Without the registration a chain that takes one builds it
/// blank (<c>new Person()</c>, empty ids), and a blank caller is in no org: a person created into the admin's org, the admin's org's
/// rooms listed, the admin's org's settings changed and a rule of the admin's org taken back, by the admin, are what show it ran. The
/// refusals that moved into a <c>LoadAsync</c> or <c>Validate</c> answer the fixed RFC problem body (owner's default 1): the admin
/// revoke's handle that names nothing here, and a provider the app does not know; the titled 400s and 409s keep the bytes
/// <c>Results.Problem</c> wrote before.
/// </summary>
[Collection("meshstead")]
public class AdminCallerTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static async Task ShouldBeTheFixedRefusalAsync(Alba.IScenarioResult r, int status, string why)
    {
        r.Context.Response.StatusCode.ShouldBe(status, why);
        (await r.ReadAsTextAsync()).ShouldBe(ProblemBodies.For(status), why);
        r.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType, customMessage: why);
    }

    private Task<Alba.IScenarioResult> SendAsync(Guid person, Action<Alba.Scenario> request) =>
        f.Host.Scenario(s => { s.AsPerson(person); request(s); s.IgnoreStatusCode(); });

    /// <summary>A standing rule of <paramref name="owner"/>'s in <paramref name="org"/>, as an "always allow" makes it; its handle.</summary>
    private async Task<(Guid Rule, Guid Handle)> RuleAsync(Guid org, Guid owner, string target)
    {
        var id = StandingApprovals.IdFor(owner, "write_file", target, "key");
        var handle = Guid.NewGuid();
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.StartStream<StandingApprovalRule>(id, new StandingApprovalCreated(id, org, owner, "write_file", target, "key",
            "label", Guid.NewGuid(), Guid.NewGuid(), "c1", DateTimeOffset.UtcNow, handle));
        await session.SaveChangesAsync();
        return (id, handle);
    }

    private async Task<IReadOnlyList<object>> RuleEventsAsync(Guid rule)
    {
        await using var q = f.Query();
        return [.. (await q.Events.FetchStreamAsync(rule)).Select(e => e.Data)];
    }

    private Task<Alba.IScenarioResult> RevokeAsync(Guid person, Guid handle) =>
        SendAsync(person, s => s.Delete.Url($"/api/admin/standing-approvals/{handle}"));

    [Fact]
    public async Task the_caller_arrives_on_the_admin_routes_and_acts_in_their_own_org()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);

        // A person created by the admin is in the admin's org.
        var created = await SendAsync(fam.Jeff, s => s.Post.Json(new { displayName = "Nan", role = "Member" }).ToUrl("/api/people"));
        created.Context.Response.StatusCode.ShouldBe(201, await created.ReadAsTextAsync());
        var nan = (await created.ReadAsJsonAsync<PersonCreated>())!.PersonId;
        (await f.OrgOfAsync(nan)).ShouldBe(org, "the new person is in the org of the admin who asked");

        // The admin's org's shared rooms are listed (a blank caller is in no org: an empty list).
        var rooms = await SendAsync(fam.Jeff, s => s.Get.Url("/api/admin/rooms"));
        using (var json = JsonDocument.Parse(await rooms.ReadAsTextAsync()))
            json.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ShouldBe([fam.G]);

        // The admin's org's settings change (a blank caller's org does not exist: a 500).
        (await SendAsync(fam.Jeff, s => s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = new[] { fam.Jeff } } }).ToUrl("/api/org/tag-rules")))
            .Context.Response.StatusCode.ShouldBe(204);
        await using (var q = f.Query()) (await q.LoadAsync<Organization>(org)).ShouldNotBeNull().TagRules.ShouldHaveSingleItem().Tag.ShouldBe("work");

        // A rule of the admin's org is taken back, by the admin, and its owner is told.
        var (rule, handle) = await RuleAsync(org, fam.Amanda, "room:x");
        Alba.IScenarioResult? revoked = null;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            revoked = await RevokeAsync(fam.Jeff, handle)));
        revoked!.Context.Response.StatusCode.ShouldBe(204, await revoked.ReadAsTextAsync());
        (await RuleEventsAsync(rule)).Last().ShouldBeOfType<StandingApprovalRevoked>().By.ShouldBe(fam.Jeff, "the caller is the one signed in");
        tracked.Sent.SingleMessage<StandingApprovalTakenBackNotice>().ShouldBe(new StandingApprovalTakenBackNotice(fam.Amanda, rule));
    }

    /// <summary>
    /// The admin revoke's handle names a rule of the caller's org, active and still named by it, or nothing: a handle no rule has, a
    /// rule of another org, and a rule already taken back (its handle still names it, so it is the <c>Validate</c> that refuses) are all
    /// the same fixed 404, and none writes or sends anything. Control: the admin's own rule is taken back, and nobody is told.
    /// </summary>
    [Fact]
    public async Task an_admin_revoke_refuses_a_handle_that_names_nothing_here_with_the_fixed_404()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var (elsewhere, elsewhereHandle) = await RuleAsync(Guid.NewGuid(), fam.Amanda, "room:elsewhere");
        var (gone, goneHandle) = await RuleAsync(org, fam.Amanda, "room:gone");
        (await RevokeAsync(fam.Amanda, goneHandle)).Context.Response.StatusCode.ShouldBe(403, "control: the admin policy refuses a member first");
        (await RevokeAsync(fam.Jeff, goneHandle)).Context.Response.StatusCode.ShouldBe(204, "taken back once");

        var tracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await ShouldBeTheFixedRefusalAsync(await RevokeAsync(fam.Jeff, Guid.NewGuid()), 404, "a handle no rule has");
            await ShouldBeTheFixedRefusalAsync(await RevokeAsync(fam.Jeff, elsewhereHandle), 404, "another org's rule");
            await ShouldBeTheFixedRefusalAsync(await RevokeAsync(fam.Jeff, goneHandle), 404, "already taken back");
        }));
        tracked.Sent.AllMessages().ShouldBeEmpty("a refusal sends nothing");
        (await RuleEventsAsync(elsewhere)).ShouldHaveSingleItem().ShouldBeOfType<StandingApprovalCreated>("a refusal writes nothing");
        (await RuleEventsAsync(gone)).Count.ShouldBe(2, "only the first revoke wrote");

        var (mine, mineHandle) = await RuleAsync(org, fam.Jeff, "room:mine");
        var own = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            (await RevokeAsync(fam.Jeff, mineHandle)).Context.Response.StatusCode.ShouldBe(204)));
        (await RuleEventsAsync(mine)).Last().ShouldBeOfType<StandingApprovalRevoked>();
        own.Sent.MessagesOf<StandingApprovalTakenBackNotice>().ShouldBeEmpty("the admin's own rule: nobody else to tell");
    }

    [Fact]
    public async Task a_provider_the_app_does_not_know_has_no_models_and_is_the_fixed_404()
    {
        var fam = await f.FamilyAsync();
        f.Model.Models = ["fake-a"];

        await ShouldBeTheFixedRefusalAsync(await SendAsync(fam.Jeff, s => s.Get.Url("/api/admin/providers/nope/models")), 404, "no provider named nope");

        var known = await SendAsync(fam.Jeff, s => s.Get.Url("/api/admin/providers/fake/models"));
        known.Context.Response.StatusCode.ShouldBe(200, "control: a provider the app knows");
        using var json = JsonDocument.Parse(await known.ReadAsTextAsync());
        json.RootElement.GetProperty("models").EnumerateArray().Select(e => e.GetString()).ShouldBe(["fake-a"]);
    }

    /// <summary>What the old <see cref="IResult"/> answer wrote, with the test host's services: the bytes a refusal sent before.</summary>
    private async Task<string> OldBodyAsync(IResult result)
    {
        using var scope = f.Host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return System.Text.Encoding.UTF8.GetString(body.ToArray());
    }

    /// <summary>
    /// The titled refusals of the room create, the people change and the tag rules are problems now, from their <c>Validate</c>, and keep
    /// the bytes <c>Results.Problem(statusCode, title)</c> wrote before: the same status, content type and body, on the wire. Each title
    /// is the literal the endpoints answered on origin/dev e20ee1b, before the conversion, never the endpoint's own constant: a test that
    /// read the constant would move with it, and a changed title would pass (review 1, I1).
    /// </summary>
    [Fact]
    public async Task the_titled_refusals_keep_the_bytes_they_had()
    {
        var fam = await f.FamilyAsync();
        var archived = await f.CreateSharedRoomAsync(fam.Jeff, "Archived", [fam.Jeff], ["jules"]);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(archived)).ShouldNotBeNull();
            room.ArchivedAt = DateTimeOffset.UtcNow;
            s.Store(room);
            await s.SaveChangesAsync();
        }

        var rows = new (string Why, int Status, string Title, Action<Alba.Scenario> Request)[]
        {
            ("a blank room name", 400, "A room name is required (up to 100 characters).",
                s => s.Post.Json(new { name = " ", people = Array.Empty<Guid>(), agents = Array.Empty<string>() }).ToUrl("/api/rooms")),
            ("a person not in the org, on create", 400, "Every person must be in this organization.",
                s => s.Post.Json(new { name = "Room", people = new[] { Guid.NewGuid() }, agents = Array.Empty<string>() }).ToUrl("/api/rooms")),
            ("an agent not in the org, on create", 400, "Every agent must exist in this organization.",
                s => s.Post.Json(new { name = "Room", people = Array.Empty<Guid>(), agents = new[] { "nobody" } }).ToUrl("/api/rooms")),
            ("a person not in the org, on a people change", 400, "Every person must be in this organization.",
                s => s.Put.Json(new[] { fam.Jeff, Guid.NewGuid() }).ToUrl($"/api/rooms/{fam.G}/people")),
            ("someone added to an archived room", 409, "This room is archived",
                s => s.Put.Json(new[] { fam.Jeff, fam.Amanda }).ToUrl($"/api/rooms/{archived}/people")),
            ("the owner leaving themselves out", 409, "Hand this room to someone before you leave.",
                s => s.Put.Json(new[] { fam.Amanda }).ToUrl($"/api/rooms/{fam.G}/people")),
            ("a tag rule with no tag", 400, "Each rule needs a tag (up to 64 characters) and a list of people.",
                s => s.Put.Json(new[] { new { tag = " ", visibleOnlyTo = new[] { fam.Jeff } } }).ToUrl("/api/org/tag-rules")),
        };
        foreach (var (why, status, title, request) in rows)
        {
            var r = await SendAsync(fam.Jeff, request);
            r.Context.Response.StatusCode.ShouldBe(status, why);
            r.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType, customMessage: why);
            (await r.ReadAsTextAsync()).ShouldBe(await OldBodyAsync(Results.Problem(statusCode: status, title: title)), why);
        }
    }

    /// <summary>
    /// The admin revoke's <c>Validate</c>, on the stream as fetched (pure, <see cref="StubEventStream{T}"/>): the rule must still be
    /// active, in the caller's org, and named by this handle. The handle clause covers a rule taken back and made again under a new
    /// handle between <c>LoadAsync</c>'s query and its fetch, a race no request can line up, so this is its only pin (review 1, M1).
    /// Control: the active rule of the caller's org with this handle goes on.
    /// </summary>
    [Fact]
    public void the_admin_revoke_validate_refuses_a_rule_the_handle_no_longer_names()
    {
        var org = Guid.NewGuid();
        var handle = Guid.NewGuid();
        var caller = new Person { Id = Guid.NewGuid(), OrgId = org, Role = OrgRole.Admin };
        StubEventStream<StandingApprovalRule> Stream(Guid named, Guid inOrg, DateTimeOffset? revokedAt = null)
        {
            var rule = new StandingApprovalRule { Id = Guid.NewGuid(), Handle = named, OrgId = inOrg, Owner = Guid.NewGuid(), RevokedAt = revokedAt };
            return new StubEventStream<StandingApprovalRule>(rule) { Id = rule.Id };
        }

        AdminRevokeStandingApprovalEndpoint.Validate(handle, Stream(handle, org), caller).ShouldBeSameAs(WolverineContinue.NoProblems, "control");
        foreach (var (why, stream) in new[]
                 {
                     ("made again under a new handle", Stream(Guid.NewGuid(), org)),
                     ("taken back", Stream(handle, org, DateTimeOffset.UtcNow)),
                     ("another org's", Stream(handle, Guid.NewGuid())),
                 })
        {
            var refused = AdminRevokeStandingApprovalEndpoint.Validate(handle, stream, caller);
            (refused.Status, refused.Title).ShouldBe((404, null), why);
            refused.ShouldNotBeSameAs(WolverineContinue.NoProblems, why);
        }
    }

    /// <summary>
    /// The stream the admin revoke's <c>LoadAsync</c> fetched carries its version to the one commit (review 1, M2): the owner takes the
    /// rule back on her own route between the admin's load and the admin's commit; <c>Validate</c>, reading the stale stream, lets it on,
    /// and the commit is refused as a concurrency conflict (the chain answers it 409), so the rule is taken back once, never twice.
    /// </summary>
    [Fact]
    public async Task an_admin_revoke_that_races_the_owners_own_fails_at_the_commit()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var (rule, handle) = await RuleAsync(org, fam.Amanda, "room:race");
        Person jeff;
        await using (var q = f.Query()) jeff = (await q.LoadAsync<Person>(fam.Jeff)).ShouldNotBeNull();

        await using var session = f.Host.DocumentStore().LightweightSession();
        var (problem, stream) = await AdminRevokeStandingApprovalEndpoint.LoadAsync(handle, jeff, session, CancellationToken.None);
        problem.ShouldBeSameAs(WolverineContinue.NoProblems);

        // The owner, meanwhile, on her own route.
        (await SendAsync(fam.Amanda, s => s.Delete.Url($"/api/me/standing-approvals/{rule}"))).Context.Response.StatusCode.ShouldBe(204);

        AdminRevokeStandingApprovalEndpoint.Validate(handle, stream!, jeff).ShouldBeSameAs(WolverineContinue.NoProblems, "the stale stream still says active");
        AdminRevokeStandingApprovalEndpoint.Delete(stream!, jeff, TimeProvider.System);
        var thrown = await Should.ThrowAsync<Exception>(() => session.SaveChangesAsync());
        var root = thrown is AggregateException many ? many.InnerExceptions.Single() : thrown;
        root.ShouldBeAssignableTo<JasperFx.ConcurrencyException>(root.GetType().FullName);
        (await RuleEventsAsync(rule)).Select(e => e.GetType()).ShouldBe([typeof(StandingApprovalCreated), typeof(StandingApprovalRevoked)],
            "created, then the owner's revoke; the admin's never landed");
    }

    /// <summary>
    /// The tag rules' <c>Validate</c> reads only the body, and is declared before the <c>LoadAsync</c> that reads the org (plan
    /// 2026-11-16, Task 1.3's exception to template note 18): Wolverine runs a class's before-methods in declaration order, so a bad
    /// body is refused before the org is read, as it was when the org was read in the method. Read from the chain Wolverine built.
    /// </summary>
    [Fact]
    public async Task the_tag_rules_check_the_body_before_reading_the_org()
    {
        var chain = f.Host.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints)
            .Select(e => e.Metadata.GetMetadata<HttpChain>())
            .First(c => c?.Method.HandlerType == typeof(PutTagRulesEndpoint))!;
        var woven = chain.Middleware.OfType<MethodCall>().Where(m => m.HandlerType == typeof(PutTagRulesEndpoint)).Select(m => m.Method.Name).ToList();
        woven.ShouldBe(["Validate", "LoadAsync"], "the body's check, then the org");

        var fam = await f.FamilyAsync();
        var bad = await SendAsync(fam.Jeff, s => s.Put.Json(new[] { new { tag = new string('t', 65), visibleOnlyTo = new[] { fam.Jeff } } }).ToUrl("/api/org/tag-rules"));
        bad.Context.Response.StatusCode.ShouldBe(400);
        // Control: a good body is stored on the admin's org.
        (await SendAsync(fam.Jeff, s => s.Put.Json(new[] { new { tag = "Work", visibleOnlyTo = new[] { fam.Jeff } } }).ToUrl("/api/org/tag-rules")))
            .Context.Response.StatusCode.ShouldBe(204);
        await using var q = f.Query();
        (await q.LoadAsync<Organization>(await f.OrgOfAsync(fam.Jeff))).ShouldNotBeNull().TagRules.Single().Tag.ShouldBe("work");
    }
}
