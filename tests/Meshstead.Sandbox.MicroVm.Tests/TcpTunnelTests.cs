using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.GuestAgent;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.MicroVm.Tests;

public class TcpTunnelTests
{
    private static async Task<(Stream Host, Stream Agent)> StreamPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var client = new TcpClient();
            var accept = listener.AcceptTcpClientAsync();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var server = await accept;
            return (client.GetStream(), server.GetStream());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task relays_bidirectional_bytes_through_guest_connection()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        binding.Hello(secret.Bytes.Span);
        var (hostStream, agentStream) = await StreamPairAsync();

        // Start a real loopback echo server inside test process.
        var appListener = new TcpListener(IPAddress.Loopback, 0);
        appListener.Start();
        var appPort = ((IPEndPoint)appListener.LocalEndpoint).Port;
        var appTask = Task.Run(async () =>
        {
            using var accepted = await appListener.AcceptTcpClientAsync();
            await using var ns = accepted.GetStream();
            await ns.CopyToAsync(ns);
        });

        try
        {
            var agentTask = new Connection(
                agentStream,
                binding,
                _ => throw new InvalidOperationException("Exec not expected"),
                new GuestHello(GuestWire.Version, WorkspaceState.Ok),
                dialTcp: (p, ct) => TcpTunnel.DialLoopbackAsync(p, ct)).RunAsync();

            await using var tunnel = await GuestClient.ConnectTcpAsync(_ => Task.FromResult(hostStream), secret, appPort, default);
            await tunnel.WriteAsync("ping-preview"u8.ToArray());
            if (tunnel is NetworkStream ns) ns.Socket.Shutdown(SocketShutdown.Send);

            using var reader = new StreamReader(tunnel, Encoding.UTF8, leaveOpen: true);
            (await reader.ReadToEndAsync()).ShouldBe("ping-preview");
            await appTask;
            await agentTask;
        }
        finally
        {
            appListener.Stop();
        }
    }

    [Fact]
    public async Task refuses_forwarder_port_and_maps_closed_port_and_capacity_limit()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        binding.Hello(secret.Bytes.Span);

        // 1. Forwarder port 3128 is refused with PortRefused.
        var (host1, agent1) = await StreamPairAsync();
        var task1 = new Connection(agent1, binding, _ => new Process(), new GuestHello(GuestWire.Version, WorkspaceState.Ok)).RunAsync();
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            GuestClient.ConnectTcpAsync(_ => Task.FromResult(host1), secret, Forwarder.Port, default));
        await task1;

        // 2. Closed port throws SandboxTcpConnectException.
        var (host2, agent2) = await StreamPairAsync();
        var task2 = new Connection(
            agent2,
            binding,
            _ => new Process(),
            new GuestHello(GuestWire.Version, WorkspaceState.Ok),
            dialTcp: (_, _) => Task.FromResult<Stream?>(null)).RunAsync();
        await Should.ThrowAsync<SandboxTcpConnectException>(() =>
            GuestClient.ConnectTcpAsync(_ => Task.FromResult(host2), secret, 5173, default));
        await task2;

        // 3. Exhausted cap fails fast with SandboxTcpConnectException.
        using var fullCap = new SemaphoreSlim(0, 1);
        var (host3, agent3) = await StreamPairAsync();
        var task3 = new Connection(
            agent3,
            binding,
            _ => new Process(),
            new GuestHello(GuestWire.Version, WorkspaceState.Ok),
            tcpCap: fullCap).RunAsync();
        await Should.ThrowAsync<SandboxTcpConnectException>(() =>
            GuestClient.ConnectTcpAsync(_ => Task.FromResult(host3), secret, 5173, default));
        await task3;
    }
}
