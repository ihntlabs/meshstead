using Meshstead.Orgs;

namespace Meshstead.Core.Tests.Orgs;

public class InviteTests
{
    [Fact]
    public void issue_hashes_raw_code_with_sha256_for_document_id()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var personId = Guid.NewGuid();

        var (invite, rawCode) = Invite.Issue(personId, now);

        rawCode.ShouldNotBeNullOrWhiteSpace();
        Convert.FromBase64String(rawCode.Replace('-', '+').Replace('_', '/') + "=").Length.ShouldBe(32);
        invite.Id.ShouldNotBe(rawCode);
        invite.Id.Length.ShouldBe(64);
        invite.Id.ShouldBe(Invite.HashCode(rawCode));
        invite.Id.ShouldBe(invite.Id.ToLowerInvariant());
        invite.PersonId.ShouldBe(personId);
        invite.ExpiresAt.ShouldBe(now + Invite.Lifetime);
        invite.IsRecovery.ShouldBeFalse();
    }
}
