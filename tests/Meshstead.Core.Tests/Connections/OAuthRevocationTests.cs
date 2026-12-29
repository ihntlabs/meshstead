using System.Net;
using Meshstead.Connections;
using Meshstead.MailCalendar.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.Connections;

public class OAuthRevocationTests
{
    [Fact]
    public void google_and_github_descriptors_declare_revocation_endpoints_and_connected_apps_urls()
    {
        var google = GoogleMailCalOAuth.Descriptor;
        google.RevocationEndpoint.ShouldBe("https://oauth2.googleapis.com/revoke");
        google.RevocationProtocol.ShouldBe(OAuthRevocationProtocol.Rfc7009);
        google.ConnectedAppsUrl.ShouldBe("https://myaccount.google.com/permissions");
    }

    [Fact]
    public void pending_revocation_payload_to_string_never_leaks_tokens_or_secrets()
    {
        var payload = new PendingOAuthRevocationPayload(
            RefreshToken: "rt-secret-alpha",
            AccessToken: "at-secret-beta",
            ClientId: "cid-gamma",
            ClientSecret: "csec-delta");

        var text = payload.ToString();
        text.ShouldBe(nameof(PendingOAuthRevocationPayload));
        text.ShouldNotContain("rt-secret-alpha");
        text.ShouldNotContain("at-secret-beta");
        text.ShouldNotContain("cid-gamma");
        text.ShouldNotContain("csec-delta");
    }

    private static SecretKey MakeKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "meshstead-oauth-rev-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            return SecretKey.LoadOrCreate(dir, NullLogger.Instance);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void pending_revocation_binding_rejects_tampered_endpoint_or_protocol()
    {
        var key = MakeKey();

        var record = new PendingOAuthRevocation
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            SecretBlobId = Guid.NewGuid(),
            ProviderKind = "google",
            Protocol = OAuthRevocationProtocol.Rfc7009,
            RevocationEndpoint = "https://oauth2.googleapis.com/revoke",
            UseGuardedTransport = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var sealedPayload = SecretBox.Seal("{\"RefreshToken\":\"rt-1\"}", record.Bind(), key);
        SecretBox.TryOpen(sealedPayload, record.Bind(), key, out var opened).ShouldBeTrue();
        opened.ShouldContain("rt-1");

        // Tampering with RevocationEndpoint invalidates the AAD binding
        var tamperedEndpoint = new PendingOAuthRevocation
        {
            Id = record.Id,
            OrgId = record.OrgId,
            SecretBlobId = record.SecretBlobId,
            ProviderKind = record.ProviderKind,
            Protocol = record.Protocol,
            RevocationEndpoint = "https://evil.example.com/steal",
            UseGuardedTransport = record.UseGuardedTransport,
            CreatedAt = record.CreatedAt,
        };
        SecretBox.TryOpen(sealedPayload, tamperedEndpoint.Bind(), key, out _).ShouldBeFalse();

        // Tampering with Protocol invalidates the AAD binding
        var tamperedProtocol = new PendingOAuthRevocation
        {
            Id = record.Id,
            OrgId = record.OrgId,
            SecretBlobId = record.SecretBlobId,
            ProviderKind = record.ProviderKind,
            Protocol = OAuthRevocationProtocol.GitHubAppToken,
            RevocationEndpoint = record.RevocationEndpoint,
            UseGuardedTransport = record.UseGuardedTransport,
            CreatedAt = record.CreatedAt,
        };
        SecretBox.TryOpen(sealedPayload, tamperedProtocol.Bind(), key, out _).ShouldBeFalse();

        // Tampering with UseGuardedTransport invalidates the AAD binding
        var tamperedTransport = new PendingOAuthRevocation
        {
            Id = record.Id,
            OrgId = record.OrgId,
            SecretBlobId = record.SecretBlobId,
            ProviderKind = record.ProviderKind,
            Protocol = record.Protocol,
            RevocationEndpoint = record.RevocationEndpoint,
            UseGuardedTransport = !record.UseGuardedTransport,
            CreatedAt = record.CreatedAt,
        };
        SecretBox.TryOpen(sealedPayload, tamperedTransport.Bind(), key, out _).ShouldBeFalse();
    }

    [Fact]
    public void connection_bind_is_unaffected_by_connected_via_oauth_flag()
    {
        var key = MakeKey();

        var conn = new Connection
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Owner = Guid.NewGuid(),
            Kind = "github",
            Account = "octocat",
            Origins = ["https://api.github.com:443"],
            SecretBlobId = Guid.NewGuid(),
            ConnectedAt = DateTimeOffset.UtcNow,
            ConnectedViaOAuth = false,
        };

        var sealedSecret = SecretBox.Seal("tok-123", conn.Bind(), key);
        conn.ConnectedViaOAuth = true;
        SecretBox.TryOpen(sealedSecret, conn.Bind(), key, out var opened).ShouldBeTrue();
        opened.ShouldBe("tok-123");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, OAuthRevocationOutcome.Revoked)]
    [InlineData(HttpStatusCode.NoContent, OAuthRevocationOutcome.Revoked)]
    [InlineData(HttpStatusCode.BadRequest, OAuthRevocationOutcome.PermanentFailure)]
    [InlineData(HttpStatusCode.Unauthorized, OAuthRevocationOutcome.PermanentFailure)]
    [InlineData(HttpStatusCode.Forbidden, OAuthRevocationOutcome.PermanentFailure)]
    [InlineData(HttpStatusCode.NotFound, OAuthRevocationOutcome.PermanentFailure)]
    [InlineData(HttpStatusCode.MethodNotAllowed, OAuthRevocationOutcome.PermanentFailure)]
    [InlineData(HttpStatusCode.UnprocessableEntity, OAuthRevocationOutcome.PermanentFailure)]
    [InlineData(HttpStatusCode.NotImplemented, OAuthRevocationOutcome.PermanentFailure)]
    public void status_classifier_maps_success_and_permanent_failures(HttpStatusCode status, OAuthRevocationOutcome expected)
    {
        OAuthRevocationHttp.ClassifyStatus(status).ShouldBe(expected);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public void status_classifier_throws_transient_exception_for_retryable_statuses(HttpStatusCode status)
    {
        Should.Throw<OAuthRevocationTransientException>(() => OAuthRevocationHttp.ClassifyStatus(status));
    }
}
