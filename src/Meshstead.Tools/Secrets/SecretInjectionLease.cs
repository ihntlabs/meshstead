using System.Collections.Frozen;
using System.Security.Cryptography;
using Meshstead.Orgs;

namespace Meshstead.Secrets;

/// <summary>
/// One host-bound secret placeholder entry attached to a command's egress window.
/// Not a record, so <see cref="ToString"/> never prints <see cref="RealValue"/> or ephemeral secret values.
/// </summary>
public sealed class SecretInjectionEntry
{
    private readonly FrozenSet<string> _allowedHostSet;

    public SecretInjectionEntry(
        string secretName,
        string placeholder,
        string realValue,
        IReadOnlyList<string> allowedHosts,
        bool allowUrlSubstitution = false,
        bool allowBodySubstitution = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(secretName);
        ArgumentException.ThrowIfNullOrEmpty(placeholder);
        ArgumentNullException.ThrowIfNull(realValue);
        ArgumentNullException.ThrowIfNull(allowedHosts);
        SecretName = secretName;
        Placeholder = placeholder;
        RealValue = realValue;
        AllowedHosts = [.. allowedHosts.Select(h => h.ToLowerInvariant())];
        _allowedHostSet = AllowedHosts.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        AllowUrlSubstitution = allowUrlSubstitution;
        AllowBodySubstitution = allowBodySubstitution;
    }

    public SecretInjectionEntry(
        string secretName,
        string placeholder,
        IEphemeralSecretSource ephemeralSource,
        IReadOnlyList<string> allowedHosts,
        bool allowUrlSubstitution = false,
        bool allowBodySubstitution = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(secretName);
        ArgumentException.ThrowIfNullOrEmpty(placeholder);
        ArgumentNullException.ThrowIfNull(ephemeralSource);
        ArgumentNullException.ThrowIfNull(allowedHosts);
        SecretName = secretName;
        Placeholder = placeholder;
        RealValue = "";
        EphemeralSource = ephemeralSource;
        AllowedHosts = [.. allowedHosts.Select(h => h.ToLowerInvariant())];
        _allowedHostSet = AllowedHosts.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        // Ephemeral OAuth credentials are strictly header-only regardless of caller flags.
        AllowUrlSubstitution = false;
        AllowBodySubstitution = false;
    }

    public string SecretName { get; }
    public string Placeholder { get; }
    internal string RealValue { get; }
    internal IEphemeralSecretSource? EphemeralSource { get; }
    public bool IsEphemeral => EphemeralSource is not null;
    public IReadOnlyList<string> AllowedHosts { get; }
    public bool AllowUrlSubstitution { get; }
    public bool AllowBodySubstitution { get; }

    public bool AllowsHost(string host) => WorkspaceNetworkAllowlist.Allows(host, _allowedHostSet);

    internal bool AllowsLocation(SecretSubstitutionLocation location) => location switch
    {
        SecretSubstitutionLocation.Header => true,
        SecretSubstitutionLocation.Url => !IsEphemeral && AllowUrlSubstitution,
        SecretSubstitutionLocation.Body => !IsEphemeral && AllowBodySubstitution,
        _ => false,
    };

    public override string ToString() => $"SecretInjectionEntry({SecretName})";
}

/// <summary>
/// In-memory lease of host-bound secret placeholders for one command's egress window.
/// Owned and disposed by <c>EgressWindow</c> on command exit or org cut.
/// </summary>
public sealed class SecretInjectionLease : IDisposable
{
    private readonly object _gate = new();
    private readonly List<SecretInjectionEntry> _entries;
    private bool _live = true;

    public SecretInjectionLease(IEnumerable<SecretInjectionEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries = [.. entries];
    }

    public bool Live
    {
        get
        {
            lock (_gate) return _live;
        }
    }

    public IReadOnlyList<SecretInjectionEntry> EntriesSnapshot()
    {
        lock (_gate)
        {
            return _live ? [.. _entries] : [];
        }
    }

    public bool AllowsAnyHost(string host)
    {
        lock (_gate)
        {
            if (!_live) return false;
            foreach (var entry in _entries)
            {
                if (entry.AllowsHost(host)) return true;
            }
            return false;
        }
    }

    public static string NewPlaceholder() =>
        UserSecretRules.PlaceholderPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public void Dispose()
    {
        lock (_gate)
        {
            _live = false;
            _entries.Clear();
        }
    }
}
