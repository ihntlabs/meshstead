using System.Net.Http.Headers;
using System.Text;
using Meshstead.Connections;
using Meshstead.Secrets;

namespace Meshstead.Tools.Git;

/// <summary>
/// The in-memory right to sign a Git provider's requests with one connection's credential: the provider's descriptor, the
/// connection's id, the account login and the secret, which is private and held only here. Made by the broker's resolver for one
/// command's window; the gate attaches it to admitted broker requests (<see cref="SignBasic"/>, <see cref="SignBearer"/>) under the same lock as revocation, so
/// a cut cannot land between the check and the header. Disposing it (window close, revocation, a failed resolution) drops the
/// secret; a disposed lease signs nothing. Its printed form, and every containing record's, holds the id and the provider only.
/// </summary>
public sealed class GitConnectionLease : IDisposable
{
    private string? _secret;

    internal GitConnectionLease(IGitConnectionKind provider, Guid connectionId, string account, string secret, IEphemeralSecretSource? ephemeralSource = null)
    {
        Provider = provider;
        ConnectionId = connectionId;
        Account = account;
        _secret = secret;
        EphemeralSource = ephemeralSource;
    }

    internal IEphemeralSecretSource? EphemeralSource { get; }

    internal void UpdateSecret(string refreshedSecret)
    {
        if (_secret is not null && !string.IsNullOrEmpty(refreshedSecret))
            _secret = refreshedSecret;
    }

    /// <summary>The provider this credential is for; the broker admits this provider's host only.</summary>
    public IGitConnectionKind Provider { get; }

    /// <summary>The connection the credential belongs to: what replacement, removal and audit key by.</summary>
    public Guid ConnectionId { get; }

    /// <summary>The account login the provider named when the connection was made: the Basic user.</summary>
    public string Account { get; }

    /// <summary>False once disposed: the secret is gone and nothing is signed.</summary>
    internal bool Live => _secret is not null;

    /// <summary>
    /// Attaches this connection's Basic credential (<c>base64(account:secret)</c>), which the provider's Git host takes, to
    /// <paramref name="request"/>. False, with no header attached, once disposed. Called only by the gate's own Sign, under the
    /// window lock, so the check and the attachment cannot be split by a revocation.
    /// </summary>
    internal bool SignBasic(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var secret = _secret;
        if (secret is null) return false;
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Account}:{secret}")));
        return true;
    }

    /// <summary>Attaches this connection's secret as a Bearer credential, which the provider's API hosts take; as <see cref="SignBasic"/>.</summary>
    internal bool SignBearer(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var secret = _secret;
        if (secret is null) return false;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return true;
    }

    /// <summary>Drops the secret; a lease never outlives the window or the revocation that disposed it.</summary>
    public void Dispose() => _secret = null;

    /// <summary>The id and the provider only: the secret, the account and any part of the credential are never printed.</summary>
    public override string ToString() => $"{nameof(GitConnectionLease)} {{ Provider = {Provider.Id}, ConnectionId = {ConnectionId} }}";
}
