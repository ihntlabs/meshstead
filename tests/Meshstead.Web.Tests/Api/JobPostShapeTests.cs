using System.Text;
using System.Text.Json.Nodes;
using Marten;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A job's post stored before <see cref="JobPost.Fetch"/> (and before <see cref="JobPost.Gated"/>) reads back with neither: no check
/// addresses, so its turn confirms none (UrlProvenance.CheckAddresses), and not gated. The field is additive and nullable, so the store's
/// serializer defaults it with no upcaster (skill marten-event-versioning-and-upcasting, "Payload changes the serializer can absorb");
/// this pins that, since the field now feeds an approval decision. The old shape is today's, serialized by the store's own serializer,
/// with the newer fields taken out; the event is written as a raw row, as one stored before them would be.
/// </summary>
[Collection("meshstead")]
public class JobPostShapeTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary><paramref name="json"/>'s <c>job</c> object, whatever casing the serializer gives its keys.</summary>
    private static JsonObject JobOf(JsonObject json) => json.First(p => p.Key.Equals("job", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();

    private static void Drop(JsonObject json, string key) =>
        json.Remove(json.Select(p => p.Key).Single(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)));

    [Fact]
    public async Task a_job_trigger_stored_before_its_check_addresses_reads_as_none()
    {
        var store = f.Host.DocumentStore();
        var (thread, room, org, owner, job) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(thread, new ThreadStarted(thread, room, org, "Briefs", owner));
            await session.SaveChangesAsync();
        }

        var current = new MessagePosted(Guid.NewGuid(), thread, room, org, AuthorKind.Job, job.ToString(), "Check it.",
            Scope.Room(new RoomId(room)).ToString(), [], [], false, DateTimeOffset.UtcNow, null,
            Job: new JobPost(JobPart.Trigger, owner, "Old", Gated: true, Fetch: ["https://a.example/"]));
        var node = JsonNode.Parse(store.Options.Serializer().ToJson(current))!.AsObject();
        Drop(JobOf(node), "fetch");
        Drop(JobOf(node), "gated");
        var old = node.ToJsonString();
        old.ShouldNotContain("a.example");

        var schema = store.Options.Events.DatabaseSchemaName;
        await using (var connection = new Npgsql.NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            long version;
            await using (var next = new Npgsql.NpgsqlCommand(
                $"update {schema}.mt_streams set version = version + 1 where id = @s returning version", connection, tx))
            {
                next.Parameters.AddWithValue("s", thread);
                version = (long)(await next.ExecuteScalarAsync())!;
            }
            await using (var insert = new Npgsql.NpgsqlCommand(
                $"""
                 insert into {schema}.mt_events (seq_id, id, stream_id, version, data, type, timestamp, tenant_id, mt_dotnet_type)
                 values (nextval('{schema}.mt_events_sequence'), gen_random_uuid(), @s, @v, @data::jsonb, 'message_posted', now(), '*DEFAULT*',
                         'Meshstead.Rooms.MessagePosted, Meshstead.Core')
                 """, connection, tx))
            {
                insert.Parameters.AddWithValue("s", thread);
                insert.Parameters.AddWithValue("v", version);
                insert.Parameters.AddWithValue("data", old);
                (await insert.ExecuteNonQueryAsync()).ShouldBe(1);
            }
            await tx.CommitAsync();
        }

        var read = (await f.ThreadEventsAsync(thread)).OfType<MessagePosted>().ShouldHaveSingleItem().Job.ShouldNotBeNull();
        (read.Part, read.ActsFor, read.Name, read.Gated, read.Fetch).ShouldBe((JobPart.Trigger, owner, "Old", false, (List<string>?)null));
    }

    [Fact]
    public void a_message_record_stored_before_its_check_addresses_reads_as_none()
    {
        var serializer = f.Host.DocumentStore().Options.Serializer();
        var record = new MessageRecord
        {
            Id = Guid.NewGuid(), AuthorKind = AuthorKind.Job, AuthorId = Guid.NewGuid().ToString(), Text = "Check it.",
            Job = new JobPost(JobPart.Trigger, Guid.NewGuid(), "Old", Gated: true, Fetch: ["https://a.example/"]),
        };
        var doc = JsonNode.Parse(serializer.ToJson(record))!.AsObject();
        Drop(JobOf(doc), "fetch");

        var back = serializer.FromJson<MessageRecord>(new MemoryStream(Encoding.UTF8.GetBytes(doc.ToJsonString())));
        var job = back.Job.ShouldNotBeNull();
        (job.Gated, job.Fetch).ShouldBe((true, (List<string>?)null));
    }
}
