namespace Meshstead.Sandbox;

/// <summary>Bound from the <c>Sandbox</c> section. The host refuses to start without a token of at least 32 characters and an endpoint.</summary>
public sealed class SandboxSettings
{
    public const string Section = "Sandbox";
    public const int MinTokenLength = 32;

    /// <summary>The bearer token the core sends. A secret: never logged, never returned.</summary>
    public string Token { get; set; } = "";
    /// <summary>The engine's API socket, e.g. <c>unix:///run/podman/podman.sock</c>.</summary>
    public string Endpoint { get; set; } = "";
    public string Image { get; set; } = "localhost/meshstead-sandbox-runtime:local";
    public string Prefix { get; set; } = "meshstead-ws";
    public int IdleSeconds { get; set; } = 300;
    public int MemoryMb { get; set; } = 1024;
    public double Cpus { get; set; } = 1.0;
    public int PidsLimit { get; set; } = 256;
    public int TmpfsMb { get; set; } = 256;
    public int KeepCheckpoints { get; set; } = 10;
    public int CheckpointDays { get; set; } = 7;
    public int CheckpointSeconds { get; set; } = 30;
    public int CheckpointWaitSeconds { get; set; } = 15;

    // ---- SPIKE (spike/dev-workspace): the "dev" workspace profile. Never merged. ----------------------------------

    /// <summary>Comma-separated room ids whose room workspace (<c>r-…</c>) is a dev workspace; <c>*</c> for every room. Empty: none.</summary>
    public string DevRooms { get; set; } = "";
    public string DevImage { get; set; } = "localhost/meshstead-sandbox-dev:local";
    public int DevIdleSeconds { get; set; } = 7200;
    public int DevMemoryMb { get; set; } = 4096;
    public double DevCpus { get; set; } = 2.0;
    public int DevPidsLimit { get; set; } = 1024;
    public int DevTmpfsMb { get; set; } = 1024;
    /// <summary>The image the egress proxy runs in (needs python3). The runtime image has it.</summary>
    public string EgressImage { get; set; } = "localhost/meshstead-sandbox-runtime:local";
    /// <summary>Comma-separated hosts the proxy lets through; <c>*.x</c> matches any subdomain of x (not x itself).</summary>
    public string EgressAllow { get; set; } =
        "registry.npmjs.org,*.npmjs.org,pypi.org,files.pythonhosted.org,api.nuget.org,*.nuget.org,github.com,"
        + "*.githubusercontent.com,codeload.github.com,objects.githubusercontent.com,"
        + "mise.jdx.dev,mise-versions.jdx.dev,nodejs.org,astral.sh,*.astral.sh,deb.debian.org,security.debian.org";

    /// <summary>True when the key is the room workspace of a room listed in <see cref="DevRooms"/>.</summary>
    public bool IsDev(string key)
    {
        if (!key.StartsWith("r-", StringComparison.Ordinal) || !Guid.TryParseExact(key[2..], "N", out var room)) return false;
        foreach (var part in DevRooms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part == "*" || (Guid.TryParse(part, out var dev) && dev == room)) return true;
        return false;
    }

    /// <summary>The limits and image of the workspace's profile: dev for <see cref="IsDev"/>, scratch otherwise.</summary>
    public WorkspaceProfile ProfileFor(string key) => IsDev(key)
        ? new WorkspaceProfile(true, DevImage, DevMemoryMb, DevCpus, DevPidsLimit, DevTmpfsMb, DevIdleSeconds)
        : new WorkspaceProfile(false, Image, MemoryMb, Cpus, PidsLimit, TmpfsMb, IdleSeconds);
}

/// <summary>SPIKE: what differs between a scratch workspace and a dev workspace.</summary>
public sealed record WorkspaceProfile(bool Dev, string Image, int MemoryMb, double Cpus, int PidsLimit, int TmpfsMb, int IdleSeconds);
