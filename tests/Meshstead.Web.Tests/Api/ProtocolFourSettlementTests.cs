extern alias sandbox;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marten;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.TestSupport;
using Meshstead.TestSupport.SandboxContract;
using Meshstead.Web.Tests.Seal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using SandboxHost = sandbox::Meshstead.Sandbox.SandboxHost;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A checkpoint record as protocol 4 stored it: every field the old settlement read, including the
/// <see cref="Fingerprint"/> this build's <see cref="WorkspaceCheckpoint"/> no longer has. Test-only: the old shape.
/// </summary>
public sealed class ProtocolFourCheckpoint
{
    public string Id { get; set; } = "";
    public string Workspace { get; set; } = "";
    public Guid TurnId { get; set; }
    public UndoPoint UndoPoint { get; set; }
    public FileChanges Changes { get; set; }
    public List<string> Running { get; set; } = [];
    public DateTimeOffset? EndedAt { get; set; }
    public DateTimeOffset? UndoneAt { get; set; }
    /// <summary>The workspace's fingerprint as the undo point was made, from the call that made it.</summary>
    public string? Fingerprint { get; set; }
}

/// <summary>
/// The deleted protocol-4 settlement, carried verbatim as a test fixture (Meshstead.Tools' CheckpointStore.SettleAsync as
/// it was before protocol 5 removed fingerprints): a record still unmeasured, not undone, with no calls under way and a
/// Ready undo point that carries a fingerprint, is measured by comparing that fingerprint with the one now; a fingerprint
/// that cannot be taken now (a sandbox without the route, one that cannot be reached) leaves the turn unmeasured. The
/// turn's end is stamped exactly as the old settle stamped it. It does NOT delegate to the current
/// <see cref="CheckpointStore"/> - the current build has no fingerprint path at all.
/// </summary>
public static class ProtocolFourSettlement
{
    /// <summary>
    /// The old settle against <paramref name="record"/> (the old shape, read from the stored row). <paramref name="fingerprintNow"/>
    /// is the old core's fingerprint question - in the boundary test it is <see cref="ProtocolFourCore"/>'s, so the deleted
    /// comparison runs on the answer the real protocol-5 host gives. True when the old rules measured the turn.
    /// </summary>
    public static async Task<bool> SettleAsync(ProtocolFourCheckpoint record, Func<string, CancellationToken, Task<string?>> fingerprintNow,
        TimeProvider clock, CancellationToken ct)
    {
        if (record.Changes != FileChanges.Unmeasured || record.UndoneAt is not null) return false;
        // First it records that the turn's end was seen, as the old settle did, whatever came of the measurement.
        record.EndedAt ??= clock.GetUtcNow();
        if (record.Running.Count != 0) return false;
        if (record is not { UndoPoint: UndoPoint.Ready, Fingerprint: { } fingerprint }) return false;
        string? now;
        try
        {
            now = await fingerprintNow(record.Workspace, ct);
        }
        catch (SandboxUnavailableException)
        {
            now = null;
        }
        if (now is null) return false;
        record.Changes = now == fingerprint ? FileChanges.Unchanged : FileChanges.Changed;
        return true;
    }
}

/// <summary>
/// The old-core settlement boundary the review asked for. What is OLD: <see cref="ProtocolFourCore"/> (the deleted
/// protocol-4 client's fingerprint semantics: the route's 404 is "no fingerprint") and <see cref="ProtocolFourSettlement"/>
/// (the deleted fingerprint comparison and its bookkeeping). What is CURRENT: a real protocol-5 sandbox host over HTTP, a
/// real Marten checkpoint record carrying the removed fingerprint key, and the re-read through the current document type.
/// No production code is involved in the old half at all.
/// </summary>
[Collection("meshstead")]
public class ProtocolFourSettlementTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string Token = "old-core-token-0123456789abcdef0123456789abcdef";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---- the boundary: the old client + the old settlement, against the protocol-5 host and a real historical record ---

    /// <summary>
    /// A historical checkpoint (a Ready undo point made with a fingerprint, the old key still in its stored JSON) settled by
    /// the OLD settlement rules, asking the OLD client, against a REAL protocol-5 host: the fingerprint route's 404 is "no
    /// fingerprint" to the old client, the old comparison has nothing to compare, and the turn stays unmeasured - no
    /// exception anywhere. The record is then re-read through the current type: <see cref="FileChanges.Unmeasured"/>, its
    /// end stamped, its old fingerprint key intact, exactly the bookkeeping the old settle would have written.
    /// </summary>
    [Fact]
    public async Task the_old_settlement_against_a_protocol_5_host_leaves_its_historical_checkpoint_unmeasured()
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        var stored = new string('f', 64);
        await StoreHistoricalCheckpointAsync(fam, turn, stored);
        var schema = Schema();

        await using var host = await ProtocolFiveHostAsync();
        var http = new HttpClient(host.Server.CreateHandler()) { BaseAddress = host.Server.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        // The host under test is protocol 5.
        var status = await http.GetFromJsonAsync<SandboxStatus>("/v1/status");
        status!.Protocol.ShouldBe(5);

        var core = new ProtocolFourCore(http, Token);

        // The old settle, on the stored row read as the old shape, asking the old client: no exception, nothing measured.
        var record = await ReadOldShapeAsync(CheckpointId.ForTurn(turn));
        (await ProtocolFourSettlement.SettleAsync(record, core.FingerprintAsync, TimeProvider.System, CancellationToken.None))
            .ShouldBeFalse("the old rules measured the turn although the host gave no fingerprint");

        await WriteBackAsync(CheckpointId.ForTurn(turn), record);

        // Re-read through the current path and document type.
        var current = (await f.CheckpointAsync(turn))!;
        current.Changes.ShouldBe(FileChanges.Unmeasured);
        current.EndedAt.ShouldNotBeNull();
        // The old bookkeeping kept the row's fingerprint key, as the old build (which still had the property) would have.
        var kept = JsonNode.Parse((await RawAsync(CheckpointId.ForTurn(turn)))!)!.AsObject();
        kept.First(p => p.Key.Equals("fingerprint", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<string>().ShouldBe(stored);
    }

    /// <summary>
    /// The fixture is the old comparison, not an always-unmeasured stand-in: with the fingerprint the sandbox gives now it
    /// measures - the same hash leaves the files unchanged, a different one says changed, and none at all leaves the turn
    /// unmeasured. Each row settles a real persisted historical record and re-reads it through the current type.
    /// </summary>
    [Theory]
    [InlineData("the same hash", "same", FileChanges.Unchanged)]
    [InlineData("a different hash", "different", FileChanges.Changed)]
    [InlineData("no fingerprint now", "none", FileChanges.Unmeasured)]
    public async Task the_old_settlement_compares_the_stored_fingerprint_with_the_one_now(string row, string nowIs, FileChanges expected)
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        var stored = new string('c', 64);
        var now = nowIs switch
        {
            "same" => stored,
            "different" => new string('d', 64),
            _ => null,
        };
        await StoreHistoricalCheckpointAsync(fam, turn, stored);

        var record = await ReadOldShapeAsync(CheckpointId.ForTurn(turn));
        (await ProtocolFourSettlement.SettleAsync(record, (_, _) => Task.FromResult(now), TimeProvider.System, CancellationToken.None))
            .ShouldBe(expected is not FileChanges.Unmeasured, row);
        await WriteBackAsync(CheckpointId.ForTurn(turn), record);

        var current = (await f.CheckpointAsync(turn))!;
        current.Changes.ShouldBe(expected, row);
        current.EndedAt.ShouldNotBeNull();
    }

    // ---- mechanics ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A real protocol-5 sandbox host, exactly as <see cref="SandboxEndToEndTests"/> boots it: the deployed host builder on
    /// this machine's rootless Podman. The old core's fingerprint request meets the missing route and never reaches the
    /// runner, so nothing else is set up.
    /// </summary>
    private static async Task<IAlbaHost> ProtocolFiveHostAsync()
    {
        var endpoint = RealSandbox.FindSocket() ?? throw new InvalidOperationException(RealSandbox.NoPodman);
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", $"--Sandbox:Endpoint={endpoint}", .. SandboxEgressArgs.For()]);
        builder.Logging.ClearProviders();
        return await AlbaHost.For(builder, SandboxHost.Configure);
    }

    private string Schema() => f.Host.DocumentStore().Options.DatabaseSchemaName;

    private async Task StoreHistoricalCheckpointAsync(Family fam, Guid turn, string fingerprint)
    {
        var now = DateTimeOffset.UtcNow;
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(new WorkspaceCheckpoint
        {
            Id = CheckpointId.ForTurn(turn),
            OrgId = (await session.LoadAsync<Person>(fam.Jeff))!.OrgId,
            Workspace = CheckpointTestData.RoomKey(fam.G),
            Scope = $"room:{fam.G}",
            ThreadId = fam.GThread,
            RoomId = fam.G,
            TurnId = turn,
            Speaker = fam.Jeff,
            Agent = "jules",
            CreatedAt = now,
            LastChangedAt = now,
            UndoPoint = UndoPoint.Ready,
            Changes = FileChanges.Unmeasured,
        });
        await session.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var give = new NpgsqlCommand(
            $$"""update {{Schema()}}.mt_doc_workspacecheckpoint set data = data || '{"fingerprint":"{{fingerprint}}","Fingerprint":"{{fingerprint}}"}'::jsonb where id = @id""", connection);
        give.Parameters.AddWithValue("id", CheckpointId.ForTurn(turn));
        (await give.ExecuteNonQueryAsync()).ShouldBe(1);
    }

    private async Task<string?> RawAsync(string id)
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand($"select data::text from {Schema()}.mt_doc_workspacecheckpoint where id = @id", connection);
        read.Parameters.AddWithValue("id", id);
        return (string?)(await read.ExecuteScalarAsync());
    }

    private async Task<ProtocolFourCheckpoint> ReadOldShapeAsync(string id) =>
        JsonSerializer.Deserialize<ProtocolFourCheckpoint>((await RawAsync(id))!, Json)!;

    /// <summary>
    /// Persists the old settle's bookkeeping by round-tripping the row's raw JSON: the keys the current type no longer has
    /// (the old fingerprint) survive, as they did under the old build.
    /// </summary>
    private async Task WriteBackAsync(string id, ProtocolFourCheckpoint record)
    {
        var node = JsonNode.Parse((await RawAsync(id))!)!.AsObject();
        Set(node, "Changes", JsonValue.Create((int)record.Changes));
        Set(node, "EndedAt", JsonValue.Create(record.EndedAt));
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var write = new NpgsqlCommand($"update {Schema()}.mt_doc_workspacecheckpoint set data = @data::jsonb where id = @id", connection);
        write.Parameters.AddWithValue("data", node.ToJsonString());
        write.Parameters.AddWithValue("id", id);
        (await write.ExecuteNonQueryAsync()).ShouldBe(1);
    }

    private static void Set(JsonObject node, string name, JsonNode? value)
    {
        var pair = node.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (pair.Key is null) node[name] = value;
        else node[pair.Key] = value;
    }
}
