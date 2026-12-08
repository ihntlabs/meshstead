using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Admin;
using Wolverine;

namespace Meshstead.Web.Tests.Admin;

/// <summary>
/// The agent's container flag as the host wires it (the agent-machine plan, Task 3): the stored <see cref="AgentDefinition.MachineContainers"/>
/// of the agent a person's workspace key names is what the real sandbox client sends, in <c>Meshstead-Machine</c>, to the sandbox's address.
/// The sandbox is a stand-in on a loopback port that records each request's header.
/// </summary>
[Collection("meshstead")]
public class MachineFlagWiringTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<IAlbaHost> StartHost(int sandboxPort) =>
        AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", f.ConnectionString);
            x.UseSetting("Meshstead:DataDir", f.DataDir);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:Sandbox:Url", $"http://127.0.0.1:{sandboxPort}");
            x.UseSetting("Meshstead:Sandbox:Token", new string('t', SandboxOptions.MinTokenLength));
            x.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
        });

    /// <summary>
    /// The host's flags read the store, not the tools module's default that sends nothing; each stored flag is read by the agent
    /// named in either a person's key or a shared room agent's key. Missing agents read as off.
    /// </summary>
    [Fact]
    public async Task the_stored_flag_of_the_agent_is_the_header_on_the_wire()
    {
        using var sandbox = new StandIn();
        await using var host = await StartHost(sandbox.Port);
        host.Services.GetRequiredService<IMachineFlags>().ShouldBeOfType<MartenMachineFlags>();
        await using (var session = host.DocumentStore().LightweightSession())
        {
            session.Store(new AgentDefinition { Id = "boxy", OrgId = Guid.NewGuid(), DisplayName = "Boxy", Provider = "echo", Model = "m", MachineContainers = true });
            session.Store(new AgentDefinition { Id = "plain", OrgId = Guid.NewGuid(), DisplayName = "Plain", Provider = "echo", Model = "m" });
            await session.SaveChangesAsync();
        }
        var person = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var client = host.Services.GetRequiredService<ISandboxClient>();

        await client.StopAsync(WorkspaceKey.ForPerson(person, "boxy"), default);
        await client.StopAsync(WorkspaceKey.ForPerson(person, "plain"), default);
        await client.StopAsync(WorkspaceKey.ForPerson(person, "ghost"), default);
        await client.StopAsync(WorkspaceKey.ForRoom(roomId, "boxy"), default);
        await client.StopAsync(WorkspaceKey.ForRoom(roomId, "plain"), default);

        sandbox.Seen.Select(s => s.Machine).ShouldBe(["n=1", "n=0", "n=0", "n=1", "n=0"]);
        sandbox.Seen.ShouldAllBe(s => s.Path.EndsWith("/stop", StringComparison.Ordinal));

        // The flag is read each time, not once: an admin's change (here, straight in the store) is the next request's header.
        await using (var session = host.DocumentStore().LightweightSession())
        {
            var boxy = (await session.LoadAsync<AgentDefinition>("boxy"))!;
            boxy.MachineContainers = false;
            session.Store(boxy);
            await session.SaveChangesAsync();
        }
        await client.StopAsync(WorkspaceKey.ForPerson(person, "boxy"), default);
        await client.StopAsync(WorkspaceKey.ForRoom(roomId, "boxy"), default);
        sandbox.Seen[^2].Machine.ShouldBe("n=0");
        sandbox.Seen[^1].Machine.ShouldBe("n=0");
    }

    /// <summary>
    /// Both a person's key and a shared room agent's key name an agent; missing agents default to off, while scratch keys and invalid
    /// strings have no flag.
    /// </summary>
    [Fact]
    public async Task both_person_and_room_keys_name_their_agent_and_a_missing_agent_reads_off()
    {
        var store = f.Host.DocumentStore();
        await using (var session = store.LightweightSession())
        {
            session.Store(new AgentDefinition { Id = "boxy", OrgId = Guid.NewGuid(), DisplayName = "Boxy", Provider = "echo", Model = "m", MachineContainers = true });
            session.Store(new AgentDefinition { Id = "plain", OrgId = Guid.NewGuid(), DisplayName = "Plain", Provider = "echo", Model = "m" });
            await session.SaveChangesAsync();
        }
        var flags = new MartenMachineFlags(store);
        var person = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var sharedRoomWithBoxy = new Meshstead.Rooms.Room { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = Meshstead.Rooms.RoomKind.Shared, Name = "boxy-room", Agents = ["plain", "boxy"] };
        var sharedRoomPlainOnly = new Meshstead.Rooms.Room { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = Meshstead.Rooms.RoomKind.Shared, Name = "plain-room", Agents = ["plain"] };
        var sharedRoomEmpty = new Meshstead.Rooms.Room { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Kind = Meshstead.Rooms.RoomKind.Shared, Name = "empty-room", Agents = [] };
        await using (var session = store.LightweightSession())
        {
            session.Store(sharedRoomWithBoxy, sharedRoomPlainOnly, sharedRoomEmpty);
            await session.SaveChangesAsync();
        }

        (await flags.ForKeyAsync(WorkspaceKey.ForPerson(person, "boxy"), default)).ShouldBe(true);
        (await flags.ForKeyAsync(WorkspaceKey.ForPerson(person, "ghost"), default)).ShouldBe(false);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(roomId, "boxy"), default)).ShouldBe(true);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(roomId, "plain"), default)).ShouldBe(false);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(roomId, "ghost"), default)).ShouldBe(false);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(sharedRoomWithBoxy.Id), default)).ShouldBe(true);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(sharedRoomPlainOnly.Id), default)).ShouldBe(false);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(sharedRoomEmpty.Id), default)).ShouldBe(false);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(Guid.NewGuid()), default)).ShouldBe(false);
        (await flags.ForKeyAsync(WorkspaceKey.ForScratch(Guid.NewGuid()), default)).ShouldBeNull();
        (await flags.ForKeyAsync("not-a-key", default)).ShouldBeNull();
        // Control: another person's or room's key for the same agent reads the agent's flag.
        (await flags.ForKeyAsync(WorkspaceKey.ForPerson(Guid.NewGuid(), "boxy"), default)).ShouldBe(true);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(Guid.NewGuid(), "boxy"), default)).ShouldBe(true);
    }

    /// <summary>A sandbox that answers every request 204 and keeps the path and the machine header of each. A bare TCP listener: no port to race for.</summary>
    private sealed class StandIn : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public ConcurrentQueue<(string Path, string? Machine)> SeenQueue { get; } = new();
        public IReadOnlyList<(string Path, string? Machine)> Seen => SeenQueue.ToList();

        public StandIn()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        _ = Task.Run(() => AnswerAsync(client));
                    }
                    catch (OperationCanceledException) { }
                    catch (ObjectDisposedException) { }
                    catch (SocketException) { }
                }
            });
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                using var reader = new StreamReader(client.GetStream(), System.Text.Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(_stop.Token) ?? "";
                string? machine = null;
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                    if (header.StartsWith(MachineHeader.Name + ":", StringComparison.OrdinalIgnoreCase)) machine = header[(MachineHeader.Name.Length + 1)..].Trim();
                SeenQueue.Enqueue((requestLine.Split(' ')[1], machine));
                await client.GetStream().WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), _stop.Token);
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
