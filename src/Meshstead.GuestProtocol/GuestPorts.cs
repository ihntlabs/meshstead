namespace Meshstead.GuestProtocol;

/// <summary>The version of the guest protocol. The guest agent says it in its <see cref="FrameType.Hello"/> reply.</summary>
public static class GuestWire
{
    public const int Version = 1;
}

/// <summary>
/// The vsock addresses of a microVM. Hybrid vsock is per VM, so every guest has the same CID. The host is CID 2 to the guest;
/// the host reaches the guest through cloud-hypervisor's unix socket (<c>CONNECT &lt;port&gt;\n</c>).
/// </summary>
public static class GuestPorts
{
    /// <summary>The guest agent's port. Below 1024, so only the guest's root can bind it.</summary>
    public const uint Agent = 600;

    /// <summary>The port the guest's forwarder connects to on the host for egress.</summary>
    public const uint Egress = 3128;

    /// <summary>The host's CID as a guest sees it: the only peer the agent accepts.</summary>
    public const uint HostCid = 2;

    /// <summary>Every guest's own CID.</summary>
    public const uint GuestCid = 3;
}

/// <summary>The fixed users of a guest.</summary>
public static class GuestUsers
{
    /// <summary>The workspace's agent: every agent exec runs as this uid and gid.</summary>
    public const int Agent = 10001;

    /// <summary>The egress forwarder: a uid of its own, so the agent's commands (10001) can neither signal it nor take its port.</summary>
    public const int Forwarder = 10002;
}
