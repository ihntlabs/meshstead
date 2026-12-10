using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Wolverine.Http;
using static Meshstead.Web.Tests.Rooms.DecisionTestData;

namespace Meshstead.Web.Tests.Rooms;

/// <summary>
/// The decisions of a thread endpoint (start, hide, unhide, post, and the chat delete's asked-again branch), called as plain
/// functions: no host and no database. What Wolverine does with them is pinned through the host in the <c>Api</c> tests.
/// </summary>
public class ThreadEndpointDecisionTests
{
    [Theory]
    [InlineData(null, StartThreadEndpoint.DefaultTitle)]
    [InlineData("", StartThreadEndpoint.DefaultTitle)]
    [InlineData("   ", StartThreadEndpoint.DefaultTitle)]
    [InlineData("  Plan the trip  ", "Plan the trip")]
    [InlineData("Plan the trip", "Plan the trip")]
    public void starting_a_thread_defaults_and_trims_the_title(string? asked, string expected)
    {
        var owner = Owner();
        var caller = MemberOf(owner);
        var room = SharedRoom(owner, owner.Id, caller.Id);

        var (created, start) = StartThreadEndpoint.Post(new StartThread(asked), room, caller);

        // A CreationResponse: Wolverine answers 201 and writes its Url as the Location.
        created.Url.ShouldBe($"/api/threads/{created.ThreadId}");
        created.ThreadId.ShouldNotBe(Guid.Empty);
        start.StreamId.ShouldBe(created.ThreadId, "the response names the chat that is started");
        var started = start.Events.ShouldHaveSingleItem().ShouldBeOfType<ThreadStarted>();
        // Started by the caller, who is not the room's owner.
        (started.ThreadId, started.RoomId, started.OrgId, started.Title, started.StartedBy)
            .ShouldBe((created.ThreadId, room.Id, room.OrgId, expected, caller.Id));
        started.StartedBy.ShouldNotBe(owner.Id);
    }

    [Fact]
    public void every_chat_started_has_its_own_id()
    {
        var owner = Owner();
        var room = SharedRoom(owner, owner.Id);

        var first = StartThreadEndpoint.Post(new StartThread("a"), room, owner).Item2;
        var second = StartThreadEndpoint.Post(new StartThread("a"), room, owner).Item2;

        first.StreamId.ShouldNotBe(second.StreamId);
    }

    [Fact]
    public void a_long_title_is_a_400_after_the_archive_check()
    {
        var owner = Owner();
        var live = SharedRoom(owner, owner.Id);
        var archived = SharedRoom(owner, owner.Id);
        archived.ArchivedAt = Now;
        var tooLong = new StartThread(new string('t', Meshstead.Web.Chat.Messages.MaxTitleLength + 1));

        var refusedLong = StartThreadEndpoint.Validate(tooLong, live);
        refusedLong.Status.ShouldBe(400);
        refusedLong.Title.ShouldBe(StartThreadEndpoint.TitleLengthTitle);

        // Both faults: the archived 409 comes first.
        var both = StartThreadEndpoint.Validate(tooLong, archived);
        both.Status.ShouldBe(409);
        both.Title.ShouldBe(RoomAccess.ArchivedTitle);

        // The archived room alone is refused too, and a good title in a live room is not.
        StartThreadEndpoint.Validate(new StartThread("Fine"), archived).Status.ShouldBe(409);
        StartThreadEndpoint.Validate(new StartThread("Fine"), live).ShouldBeSameAs(WolverineContinue.NoProblems);
    }

    public static TheoryData<string> GoodTitles() =>
    [
        "", "   ",
        new string('t', Meshstead.Web.Chat.Messages.MaxTitleLength),
        "  " + new string('t', Meshstead.Web.Chat.Messages.MaxTitleLength) + "  ", // only that long once trimmed
    ];

    /// <summary>Includes a title of exactly the longest length, and one that is only that long once trimmed.</summary>
    [Theory]
    [MemberData(nameof(GoodTitles))]
    public void a_title_within_the_limit_continues(string title) =>
        StartThreadEndpoint.Validate(new StartThread(title), SharedRoom(Owner())).ShouldBeSameAs(WolverineContinue.NoProblems);

    [Fact]
    public void hiding_stores_the_persons_record_for_that_thread()
    {
        var owner = Owner();
        var caller = MemberOf(owner);
        var other = MemberOf(owner);
        var thread = Guid.NewGuid();

        var stored = HideThreadEndpoint.Put(thread, caller, new FixedClock()).Entity;

        (stored.Id, stored.PersonId, stored.ThreadId, stored.At).ShouldBe((HiddenThread.IdFor(caller.Id, thread), caller.Id, thread, Now));
        // One record per person and chat: another person's, or another chat's, is a different record.
        stored.Id.ShouldNotBe(HideThreadEndpoint.Put(thread, other, new FixedClock()).Entity.Id);
        stored.Id.ShouldNotBe(HideThreadEndpoint.Put(Guid.NewGuid(), caller, new FixedClock()).Entity.Id);
    }

    [Fact]
    public void unhiding_deletes_the_persons_record_for_that_thread()
    {
        var owner = Owner();
        var caller = MemberOf(owner);
        var other = MemberOf(owner);
        var thread = Guid.NewGuid();

        var deleted = UnhideThreadEndpoint.Delete(thread, caller).Entity;

        deleted.Id.ShouldBe(HiddenThread.IdFor(caller.Id, thread));
        deleted.Id.ShouldNotBe(UnhideThreadEndpoint.Delete(thread, other).Entity.Id, "another person's record stays");
        deleted.Id.ShouldNotBe(UnhideThreadEndpoint.Delete(Guid.NewGuid(), caller).Entity.Id, "another chat's record stays");
    }

    [Fact]
    public void a_post_to_an_archived_room_is_refused_before_its_text_is_checked()
    {
        var owner = Owner();
        var live = SharedRoom(owner, owner.Id);
        var archived = SharedRoom(owner, owner.Id);
        archived.ArchivedAt = Now;

        var artifacts = new Meshstead.Artifacts.ArtifactSettings();
        // Whatever the text (empty, missing, too long, or fine), an archived room answers 409 and says nothing of the text.
        foreach (var text in new string?[] { "", null, new string('m', Meshstead.Web.Chat.Messages.MaxLength + 1), "Fine" })
        {
            var refused = PostMessageEndpoint.Validate(new PostMessage(text), archived, artifacts);
            refused.Status.ShouldBe(409);
            refused.Title.ShouldBe(RoomAccess.ArchivedTitle);
        }

        // In a live room it is the text that is refused, with the 400.
        foreach (var text in new string?[] { "", null, new string('m', Meshstead.Web.Chat.Messages.MaxLength + 1) })
        {
            var refused = PostMessageEndpoint.Validate(new PostMessage(text), live, artifacts);
            refused.Status.ShouldBe(400);
            refused.Title.ShouldBe(PostMessageEndpoint.TextTitle);
        }
    }

    [Theory]
    [InlineData("a")]
    [InlineData(" ")] // blank is still text: only empty is refused
    [InlineData("hello there")]
    public void a_short_or_blank_message_continues(string text) =>
        PostMessageEndpoint.Validate(new PostMessage(text), SharedRoom(Owner()), new Meshstead.Artifacts.ArtifactSettings()).ShouldBeSameAs(WolverineContinue.NoProblems);

    [Fact]
    public void a_message_of_exactly_the_longest_length_continues_and_one_more_is_a_400()
    {
        var room = SharedRoom(Owner());
        var artifacts = new Meshstead.Artifacts.ArtifactSettings();

        PostMessageEndpoint.Validate(new PostMessage(new string('m', Meshstead.Web.Chat.Messages.MaxLength)), room, artifacts).ShouldBeSameAs(WolverineContinue.NoProblems);
        PostMessageEndpoint.Validate(new PostMessage(new string('m', Meshstead.Web.Chat.Messages.MaxLength + 1)), room, artifacts).Status.ShouldBe(400);
    }

    /// <summary>A minute past the erase's retry budget, as the clock reads now.</summary>
    private static readonly DateTimeOffset RequestedPastTheBudget = Now - DeletionAnswer.ResendAfter - TimeSpan.FromMinutes(1);

    private static ThreadDeletion Deletion(Person asker, DateTimeOffset? completedAt, DateTimeOffset? requestedAt = null, DateTimeOffset? resentAt = null) => new()
    {
        Id = Guid.NewGuid(), OrgId = asker.OrgId, RoomId = Guid.NewGuid(), RequestedBy = asker.Id, RequestedAt = requestedAt ?? RequestedPastTheBudget,
        CompletedAt = completedAt, ResentAt = resentAt,
    };

    /// <summary>
    /// The chat delete's asked-again branch decides before it touches the session or the lock (the session is null here: reaching it
    /// would throw; what it writes is returned, for Wolverine to execute). Past the retry budget, it answers 202 with the record as it
    /// stands to the person who asked and to an admin of its org when the chat's room is a shared one, and 404 to anyone else (an admin
    /// when the room was private or no longer loads), and sends the erase again, with when, only to them, and only while it is unfinished.
    /// </summary>
    [Theory]
    [InlineData("the asker", false, 202, true)]
    [InlineData("the asker", true, 202, false)]
    [InlineData("an admin of the org", false, 202, true)]
    [InlineData("an admin of the org", true, 202, false)]
    [InlineData("another member of the org", false, 404, false)]
    [InlineData("another member of the org", true, 404, false)]
    [InlineData("an admin of the org, its room private", false, 404, false)]
    [InlineData("an admin of the org, its room private", true, 404, false)]
    [InlineData("an admin of the org, its room gone", false, 404, false)]
    [InlineData("an admin of the org, its room gone", true, 404, false)]
    [InlineData("the asker, its room gone", false, 202, true)]
    [InlineData("an admin of another org", false, 404, false)]
    [InlineData("an admin of another org", true, 404, false)]
    public async Task a_delete_asked_again_answers_only_who_may_hear(string who, bool finished, int status, bool sendsTheEraseAgain)
    {
        var owner = Owner();
        var asker = MemberOf(owner);
        var asked = Deletion(asker, finished ? Now : null);
        var caller = who switch
        {
            "the asker" or "the asker, its room gone" => asker,
            "an admin of the org" or "an admin of the org, its room private" or "an admin of the org, its room gone" => AdminOf(owner),
            "another member of the org" => MemberOf(owner),
            _ => new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Role = OrgRole.Admin },
        };
        var room = who switch
        {
            "an admin of the org, its room private" => new Room { Id = asked.RoomId, OrgId = owner.OrgId, Kind = RoomKind.Private, People = [asker.Id] },
            "an admin of the org, its room gone" or "the asker, its room gone" => null,
            _ => SharedRoom(owner, asker.Id),
        };

        var (answer, sent, resent) = await DeleteThreadEndpoint.Delete(asked.Id, new ThreadDeleteAsk(asked, room), caller, null!, null!, new FixedClock(), CancellationToken.None);

        if (status == 202)
        {
            var accepted = answer.ShouldBeOfType<Accepted<ThreadDeletionView>>();
            accepted.Value.ShouldBe(new ThreadDeletionView(asked.Id, asked.RequestedAt, asked.CompletedAt), "the record as it stands");
        }
        else
        {
            // The shared refusal bytes: the same fixed problem a Load's 404 writes (Refusals.NotFound), not an empty body.
            var refused = answer.ShouldBeOfType<ProblemHttpResult>();
            refused.StatusCode.ShouldBe(404);
            refused.ProblemDetails.Title.ShouldBe("Not Found", "nothing but the RFC defaults, the same for every request (the wire bytes are pinned in ThreadCloseTests)");
        }
        if (sendsTheEraseAgain)
        {
            sent.ShouldHaveSingleItem().ShouldBe(new DeleteThread(asked.Id));
            resent.ShouldBe(new ThreadEraseResent(asked.Id, Now), "when it was sent, in the same commit");
        }
        else
        {
            sent.ShouldBeEmpty();
            resent.ShouldBeNull();
        }
    }

    public static TheoryData<string, DateTimeOffset, DateTimeOffset?, bool> ResendTimes() => new()
    {
        { "just asked", Now.AddMinutes(-5), null, false },
        { "asked exactly the budget ago", Now - DeletionAnswer.ResendAfter, null, false },
        { "asked just past the budget ago", Now - DeletionAnswer.ResendAfter - TimeSpan.FromTicks(1), null, true },
        { "asked long ago, sent again just now", Now.AddDays(-5), Now.AddMinutes(-5), false },
        { "asked long ago, sent again exactly the budget ago", Now.AddDays(-5), Now - DeletionAnswer.ResendAfter, false },
        { "asked long ago, sent again past the budget ago", Now.AddDays(-5), Now - DeletionAnswer.ResendAfter - TimeSpan.FromMinutes(1), true },
    };

    /// <summary>
    /// The asker of an unfinished erase is sent nothing again inside the budget, which runs from the last re-send when there was
    /// one and from the first ask when there was not; past it, the erase and when it was sent. The answer is the record either way.
    /// </summary>
    [Theory]
    [MemberData(nameof(ResendTimes))]
    public async Task a_delete_asked_again_sends_the_erase_again_only_past_the_retry_budget(string when, DateTimeOffset requestedAt, DateTimeOffset? resentAt,
        bool sendsTheEraseAgain)
    {
        var asker = MemberOf(Owner());
        var asked = Deletion(asker, null, requestedAt, resentAt);

        var (answer, sent, resent) = await DeleteThreadEndpoint.Delete(asked.Id, new ThreadDeleteAsk(asked, null), asker, null!, null!, new FixedClock(), CancellationToken.None);

        answer.ShouldBeOfType<Accepted<ThreadDeletionView>>().Value.ShouldBe(new ThreadDeletionView(asked.Id, requestedAt, null), when);
        if (sendsTheEraseAgain)
        {
            sent.ShouldHaveSingleItem().ShouldBe(new DeleteThread(asked.Id), when);
            resent.ShouldBe(new ThreadEraseResent(asked.Id, Now), when);
        }
        else
        {
            sent.ShouldBeEmpty(when);
            resent.ShouldBeNull(when);
        }
        asked.ResentAt.ShouldBe(resentAt, "the record read is not changed: only the returned write is");
    }

    [Fact]
    public void asking_to_clear_the_workspace_of_a_chat_in_a_shared_room_is_a_400_before_the_lock_is_asked_for()
    {
        var owner = Owner();
        var shared = SharedRoom(owner, owner.Id);
        var mine = new Room { Id = Guid.NewGuid(), OrgId = owner.OrgId, Kind = RoomKind.Private, People = [owner.Id] };

        // A Validate, after the gate and before the method: the session and the clock are never in reach of this refusal.
        var refused = DeleteThreadEndpoint.Validate(Guid.NewGuid(), new ThreadDeleteAsk(null, shared), clearWorkspace: true);
        refused.ShouldNotBeSameAs(WolverineContinue.NoProblems);
        refused.Status.ShouldBe(400);
        refused.Title.ShouldBe(DeleteThreadEndpoint.WorkspaceGoesWithRoomTitle);

        // Controls: not asked, a private room (the one place a chat's delete clears the workspace), and a delete asked for again (answered
        // as it was, never refused here).
        DeleteThreadEndpoint.Validate(Guid.NewGuid(), new ThreadDeleteAsk(null, shared), clearWorkspace: false).ShouldBeSameAs(WolverineContinue.NoProblems);
        DeleteThreadEndpoint.Validate(Guid.NewGuid(), new ThreadDeleteAsk(null, mine), clearWorkspace: true).ShouldBeSameAs(WolverineContinue.NoProblems);
        DeleteThreadEndpoint.Validate(Guid.NewGuid(), new ThreadDeleteAsk(Deletion(owner, null), null), clearWorkspace: true).ShouldBeSameAs(WolverineContinue.NoProblems);
    }
}
