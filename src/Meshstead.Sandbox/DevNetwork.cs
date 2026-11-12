using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox;

/// <summary>
/// SPIKE (spike/dev-workspace). The network of dev workspaces: each dev workspace has its own internal Podman network
/// (no route out, and Podman's DNS on an internal network answers only its members' names), whose only other member is
/// the egress proxy, a container this service owns. The proxy also sits on one ordinary network with a route out. It
/// lets through HTTP (port 80) and CONNECT (port 443) to the hosts in <see cref="SandboxSettings.EgressAllow"/> only,
/// and refuses any name that resolves to an address that is not public (private, loopback, link-local, reserved),
/// connecting to the address it checked, never re-resolving.
/// </summary>
sealed class DevNetwork(IDockerClient docker, SandboxSettings settings, ILogger log)
{
    public const string ProxyAlias = "egress";
    public const int ProxyPort = 3128;
    public const string ProxyRole = "egress";

    public static string NetworkName(string prefix, string key) => $"{prefix}-net-{key}";
    private string OutNetwork => $"{settings.Prefix}-egress-out";
    private string ProxyName => $"{settings.Prefix}-egress";

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>The workspace's internal network exists, the proxy runs, and the proxy is on that network as <c>egress</c>.</summary>
    public async Task EnsureAsync(string key, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var net = NetworkName(settings.Prefix, key);
            await EnsureNetworkAsync(net, isInternal: true, key, ct);
            await EnsureNetworkAsync(OutNetwork, isInternal: false, null, ct);
            var proxy = await EnsureProxyAsync(ct);
            if (proxy.NetworkSettings?.Networks?.ContainsKey(net) != true)
            {
                await docker.Networks.ConnectNetworkAsync(net, new NetworkConnectParameters
                {
                    Container = proxy.ID,
                    EndpointConfig = new EndpointSettings { Aliases = [ProxyAlias] },
                }, ct);
                log.LogInformation("Connected the egress proxy to the network of {Workspace}", key);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task EnsureNetworkAsync(string name, bool isInternal, string? key, CancellationToken ct)
    {
        try
        {
            var existing = await docker.Networks.InspectNetworkAsync(name, ct);
            if (existing.Internal != isInternal) throw new InvalidOperationException($"Network {name} exists with the wrong internal flag.");
            return;
        }
        catch (DockerNetworkNotFoundException)
        {
        }
        catch (DockerApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
        }
        var labels = new Dictionary<string, string> { [SealFlags.OwnerLabel] = settings.Prefix };
        if (key is not null) labels[SealFlags.WorkspaceLabel] = key;
        await docker.Networks.CreateNetworkAsync(new NetworksCreateParameters
        {
            Name = name,
            Driver = "bridge",
            Internal = isInternal,
            Labels = labels,
        }, ct);
        log.LogInformation("Created network {Network} (internal: {Internal})", name, isInternal);
    }

    private async Task<ContainerInspectResponse> EnsureProxyAsync(CancellationToken ct)
    {
        try
        {
            var existing = await docker.Containers.InspectContainerAsync(ProxyName, ct);
            if (existing.State?.Running == true) return existing;
            await docker.Containers.RemoveContainerAsync(existing.ID, new ContainerRemoveParameters { Force = true }, ct);
        }
        catch (DockerContainerNotFoundException)
        {
        }

        var allow = settings.EgressAllow.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var created = await docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = ProxyName,
            Image = settings.EgressImage,
            User = SealFlags.User,
            Cmd = ["python3", "-I", "-u", "-c", ProxyScript, .. allow],
            WorkingDir = "/",
            Env = ["LANG=C.UTF-8", "TZ=UTC"],
            Labels = new Dictionary<string, string>
            {
                [SealFlags.OwnerLabel] = settings.Prefix,
                [SealFlags.RoleLabel] = ProxyRole,
            },
            HostConfig = new HostConfig
            {
                NetworkMode = OutNetwork,
                Privileged = false,
                ReadonlyRootfs = true,
                CapDrop = ["ALL"],
                SecurityOpt = ["no-new-privileges"],
                Init = true,
                Memory = 256L * 1024 * 1024,
                MemorySwap = 256L * 1024 * 1024,
                PidsLimit = 64,
            },
            NetworkingConfig = new NetworkingConfig
            {
                EndpointsConfig = new Dictionary<string, EndpointSettings> { [OutNetwork] = new EndpointSettings() },
            },
        }, ct);
        await docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
        log.LogInformation("Started the egress proxy");
        return await docker.Containers.InspectContainerAsync(created.ID, ct);
    }

    /// <summary>
    /// The proxy: Python's standard library only (the runtime image has python3). argv: the allowlist. It logs one line
    /// per request: the verdict, the method and host:port (never a path, header or body).
    /// </summary>
    internal const string ProxyScript = """
import asyncio, ipaddress, socket, sys, urllib.parse
ALLOW = [a.lower() for a in sys.argv[1:]]
PORT = 3128

def allowed(host):
    host = host.lower().rstrip('.')
    for a in ALLOW:
        if a.startswith('*.'):
            if host.endswith(a[1:]) and host != a[2:]:
                return True
        elif host == a:
            return True
    return False

def public(addr):
    ip = ipaddress.ip_address(addr.split('%')[0])
    if ip.version == 6 and ip.ipv4_mapped is not None:
        ip = ip.ipv4_mapped
    return ip.is_global and not ip.is_multicast

async def resolve(host, port):
    try:
        ipaddress.ip_address(host)
        return None  # an address literal is never on the allowlist
    except ValueError:
        pass
    infos = await asyncio.get_running_loop().getaddrinfo(host, port, type=socket.SOCK_STREAM)
    addrs = list(dict.fromkeys(i[4][0] for i in infos))
    # Every address the name has must be public: a name with one private address among public ones is refused.
    if not addrs or not all(public(a) for a in addrs):
        return None
    return sorted(addrs, key=lambda a: ':' in a)  # IPv4 first

async def pipe(src, dst):
    try:
        while True:
            data = await src.read(65536)
            if not data:
                break
            dst.write(data)
            await dst.drain()
    except Exception:
        pass
    finally:
        try:
            dst.close()
        except Exception:
            pass

async def deny(w, code, why, method, host, port):
    print(f'DENY {method} {host}:{port} {why}', flush=True)
    body = (why + '\n').encode()
    w.write(f'HTTP/1.1 {code} Refused\r\nContent-Type: text/plain\r\nContent-Length: {len(body)}\r\nConnection: close\r\n\r\n'.encode() + body)
    try:
        await w.drain()
    finally:
        w.close()

async def handle(r, w):
    try:
        line = await asyncio.wait_for(r.readline(), 30)
        parts = line.decode('latin-1').split()
        if len(parts) != 3:
            w.close(); return
        method, target, version = parts
        headers = []
        while True:
            h = await asyncio.wait_for(r.readline(), 30)
            if h in (b'\r\n', b'\n', b''):
                break
            headers.append(h)
            if len(headers) > 100:
                w.close(); return
        if method == 'CONNECT':
            host, _, port = target.rpartition(':')
            host = host.strip('[]')
            port = int(port) if port.isdigit() else 0
            if port != 443:
                return await deny(w, 403, 'only port 443 may be tunnelled', method, host, port)
        else:
            u = urllib.parse.urlsplit(target)
            host = u.hostname or ''
            port = u.port or 80
            if u.scheme != 'http' or port != 80:
                return await deny(w, 403, 'only http on port 80 is forwarded', method, host, port)
            path = (u.path or '/') + ('?' + u.query if u.query else '')
        if not allowed(host):
            return await deny(w, 403, 'not on the allowlist', method, host, port)
        try:
            addrs = await resolve(host, port)
        except Exception:
            addrs = None
        if not addrs:
            return await deny(w, 403, 'does not resolve to public addresses only', method, host, port)
        upstream = None
        for addr in addrs:
            try:
                upstream = await asyncio.wait_for(asyncio.open_connection(addr, port), 15)
                break
            except Exception:
                continue
        if upstream is None:
            return await deny(w, 502, 'could not connect', method, host, port)
        ur, uw = upstream
        print(f'ALLOW {method} {host}:{port}', flush=True)
        if method == 'CONNECT':
            w.write(b'HTTP/1.1 200 Connection established\r\n\r\n')
            await w.drain()
        else:
            # One request per connection: a second request on a kept-alive connection would skip the checks.
            kept = [h for h in headers if not h.lower().startswith((b'proxy-', b'connection:', b'keep-alive:'))]
            uw.write(f'{method} {path} {version}\r\n'.encode('latin-1') + b''.join(kept) + b'Connection: close\r\n\r\n')
            await uw.drain()
        await asyncio.gather(pipe(r, uw), pipe(ur, w))
    except Exception:
        try:
            w.close()
        except Exception:
            pass

async def main():
    server = await asyncio.start_server(handle, '0.0.0.0', PORT)
    print(f'egress proxy on {PORT}, allowing {len(ALLOW)} hosts', flush=True)
    async with server:
        await server.serve_forever()

asyncio.run(main())
""";
}
