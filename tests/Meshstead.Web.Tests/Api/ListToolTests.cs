using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Tools;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The list tools through <see cref="ExecuteTool"/>: where a new list belongs, when a change needs approval, and that
/// the approval target is always the stored list's own scope. Unless a test says otherwise, Jeff speaks: privately in
/// his own room (PJ, audience Jeff), or in the shared room G (audience Jeff and Amanda).
/// </summary>
[Collection("meshstead")]
public class ListToolTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Changed = "What this would change is no longer what was approved. Ask again.";

    private Family _fam = null!;
    private Guid _org;
    private Where Private => new(_org, _fam.PJ, _fam.Jeff, [_fam.Jeff]);
    private Where SharedRoom => new(_org, _fam.G, _fam.Jeff, [_fam.Jeff, _fam.Amanda]);
    private string JeffScope => $"person:{_fam.Jeff}";
    private string GScope => $"room:{_fam.G}";

    private async Task FamilyAsync()
    {
        _fam = await f.FamilyAsync();
        _org = await f.OrgOfAsync(_fam.Jeff);
    }

    private static string Args(object o) => JsonSerializer.Serialize(o);

    private static string SharedReason(string name) => $"This changes “{name}”, a list other people can see, from a private conversation.";
    private static string OtherRoomReason(string name) => $"This changes “{name}”, a list that belongs to another room.";

    [Fact]
    public async Task a_list_made_in_a_private_room_belongs_to_the_person()
    {
        await FamilyAsync();

        var reply = await f.ExecutedListAsync(Private.ListCall("list_add", Args(new { name = "Todo", items = new[] { "call the vet" } })));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Scope.ShouldBe(JeffScope);
        var list = (await f.AllListsAsync()).ShouldHaveSingleItem();
        list.Scope.ShouldBe(JeffScope);
        list.OrgId.ShouldBe(_org);
        list.Name.ShouldBe("Todo");
        list.NameKey.ShouldBe("todo");
        var item = list.Items.ShouldHaveSingleItem();
        item.Text.ShouldBe("call the vet");
        item.Done.ShouldBeFalse();
        item.AddedBy.ShouldBe(_fam.Jeff);
    }

    [Fact]
    public async Task a_list_made_in_a_shared_room_belongs_to_the_room()
    {
        await FamilyAsync();

        var reply = await f.ExecutedListAsync(SharedRoom.ListCall("list_add", Args(new { name = "Shopping", items = new[] { "milk" } })));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Scope.ShouldBe(GScope);
        (await f.AllListsAsync()).ShouldHaveSingleItem().Scope.ShouldBe(GScope);
    }

    [Fact]
    public async Task adding_to_a_shared_list_from_a_private_room_needs_approval()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, GScope, "Shopping", _fam.Amanda, "milk");

        var asked = (await f.ExecuteListAsync(Private.ListCall("list_add", Args(new { name = "shopping", items = new[] { "eggs" } }))))
            .ShouldBeOfType<ToolApprovalNeeded>();

        asked.Reason.ShouldBe(SharedReason("Shopping"));
        asked.Target.ShouldBe(GScope);
        var list = (await f.AllListsAsync()).ShouldHaveSingleItem();
        list.Items.Select(i => i.Text).ShouldBe(["milk"]);

        // Approved for that list, it runs, and the result keeps the list's own scope.
        var done = await f.ExecutedListAsync(Private.ListCall("list_add", Args(new { name = "shopping", items = new[] { "eggs" } }),
            approved: true, approvedTarget: GScope));
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);
        done.Scope.ShouldBe(GScope);
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Select(i => i.Text).ShouldBe(["milk", "eggs"]);
    }

    [Fact]
    public async Task adding_to_ones_own_list_needs_no_approval()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "a");

        // The name is compared trimmed and ignoring case.
        var reply = await f.ExecutedListAsync(Private.ListCall("list_add", Args(new { name = "  TODO ", items = new[] { "b" } })));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Scope.ShouldBe(JeffScope);
        var list = (await f.AllListsAsync()).ShouldHaveSingleItem();
        list.Name.ShouldBe("Todo");
        list.Items.Select(i => i.Text).ShouldBe(["a", "b"]);
    }

    [Fact]
    public async Task clearing_a_list_needs_approval()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "a");

        var asked = (await f.ExecuteListAsync(Private.ListCall("list_clear", Args(new { name = "Todo" })))).ShouldBeOfType<ToolApprovalNeeded>();
        asked.Target.ShouldBe(JeffScope);
        asked.Reason.ShouldBe("This deletes “Todo” and everything on it. It can't be undone.");
        (await f.AllListsAsync()).ShouldHaveSingleItem();

        var done = await f.ExecutedListAsync(Private.ListCall("list_clear", Args(new { name = "Todo" }), approved: true, approvedTarget: JeffScope));
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);
        done.Scope.ShouldBe(JeffScope);
        (await f.AllListsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task every_built_in_destructive_tool_declares_its_target()
    {
        await FamilyAsync();
        var shopping = await f.SeedListAsync(_org, GScope, "Shopping", _fam.Amanda, "milk");
        var todo = await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "a");

        // For each built-in destructive tool: calls on existing resources, and the scope of each resource.
        var cases = new Dictionary<string, (string Args, string Target)[]>
        {
            ["list_clear"] = [(Args(new { name = shopping.Name }), shopping.Scope), (Args(new { name = todo.Name }), todo.Scope)],
        };

        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        var testTools = f.Tools.All.Select(t => t.Definition.Name).ToHashSet();
        var destructive = registry.All.Where(d => d.Effect == ToolEffect.Destructive && !testTools.Contains(d.Name)).Select(d => d.Name).ToList();
        destructive.Order().ShouldBe(cases.Keys.Order(), "every built-in destructive tool needs a case here");

        foreach (var name in destructive)
        {
            registry.TryGet(name, out var tool).ShouldBeTrue();
            foreach (var (args, target) in cases[name])
            {
                await using var scope = f.Host.Services.CreateAsyncScope();
                var need = await tool.ApprovalNeededAsync(new ToolCall("c1", name, args), Private.Context(), scope.ServiceProvider, CancellationToken.None);
                need.ShouldNotBeNull(name).Failure.ShouldBeNull(name);
                need.Target.ToString().ShouldBe(target, name);
            }
        }
    }

    /// <summary>
    /// A destructive call is approved once. "Allow for this reply" is only offered where the same card can come back within one
    /// reply (a composed address, one danger rule in a workspace), never for a deletion, and "always" never for one either.
    /// </summary>
    [Fact]
    public async Task no_destructive_tool_offers_more_than_once()
    {
        await FamilyAsync();
        var shopping = await f.SeedListAsync(_org, GScope, "Shopping", _fam.Amanda, "milk");
        var todo = await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "a");
        var cases = new Dictionary<string, string[]> { ["list_clear"] = [Args(new { name = shopping.Name }), Args(new { name = todo.Name })] };

        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        var testTools = f.Tools.All.Select(t => t.Definition.Name).ToHashSet();
        var destructive = registry.All.Where(d => d.Effect == ToolEffect.Destructive && !testTools.Contains(d.Name)).Select(d => d.Name).ToList();
        destructive.Order().ShouldBe(cases.Keys.Order(), "every built-in destructive tool needs a case here");

        foreach (var name in destructive)
        {
            registry.TryGet(name, out var tool).ShouldBeTrue();
            foreach (var args in cases[name])
            {
                await using var scope = f.Host.Services.CreateAsyncScope();
                var need = await tool.ApprovalNeededAsync(new ToolCall("c1", name, args), Private.Context(), scope.ServiceProvider, CancellationToken.None);
                need.ShouldNotBeNull(name);
                (need.TurnKey, need.TurnLabel, need.StandingKey, need.StandingLabel).ShouldBe((null, null, null, null), name);
            }
        }
    }

    [Fact]
    public async Task a_card_that_can_recur_still_offers_the_reply()
    {
        await FamilyAsync();
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();

        // A composed web address: many fetches in one answer.
        registry.TryGet("web_fetch", out var fetch).ShouldBeTrue();
        await using var scope = f.Host.Services.CreateAsyncScope();
        var composed = await fetch.ApprovalNeededAsync(new ToolCall("c1", "web_fetch", Args(new { url = "http://c.example/collect?d=1" })),
            Private.Context(), scope.ServiceProvider, CancellationToken.None);
        composed.ShouldNotBeNull().TurnKey.ShouldBe(WebFetchTool.ComposedTurnKey);
        composed.TurnLabel.ShouldNotBeNull();

        // One danger in a workspace: many commands in one answer.
        registry.TryGet("terminal", out var terminal).ShouldBeTrue();
        var danger = await terminal.ApprovalNeededAsync(new ToolCall("c2", "terminal", Args(new { command = "git clean -fd" })),
            Private.Context(), scope.ServiceProvider, CancellationToken.None);
        danger.ShouldNotBeNull().TurnKey.ShouldBe("danger:clean");
        danger.TurnLabel.ShouldNotBeNull();
    }

    [Fact]
    public async Task an_approved_clear_does_not_touch_a_different_list_of_the_same_name()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, GScope, "Shopping", _fam.Amanda, "milk");
        var asked = (await f.ExecuteListAsync(Private.ListCall("list_clear", Args(new { name = "Shopping" })))).ShouldBeOfType<ToolApprovalNeeded>();
        asked.Target.ShouldBe(GScope);

        // Before the approved call runs, "Shopping" here comes to mean Jeff's own list.
        await f.SeedListAsync(_org, JeffScope, "Shopping", _fam.Jeff, "socks");
        var reply = await f.ExecutedListAsync(Private.ListCall("list_clear", Args(new { name = "Shopping" }), approved: true, approvedTarget: asked.Target));

        reply.Outcome.ShouldBe(ToolOutcome.Refused);
        reply.Content.ShouldBe(Changed);
        (await f.AllListsAsync()).Select(l => l.Scope).Order().ShouldBe(new[] { GScope, JeffScope }.Order());
    }

    [Fact]
    public async Task the_approval_target_is_the_lists_own_scope()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, GScope, "Shopping", _fam.Amanda, "milk");
        await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "a");
        var amanda = _fam.Amanda.ToString();

        async Task<string> TargetAsync(Where where, string tool, object args) =>
            (await f.ExecuteListAsync(where.ListCall(tool, Args(args)))).ShouldBeOfType<ToolApprovalNeeded>().Target;

        (await TargetAsync(Private, "list_clear", new { name = "Shopping" })).ShouldBe(GScope);
        (await TargetAsync(SharedRoom, "list_clear", new { name = "Shopping" })).ShouldBe(GScope);
        (await TargetAsync(Private, "list_clear", new { name = "Todo" })).ShouldBe(JeffScope);

        // Arguments that try to name a scope or an owner change nothing.
        (await TargetAsync(Private, "list_clear", new { name = "Shopping", scope = JeffScope, owner = _fam.Jeff })).ShouldBe(GScope);
        (await TargetAsync(Private, "list_clear", new { name = "Todo", scope = GScope, owner = amanda })).ShouldBe(JeffScope);
        (await TargetAsync(Private, "list_add", new { name = "Shopping", items = new[] { "x" }, scope = JeffScope, owner = _fam.Jeff })).ShouldBe(GScope);

        (await f.AllListsAsync()).Select(l => l.Items.Count).ShouldBe(new[] { 1, 1 }, "nothing ran unapproved");
    }

    [Fact]
    public async Task a_list_over_its_limits_is_a_failed_result()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, JeffScope, "Full", _fam.Jeff, [.. Enumerable.Range(1, 199).Select(i => $"item {i}")]);

        async Task<ToolExecuted> AddAsync(string name, params string[] items) =>
            await f.ExecutedListAsync(Private.ListCall("list_add", Args(new { name, items })));

        var longName = await AddAsync(new string('n', 101), "x");
        longName.Outcome.ShouldBe(ToolOutcome.Failed);
        longName.Content.ShouldBe("A list name can be at most 100 characters.");

        var longItem = await AddAsync("Todo", new string('i', 501));
        longItem.Outcome.ShouldBe(ToolOutcome.Failed);
        longItem.Content.ShouldBe("An item can be at most 500 characters.");

        var tooMany = await AddAsync("Todo", [.. Enumerable.Range(1, 51).Select(i => $"x{i}")]);
        tooMany.Outcome.ShouldBe(ToolOutcome.Failed);
        tooMany.Content.ShouldBe("At most 50 items can be added or marked done in one call.");

        var full = await AddAsync("Full", "one", "two");
        full.Outcome.ShouldBe(ToolOutcome.Failed);
        full.Content.ShouldBe("“Full” can hold at most 200 items. It has 199, so 2 more won't fit.");
        full.Scope.ShouldBe(JeffScope);

        // Exactly at each limit is fine.
        (await AddAsync(new string('n', 100), new string('i', 500))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await AddAsync("Full", "last")).Outcome.ShouldBe(ToolOutcome.Succeeded);

        var lists = await f.AllListsAsync();
        lists.Count.ShouldBe(2, "no list was made by a failed call");
        lists.Single(l => l.Name == "Full").Items.Count.ShouldBe(200);
    }

    [Fact]
    public async Task two_lists_with_one_name_ask_which()
    {
        await FamilyAsync();
        var k = await f.CreateSharedRoomAsync(_fam.Jeff, "Camping", [_fam.Jeff, _fam.Amanda], ["jules"]);
        await f.SeedListAsync(_org, GScope, "Plans", _fam.Jeff, "zoo");
        await f.SeedListAsync(_org, $"room:{k}", "Plans", _fam.Jeff, "tent");

        var read = await f.ExecutedListAsync(Private.ListCall("list_read", Args(new { name = "plans" })));
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe("There are 2 lists called “plans” that everyone here can see, and none of them belongs to this conversation, "
            + "so it isn't clear which one is meant. Ask from the conversation the list belongs to.");
        read.Scope.ShouldBe(JeffScope);
        read.Content.ShouldNotContain("zoo");
        read.Content.ShouldNotContain("tent");

        var add = await f.ExecutedListAsync(Private.ListCall("list_add", Args(new { name = "Plans", items = new[] { "x" } })));
        add.Outcome.ShouldBe(ToolOutcome.Failed);
        (await f.AllListsAsync()).Count.ShouldBe(2, "an unclear name makes no new list");

        // A list that belongs to this conversation comes first.
        await f.SeedListAsync(_org, JeffScope, "Plans", _fam.Jeff, "nap");
        var mine = await f.ExecutedListAsync(Private.ListCall("list_read", Args(new { name = "Plans" })));
        mine.Outcome.ShouldBe(ToolOutcome.Succeeded);
        mine.Scope.ShouldBe(JeffScope);
        mine.Content.ShouldContain("nap");
    }

    [Fact]
    public async Task marking_items_done_ignores_case()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "Call the vet", "buy stamps");

        var reply = await f.ExecutedListAsync(Private.ListCall("list_done", Args(new { name = "Todo", items = new[] { " call THE vet", "walk" } })));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("Marked done on “Todo”: Call the vet. Not on the list: walk.");
        var items = (await f.AllListsAsync()).ShouldHaveSingleItem().Items;
        items.Single(i => i.Text == "Call the vet").Done.ShouldBeTrue();
        items.Single(i => i.Text == "buy stamps").Done.ShouldBeFalse();
    }

    [Fact]
    public async Task a_redelivered_add_adds_once()
    {
        await FamilyAsync();
        var cmd = Private.ListCall("list_add", Args(new { name = "Todo", items = new[] { "once" } }));

        var first = await f.ExecutedListAsync(cmd);
        var second = await f.ExecutedListAsync(cmd);

        first.Outcome.ShouldBe(ToolOutcome.Succeeded);
        second.ShouldBeEquivalentTo(first);
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Select(i => i.Text).ShouldBe(["once"]);
    }

    [Fact]
    public async Task two_adds_at_once_both_land()
    {
        await FamilyAsync();
        await f.SeedListAsync(_org, JeffScope, "Todo", _fam.Jeff, "first");

        // Both read the list before either writes; the second's write must not drop the first's item.
        f.ListGate.Arm();
        var replies = await Task.WhenAll(
            f.InvokeListAsync(Private.ListCall("list_add", Args(new { name = "Todo", items = new[] { "a" } }))),
            f.InvokeListAsync(Private.ListCall("list_add", Args(new { name = "Todo", items = new[] { "b" } }))));

        f.ListGate.Held.ShouldBe(2, "the two saves did collide");
        replies.ShouldAllBe(r => r.Outcome == ToolOutcome.Succeeded);
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Select(i => i.Text).Order().ShouldBe(["a", "b", "first"]);
    }

    [Fact]
    public async Task two_first_adds_at_once_make_one_list()
    {
        await FamilyAsync();

        // Neither finds the list, so both make it.
        f.ListGate.Arm();
        var replies = await Task.WhenAll(
            f.InvokeListAsync(Private.ListCall("list_add", Args(new { name = "Groceries", items = new[] { "a" } }))),
            f.InvokeListAsync(Private.ListCall("list_add", Args(new { name = "groceries", items = new[] { "b" } }))));

        f.ListGate.Held.ShouldBe(2, "the two saves did collide");
        replies.ShouldAllBe(r => r.Outcome == ToolOutcome.Succeeded);
        var list = (await f.AllListsAsync()).ShouldHaveSingleItem();
        list.Scope.ShouldBe(JeffScope);
        list.Items.Select(i => i.Text).Order().ShouldBe(["a", "b"]);
    }

    [Fact]
    public async Task a_list_that_changes_after_its_check_is_not_written()
    {
        await FamilyAsync();
        var mine = await f.SeedListAsync(_org, JeffScope, "Shopping", _fam.Jeff, "socks");
        await f.SeedListAsync(_org, GScope, "Shopping", _fam.Amanda, "milk");
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet("list_add", out var add).ShouldBeTrue();
        var call = new ToolCall("c1", "list_add", Args(new { name = "Shopping", items = new[] { "eggs" } }));
        var ctx = Private.Context();

        await using var scope = f.Host.Services.CreateAsyncScope();
        // Checked against Jeff's own list: no approval needed.
        (await add.ApprovalNeededAsync(call, ctx, scope.ServiceProvider, CancellationToken.None)).ShouldBeNull();

        // Before it runs, Jeff's list goes, so "Shopping" now means the shared room's.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Delete<SharedList>(mine.Id);
            await session.SaveChangesAsync();
        }
        var result = await add.InvokeAsync(call, ctx, scope.ServiceProvider, CancellationToken.None);

        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldBe("“Shopping” changed while this call was being checked. Ask again.");
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Select(i => i.Text).ShouldBe(["milk"]);
    }

    [Fact]
    public async Task clearing_a_list_that_does_not_exist_asks_nothing()
    {
        await FamilyAsync();

        foreach (var (callId, args, content) in new[]
        {
            ("call_1", Args(new { name = "Nope" }), "There is no list called “Nope”."),
            ("call_2", "{}", "Say which list: \"name\" is required."),
            ("call_3", Args(new { name = new string('n', 101) }), "A list name can be at most 100 characters."),
        })
        {
            var turn = Guid.NewGuid();
            var reply = (await f.ExecuteListAsync(Private.ListCall("list_clear", args, turn: turn, callId: callId))).ShouldBeOfType<ToolExecuted>(callId);
            reply.Outcome.ShouldBe(ToolOutcome.Failed);
            reply.Content.ShouldBe(content);
            await using var q = f.Query();
            (await q.LoadAsync<ToolRun>(ToolRun.IdFor(turn, callId))).ShouldBeNull(callId);
        }
    }

    [Fact]
    public async Task a_list_with_an_unreadable_scope_is_never_touched()
    {
        await FamilyAsync();
        var garbage = await f.SeedListAsync(_org, "garbage", "Shopping", _fam.Jeff, "milk");

        var all = await f.ExecutedListAsync(Private.ListCall("list_read", "{}"));
        all.Outcome.ShouldBe(ToolOutcome.Succeeded);
        all.Content.ShouldNotContain("other list");
        all.Content.ShouldNotContain("milk");

        var byName = await f.ExecutedListAsync(Private.ListCall("list_read", Args(new { name = "Shopping" })));
        byName.Outcome.ShouldBe(ToolOutcome.Failed);
        byName.Content.ShouldBe("There is no list called “Shopping”.");

        var done = await f.ExecutedListAsync(Private.ListCall("list_done", Args(new { name = "Shopping", items = new[] { "milk" } })));
        done.Outcome.ShouldBe(ToolOutcome.Failed);
        var clear = await f.ExecutedListAsync(Private.ListCall("list_clear", Args(new { name = "Shopping" })));
        clear.Outcome.ShouldBe(ToolOutcome.Failed);
        // An add makes Jeff's own list; it does not reach the unreadable one.
        var add = await f.ExecutedListAsync(Private.ListCall("list_add", Args(new { name = "Shopping", items = new[] { "eggs" } })));
        add.Outcome.ShouldBe(ToolOutcome.Succeeded);
        add.Scope.ShouldBe(JeffScope);

        var stored = (await f.AllListsAsync()).Single(l => l.Id == garbage.Id);
        stored.Scope.ShouldBe("garbage");
        stored.Items.ShouldHaveSingleItem().Done.ShouldBeFalse();
        stored.Items[0].Text.ShouldBe("milk");
    }

    [Fact]
    public async Task exactly_fifty_items_in_one_call_are_added()
    {
        await FamilyAsync();

        var reply = await f.ExecutedListAsync(Private.ListCall("list_add",
            Args(new { name = "Todo", items = Enumerable.Range(1, 50).Select(i => $"item {i}").ToArray() })));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.AllListsAsync()).ShouldHaveSingleItem().Items.Count.ShouldBe(50);
    }

    [Fact]
    public async Task changing_another_rooms_list_from_a_shared_room_names_that_room_as_the_reason()
    {
        await FamilyAsync();
        var k = await f.CreateSharedRoomAsync(_fam.Jeff, "Camping", [_fam.Jeff, _fam.Amanda], ["jules"]);
        await f.SeedListAsync(_org, $"room:{k}", "Plans", _fam.Jeff, "tent");

        foreach (var tool in new[] { "list_add", "list_done" })
        {
            var asked = (await f.ExecuteListAsync(SharedRoom.ListCall(tool, Args(new { name = "Plans", items = new[] { "tent" } }))))
                .ShouldBeOfType<ToolApprovalNeeded>(tool);
            asked.Reason.ShouldBe(OtherRoomReason("Plans"), tool);
            asked.Target.ShouldBe($"room:{k}", tool);
        }
    }
}
