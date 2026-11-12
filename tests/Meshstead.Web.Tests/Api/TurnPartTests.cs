using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Circles;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using static Meshstead.Web.Tests.ArtifactTestData;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A part a tool result carried (<see cref="TurnPartAdded"/>) is stored on the thread, and a file part projects one
/// <see cref="ChatArtifact"/>, read only through <see cref="ChatArtifactStore"/>. Events are appended straight to a seeded
/// thread: the handler that appends them in a turn comes later.
/// </summary>
[Collection("meshstead")]
public class TurnPartTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Seeded(Guid Owner, Guid Member, Guid Guest, Guid Circle, Guid Room, Guid Thread, Guid OtherRoom, Guid OtherThread);

    private async Task<Seeded> SeedAsync()
    {
        var fam = await f.FamilyAsync();
        return new Seeded(fam.Jeff, fam.Amanda, fam.Gus, await f.CircleOfAsync(fam.Jeff), fam.G, fam.GThread, fam.PJ, fam.PJThread);
    }

    private static FilePartData FileData(string id, string title = "notes.txt", long size = 12) =>
        new(id, title, "text/plain", size, new string('a', 64), FileDisplay.Text, Source: true, FileProvenance.Workspace());

    private static TurnPartAdded Part(Guid turn, string id, string scope, string? dataJson = null, string kind = TurnPartKinds.File,
        int kindVersion = TurnPartKinds.FileVersion, int step = 1, string? callId = "call_1", List<string>? tags = null,
        List<Guid>? sharedWith = null, bool guestVisible = false, string summary = "File: notes.txt, 12 bytes, from the agent's workspace", DateTimeOffset? at = null) =>
        new(turn, step, id, kind, kindVersion, callId, summary, dataJson ?? FileData(id).ToJson(), scope, tags ?? [], sharedWith ?? [],
            guestVisible, at ?? DateTimeOffset.UtcNow);

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private async Task<ChatArtifact?> LoadAsync(string id)
    {
        await using var q = f.Query();
        return await q.LoadAsync<ChatArtifact>(id);
    }

    private async Task<List<ChatArtifact>> AllAsync()
    {
        await using var q = f.Query();
        return [.. await q.Query<ChatArtifact>().ToListAsync()];
    }

    private async Task<long> VersionOfLastAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.Events.FetchStreamAsync(thread)).Last().Version;
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> run)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await run(scope.ServiceProvider);
    }

    private Task<CircleSnapshot> CircleAsync(Guid circle) =>
        InScopeAsync(sp => sp.GetRequiredService<ICircleSnapshotSource>().GetAsync(new CircleId(circle), CancellationToken.None));

    private Task<ChatArtifact?> ForViewerAsync(Guid thread, string id, Guid viewer, CircleSnapshot circle) =>
        InScopeAsync(sp => sp.GetRequiredService<ChatArtifactStore>().ForViewerAsync(thread, id, new PersonId(viewer), circle, CancellationToken.None));

    private static string Json(object? record) => JsonSerializer.Serialize(record);

    [Fact]
    public async Task a_file_part_projects_a_chat_artifact_with_its_seq_and_visibility()
    {
        var s = await SeedAsync();
        await f.SeedMessageAsync(s.Thread, s.Owner, "first, so the part is not the stream's opening event");
        var turn = Guid.NewGuid();
        var id = ArtifactIds.New();
        var data = FileData(id, "report.txt", 2_048).ToJson();
        var part = Part(turn, id, $"person:{s.Owner}", data, step: 3, callId: "call_9", tags: ["work"], sharedWith: [s.Member], guestVisible: true,
            summary: "File: report.txt, 2 KB, from the agent's workspace");

        await AppendAsync(s.Thread, part);

        var a = (await LoadAsync(id)).ShouldNotBeNull();
        a.Id.ShouldBe(id);
        a.ThreadId.ShouldBe(s.Thread);
        a.TurnId.ShouldBe(turn);
        a.Step.ShouldBe(3);
        a.CallId.ShouldBe("call_9");
        a.Seq.ShouldBe(await VersionOfLastAsync(s.Thread));
        a.Seq.ShouldBeGreaterThan(1);
        a.Title.ShouldBe("report.txt");
        a.MediaType.ShouldBe("text/plain");
        a.Size.ShouldBe(2_048);
        a.Sha256.ShouldBe(new string('a', 64));
        a.Display.ShouldBe("text");
        a.Source.ShouldBeTrue();
        a.ProvenanceClass.ShouldBe("supplied");
        a.ProvenanceBy.ShouldBe("workspace");
        a.ProvenanceTool.ShouldBeNull();
        a.Summary.ShouldBe("File: report.txt, 2 KB, from the agent's workspace");
        a.DataJson.ShouldBe(data);
        a.Scope.ShouldBe($"person:{s.Owner}");
        a.Tags.ShouldBe(["work"]);
        a.SharedWith.ShouldBe([s.Member]);
        a.GuestVisible.ShouldBeTrue();
        a.At.ShouldBe(part.At, TimeSpan.FromMilliseconds(1));

        var v = ChatArtifactStore.VisibilityOf(a);
        v.Scope.ShouldBe(Scope.Person(new PersonId(s.Owner)));
        v.Tags.ShouldBe(["work"]);
        v.SharedWith.ShouldBe([new PersonId(s.Member)]);
        v.GuestVisible.ShouldBeTrue();
    }

    [Fact]
    public async Task a_fetched_file_part_keeps_the_tool_that_fetched_it()
    {
        var s = await SeedAsync();
        var id = ArtifactIds.New();
        var data = (FileData(id) with { Source = false, MediaType = "application/octet-stream", Display = FileDisplay.Download,
            Provenance = FileProvenance.FromTool("web_fetch") }).ToJson();

        await AppendAsync(s.Thread, Part(Guid.NewGuid(), id, $"room:{s.Room}", data));

        var a = (await LoadAsync(id)).ShouldNotBeNull();
        a.ProvenanceBy.ShouldBe("tool");
        a.ProvenanceTool.ShouldBe("web_fetch");
        a.Display.ShouldBe("download");
        a.Source.ShouldBeFalse();

        var image = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), image, $"room:{s.Room}",
            (FileData(image) with { Source = false, MediaType = "image/png", Display = FileDisplay.Image }).ToJson()));
        (await LoadAsync(image)).ShouldNotBeNull().Display.ShouldBe("image");
    }

    [Fact]
    public async Task a_part_of_another_kind_or_version_projects_nothing()
    {
        var s = await SeedAsync();
        var turn = Guid.NewGuid();
        var room = $"room:{s.Room}";
        var card = ArtifactIds.New();
        var nextVersion = ArtifactIds.New();
        var file = ArtifactIds.New();

        // Each carries a payload a version 1 file part would accept: only the kind or its version differs.
        await AppendAsync(s.Thread,
            Part(turn, card, room, kind: "card"),
            Part(turn, nextVersion, room, kindVersion: 2));

        (await AllAsync()).ShouldBeEmpty();

        // Control: the same payload as a file, version 1, does project.
        await AppendAsync(s.Thread, Part(turn, file, room));
        (await AllAsync()).ShouldHaveSingleItem().Id.ShouldBe(file);
    }

    [Fact]
    public async Task a_malformed_payload_projects_nothing_and_the_append_still_commits()
    {
        var s = await SeedAsync();
        var turn = Guid.NewGuid();
        var room = $"room:{s.Room}";
        var other = ArtifactIds.New();
        var upper = ArtifactIds.New().ToUpperInvariant();
        var bad = new[]
        {
            Part(turn, ArtifactIds.New(), room, dataJson: "not json"),
            Part(turn, ArtifactIds.New(), room, dataJson: "{}"),
            Part(turn, ArtifactIds.New(), room) with { DataJson = null! },
            Part(turn, ArtifactIds.New(), room, dataJson: FileData(ArtifactIds.New()).ToJson().Replace("\"text\"", "\"html\"", StringComparison.Ordinal)),
            // The part names one artifact, its data another: the bytes it would serve are not its own.
            Part(turn, ArtifactIds.New(), room, dataJson: FileData(other).ToJson()),
            // An id that is not 32 lowercase hex characters, even with data that names it.
            Part(turn, upper, room, dataJson: FileData(other).ToJson().Replace(other, upper, StringComparison.Ordinal)),
            Part(turn, "../" + ArtifactIds.New(), room),
            // No id at all: the append commits and it projects nothing.
            Part(turn, ArtifactIds.New(), room) with { PartId = null! },
        };

        await AppendAsync(s.Thread, bad);

        (await AllAsync()).ShouldBeEmpty();
        (await f.ThreadEventsAsync(s.Thread)).OfType<TurnPartAdded>().Count().ShouldBe(bad.Length);

        // Control: a well-formed part in the same thread projects.
        var good = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(turn, good, room));
        (await AllAsync()).ShouldHaveSingleItem().Id.ShouldBe(good);
    }

    [Fact]
    public async Task a_second_part_with_the_same_id_does_not_change_the_first()
    {
        var s = await SeedAsync();
        var id = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), id, $"person:{s.Owner}"));
        var first = Json(await LoadAsync(id));

        // The same thread again, and another thread, each with a different title and a wider audience.
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), id, $"room:{s.Room}", FileData(id, "again.txt").ToJson(), guestVisible: true));
        await AppendAsync(s.OtherThread, Part(Guid.NewGuid(), id, $"room:{s.Room}", FileData(id, "elsewhere.txt").ToJson(), sharedWith: [s.Member]));

        var after = (await LoadAsync(id)).ShouldNotBeNull();
        Json(after).ShouldBe(first);
        after.ThreadId.ShouldBe(s.Thread);
        after.Title.ShouldBe("notes.txt");
        (await AllAsync()).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_stored_turn_part_added_payload_from_0_2_still_reads()
    {
        var s = await SeedAsync();
        var stored = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "turn_part_added_v1.json"));
        const string id = "0123456789abcdef0123456789abcdef";

        // Inserted as a raw row, as 0.2 wrote it: not a round trip through today's type.
        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        long version;
        await using (var connection = new Npgsql.NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await using (var next = new Npgsql.NpgsqlCommand($"update {schema}.mt_streams set version = version + 1 where id = @s returning version", connection, tx))
            {
                next.Parameters.AddWithValue("s", s.Thread);
                version = (long)(await next.ExecuteScalarAsync())!;
            }
            await using (var insert = new Npgsql.NpgsqlCommand(
                $"""
                 insert into {schema}.mt_events (seq_id, id, stream_id, version, data, type, timestamp, tenant_id, mt_dotnet_type)
                 values (nextval('{schema}.mt_events_sequence'), gen_random_uuid(), @s, @v, @data::jsonb, 'turn_part_added', now(), '*DEFAULT*',
                         'Meshstead.Rooms.TurnPartAdded, Meshstead.Core')
                 """, connection, tx))
            {
                insert.Parameters.AddWithValue("s", s.Thread);
                insert.Parameters.AddWithValue("v", version);
                insert.Parameters.AddWithValue("data", stored);
                (await insert.ExecuteNonQueryAsync()).ShouldBe(1);
            }
            await tx.CommitAsync();
        }

        var e = (await f.ThreadEventsAsync(s.Thread)).OfType<TurnPartAdded>().ShouldHaveSingleItem();
        e.TurnId.ShouldBe(Guid.Parse("5d0c6a0e-3f1b-4c47-9a8e-2b6f1d7c9e01"));
        e.Step.ShouldBe(2);
        e.PartId.ShouldBe(id);
        e.Kind.ShouldBe("file");
        e.KindVersion.ShouldBe(1);
        e.CallId.ShouldBe("call_7");
        e.Summary.ShouldBe("File: notes.txt, 12 bytes, from the agent's workspace");
        FilePartData.TryParse(e.DataJson).ShouldNotBeNull().Title.ShouldBe("notes.txt");
        e.Scope.ShouldBe("person:7a1e2c3d-4b5f-4a6b-8c9d-0e1f2a3b4c5d");
        e.Tags.ShouldBe(["work"]);
        e.SharedWith.ShouldBe([Guid.Parse("9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a")]);
        e.GuestVisible.ShouldBeFalse();
        e.At.ShouldBe(DateTimeOffset.Parse("2026-11-12T09:30:00+00:00", System.Globalization.CultureInfo.InvariantCulture));

        // A raw row runs no inline projection: a rebuild projects it, as one would after an upgrade.
        (await LoadAsync(id)).ShouldBeNull();
        using (var daemon = await f.Host.DocumentStore().BuildProjectionDaemonAsync())
            await daemon.RebuildProjectionAsync<ChatArtifactProjection>(CancellationToken.None);

        var a = (await LoadAsync(id)).ShouldNotBeNull();
        a.ThreadId.ShouldBe(s.Thread);
        a.Seq.ShouldBe(version);
        a.Title.ShouldBe("notes.txt");
        a.Size.ShouldBe(12);
        a.Scope.ShouldBe("person:7a1e2c3d-4b5f-4a6b-8c9d-0e1f2a3b4c5d");
    }

    [Fact]
    public async Task the_part_event_is_stored_as_turn_part_added()
    {
        var s = await SeedAsync();
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), ArtifactIds.New(), $"room:{s.Room}"));

        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        await using var connection = new Npgsql.NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var read = new Npgsql.NpgsqlCommand(
            $"select type, data ? 'DataJson' and jsonb_typeof(data -> 'DataJson') = 'string' from {schema}.mt_events where stream_id = @s order by version desc limit 1",
            connection);
        read.Parameters.AddWithValue("s", s.Thread);
        await using var row = await read.ExecuteReaderAsync();
        (await row.ReadAsync()).ShouldBeTrue();
        row.GetString(0).ShouldBe("turn_part_added");
        // The payload is a string, so a kind's schema is never bound to a CLR type (and the fixture above has the stored shape).
        row.GetBoolean(1).ShouldBeTrue();
    }

    [Fact]
    public async Task a_part_changes_nothing_about_the_turn_or_its_step_record()
    {
        var s = await SeedAsync();
        var trigger = await f.SeedMessageAsync(s.Thread, s.Owner, "share it");
        var turn = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await AppendAsync(s.Thread,
            new TurnStarted(turn, s.Owner, "jules", trigger, At: now, Audience: [s.Owner, s.Member]),
            new TurnStepDecided(turn, 1, trigger, "jules", null, [new RequestedCall("call_1", "share_file", "{}")], null, [], now),
            new ToolCallCompleted(turn, 1, "call_1", ToolOutcome.Succeeded, "Shared.", $"room:{s.Room}", [], [], false, false, now));

        async Task<(string Turn, string Step)> RecordsAsync()
        {
            await using var q = f.Query();
            var t = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
            var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1))).ShouldNotBeNull();
            step.Calls.ShouldHaveSingleItem().State.ShouldBe(StepCallState.Done);
            return (Json(t), Json(step));
        }

        var before = await RecordsAsync();
        await AppendAsync(s.Thread, Part(turn, ArtifactIds.New(), $"room:{s.Room}", at: now.AddSeconds(5)));
        var after = await RecordsAsync();

        (await AllAsync()).ShouldHaveSingleItem();
        after.Turn.ShouldBe(before.Turn);
        after.Step.ShouldBe(before.Step);
    }

    [Fact]
    public async Task artifact_read_does_not_read_a_chat_artifact()
    {
        var s = await SeedAsync();
        var where = new Where(s.Circle, s.Room, s.Owner, [s.Owner, s.Member]);
        var turn = Guid.NewGuid();
        var id = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(turn, id, $"room:{s.Room}"));
        (await LoadAsync(id)).ShouldNotBeNull();

        ExecuteTool InThread(string tool, string args, Guid t) =>
            where.ListCall(tool, args, t) with { ThreadId = s.Thread, Context = where.Wire(s.Thread, t) };

        var read = await f.ExecutedListAsync(InThread("artifact_read", ReadArgs(id), turn));
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(ArtifactReadTool.NotHere);

        // Control: a result spilled in the same thread, by the same audience, reads.
        var spillTurn = Guid.NewGuid();
        var spilled = await f.ExecutedListAsync(InThread("echo_tool", JsonSerializer.Serialize(new { text = Numbered(2_000) }), spillTurn));
        spilled.Truncated.ShouldBeTrue();
        var page = await f.ExecutedListAsync(InThread("artifact_read", ReadArgs(ToolRun.IdFor(spillTurn, "call_1")), Guid.NewGuid()));
        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.Content.ShouldStartWith(Numbered(2_000)[..100]);
    }

    [Fact]
    public async Task the_store_answers_only_for_a_part_in_that_thread_the_viewer_may_see()
    {
        var s = await SeedAsync();
        var owners = ArtifactIds.New();
        var rooms = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), owners, $"person:{s.Owner}"), Part(Guid.NewGuid(), rooms, $"room:{s.Room}"));
        var circle = await CircleAsync(s.Circle);

        // Control: each viewer reads what they may see, in its own thread.
        (await ForViewerAsync(s.Thread, owners, s.Owner, circle)).ShouldNotBeNull().Id.ShouldBe(owners);
        (await ForViewerAsync(s.Thread, rooms, s.Member, circle)).ShouldNotBeNull().Id.ShouldBe(rooms);

        // Hidden, from another thread, missing, and not an id at all: all the same null.
        (await ForViewerAsync(s.Thread, owners, s.Member, circle)).ShouldBeNull();
        (await ForViewerAsync(s.Thread, rooms, s.Guest, circle)).ShouldBeNull();
        (await ForViewerAsync(s.OtherThread, rooms, s.Owner, circle)).ShouldBeNull();
        (await ForViewerAsync(s.Thread, ArtifactIds.New(), s.Owner, circle)).ShouldBeNull();
        (await ForViewerAsync(s.Thread, rooms.ToUpperInvariant(), s.Owner, circle)).ShouldBeNull();
        (await ForViewerAsync(Guid.NewGuid(), rooms, s.Owner, circle)).ShouldBeNull();
    }

    private Task<IReadOnlyList<ChatArtifact>> ListAsync(Guid thread, Guid viewer, CircleSnapshot circle) =>
        InScopeAsync(sp => sp.GetRequiredService<ChatArtifactStore>().ListForViewerAsync(thread, new PersonId(viewer), circle, CancellationToken.None));

    private async Task SetRoomPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    [Fact]
    public async Task a_room_part_shared_with_someone_outside_the_room_is_not_theirs()
    {
        var s = await SeedAsync();
        // The owner's private room: the member is in the circle, not in this room.
        var privateRoom = s.OtherRoom;
        var id = ArtifactIds.New();
        await AppendAsync(s.OtherThread, Part(Guid.NewGuid(), id, $"room:{privateRoom}", sharedWith: [s.Member]));
        var circle = await CircleAsync(s.Circle);
        var a = (await LoadAsync(id)).ShouldNotBeNull();

        // Control: someone in the room gets it.
        (await ForViewerAsync(s.OtherThread, id, s.Owner, circle)).ShouldNotBeNull();
        (await ListAsync(s.OtherThread, s.Owner, circle)).Select(x => x.Id).ShouldBe([id]);

        // The share alone would let the member see it; the room is what keeps it from them.
        VisibilityPolicy.CanSee(new PersonId(s.Member), ChatArtifactStore.VisibilityOf(a), circle).ShouldBeTrue();
        (await ForViewerAsync(s.OtherThread, id, s.Member, circle)).ShouldBeNull();
        (await ListAsync(s.OtherThread, s.Member, circle)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_person_part_s_owner_who_left_the_room_no_longer_gets_it()
    {
        var s = await SeedAsync();
        var id = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), id, $"person:{s.Member}"));

        // Control: while in the room, the member gets their own part.
        var before = await CircleAsync(s.Circle);
        (await ForViewerAsync(s.Thread, id, s.Member, before)).ShouldNotBeNull();
        (await ListAsync(s.Thread, s.Member, before)).Select(x => x.Id).ShouldBe([id]);

        await SetRoomPeopleAsync(s.Owner, s.Room, s.Owner);
        var after = await CircleAsync(s.Circle);
        after.RoomMembers[new RoomId(s.Room)].ShouldNotContain(new PersonId(s.Member));

        // The part is still theirs by scope; they are no longer in the room it was shared in.
        var a = (await LoadAsync(id)).ShouldNotBeNull();
        VisibilityPolicy.CanSee(new PersonId(s.Member), ChatArtifactStore.VisibilityOf(a), after).ShouldBeTrue();
        (await ForViewerAsync(s.Thread, id, s.Member, after)).ShouldBeNull();
        (await ListAsync(s.Thread, s.Member, after)).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_store_lists_what_the_viewer_may_see_in_the_thread_oldest_first()
    {
        var s = await SeedAsync();
        // Ids that sort the other way round from the order they are appended in: only Seq gives this order.
        var first = new string('f', 32);
        var hidden = new string('c', 32);
        var last = new string('a', 32);
        var elsewhere = ArtifactIds.New();
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), first, $"room:{s.Room}"));
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), hidden, $"person:{s.Owner}"));
        await AppendAsync(s.Thread, Part(Guid.NewGuid(), last, $"room:{s.Room}"));
        await AppendAsync(s.OtherThread, Part(Guid.NewGuid(), elsewhere, $"room:{s.Room}"));
        var circle = await CircleAsync(s.Circle);

        var forMember = await InScopeAsync(sp => sp.GetRequiredService<ChatArtifactStore>()
            .ListForViewerAsync(s.Thread, new PersonId(s.Member), circle, CancellationToken.None));
        forMember.Select(a => a.Id).ShouldBe([first, last]);

        var forOwner = await InScopeAsync(sp => sp.GetRequiredService<ChatArtifactStore>()
            .ListForViewerAsync(s.Thread, new PersonId(s.Owner), circle, CancellationToken.None));
        forOwner.Select(a => a.Id).ShouldBe([first, hidden, last]);
        forOwner.Select(a => a.Seq).ShouldBeInOrder();
    }

    [Fact]
    public async Task usage_counts_the_turn_s_files_and_the_thread_s_bytes()
    {
        var s = await SeedAsync();
        var turn = Guid.NewGuid();
        var room = $"room:{s.Room}";

        (await InScopeAsync(sp => sp.GetRequiredService<ChatArtifactStore>().UsageAsync(s.Thread, turn, CancellationToken.None)))
            .ShouldBe((0, 0L));

        var a = ArtifactIds.New();
        var b = ArtifactIds.New();
        var c = ArtifactIds.New();
        var d = ArtifactIds.New();
        await AppendAsync(s.Thread,
            Part(turn, a, room, FileData(a, size: 100).ToJson()),
            Part(turn, b, $"person:{s.Owner}", FileData(b, size: 200).ToJson()),
            Part(Guid.NewGuid(), c, room, FileData(c, size: 4_000).ToJson()));
        await AppendAsync(s.OtherThread, Part(turn, d, room, FileData(d, size: 80_000).ToJson()));

        (await InScopeAsync(sp => sp.GetRequiredService<ChatArtifactStore>().UsageAsync(s.Thread, turn, CancellationToken.None)))
            .ShouldBe((2, 4_300L));
    }
}
