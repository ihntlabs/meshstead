using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Git;

/// <summary>
/// The fixed per-command environment a run's non-secret Git transport descriptors (<see cref="RunRequest.GitTransports"/>)
/// become, nothing else: for each descriptor, one numbered <c>GIT_CONFIG_*</c> pair that rewrites the provider's ordinary
/// HTTPS remote prefix to a plain-HTTP URL on port 443 of the same host, so the workspace's Git speaks to its own proxy in
/// the only framing the egress admits for this, under one <c>GIT_CONFIG_COUNT</c>; and <c>GIT_TERMINAL_PROMPT=0</c>, so a
/// refused Git never waits on a credential prompt. The saved remote stays HTTPS; only the transport is rewritten. The first
/// descriptor with a commit identity adds <c>user.name</c> and <c>user.email</c> under the same count, and the descriptors' signed
/// hosts become one variable (<see cref="SignedHostsVariable"/>), joined with commas, that a tool in the workspace reads.
/// <para>
/// The descriptors are validated here, before anything runs: at most <see cref="SandboxLimits.MaxGitTransports"/>, each a
/// canonical kind id and host, none repeated. The host is read with <see cref="GitHost.IsCanonical"/>, the one grammar the
/// core's provider catalog reads too, so a catalog-valid provider is never refused at the sandbox; it is interpolated into
/// fixed environment text, so only that spelling is accepted. Provider-neutral: the kind is validated and carried for
/// matching only, never emitted, so no provider name or literal belongs in this file.
/// </para>
/// </summary>
public static class GitEnvironment
{
    /// <summary>The most descriptors one run may name; the protocol's cap (<see cref="SandboxLimits.MaxGitTransports"/>).</summary>
    public const int MaxTransports = SandboxLimits.MaxGitTransports;

    /// <summary>The most signed hosts one descriptor may name.</summary>
    public const int MaxSignedHosts = 8;

    /// <summary>The variable that names the run's signed hosts to the command.</summary>
    public const string SignedHostsVariable = "MESHSTEAD_SIGNED_HOSTS";

    public const string TooMany = "At most 8 Git transports can be named in one run.";
    public const string BadKind = "A Git transport's kind is not a kind id.";
    public const string BadHost = "A Git transport's host is not a canonical host.";
    public const string Duplicate = "The same Git transport is named twice.";
    public const string BadSignedHost = "A Git transport's signed host is not a canonical host.";
    public const string BadIdentity = "A Git transport's commit identity is not usable.";

    /// <summary>
    /// The run's descriptors as the fixed environment, or null when there are none (the run's environment is then exactly the
    /// machine's). <paramref name="transports"/> null or empty is none; anything else must validate.
    /// </summary>
    /// <exception cref="ArgumentException">A descriptor is not a canonical kind/host pair, one is repeated, there are more than
    /// <see cref="MaxTransports"/>, a signed host is not canonical or is named elsewhere, or a commit identity is not one: the message is the fixed sentence the API answers with. A JSON null kind or host is the
    /// refusal's own case, never a null reference.</exception>
    public static IReadOnlyList<string>? For(IReadOnlyList<GitTransport>? transports)
    {
        if (transports is null || transports.Count == 0) return null;
        if (transports.Count > MaxTransports) throw new ArgumentException(TooMany);

        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transport in transports)
        {
            if (transport?.Kind is not { } kind || !IsKindId(kind)) throw new ArgumentException(BadKind);
            if (!GitHost.IsCanonical(transport.Host)) throw new ArgumentException(BadHost);
            if (!kinds.Add(kind) || !hosts.Add(transport.Host)) throw new ArgumentException(Duplicate);
            if (transport.CommitName is not null || transport.CommitEmail is not null)
                if (!CommitIdentity.IsName(transport.CommitName) || !CommitIdentity.IsEmail(transport.CommitEmail)) throw new ArgumentException(BadIdentity);
        }

        // After every host is known: a signed host is no descriptor's Git host, whichever comes first.
        List<string> signed = [];
        foreach (var transport in transports)
        {
            var named = transport.SignedHosts ?? [];
            if (named.Count > MaxSignedHosts) throw new ArgumentException(BadSignedHost);
            foreach (var host in named)
            {
                if (!GitHost.IsCanonical(host) || hosts.Contains(host) || signed.Contains(host, StringComparer.Ordinal)) throw new ArgumentException(BadSignedHost);
                signed.Add(host);
            }
        }

        List<(string Key, string Value)> config = [.. transports.Select(t => ($"url.http://{t.Host}:443/.insteadOf", $"https://{t.Host}/"))];
        if (transports.FirstOrDefault(t => t.CommitName is not null) is { } author)
        {
            config.Add(("user.name", author.CommitName!));
            config.Add(("user.email", author.CommitEmail!));
        }

        List<string> env = [$"GIT_CONFIG_COUNT={config.Count}"];
        for (var i = 0; i < config.Count; i++)
        {
            env.Add($"GIT_CONFIG_KEY_{i}={config[i].Key}");
            env.Add($"GIT_CONFIG_VALUE_{i}={config[i].Value}");
        }
        env.Add("GIT_TERMINAL_PROMPT=0");
        if (signed.Count > 0) env.Add($"{SignedHostsVariable}={string.Join(',', signed)}");
        return env;
    }

    // The shape registered connection-kind ids have: a lower-case ASCII letter or digit, then lower-case letters, digits,
    // hyphens and underscores, at most 32 characters. The kind is never emitted into the environment, so this is a sanity
    // bound on the wire's shape, not a security boundary.
    private static bool IsKindId(string? kind)
    {
        if (kind is null || kind.Length is < 1 or > 32 || !(char.IsAsciiLetterLower(kind[0]) || char.IsAsciiDigit(kind[0]))) return false;
        return kind.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');
    }
}
