namespace Meshstead.GuestProtocol;

/// <summary>
/// The size limits of the guest protocol, per direction (the microVM plan, §3). Every frame is checked against them before its
/// payload is read, on both sides, so neither side ever allocates more than a frame's limit for a peer.
/// </summary>
public static class GuestLimits
{
    /// <summary>The boot's secret, in <see cref="FrameType.Hello"/> and <see cref="FrameType.Auth"/>.</summary>
    public const int SecretBytes = 32;

    /// <summary>
    /// Host to guest: an <see cref="FrameType.Exec"/> request. A command may be 32,000 bytes, and the zip script and the
    /// environment come on top, so this is far above both.
    /// </summary>
    public const int ExecBytes = 256 * 1024;

    /// <summary>Host to guest: one <see cref="FrameType.Stdin"/> frame.</summary>
    public const int StdinBytes = 64 * 1024;

    /// <summary>Guest to host: one <see cref="FrameType.Stdout"/> or <see cref="FrameType.Stderr"/> frame.</summary>
    public const int OutputBytes = 64 * 1024;

    /// <summary>cloud-hypervisor's answer to <c>CONNECT &lt;port&gt;\n</c> (<c>OK &lt;port&gt;\n</c>), newline included.</summary>
    public const int ConnectReplyBytes = 32;

    /// <summary>Most argv entries, environment entries, in one request.</summary>
    public const int MaxListEntries = 4096;
}
