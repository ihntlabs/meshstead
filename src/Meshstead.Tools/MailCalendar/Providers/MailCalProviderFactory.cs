using Meshstead.Connections;
using Meshstead.MailCalendar.Providers;
using Meshstead.Tools;

namespace Meshstead.MailCalendar;

/// <summary>
/// Builds <see cref="IMailProvider"/> and <see cref="ICalendarProvider"/> instances from a <see cref="MailCalAccount"/> and
/// its unsealed <see cref="MailCalSecretPayload"/>, binding every network call through <see cref="IMailCalTransport"/> and
/// <see cref="ApprovedDestination"/>.
/// </summary>
public sealed class MailCalProviderFactory(
    IMailCalTransport transport,
    InternalDestinations destinations,
    MailCalAccountStore store,
    TimeProvider clock,
    IOAuthClientResolver? oauthClients = null)
{
    public sealed record ProviderSession(IMailProvider? Mail, ICalendarProvider? Calendar, IDisposable? Lease) : IDisposable
    {
        public void Dispose() => Lease?.Dispose();
    }

    public async Task<ProviderSession> OpenAsync(MailCalAccount account, MailCalSecretPayload secret, CancellationToken ct)
    {
        var org = new OrgId(account.OrgId);
        var approved = await ApprovedForAccountAsync(org, account, ct);
        var effectiveSecret = secret;
        var usedOrgClient = false;
        if (account.Kind == MailCalAccountKind.Google
            && oauthClients is not null
            && (string.IsNullOrWhiteSpace(secret.ClientId) || string.IsNullOrWhiteSpace(secret.ClientSecret)))
        {
            var resolved = await oauthClients.ResolveAsync(account.OrgId, GoogleMailCalOAuth.ProviderId, ct);
            if (resolved is not null)
            {
                usedOrgClient = true;
                effectiveSecret = secret with
                {
                    ClientId = string.IsNullOrWhiteSpace(secret.ClientId) ? resolved.ClientId : secret.ClientId,
                    ClientSecret = string.IsNullOrWhiteSpace(secret.ClientSecret) ? resolved.ClientSecret : secret.ClientSecret,
                };
            }
        }
        return CreateSession(account, effectiveSecret, approved, (updated, tokenCt) =>
        {
            var toPersist = usedOrgClient ? updated with { ClientId = null, ClientSecret = null } : updated;
            return store.UpdateSecretAsync(account, toPersist, clock.GetUtcNow(), tokenCt);
        });
    }

    /// <summary>Builds a provider session directly (used during account verification before persistence).</summary>
    public ProviderSession CreateSession(
        MailCalAccount account,
        MailCalSecretPayload secret,
        IReadOnlyList<ApprovedDestination> approved,
        Func<MailCalSecretPayload, CancellationToken, Task>? onTokenRefreshed = null)
    {
        switch (account.Kind)
        {
            case MailCalAccountKind.Jmap:
            {
                var baseUri = new Uri(account.Endpoint);
                var http = transport.CreateHttpClient(approved);
                var token = secret.BearerToken ?? secret.Password ?? "";
                return new ProviderSession(new JmapMailProvider(http, baseUri, token), null, http);
            }
            case MailCalAccountKind.Imap:
            {
                if (!MailCalRules.TryParseHostPort(account.Endpoint, account.UseTls ? 993 : 143, out var host, out var port, out _, out var err))
                    throw new MailCalProviderException(err ?? "Invalid IMAP endpoint.");
                string? smtpHost = null;
                var smtpPort = account.SmtpUseTls ? 465 : 587;
                if (!string.IsNullOrWhiteSpace(account.SmtpEndpoint)
                    && MailCalRules.TryParseHostPort(account.SmtpEndpoint, smtpPort, out var sh, out var sp, out _, out _))
                {
                    smtpHost = sh;
                    smtpPort = sp;
                }
                var user = secret.Username ?? account.AccountAddress;
                var pass = secret.Password ?? secret.BearerToken ?? "";
                var mail = new ImapMailProvider(transport, host, port, account.UseTls, user, pass, approved, smtpHost, smtpPort, account.SmtpUseTls);
                return new ProviderSession(mail, null, null);
            }
            case MailCalAccountKind.CalDav:
            {
                var baseUri = new Uri(account.Endpoint);
                var http = transport.CreateHttpClient(approved);
                var useBearer = !string.IsNullOrEmpty(secret.BearerToken) && string.IsNullOrEmpty(secret.Username);
                var cred = useBearer ? secret.BearerToken! : secret.Password ?? secret.BearerToken ?? "";
                var cal = new CalDavProvider(http, baseUri, secret.Username ?? account.AccountAddress, cred, useBearer, account.DefaultCalendarId, account.AccountAddress);
                return new ProviderSession(null, cal, http);
            }
            case MailCalAccountKind.Google:
            {
                var http = transport.CreateHttpClient(approved);
                var tokens = new GoogleOAuthTokenSource(http, secret, clock, onTokenRefreshed);
                return new ProviderSession(
                    new GoogleMailProvider(tokens),
                    new GoogleCalendarProvider(tokens, account.DefaultCalendarId),
                    http);
            }
            default:
                throw new MailCalProviderException($"Unsupported account kind '{account.Kind}'.");
        }
    }

    private async Task<IReadOnlyList<ApprovedDestination>> ApprovedForAccountAsync(OrgId org, MailCalAccount account, CancellationToken ct)
    {
        var list = new List<ApprovedDestination>();
        await TryAddApprovedAsync(org, account.Endpoint, account.Kind == MailCalAccountKind.Imap ? (account.UseTls ? 993 : 143) : 443, list, ct);
        if (!string.IsNullOrWhiteSpace(account.SmtpEndpoint))
            await TryAddApprovedAsync(org, account.SmtpEndpoint, account.SmtpUseTls ? 465 : 587, list, ct);
        return list;
    }

    private async Task TryAddApprovedAsync(OrgId org, string endpoint, int defaultPort, List<ApprovedDestination> list, CancellationToken ct)
    {
        string? host = null;
        int port = defaultPort;
        if (Origin.TryParse(endpoint, out var origin))
        {
            host = origin.Host;
            port = origin.Port;
        }
        else if (MailCalRules.TryParseHostPort(endpoint, defaultPort, out var h, out var p, out _, out _))
        {
            host = h;
            port = p;
        }
        if (host is null) return;

        if (await destinations.FindAsync(org, host, port, ct) is { Addresses.Count: > 0 } entry)
            list.Add(ApprovedDestination.Of(entry));
    }
}
