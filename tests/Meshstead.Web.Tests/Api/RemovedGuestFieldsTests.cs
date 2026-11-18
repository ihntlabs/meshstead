using System.Text.Json;
using System.Text.Json.Nodes;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Sandbox.Protocol;
using Npgsql;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Stored data from before the guest role was removed (remove-guests plan, binding point B2). Events are never rewritten and documents are
/// not migrated, so the live install keeps rows that carry <c>GuestVisible</c>, <c>WrittenWithoutGuest</c>, <c>BuiltWithGuest</c> and
/// <c>GuestsSeeEarlierFiles</c>, which this build's types no longer have. Each row stores the old shape with the removed field set to
/// <c>true</c> (the value that mattered), checks the stored JSON really holds it, and reads it back through the path the app reads it by.
/// Every theory has a control row holding no such key, which answers the same.
/// <list type="bullet">
/// <item>Events are inserted as raw rows from files frozen with the pre-deletion types (<c>TestData/removed-guest-fields</c>; the ids in
/// them are placeholders swapped for the test's own), then projected by a rebuild, as an upgrade would.</item>
/// <item>Projected documents, which the install holds and is not asked to rebuild, are made the normal way and then given the key with
/// <c>jsonb_set</c>, at the path the old type wrote it.</item>
/// <item>Hand-kept documents get the key merged into the stored row, as <c>ChatDeleteTests</c> writes an old shape.</item>
/// </list>
/// These rows stay plain xUnit (docs/testing.md): a typed Given cannot express a field the type no longer has.
/// </summary>
[Collection("meshstead")]
public class RemovedGuestFieldsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // The placeholders the frozen files were written with (see the Step 0 commit).
    private const string OrgSlot = "0a000000-0000-4000-8000-000000000001";
    private const string RoomSlot = "0a000000-0000-4000-8000-000000000002";
    private const string ThreadSlot = "0a000000-0000-4000-8000-000000000003";
    private const string OwnerSlot = "0a000000-0000-4000-8000-000000000004";
    private const string OtherSlot = "0a000000-0000-4000-8000-000000000005";
    private const string TurnSlot = "0a000000-0000-4000-8000-000000000006";
    private const string MessageSlot = "0a000000-0000-4000-8000-000000000007";
    private const string SummarySlot = "0a000000-0000-4000-8000-000000000008";
    private const string PartSlot = "0a0000000000400080000000000000a9";

    private static readonly byte[] HelloWorld = "hello world\n"u8.ToArray();

    // ---- Events, as raw rows -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_message_posted_with_the_guest_flag_still_reads(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var id = await AppendFrozenAsync(w, "message_posted_guest_visible.json", "message_posted", typeof(MessagePosted), withTheGuestKey, "GuestVisible");

        var e = (await f.ThreadEventsAsync(w.Thread)).OfType<MessagePosted>().Where(m => m.MessageId == id).ShouldHaveSingleItem();
        (e.ThreadId, e.RoomId, e.OrgId, e.AuthorKind, e.AuthorId).ShouldBe((w.Thread, w.Room, w.Org, AuthorKind.Person, w.Owner.ToString()));
        (e.Text, e.Scope, e.TurnId).ShouldBe(("A message from before the guest flag went.", $"room:{w.Room}", (Guid?)null));
        e.Tags.ShouldBeEmpty();

        await RebuildAsync<MessageRecordProjection>();
        (await f.MessagesAsync(w.Other, w.Thread)).Texts().ShouldContain("A message from before the guest flag went.");
        NoLongerHas(typeof(MessagePosted), "GuestVisible");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_tool_result_with_the_guest_flag_still_reads(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var asked = await f.SeedMessageAsync(w.Thread, w.Owner, "please look");
        await AppendAsync(w.Thread, new TurnStepDecided(w.Turn, 1, asked, "jules", "Looking.", [new RequestedCall("call_1", "echo_tool", "{}")], null, [],
            DateTimeOffset.UtcNow));
        await AppendFrozenAsync(w, "tool_call_completed_guest_visible.json", "tool_call_completed", typeof(ToolCallCompleted), withTheGuestKey, "GuestVisible");

        var e = (await f.ThreadEventsAsync(w.Thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (e.TurnId, e.Step, e.CallId, e.Outcome, e.Scope, e.Truncated, e.Outside).ShouldBe((w.Turn, 1, "call_1", ToolOutcome.Succeeded, $"room:{w.Room}", false, false));

        await RebuildAsync<TurnStepRecordProjection>();
        var call = (await ContextAsync(w.Thread, w.Owner, w.Other)).Steps.ShouldHaveSingleItem().Calls.ShouldHaveSingleItem();
        $"{call.State} {call.Outcome} withheld:{call.Withheld} {call.Content}".ShouldBe("Done Succeeded withheld:False A result from before the guest flag went.");
        NoLongerHas(typeof(ToolCallCompleted), "GuestVisible");
        NoLongerHas(typeof(StepCall), "GuestVisible");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_approval_with_the_guest_mark_still_reads_and_is_seen_by_its_audience(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        await AppendFrozenAsync(w, "approval_requested_built_with_guest.json", "approval_requested", typeof(ApprovalRequested), withTheGuestKey, "BuiltWithGuest");

        var e = (await f.ThreadEventsAsync(w.Thread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (e.TurnId, e.CallId, e.Owner, e.Target, e.Reason).ShouldBe((w.Turn, "call_2", w.Owner, $"room:{w.Room}", "An approval from before the guest mark went."));
        e.Audience.ShouldBe([w.Owner]);

        await RebuildAsync<ConversationThread>();
        // Its audience was the owner alone: the owner sees it; another member of the room, outside that audience, does not.
        (await CardsAsync(w.Owner, w.Thread)).ShouldBe(["call_2|An approval from before the guest mark went.|approve:True|deny:True"]);
        (await CardsAsync(w.Other, w.Thread)).ShouldBeEmpty();
        NoLongerHas(typeof(ApprovalRequested), "BuiltWithGuest");
        NoLongerHas(typeof(PendingApproval), "BuiltWithGuest");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_summary_with_the_guest_mark_still_reads_and_is_used_by_its_audience(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        await AppendFrozenAsync(w, "thread_compacted_built_with_guest.json", "thread_compacted", typeof(ThreadCompacted), withTheGuestKey, "BuiltWithGuest");

        var e = (await f.ThreadEventsAsync(w.Thread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        (e.SummaryId, e.ThreadId, e.RoomId, e.UpToVersion, e.Text).ShouldBe((w.Summary, w.Thread, w.Room, 1L, "A SUMMARY FROM BEFORE THE GUEST MARK WENT"));
        e.Audience.ShouldBe([w.Owner]);

        await RebuildAsync<ThreadSummaryRecordProjection>();
        // Built for the owner alone: used for the owner, not for an audience wider than its own.
        (await ContextAsync(w.Thread, w.Owner)).Summary.ShouldNotBeNull().Text.ShouldBe("A SUMMARY FROM BEFORE THE GUEST MARK WENT");
        (await ContextAsync(w.Thread, w.Owner, w.Other)).Summary.ShouldBeNull();
        NoLongerHas(typeof(ThreadCompacted), "BuiltWithGuest");
        NoLongerHas(typeof(ThreadSummaryRecord), "BuiltWithGuest");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_file_part_with_the_guest_fields_still_reads(bool withTheGuestKeys)
    {
        var w = await WorldAsync();
        await f.Host.Services.GetRequiredService<IArtifactFileStore>().WriteAsync(w.Thread, w.Part, new MemoryStream(HelloWorld), 1_000_000, default);
        await AppendFrozenAsync(w, "turn_part_added_guest_fields.json", "turn_part_added", typeof(TurnPartAdded), withTheGuestKeys, "GuestVisible", "WrittenWithoutGuest");

        var e = (await f.ThreadEventsAsync(w.Thread)).OfType<TurnPartAdded>().ShouldHaveSingleItem();
        (e.PartId, e.Kind, e.KindVersion, e.Scope).ShouldBe((w.Part, TurnPartKinds.File, 1, $"person:{w.Owner}"));
        FilePartData.TryParse(e.DataJson).ShouldNotBeNull().ArtifactId.ShouldBe(w.Part);

        await RebuildAsync<ChatArtifactProjection>();
        // Scoped to the owner: fetched by the owner, and a 404 to another member of the room it is not visible to.
        (await FileAnswerAsync(w.Owner, w.Thread, w.Part)).ShouldBe("200 hello world\n");
        (await FileAnswerAsync(w.Other, w.Thread, w.Part)).ShouldBe("404");
        NoLongerHas(typeof(TurnPartAdded), "GuestVisible");
        NoLongerHas(typeof(TurnPartAdded), "WrittenWithoutGuest");
        NoLongerHas(typeof(ChatArtifact), "GuestVisible");
        NoLongerHas(typeof(ChatArtifact), "WrittenWithoutGuest");
    }

    // ---- Projected documents, as the live install holds them -------------------------------------------------------------------

    /// <summary>
    /// One row per projected table that held a guest field, made by the normal write (an event appended, its inline projection run), then,
    /// in the keyed rows, given the old key with <c>jsonb_set</c> at the path the old type wrote it. Read through its normal path, it
    /// answers exactly what it answered before the key went in, and what the control row answers.
    /// </summary>
    [Theory]
    [InlineData("mt_doc_messagerecord", true)]
    [InlineData("mt_doc_messagerecord", false)]
    [InlineData("mt_doc_turnsteprecord", true)]
    [InlineData("mt_doc_turnsteprecord", false)]
    [InlineData("mt_doc_conversationthread", true)]
    [InlineData("mt_doc_conversationthread", false)]
    [InlineData("mt_doc_threadsummaryrecord", true)]
    [InlineData("mt_doc_threadsummaryrecord", false)]
    [InlineData("mt_doc_chatartifact", true)]
    [InlineData("mt_doc_chatartifact", false)]
    public async Task a_projected_document_stored_with_a_guest_key_still_reads(string table, bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var row = table switch
        {
            "mt_doc_messagerecord" => await MessageRowAsync(w),
            "mt_doc_turnsteprecord" => await StepRowAsync(w),
            "mt_doc_conversationthread" => await CardRowAsync(w),
            "mt_doc_threadsummaryrecord" => await SummaryRowAsync(w),
            "mt_doc_chatartifact" => await FileRowAsync(w),
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };
        (await TableExistsAsync(table)).ShouldBeTrue($"{table} is the table the install holds");

        var before = await row.Read();
        before.ShouldBe(row.Expected, "the row as this build writes it");
        if (withTheGuestKey)
            foreach (var path in row.GuestPaths)
                await SetKeyAsync(table, row.Id, path);

        foreach (var path in row.GuestPaths)
            (await StoredAtAsync(table, row.Id, path)).ShouldBe(withTheGuestKey ? "true" : null, $"{table} {string.Join('.', path)}");
        (await row.Read()).ShouldBe(before);
        NoLongerHas(row.Type, row.GuestPaths[0][^1]);
    }

    private sealed record ProjectedRow(object Id, Type Type, string[][] GuestPaths, Func<Task<string>> Read, string Expected);

    private async Task<ProjectedRow> MessageRowAsync(World w)
    {
        var id = await f.SeedMessageAsync(w.Thread, w.Owner, "A message the reader shows.");
        return new(id, typeof(MessageRecord), [["GuestVisible"]],
            async () => string.Join("|", (await f.MessagesAsync(w.Other, w.Thread)).Texts()), "A message the reader shows.");
    }

    private async Task<ProjectedRow> StepRowAsync(World w)
    {
        var asked = await f.SeedMessageAsync(w.Thread, w.Owner, "please look");
        var now = DateTimeOffset.UtcNow;
        await AppendAsync(w.Thread,
            new TurnStepDecided(w.Turn, 1, asked, "jules", "Looking.", [new RequestedCall("call_1", "echo_tool", "{}")], null, [], now),
            new ToolCallCompleted(w.Turn, 1, "call_1", ToolOutcome.Succeeded, "The call's result.", $"room:{w.Room}", [], [], false, now));
        return new(TurnStepRecord.IdFor(w.Turn, 1), typeof(StepCall), [["Calls", "0", "GuestVisible"]],
            async () => string.Join("|", (await ContextAsync(w.Thread, w.Owner, w.Other)).Steps.SelectMany(s => s.Calls)
                .Select(c => $"{c.CallId} {c.State} {c.Outcome} withheld:{c.Withheld} {c.Content}")),
            "call_1 Done Succeeded withheld:False The call's result.");
    }

    private async Task<ProjectedRow> CardRowAsync(World w)
    {
        var now = DateTimeOffset.UtcNow;
        await AppendAsync(w.Thread, new ApprovalRequested(w.Turn, 1, "call_2", "jules", "echo_tool", "{}", w.Owner, $"room:{w.Room}", [w.Owner], [],
            "A card made for its asker alone.", now.AddHours(1), now));
        return new(w.Thread, typeof(PendingApproval), [["PendingApprovals", TurnStepRecord.CallKey(w.Turn, "call_2"), "BuiltWithGuest"]],
            async () => $"owner: {string.Join(",", await CardsAsync(w.Owner, w.Thread))}; other: {string.Join(",", await CardsAsync(w.Other, w.Thread))}",
            "owner: call_2|A card made for its asker alone.|approve:True|deny:True; other: ");
    }

    private async Task<ProjectedRow> SummaryRowAsync(World w)
    {
        await f.AppendSummaryAsync(w.Thread, [w.Owner], "A SUMMARY FOR THE OWNER", []);
        var id = (await f.ThreadEventsAsync(w.Thread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().SummaryId;
        return new(id, typeof(ThreadSummaryRecord), [["BuiltWithGuest"]],
            async () => $"owner: {(await ContextAsync(w.Thread, w.Owner)).Summary?.Text}; wider: {(await ContextAsync(w.Thread, w.Owner, w.Other)).Summary?.Text}",
            "owner: A SUMMARY FOR THE OWNER; wider: ");
    }

    private async Task<ProjectedRow> FileRowAsync(World w)
    {
        var id = await f.SeedFileAsync(w.Thread, $"person:{w.Owner}", new SeedFile(HelloWorld, "text/plain", FileDisplay.Text));
        return new(id, typeof(ChatArtifact), [["GuestVisible"], ["WrittenWithoutGuest"]],
            async () => $"owner: {await FileAnswerAsync(w.Owner, w.Thread, id)}; other: {await FileAnswerAsync(w.Other, w.Thread, id)}",
            "owner: 200 hello world\n; other: 404");
    }

    // ---- Hand-kept documents, the old shape by SQL -----------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_org_stored_with_the_earlier_files_setting_still_loads_and_saves(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        if (withTheGuestKey) await MergeAsync("mt_doc_organization", w.Org, """{"GuestsSeeEarlierFiles": true}""");
        (await StoredAtAsync("mt_doc_organization", w.Org, ["GuestsSeeEarlierFiles"])).ShouldBe(withTheGuestKey ? "true" : null);

        // A later save of another org setting loads the stored row and stores the whole document: it succeeds, and the key is gone.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Owner);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = new[] { w.Owner } } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });
        (await StoredAtAsync("mt_doc_organization", w.Org, ["GuestsSeeEarlierFiles"])).ShouldBeNull("the next save writes only what the type has");
        await using var q = f.Query();
        (await q.LoadAsync<Organization>(w.Org)).ShouldNotBeNull().TagRules.ShouldHaveSingleItem().Tag.ShouldBe("work");
        NoLongerHas(typeof(Organization), "GuestsSeeEarlierFiles");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_list_stored_with_the_guest_mark_is_read_by_a_member(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var list = await f.SeedListAsync(w.Org, $"room:{w.Room}", "Plans", w.Owner, "eggs", "milk");
        if (withTheGuestKey) await MergeAsync("mt_doc_sharedlist", list.Id, """{"WrittenWithoutGuest": true}""");
        (await StoredAtAsync("mt_doc_sharedlist", list.Id, ["WrittenWithoutGuest"])).ShouldBe(withTheGuestKey ? "true" : null);

        var read = await f.ExecutedListAsync(new Where(w.Org, w.Room, w.Other, [w.Owner, w.Other]).ListCall("list_read", JsonSerializer.Serialize(new { name = "Plans" })));

        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldContain("eggs");
        read.Content.ShouldContain("milk");
        NoLongerHas(typeof(SharedList), "WrittenWithoutGuest");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_workspace_record_with_the_guest_mark_is_read_by_a_member(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var key = WorkspaceKey.ForRoom(w.Room);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkspaceTaint { Id = key, Tags = ["work"] });
            await session.SaveChangesAsync();
        }
        if (withTheGuestKey) await MergeAsync("mt_doc_workspacetaint", key, """{"WrittenWithoutGuest": true}""");
        (await StoredAtAsync("mt_doc_workspacetaint", key, ["WrittenWithoutGuest"])).ShouldBe(withTheGuestKey ? "true" : null);
        f.Sandbox.Files[key] = new() { ["plan.txt"] = "4242" };

        var turn = Guid.NewGuid();
        var read = await ExecutedAsync(new ExecuteTool(w.Thread, turn, 1, new ToolCall("c1", "read_file", JsonSerializer.Serialize(new { path = "plan.txt" })),
            new TurnContextWire(w.Org, w.Room, w.Thread, w.Other, [w.Owner, w.Other], "jules", turn), DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 210, SourceTags: []));

        (read.Outcome, read.Content).ShouldBe((ToolOutcome.Succeeded, "4242"));
        read.Tags.ShouldContain("work", "the record's tags still mark what comes out of the workspace");
        NoLongerHas(typeof(WorkspaceTaint), "WrittenWithoutGuest");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_skill_stored_with_the_guest_mark_is_in_the_rooms_index(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, "jules", SkillTestData.ReachOf(w.Room), "packing-list", "Pack the bags.");
        if (withTheGuestKey) await MergeAsync("mt_doc_skill", skill.Id, """{"WrittenWithoutGuest": true}""");
        (await StoredAtAsync("mt_doc_skill", skill.Id, ["WrittenWithoutGuest"])).ShouldBe(withTheGuestKey ? "true" : null);

        var index = await f.SkillIndexAsync(SkillTestData.Use(w.Org, "jules", w.Room, w.Owner, w.Other));

        index.Select(l => l.Name).ShouldContain("packing-list");
        NoLongerHas(typeof(Skill), "WrittenWithoutGuest");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_kept_result_stored_with_the_guest_flag_loads(bool withTheGuestKey)
    {
        var w = await WorldAsync();
        var artifact = await f.SeedArtifactAsync(w.Org, $"room:{w.Room}", "A result kept from before the guest flag went.");
        if (withTheGuestKey) await MergeAsync("mt_doc_artifact", artifact.Id, """{"GuestVisible": true}""");
        (await StoredAtAsync("mt_doc_artifact", artifact.Id, ["GuestVisible"])).ShouldBe(withTheGuestKey ? "true" : null);

        // Its readers, the room's people, read it; someone the room does not hold is told there is no such artifact.
        var read = await f.ReadArtifactAsync(new Where(w.Org, w.Room, w.Other, [w.Owner, w.Other]), artifact.Id);
        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldContain("A result kept from before the guest flag went.");
        var outside = await f.ReadArtifactAsync(new Where(w.Org, w.Room, w.Outsider, [w.Outsider]), artifact.Id);
        outside.Content.ShouldNotContain("A result kept");
        NoLongerHas(typeof(Artifact), "GuestVisible");
    }

    /// <summary>
    /// A tool run keeps the whole answer it gave (<see cref="ToolRun.Reply"/>, a <see cref="ToolExecuted"/> in Marten's shape), so a run stored
    /// before the guest fields went carries <c>Reply.GuestVisible</c> and <c>Reply.Parts[n].WrittenWithoutGuest</c>. A redelivery of its call is
    /// answered from it, as the app reads it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_tool_run_stored_with_the_guest_fields_still_answers_its_redelivered_call(bool withTheGuestKeys)
    {
        var w = await WorldAsync();
        var id = ToolRun.IdFor(w.Turn, "c1");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new ToolRun
            {
                Id = id, Tool = "write_file", StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow,
                Reply = new ToolExecuted(w.Thread, w.Turn, 1, "c1", ToolOutcome.Succeeded, "An answer kept from before the guest flags went.",
                    $"room:{w.Room}", ["work"], [], false, [new PartOutput(w.Part, TurnPartKinds.File, 1, "File: old.txt", "{}")]),
            });
            await session.SaveChangesAsync();
        }
        string[][] guestPaths = [["Reply", "GuestVisible"], ["Reply", "Parts", "0", "WrittenWithoutGuest"]];
        if (withTheGuestKeys)
            foreach (var path in guestPaths)
                await SetKeyAsync("mt_doc_toolrun", id, path);
        foreach (var path in guestPaths)
            (await StoredAtAsync("mt_doc_toolrun", id, path)).ShouldBe(withTheGuestKeys ? "true" : null, string.Join('.', path));

        var again = await ExecutedAsync(new ExecuteTool(w.Thread, w.Turn, 1, new ToolCall("c1", "write_file", "{}"),
            new TurnContextWire(w.Org, w.Room, w.Thread, w.Owner, [w.Owner, w.Other], "jules", w.Turn), DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 210));

        (again.Outcome, again.Content).ShouldBe((ToolOutcome.Succeeded, "An answer kept from before the guest flags went."));
        again.Tags.ShouldBe(["work"]);
        again.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(w.Part);
        NoLongerHas(typeof(ToolExecuted), "GuestVisible");
        NoLongerHas(typeof(PartOutput), "WrittenWithoutGuest");
    }

    // ---- The world and the mechanics ------------------------------------------------------------------------------------------

    /// <summary>
    /// The family org: the owner (Jeff, an admin) and Other (Amanda, a member) in the shared room, one chat in it, and Outsider (Bob, a
    /// member) in no room. Turn, Summary and Part are fresh ids for the frozen files' slots.
    /// </summary>
    private sealed record World(Guid Org, Guid Room, Guid Thread, Guid Owner, Guid Other, Guid Outsider, Guid Turn, Guid Message, Guid Summary, string Part)
    {
        public string Fill(string json) => json
            .Replace(OrgSlot, Org.ToString()).Replace(RoomSlot, Room.ToString()).Replace(ThreadSlot, Thread.ToString())
            .Replace(OwnerSlot, Owner.ToString()).Replace(OtherSlot, Other.ToString()).Replace(TurnSlot, Turn.ToString())
            .Replace(MessageSlot, Message.ToString()).Replace(SummarySlot, Summary.ToString()).Replace(PartSlot, Part);
    }

    private async Task<World> WorldAsync()
    {
        var fam = await f.FamilyAsync();
        var bob = (await f.AddPersonAsync(fam.Jeff, "Bob")).PersonId;
        return new World(await f.OrgOfAsync(fam.Jeff), fam.G, fam.GThread, fam.Jeff, fam.Amanda, bob, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            ArtifactIds.New());
    }

    /// <summary>
    /// Appends the frozen file (its slots filled), or the control (the same with <paramref name="guestKeys"/> taken out), to the chat's stream
    /// as a raw row, as the old build wrote it: not a round trip through today's type. Checks the stored row holds the keys, set, or none of
    /// them. Returns the message id slot's value.
    /// </summary>
    private async Task<Guid> AppendFrozenAsync(World w, string file, string eventType, Type type, bool withTheGuestKeys, params string[] guestKeys)
    {
        var frozen = w.Fill(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "removed-guest-fields", file)));
        var node = JsonNode.Parse(frozen)!.AsObject();
        foreach (var key in guestKeys)
        {
            node[key].ShouldNotBeNull($"the frozen {file} holds {key}").GetValue<bool>().ShouldBeTrue();
            if (!withTheGuestKeys) node.Remove(key);
        }
        var data = withTheGuestKeys ? frozen : node.ToJsonString();

        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        var id = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            long version;
            await using (var next = new NpgsqlCommand($"update {schema}.mt_streams set version = version + 1 where id = @s returning version", connection, tx))
            {
                next.Parameters.AddWithValue("s", w.Thread);
                version = (long)(await next.ExecuteScalarAsync())!;
            }
            await using (var insert = new NpgsqlCommand(
                $"""
                 insert into {schema}.mt_events (seq_id, id, stream_id, version, data, type, timestamp, tenant_id, mt_dotnet_type)
                 values (nextval('{schema}.mt_events_sequence'), @id, @s, @v, @data::jsonb, @type, now(), '*DEFAULT*', @dotnet)
                 """, connection, tx))
            {
                insert.Parameters.AddWithValue("id", id);
                insert.Parameters.AddWithValue("s", w.Thread);
                insert.Parameters.AddWithValue("v", version);
                insert.Parameters.AddWithValue("data", data);
                insert.Parameters.AddWithValue("type", eventType);
                insert.Parameters.AddWithValue("dotnet", $"{type.FullName}, {type.Assembly.GetName().Name}");
                (await insert.ExecuteNonQueryAsync()).ShouldBe(1);
            }
            await tx.CommitAsync();
        }

        var stored = JsonNode.Parse(await ScalarAsync<string>($"select data::text from {schema}.mt_events where id = @id", ("id", id)))!.AsObject();
        foreach (var key in guestKeys)
            (stored[key]?.ToJsonString()).ShouldBe(withTheGuestKeys ? "true" : null, $"the stored event's {key}");
        return w.Message;
    }

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    /// <summary>A raw row runs no inline projection: a rebuild projects it, as one would after an upgrade.</summary>
    private async Task RebuildAsync<T>()
    {
        using var daemon = await f.Host.DocumentStore().BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync<T>(CancellationToken.None);
    }

    /// <summary>The prompt history's read for <paramref name="audience"/>, against the org as it is now.</summary>
    private async Task<ConversationContext> ContextAsync(Guid thread, params Guid[] audience)
    {
        await using var q = f.Query();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId((await q.LoadAsync<ConversationThread>(thread))!.OrgId), default);
        return await new MartenConversationReader(q).ReadContextAsync(new ThreadId(thread), audience.Select(p => new PersonId(p)).ToHashSet(), org, default);
    }

    /// <summary>The cards <paramref name="person"/> is shown, each as its call, its reason and what they may do.</summary>
    private async Task<List<string>> CardsAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/approvals"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return [.. json.RootElement.EnumerateArray().Select(c =>
            $"{c.GetProperty("callId").GetString()}|{c.GetProperty("reason").GetString()}|approve:{c.GetProperty("canApprove").GetBoolean()}|deny:{c.GetProperty("canDeny").GetBoolean()}")];
    }

    /// <summary>The file route's answer to <paramref name="person"/>: the status, and the body when it is 200.</summary>
    private async Task<string> FileAnswerAsync(Guid person, Guid thread, string id)
    {
        var r = await f.FetchAsync(person, thread, id);
        return r.Status() == 200 ? $"200 {await r.ReadAsTextAsync()}" : r.Status().ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem().ShouldBeOfType<ToolExecuted>();
    }

    private string Table(string table) => $"{f.Host.DocumentStore().Options.DatabaseSchemaName}.{table}";

    /// <summary>The table is in the schema, so the name each row writes to is not assumed.</summary>
    private async Task<bool> TableExistsAsync(string table) =>
        await ScalarAsync<long>("select count(*) from information_schema.tables where table_schema = @schema and table_name = @table",
            ("schema", f.Host.DocumentStore().Options.DatabaseSchemaName), ("table", table)) == 1;

    /// <summary>Sets the key at <paramref name="path"/> of the stored row to <c>true</c>, as the old type wrote it.</summary>
    private async Task SetKeyAsync(string table, object id, string[] path) =>
        (await ExecuteAsync($"update {Table(table)} set data = jsonb_set(data, @path, 'true'::jsonb) where id = @id", ("path", path), ("id", id))).ShouldBe(1);

    /// <summary>Merges <paramref name="old"/> into the stored row: the hand-kept document's old shape.</summary>
    private async Task MergeAsync(string table, object id, string old) =>
        (await ExecuteAsync($"update {Table(table)} set data = data || @old::jsonb where id = @id", ("old", old), ("id", id))).ShouldBe(1);

    /// <summary>The stored row's JSON at <paramref name="path"/>, as text; null when there is no such key.</summary>
    private Task<string?> StoredAtAsync(string table, object id, string[] path) =>
        ScalarAsync<string?>($"select (data #> @path)::text from {Table(table)} where id = @id", ("path", path), ("id", id));

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] args)
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    /// <summary>The type no longer has the member, so the stored key is one nothing reads.</summary>
    private static void NoLongerHas(Type type, string member) =>
        type.GetProperty(member).ShouldBeNull($"{type.Name}.{member} was removed with the guest role: the stored key is one this build does not read");
}
