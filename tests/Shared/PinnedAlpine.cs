namespace Meshstead.TestSupport;

/// <summary>
/// The image nested containers run in the machine rows: alpine, pinned by digest, pulled by the host's engine once (that needs the
/// network on a cold cache, as the runtime image's bases do; the rows are not gated) and loaded as <c>/workspace/alpine.tar</c>.
/// The command <see cref="Load"/> loads it there and names it <c>docker.io/library/alpine:latest</c>.
/// </summary>
internal static class PinnedAlpine
{
    /// <summary>alpine:latest (3.24.4) on 2026-11-18, the manifest list.</summary>
    public const string Image = "docker.io/library/alpine@sha256:0f49f331d9212aff11b932863be4eb01cdf962969aa86dab7d1ee21ac6f5f52b";

    /// <summary>Run as the agent in the machine after loading <c>/workspace/alpine.tar</c>: prints <c>loaded</c>.</summary>
    public const string Load =
        "image=$(podman load -q -i /workspace/alpine.tar | sed -n 's/^Loaded image: //p') && podman tag \"$image\" docker.io/library/alpine:latest && echo loaded";
}
