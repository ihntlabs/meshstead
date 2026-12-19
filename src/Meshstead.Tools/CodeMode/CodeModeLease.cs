using System.Buffers.Text;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Immutable per-command authorization lease binding an ephemeral bearer token to one turn, workspace key,
/// speaker audience, and read-only toolset. Token comparisons are constant-time; revocation and budget
/// accounting are lock-free and atomic.
/// </summary>
public sealed class CodeModeLease : IDisposable
{
    private readonly byte[] _tokenUtf8;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _concurrency = new(CodeModeLimits.MaxConcurrencyPerLease, CodeModeLimits.MaxConcurrencyPerLease);
    private int _revoked;
    private int _callsUsed;
    private int _discoveryCallsUsed;
    private long _responseBytesUsed;

    private CodeModeLease(
        string workspaceKey,
        Guid turnId,
        TurnContext context,
        int delegationDepth,
        Guid? parentSubagentRunId,
        DateTimeOffset expiresAt,
        FrozenSet<string> allowedToolNames,
        string token,
        TimeProvider clock)
    {
        WorkspaceKey = workspaceKey;
        TurnId = turnId;
        Context = context;
        DelegationDepth = delegationDepth;
        ParentSubagentRunId = parentSubagentRunId;
        ExpiresAt = expiresAt;
        AllowedToolNames = allowedToolNames;
        Token = token;
        _tokenUtf8 = Encoding.UTF8.GetBytes(token);
        _clock = clock;
    }

    public string WorkspaceKey { get; }
    public Guid TurnId { get; }
    public TurnContext Context { get; }
    public int DelegationDepth { get; }
    public Guid? ParentSubagentRunId { get; }
    public DateTimeOffset ExpiresAt { get; }
    public FrozenSet<string> AllowedToolNames { get; }

    /// <summary>
    /// 256-bit CSPRNG base64url bearer token (43 chars). Exposed only for command environment injection
    /// and secret scrubbing — never logged or included in <see cref="ToString"/>.
    /// </summary>
    public string Token { get; }

    public bool IsLive => Volatile.Read(ref _revoked) == 0 && _clock.GetUtcNow() < ExpiresAt;

    public bool IsRevoked => Volatile.Read(ref _revoked) != 0;

    public TimeSpan RemainingTime
    {
        get
        {
            var remaining = ExpiresAt - _clock.GetUtcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public int CallsUsed => Volatile.Read(ref _callsUsed);

    public int RemainingCalls => Math.Max(0, CodeModeLimits.MaxCallsPerLease - Volatile.Read(ref _callsUsed));

    public int DiscoveryCallsUsed => Volatile.Read(ref _discoveryCallsUsed);

    public int RemainingDiscoveryCalls => Math.Max(0, CodeModeLimits.MaxDiscoveryCallsPerLease - Volatile.Read(ref _discoveryCallsUsed));

    public long ResponseBytesUsed => Interlocked.Read(ref _responseBytesUsed);

    /// <summary>
    /// Mints a new ephemeral Code Mode lease for a <c>p-</c> or <c>r-</c> workspace. Refuses scratch (<c>s-</c>)
    /// and MCP stdio (<c>m-</c>) keys unconditionally.
    /// </summary>
    public static CodeModeLease Mint(
        string workspaceKey,
        TurnContext context,
        FrozenSet<string> allowedToolNames,
        DateTimeOffset expiresAt,
        int delegationDepth = 0,
        Guid? parentSubagentRunId = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(allowedToolNames);

        if (string.IsNullOrEmpty(workspaceKey)
            || workspaceKey[0] is not ('p' or 'r')
            || Sandbox.Protocol.WorkspaceKey.IsScratch(workspaceKey)
            || Sandbox.Protocol.WorkspaceKey.IsMcp(workspaceKey)
            || !Sandbox.Protocol.WorkspaceKey.IsValid(workspaceKey))
        {
            throw new ArgumentException("Code Mode leases may only be minted for p- or r- workspaces.", nameof(workspaceKey));
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return new CodeModeLease(
            workspaceKey,
            context.Turn.Value,
            context,
            delegationDepth,
            parentSubagentRunId,
            expiresAt,
            allowedToolNames,
            token,
            clock ?? TimeProvider.System);
    }

    /// <summary>
    /// Checks <paramref name="candidate"/> against <see cref="Token"/> in constant time and verifies the lease is still live.
    /// </summary>
    public bool MatchesToken(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        var equal = CryptographicOperations.FixedTimeEquals(_tokenUtf8, candidateBytes);
        return equal && IsLive;
    }

    /// <summary>
    /// Checks <paramref name="candidateUtf8"/> against <see cref="Token"/> in constant time and verifies the lease is still live.
    /// </summary>
    public bool MatchesToken(ReadOnlySpan<byte> candidateUtf8)
    {
        if (candidateUtf8.IsEmpty) return false;
        var equal = CryptographicOperations.FixedTimeEquals(_tokenUtf8, candidateUtf8);
        return equal && IsLive;
    }

    /// <summary>Atomically reserves one tool call slot against <see cref="CodeModeLimits.MaxCallsPerLease"/>.</summary>
    public bool TryReserveCall()
    {
        while (true)
        {
            var current = Volatile.Read(ref _callsUsed);
            if (current >= CodeModeLimits.MaxCallsPerLease) return false;
            if (Interlocked.CompareExchange(ref _callsUsed, current + 1, current) == current)
                return true;
        }
    }

    /// <summary>Atomically reserves one <c>GET /v1/tools</c> discovery call against <see cref="CodeModeLimits.MaxDiscoveryCallsPerLease"/>.</summary>
    public bool TryReserveDiscovery()
    {
        while (true)
        {
            var current = Volatile.Read(ref _discoveryCallsUsed);
            if (current >= CodeModeLimits.MaxDiscoveryCallsPerLease) return false;
            if (Interlocked.CompareExchange(ref _discoveryCallsUsed, current + 1, current) == current)
                return true;
        }
    }

    /// <summary>
    /// Atomically reserves <paramref name="byteCount"/> response bytes against both
    /// <see cref="CodeModeLimits.MaxSingleResponseBytes"/> and <see cref="CodeModeLimits.MaxTotalResponseBytesPerLease"/>.
    /// </summary>
    public bool TryReserveResponseBytes(int byteCount)
    {
        if (byteCount < 0 || byteCount > CodeModeLimits.MaxSingleResponseBytes)
            return false;

        while (true)
        {
            var current = Interlocked.Read(ref _responseBytesUsed);
            if (current + byteCount > CodeModeLimits.MaxTotalResponseBytesPerLease)
                return false;
            if (Interlocked.CompareExchange(ref _responseBytesUsed, current + byteCount, current) == current)
                return true;
        }
    }

    public async Task<IDisposable> AcquireConcurrencySlotAsync(CancellationToken ct)
    {
        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        return new SlotReleaser(_concurrency);
    }

    /// <summary>Atomically revokes this lease. Idempotent.</summary>
    public void Revoke() => Interlocked.Exchange(ref _revoked, 1);

    public void Dispose() => Revoke();

    public override string ToString() =>
        $"CodeModeLease({WorkspaceKey}, Turn={TurnId}, Live={IsLive}, CallsUsed={CallsUsed})";

    private sealed class SlotReleaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                semaphore.Release();
        }
    }
}
