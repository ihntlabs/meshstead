using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Jobs;
using Meshstead.Tools;
using Npgsql;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The indexes Program.cs declares for queries that run often: the usage report's time window over provider calls, an
/// org's agents (read on every turn step), and the scheduled jobs a tick finds due and a person lists. Each test takes the SQL Marten really generates for the query and has Postgres
/// plan it with sequential scans disabled, so a plan that does not use the index is the index being unusable for that SQL
/// (a table this small would otherwise always be scanned, whatever indexes exist).
/// </summary>
[Collection("meshstead")]
public class IndexUsageTests(MeshsteadFixture f)
{
    [Fact]
    public async Task the_usage_reports_time_window_over_provider_calls_is_planned_on_the_time_index()
    {
        await using var q = f.Host.DocumentStore().QuerySession();
        var since = DateTimeOffset.UtcNow.AddDays(-30);

        // The query of AdminUsageEndpoint.Get.
        var plan = await PlanAsync(q.Query<ProviderCallRecord>().Where(c => c.At >= since).ToCommand());

        plan.ShouldMatch(IndexScanOn("mt_doc_providercallrecord_idx_at"), plan);
    }

    [Fact]
    public async Task an_orgs_agents_are_planned_on_the_org_index()
    {
        await using var q = f.Host.DocumentStore().QuerySession();
        var org = Guid.NewGuid();

        // The query TurnLoader, RunTurnHandler and CheckTurnHandler run every step.
        var plan = await PlanAsync(q.Query<AgentDefinition>().Where(a => a.OrgId == org).ToCommand());

        plan.ShouldMatch(IndexScanOn("mt_doc_agentdefinition_idx_org_id"), plan);
    }

    [Fact]
    public async Task the_due_query_is_planned_on_the_state_and_next_run_index()
    {
        await using var q = f.Host.DocumentStore().QuerySession();

        // The query of the tick (JobStore.DueAsync): a job that is on and due, or one whose lease lapsed, outside the paused orgs.
        var plan = await PlanAsync(JobStore.DueQuery(q, DateTimeOffset.UtcNow, [Guid.NewGuid()], JobLimits.TickBatch).ToCommand());

        // On the (state, next run) index, by its state prefix, and not the table. The lease arm has no index of its own: the planner
        // chose this one even for that arm alone, so a Run.ClaimedAt index was never used and is not declared.
        plan.ShouldMatch(IndexScanOn("mt_doc_job_idx_statenext_run_at"), plan);
        plan.ShouldNotContain("Seq Scan", customMessage: plan);
    }

    [Fact]
    public async Task a_persons_jobs_are_planned_on_the_owner_index()
    {
        await using var q = f.Host.DocumentStore().QuerySession();

        // The query of the Jobs page and of the agent's job tool (JobStore.MineAsync).
        var plan = await PlanAsync(JobStore.MineQuery(q, Guid.NewGuid(), Guid.NewGuid()).ToCommand());

        plan.ShouldMatch(IndexScanOn("mt_doc_job_idx_owner"), plan);
    }

    [Fact]
    public async Task an_orgs_internal_destinations_are_planned_on_the_org_host_port_index()
    {
        await using var q = f.Host.DocumentStore().QuerySession();
        var org = Guid.NewGuid();
        var host = "10.0.0.20";
        var port = 8123;

        // The two queries of InternalDestinations (FindAsync, ListAsync), written as it writes them: both on the unique index, which
        // leads with the org, so no index of the org alone is declared.
        var find = await PlanAsync(q.Query<InternalDestination>().Where(d => d.OrgId == org && d.Host == host && d.Port == port).ToCommand());
        var list = await PlanAsync(q.Query<InternalDestination>().Where(d => d.OrgId == org).ToCommand());

        find.ShouldMatch(IndexScanOn(InternalDestinations.UniqueIndex), find);
        list.ShouldMatch(IndexScanOn(InternalDestinations.UniqueIndex), list);
    }

    [Fact]
    public async Task a_persons_connections_are_planned_on_the_unique_index()
    {
        await using var q = f.Host.DocumentStore().QuerySession();
        var org = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var kind = "home_assistant";

        // The two queries of ConnectionStore (FindAsync, ListAsync), written as it writes them: both on the unique index, which leads with
        // the org and the owner, so no index of the owner alone is declared.
        var find = await PlanAsync(q.Query<Meshstead.Connections.Connection>().Where(c => c.OrgId == org && c.Owner == owner && c.Kind == kind).ToCommand());
        var list = await PlanAsync(q.Query<Meshstead.Connections.Connection>().Where(c => c.OrgId == org && c.Owner == owner).ToCommand());

        find.ShouldMatch(IndexScanOn(Meshstead.Connections.ConnectionStore.UniqueIndex), find);
        list.ShouldMatch(IndexScanOn(Meshstead.Connections.ConnectionStore.UniqueIndex), list);
    }

    [Fact]
    public async Task network_use_is_planned_on_its_scope_and_time_its_time_its_chat_and_its_room_indexes()
    {
        await using var q = f.Host.DocumentStore().QuerySession();
        var scope = $"person:{Guid.NewGuid()}";
        var since = DateTimeOffset.UtcNow.AddDays(-30);
        var thread = Guid.NewGuid();
        var room = Guid.NewGuid();

        // The list: NetworkUseStore.ListQuery itself, the query ListAsync runs, with the scope arm (the person's scope and the scopes of
        // their rooms: an IN list), a tag the viewer's rules hide, and the second batch. The composite leads with the scope, so it serves the IN
        // list and both time bounds; the order is made by a sort over the person's own rows of the 30 days, which the tag condition (a filter) thins.
        var now = DateTimeOffset.UtcNow;
        string[] scopes = [scope, $"room:{Guid.NewGuid()}", $"room:{Guid.NewGuid()}"];
        var list = await PlanAsync(NetworkUseStore.ListQuery(q, Guid.NewGuid(), since, now, scopes, ["secret", "work"], skip: 100).ToCommand());
        var listNoHidden = await PlanAsync(NetworkUseStore.ListQuery(q, Guid.NewGuid(), since, now, scopes, [], skip: 0).ToCommand());
        // The prune's predicate (NetworkUseStore.PruneAsync) as a select, since a delete is not planned here: the whole install, by time.
        var prune = await PlanAsync(q.Query<NetworkUse>().Where(n => n.ClosedAt < since).ToCommand());
        // The erase of a deleted chat (ThreadEraser, SweepDeletedThreadHandler), as a select.
        var erase = await PlanAsync(q.Query<NetworkUse>().Where(n => n.ThreadId == thread).ToCommand());
        // The erase of a deleted room (DeleteRoomHandler), as a select.
        var eraseRoom = await PlanAsync(q.Query<NetworkUse>().Where(n => n.RoomId == room).ToCommand());

        list.ShouldMatch(IndexScanOn("mt_doc_networkuse_idx_scopeclosed_at"), list);
        // The tag condition is translated (not left to the client), as a filter over the row's Tags on top of the same index scan.
        list.ShouldMatch(@"(?s)NOT EXISTS.*jsonb_array_elements_text", list);
        listNoHidden.ShouldMatch(IndexScanOn("mt_doc_networkuse_idx_scopeclosed_at"), listNoHidden);
        prune.ShouldMatch(IndexScanOn("mt_doc_networkuse_idx_closed_at"), prune);
        erase.ShouldMatch(IndexScanOn("mt_doc_networkuse_idx_thread_id"), erase);
        eraseRoom.ShouldMatch(IndexScanOn("mt_doc_networkuse_idx_room_id"), eraseRoom);
    }

    /// <summary>An index scan, forward or backward, or a bitmap index scan on the index (<c>Index Scan using x on t</c>, <c>Index Scan Backward using x on t</c>, <c>Bitmap Index Scan on x</c>).</summary>
    private static string IndexScanOn(string index) => $@"Index Scan( Backward)? (using|on) {index}\b";

    private async Task<string> PlanAsync(NpgsqlCommand query)
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using (var off = new NpgsqlCommand("set enable_seqscan = off", connection)) await off.ExecuteNonQueryAsync();
        query.Connection = connection;
        query.CommandText = "explain " + query.CommandText;
        var lines = new List<string>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        lines.ShouldNotBeEmpty("EXPLAIN returned no plan, so a missing index could not show");
        return string.Join('\n', lines);
    }
}
