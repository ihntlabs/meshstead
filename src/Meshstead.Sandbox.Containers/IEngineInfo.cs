using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Meshstead.Sandbox.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Containers;

/// <summary>What the engine behind <see cref="SandboxSettings.Endpoint"/> is, and which limits it can apply.</summary>
public interface IEngineInfo
{
    /// <summary>Throws when the engine can't be reached.</summary>
    Task<EngineInfo> GetAsync(CancellationToken ct);
}

/// <summary>IsPodman: Podman's own API answers. The three limits: whether that cgroup controller is delegated to the engine's user.</summary>
public sealed record EngineInfo(bool IsPodman, bool Rootless, bool MemoryLimit, bool PidsLimit, bool CpuLimit);

/// <summary>
/// Asks Podman's own endpoint, <c>libpod/info</c>, on the same socket: a plain HTTP request, since Docker.DotNet does not
/// know it. An engine without it (Docker, rootless or not) is not Podman.
/// </summary>
sealed class PodmanEngineInfo(IOptions<SandboxSettings> settings) : IEngineInfo
{
    // Podman 4 serves its own routes only under a version prefix (the bare /libpod/info is a 404 there); 4.0.0 is the
    // oldest libpod API that Podman 4 and 5 both serve.
    private const string InfoPath = "/v4.0.0/libpod/info";

    public async Task<EngineInfo> GetAsync(CancellationToken ct)
    {
        using var http = Client(settings.Value.Endpoint);
        using var response = await http.GetAsync(InfoPath, ct);
        if (response.StatusCode != HttpStatusCode.OK) return new EngineInfo(false, false, false, false, false);

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (JsonException)
        {
            return new EngineInfo(false, false, false, false, false);
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("host", out var host))
                return new EngineInfo(false, false, false, false, false);
            var rootless = host.TryGetProperty("security", out var security)
                && security.TryGetProperty("rootless", out var flag) && flag.ValueKind == JsonValueKind.True;
            var controllers = host.TryGetProperty("cgroupControllers", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(c => c.GetString()).ToHashSet(StringComparer.Ordinal)
                : [];
            return new EngineInfo(true, rootless, controllers.Contains("memory"), controllers.Contains("pids"), controllers.Contains("cpu"));
        }
    }

    /// <summary>An HTTP client for the engine's socket: <c>unix:///path</c>, or <c>tcp://</c> / <c>http://</c> host and port.</summary>
    private static HttpClient Client(string endpoint)
    {
        var uri = new Uri(endpoint);
        if (uri.Scheme == "unix")
        {
            var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(uri.LocalPath), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            };
            return new HttpClient(handler) { BaseAddress = new Uri("http://engine"), Timeout = TimeSpan.FromSeconds(10) };
        }
        var scheme = uri.Scheme == "tcp" ? "http" : uri.Scheme;
        return new HttpClient { BaseAddress = new UriBuilder(uri) { Scheme = scheme, Path = "/" }.Uri, Timeout = TimeSpan.FromSeconds(10) };
    }
}
