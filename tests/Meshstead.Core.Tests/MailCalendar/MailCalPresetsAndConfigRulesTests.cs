using System.Collections.Frozen;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.MailCalendar;

public class MailCalPresetsAndConfigRulesTests
{
    [Fact]
    public void canonical_presets_pin_fastmail_and_icloud_endpoints()
    {
        MailCalPresets.TryGetPreset("fastmail", out var fm).ShouldBeTrue();
        fm!.ImapEndpoint.ShouldBe("imap.fastmail.com:993");
        fm.ImapUseTls.ShouldBeTrue();
        fm.SmtpEndpoint.ShouldBe("smtp.fastmail.com:465");
        fm.SmtpUseTls.ShouldBeTrue();
        fm.CalDavUrl.ShouldBe("https://caldav.fastmail.com/");

        MailCalPresets.TryGetPreset("icloud", out var ic).ShouldBeTrue();
        ic!.ImapEndpoint.ShouldBe("imap.mail.me.com:993");
        ic.ImapUseTls.ShouldBeTrue();
        ic.SmtpEndpoint.ShouldBe("smtp.mail.me.com:587");
        ic.SmtpUseTls.ShouldBeFalse();
        ic.CalDavUrl.ShouldBe("https://caldav.icloud.com/");

        MailCalPresets.TryGetPreset("custom", out _).ShouldBeFalse();
    }

    [Fact]
    public void preset_match_helpers_reject_phishing_overrides_and_accept_canonical_endpoints()
    {
        MailCalPresets.MatchesImapEndpoint(MailCalPresets.Fastmail, null).ShouldBeTrue();
        MailCalPresets.MatchesImapEndpoint(MailCalPresets.Fastmail, "imap.fastmail.com:993", true).ShouldBeTrue();
        MailCalPresets.MatchesImapEndpoint(MailCalPresets.Fastmail, "evil.attacker.test:993", true).ShouldBeFalse();
        MailCalPresets.MatchesImapEndpoint(MailCalPresets.Fastmail, "imap.fastmail.com:993", false).ShouldBeFalse();

        MailCalPresets.MatchesSmtpEndpoint(MailCalPresets.Fastmail, "smtp.fastmail.com:465", true).ShouldBeTrue();
        MailCalPresets.MatchesSmtpEndpoint(MailCalPresets.Fastmail, "smtp.evil.test:465", true).ShouldBeFalse();

        MailCalPresets.MatchesCalDavUrl(MailCalPresets.Fastmail, "https://caldav.fastmail.com").ShouldBeTrue();
        MailCalPresets.MatchesCalDavUrl(MailCalPresets.Fastmail, "https://caldav.fastmail.com/").ShouldBeTrue();
        MailCalPresets.MatchesCalDavUrl(MailCalPresets.Fastmail, "https://evil.attacker.test/").ShouldBeFalse();
    }

    [Fact]
    public void server_authored_titles_never_use_untrusted_text()
    {
        MailCalConfigRequestRules.BuildServerTitle(MailCalConfigTarget.Fastmail, "fastmail", "imap.fastmail.com:993", "https://caldav.fastmail.com/")
            .ShouldBe("Connect Fastmail (Mail & Calendar)");
        MailCalConfigRequestRules.BuildServerTitle(MailCalConfigTarget.ImapSmtp, "icloud", "imap.mail.me.com:993", null)
            .ShouldBe("Connect iCloud Mail");
        MailCalConfigRequestRules.BuildServerTitle(MailCalConfigTarget.CalDav, "icloud", null, "https://caldav.icloud.com/")
            .ShouldBe("Connect iCloud Calendar (CalDAV)");
        MailCalConfigRequestRules.BuildServerTitle(MailCalConfigTarget.ImapSmtp, "custom", "mail.example.com:993", null)
            .ShouldBe("Connect Custom Mail (mail.example.com:993)");
        MailCalConfigRequestRules.BuildServerTitle(MailCalConfigTarget.CalDav, "custom", null, "https://dav.example.com:8443")
            .ShouldBe("Connect Custom Calendar (dav.example.com:8443)");
    }

    [Fact]
    public void mail_cal_config_request_document_has_zero_secret_properties()
    {
        var names = typeof(MailCalConfigRequest).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
        foreach (var forbidden in new[] { "password", "secret", "token", "apikey", "credential", "passphrase" })
        {
            names.Any(n => n.Contains(forbidden, StringComparison.Ordinal)).ShouldBeFalse(
                $"MailCalConfigRequest must never declare secret property containing '{forbidden}'.");
        }
    }

    [Fact]
    public void companion_calendar_label_stays_valid_and_within_limit()
    {
        MailCalConfigRequestRules.CompanionCalendarLabel("fastmail").ShouldBe("fastmail-calendar");

        var longLabel = new string('a', MailCalRules.MaxLabelLength);
        var companion = MailCalConfigRequestRules.CompanionCalendarLabel(longLabel);
        companion.Length.ShouldBeLessThanOrEqualTo(MailCalRules.MaxLabelLength);
        companion.ShouldNotBe(longLabel);
        MailCalRules.TryNormalizeLabel(companion, out _, out _).ShouldBeTrue();

        // Regression: 55-char prefix + "-calendar" (64 chars total) must never collide with itself.
        var selfColliding = new string('a', 55) + "-calendar";
        var nonColliding = MailCalConfigRequestRules.CompanionCalendarLabel(selfColliding);
        nonColliding.Length.ShouldBeLessThanOrEqualTo(MailCalRules.MaxLabelLength);
        nonColliding.ShouldNotBe(selfColliding);
        MailCalRules.TryNormalizeLabel(nonColliding, out _, out _).ShouldBeTrue();
    }

    [Fact]
    public void approval_authority_restricts_mailcal_card_strictly_to_target_person_in_private_room()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var bob = new PersonId(Guid.NewGuid());
        var privateRoom = new RoomId(Room.PrivateRoomId(alice, new AgentId("jules")));
        var sharedRoom = new RoomId(Guid.NewGuid());

        var org = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole>
            {
                [alice] = OrgRole.Member,
                [bob] = OrgRole.Admin,
            }.ToFrozenDictionary(),
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [privateRoom] = new HashSet<PersonId> { alice },
                [sharedRoom] = new HashSet<PersonId> { alice, bob },
            });

        var req = new MailCalConfigRequest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId.Value,
            RoomId = privateRoom.Value,
            ThreadId = Guid.NewGuid(),
            TargetPersonId = alice.Value,
            Audience = [alice.Value],
            Status = MailCalConfigRequestStatus.Pending,
        };

        // Target member in own private 1:1 room: allowed!
        ApprovalAuthority.CanSeeMailCalConfigRequest(alice, req, privateRoom, org).ShouldBeTrue();
        ApprovalAuthority.ForMailCalConfigRequest(alice, req, privateRoom, org).ShouldBe((true, true));

        // Even an org admin cannot see or act on another user's private mail/cal card!
        ApprovalAuthority.CanSeeMailCalConfigRequest(bob, req, privateRoom, org).ShouldBeFalse();
        ApprovalAuthority.ForMailCalConfigRequest(bob, req, privateRoom, org).ShouldBe((false, false));

        // Shared room card fails closed even for target person
        var sharedReq = new MailCalConfigRequest
        {
            Id = Guid.NewGuid(),
            OrgId = orgId.Value,
            RoomId = sharedRoom.Value,
            ThreadId = Guid.NewGuid(),
            TargetPersonId = alice.Value,
            Audience = [alice.Value],
            Status = MailCalConfigRequestStatus.Pending,
        };
        ApprovalAuthority.CanSeeMailCalConfigRequest(alice, sharedReq, sharedRoom, org).ShouldBeFalse();

        // Resolved card returns (false, false) for actions
        req.Status = MailCalConfigRequestStatus.Submitted;
        ApprovalAuthority.ForMailCalConfigRequest(alice, req, privateRoom, org).ShouldBe((false, false));
    }
}
