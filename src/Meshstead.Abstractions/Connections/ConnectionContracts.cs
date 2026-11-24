namespace Meshstead.Connections;

/// <summary>
/// One service a person can connect: what the secret card asks for, where the secret may be sent, and how a candidate is checked
/// before anything is stored. A plugin declares its kinds; the core stores the secret (encrypted) and signs each request with it, so
/// a kind never holds the secret.
/// <para>
/// A kind has either catalog hosts (<see cref="Hosts"/> non-empty, <see cref="AddressLabel"/> and <see cref="AddressHelp"/> null: the
/// service is at a known address) or asks for an address (<see cref="Hosts"/> empty, both set: the person types where the service is,
/// as for a service on their own network). Any other mix is not a kind.
/// </para>
/// </summary>
public interface IConnectionKind
{
    /// <summary>The kind's id, such as <c>fastmail</c>: stored on the connection, the values <c>ask_for_secret</c> takes for its <c>service</c>, and the key tools ask for.</summary>
    string Id { get; }

    /// <summary>The name the card, My connections and every sentence the agent gets use.</summary>
    string DisplayName { get; }

    /// <summary>The masked field's label, shown by the server part of the card.</summary>
    string SecretLabel { get; }

    /// <summary>One line saying where to make the secret. Server-rendered, so the agent cannot rewrite it.</summary>
    string SecretHelp { get; }

    /// <summary>The service's own help page, shown as a link beside <see cref="SecretHelp"/> (menu paths change; the page is the authority). Null for none.</summary>
    string? HelpUrl { get; }

    /// <summary>
    /// A catalog kind's hosts: the only hosts the secret may be sent to, each over https on port 443. The store records them as
    /// origins (<c>https://api.fastmail.com:443</c>) when a connection is saved. Empty for a kind that asks for an address.
    /// </summary>
    IReadOnlyList<string> Hosts { get; }

    /// <summary>The label of the address field of a kind that asks for one. Null for a catalog kind.</summary>
    string? AddressLabel { get; }

    /// <summary>The help line under the address field. Null for a catalog kind.</summary>
    string? AddressHelp { get; }

    /// <summary>How the secret is attached to a request. The core attaches it, so it must know how.</summary>
    ConnectionAuth Auth { get; }

    /// <summary>
    /// Checks a candidate before anything is stored: <paramref name="http"/> is bound to the candidate's origin (its
    /// <c>BaseAddress</c>, for a kind that asks for an address) and signs each request with the candidate secret. Answers the
    /// account to show or the sentence to give the person. Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="ct"/> is cancelled; every other failure (the request failing, the client's timeout, a body over the client's cap)
    /// is answered as a <see cref="ConnectionCheck.Problem"/>.
    /// </summary>
    Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct);
}

/// <summary>How the core attaches a secret to a request.</summary>
public enum ConnectionAuth
{
    /// <summary>An <c>Authorization: Bearer</c> header.</summary>
    Bearer,
}

/// <summary>
/// A connection kind that is also a Git provider: what the Git broker needs to rewrite an ordinary command's Git transport and to
/// attach the stored credential in core memory. A kind declares the descriptor; the catalog of <see cref="IGitConnectionKind"/>s the
/// registered kinds make is validated and read by the core, so no provider name or setup literal belongs in the broker.
/// </summary>
public interface IGitConnectionKind : IConnectionKind
{
    /// <summary>The provider's canonical Git host, such as <c>git.example.com</c>: the host the broker dials and admits.</summary>
    string GitHost { get; }

    /// <summary>The exact prefix of the provider's ordinary HTTPS remotes, <c>https://{GitHost}/</c>: what the workspace's Git is
    /// configured to rewrite to the broker.</summary>
    string HttpsRemotePrefix { get; }

    /// <summary>How the broker attaches the stored credential to an admitted Git request. The core constructs it from the stored
    /// account and secret; the kind never holds the secret.</summary>
    GitConnectionAuth GitAuthentication { get; }

    /// <summary>
    /// The provider's API hosts the core also signs for (with Bearer), such as <c>api.example.com</c>: each canonical as
    /// <see cref="GitHost"/> is, among the kind's <see cref="IConnectionKind.Hosts"/> (so a connection records it), no kind's
    /// <see cref="GitHost"/> and no other kind's API host. Empty for a provider whose API is not signed for.
    /// </summary>
    IReadOnlyList<string> ApiHosts => [];
}

/// <summary>How the Git broker attaches a stored credential to an admitted request.</summary>
public enum GitConnectionAuth
{
    /// <summary>HTTP Basic from the stored account name and secret (<c>base64(account:secret)</c>).</summary>
    BasicAccountPassword,
}

/// <summary>The answer of <see cref="IConnectionKind.CheckAsync"/>: exactly one of the account and the problem is set.</summary>
/// <param name="Account">What to show for the connection (an address, a name): set when the candidate was accepted.</param>
/// <param name="Problem">The sentence for the person: set when it was not.</param>
/// <param name="CommitName">The name Git records on a commit made with this connection; null when the service gives none.</param>
/// <param name="CommitEmail">The email Git records with it; null when the service gives none.</param>
public sealed record ConnectionCheck(string? Account, string? Problem, string? CommitName = null, string? CommitEmail = null);

/// <summary>
/// The only way a tool reaches a connection: the call's own speaker, this kind. It takes no person, id or context, so a tool cannot
/// ask for someone else's connection; the core binds it to the call being run.
/// </summary>
public interface IConnectionAccess
{
    /// <summary>The speaker's connection of <paramref name="kind"/>, ready to use, or the sentence that says why it is not.</summary>
    Task<ConnectionUse> ForSpeakerAsync(string kind, CancellationToken ct);
}

/// <summary>
/// A connection ready to use, or why it is not. <see cref="Http"/> is bound to the connection's recorded origins (with a
/// <c>BaseAddress</c> for a kind that asks for an address) and signs each request with the secret, which the tool never sees.
/// Disposing it drops the client, and with it the secret.
/// </summary>
public sealed class ConnectionUse : IDisposable
{
    /// <summary>The signing client; null when the connection is not usable (see <see cref="Refusal"/>).</summary>
    public HttpClient? Http { get; init; }

    /// <summary>The connection's id: what a standing approval for it is keyed by. <see cref="Guid.Empty"/> when it is not usable.</summary>
    public Guid ConnectionId { get; init; }

    /// <summary>
    /// The recorded origin, as its canonical text (<c>http://10.0.0.20:80</c>), of a kind that asks for an address: what a standing
    /// approval for it is keyed by. <see cref="Http"/>'s <c>BaseAddress</c> is not that text (it drops a default port). Null for a
    /// catalog kind, and when the connection is not usable.
    /// </summary>
    public string? Origin { get; init; }

    /// <summary>What the connection shows as: for the card and for the tool's own lines.</summary>
    public string? Account { get; init; }

    /// <summary>The fixed sentence for the model when the connection is not usable. Null when it is.</summary>
    public string? Refusal { get; init; }

    public void Dispose() => Http?.Dispose();
}

/// <summary>
/// A request of <see cref="ConnectionUse.Http"/> was not let through to its origin now. Its message is the sentence for the model: to
/// connect again when the address it was allowed at has changed or an admin removed it, or that connecting again won't help when the
/// address is one this server never reaches (its own machine, loopback, its own networks, or a private address for a service on the
/// internet). Nothing was sent.
/// </summary>
public sealed class ConnectionNotAllowedException(string message) : Exception(message);

/// <summary>
/// A request of <see cref="ConnectionUse.Http"/> failed on its way: the connection, the name having no address, or the answer (one longer
/// than the client reads, however it is read). Its message names the host and what failed and nothing else: never the request, its
/// headers or the secret. It has no inner exception for the same reason.
/// </summary>
public sealed class ConnectionFailedException(string message) : Exception(message);

/// <summary>
/// A request of <see cref="ConnectionUse.Http"/> was not one the core sends: not to a recorded origin, or carrying an <c>Authorization</c>,
/// <c>Host</c> or <c>Proxy-Authorization</c> header of its own. Nothing was sent. For a tool this is a bug in the tool, not something to
/// tell the person.
/// </summary>
public sealed class ConnectionRefusedException(string message) : Exception(message);
