using Meshstead.BrowserProfiles;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Vault;
using Meshstead.Vault;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.BrowserProfiles;

public class BrowserProfileScopeAndOriginTests
{
    [Fact]
    public void scopes_generate_unique_scope_keys_and_server_slugs()
    {
        var orgId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();

        var personal = BrowserProfileScope.Personal(orgId, owner, "assistant");
        var scopeJobA = BrowserProfileScope.Job(orgId, owner, "assistant", jobA);
        var scopeJobB = BrowserProfileScope.Job(orgId, owner, "assistant", jobB);

        personal.ScopeKey.ShouldBe($"p:{owner:N}:assistant");
        personal.ServerSlug.ShouldBe($"builtin_browser_p_{owner:N}_assistant");

        scopeJobA.ScopeKey.ShouldBe($"j:{jobA:N}");
        scopeJobA.ServerSlug.ShouldBe($"builtin_browser_j_{jobA:N}");

        var slugs = new[]
        {
            BrowserTool.BuiltInServer(new OrgId(orgId)).Slug,
            BrowserTool.ServerFor(new OrgId(orgId), personal).Slug,
            BrowserTool.ServerFor(new OrgId(orgId), scopeJobA).Slug,
            BrowserTool.ServerFor(new OrgId(orgId), scopeJobB).Slug,
        };
        slugs.Distinct(StringComparer.Ordinal).Count().ShouldBe(4);
    }

    [Fact]
    public void derive_allowed_origins_rejects_wildcards_and_non_loopback_http()
    {
        var hosts = new[] { "*.example.com", "*", "app.example.com", "PORTAL.EXAMPLE.COM.", "10.0.0.020", "https://evil.com" };

        var derived = VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(hosts, "http://app.example.com:8080/login");
        derived.ShouldBe(["https://app.example.com:443", "https://portal.example.com:443"]);
        VaultOrigin.IsOriginAllowed("http://app.example.com:8080/login", derived).ShouldBeFalse();
        VaultOrigin.IsOriginAllowed("https://sub.example.com/login", derived).ShouldBeFalse();
        VaultOrigin.IsOriginAllowed("https://app.example.com/login", derived).ShouldBeTrue();

        VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(["*.example.com", "*"], "https://sub.example.com")
            .ShouldBeEmpty();
    }

    [Fact]
    public void derive_allowed_origins_allows_loopback_http_only_when_exact_host_pinned_and_requested()
    {
        var localhostOrigins = VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(["localhost"], "http://localhost:5173/login");
        localhostOrigins.ShouldBe(["http://localhost:5173", "https://localhost:443"]);

        // Cross-loopback (127.0.0.1 vs localhost) must NOT add http://127.0.0.1:<port>.
        var crossLoopback = VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(["localhost"], "http://127.0.0.1:5173/login");
        crossLoopback.ShouldBe(["https://localhost:443"]);

        var ipv4Loopback = VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(["127.0.0.1"], "http://127.0.0.1:8080/signin");
        ipv4Loopback.ShouldBe(["http://127.0.0.1:8080", "https://127.0.0.1:443"]);

        // Non-loopback host never gets http:// even if requestedUrl is http://.
        var nonLoopback = VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(["intranet.home"], "http://intranet.home:8080/login");
        nonLoopback.ShouldBe(["https://intranet.home:443"]);
    }

    [Fact]
    public void secret_box_aad_blocks_cross_scope_blob_swapping()
    {
        var tempDir = Directory.CreateTempSubdirectory("meshstead-bp-key-");
        try
        {
            var key = SecretKey.LoadOrCreate(tempDir.FullName, NullLogger.Instance);
            var org = Guid.NewGuid();
            var otherOrg = Guid.NewGuid();
            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();
            var jobId = Guid.NewGuid();

            var personal = new BrowserProfile
            {
                Id = Guid.NewGuid(),
                OrgId = org,
                Owner = alice,
                ScopeKind = BrowserProfileScopeKind.Personal,
                ScopeKey = $"p:{alice:N}:assistant",
                AgentId = "assistant",
                SecretBlobId = Guid.NewGuid(),
            };

            var sealedState = SecretBox.Seal("""{"cookies":[{"name":"sid","value":"secret"}],"origins":[]}""", BrowserProfileStore.BindOf(personal), key);

            // Exact binding opens cleanly.
            SecretBox.TryOpen(sealedState, BrowserProfileStore.BindOf(personal), key, out var opened).ShouldBeTrue();
            opened.ShouldContain("secret");

            // Any tampered field fails AES-GCM authentication.
            var wrongOrg = new BrowserProfile { Id = personal.Id, OrgId = otherOrg, Owner = alice, ScopeKind = personal.ScopeKind, ScopeKey = personal.ScopeKey, AgentId = personal.AgentId };
            SecretBox.TryOpen(sealedState, BrowserProfileStore.BindOf(wrongOrg), key, out _).ShouldBeFalse();

            var wrongOwner = new BrowserProfile { Id = personal.Id, OrgId = org, Owner = bob, ScopeKind = personal.ScopeKind, ScopeKey = personal.ScopeKey, AgentId = personal.AgentId };
            SecretBox.TryOpen(sealedState, BrowserProfileStore.BindOf(wrongOwner), key, out _).ShouldBeFalse();

            var wrongAgent = new BrowserProfile { Id = personal.Id, OrgId = org, Owner = alice, ScopeKind = personal.ScopeKind, ScopeKey = personal.ScopeKey, AgentId = "other" };
            SecretBox.TryOpen(sealedState, BrowserProfileStore.BindOf(wrongAgent), key, out _).ShouldBeFalse();

            var wrongId = new BrowserProfile { Id = Guid.NewGuid(), OrgId = org, Owner = alice, ScopeKind = personal.ScopeKind, ScopeKey = personal.ScopeKey, AgentId = personal.AgentId };
            SecretBox.TryOpen(sealedState, BrowserProfileStore.BindOf(wrongId), key, out _).ShouldBeFalse();

            var jobScope = new BrowserProfile { Id = personal.Id, OrgId = org, Owner = alice, ScopeKind = BrowserProfileScopeKind.Job, ScopeKey = $"j:{jobId:N}", AgentId = personal.AgentId, JobId = jobId };
            SecretBox.TryOpen(sealedState, BrowserProfileStore.BindOf(jobScope), key, out _).ShouldBeFalse();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void saved_secret_vault_fill_policy_enforces_wall_1_and_wall_3()
    {
        var org = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var bob = new PersonId(Guid.NewGuid());
        var agent = new AgentId("assistant");
        var roomId = new RoomId(Room.PrivateRoomId(alice, agent));
        var jobId = Guid.NewGuid();

        var privateRoom = new Room { Id = roomId.Value, OrgId = org.Value, Kind = RoomKind.Private, People = [alice.Value], Agents = [agent.Value] };
        var sharedRoom = new Room { Id = roomId.Value, OrgId = org.Value, Kind = RoomKind.Shared, People = [alice.Value, bob.Value], Agents = [agent.Value] };
        var directRoom = new Room { Id = roomId.Value, OrgId = org.Value, Kind = RoomKind.Direct, People = [alice.Value, bob.Value] };
        var archivedRoom = new Room { Id = roomId.Value, OrgId = org.Value, Kind = RoomKind.Private, People = [alice.Value], Agents = [agent.Value], ArchivedAt = DateTimeOffset.UtcNow };

        var loginSecret = new UserSecret
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Owner = alice.Value,
            Name = "PORTAL_LOGIN",
            Kind = UserSecretKind.Login,
            Username = "alice",
            AllowedHosts = ["portal.example.com"],
        };

        var wildcardSecret = new UserSecret
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Owner = alice.Value,
            Name = "WILD_LOGIN",
            Kind = UserSecretKind.Login,
            Username = "alice",
            AllowedHosts = ["*.example.com"],
        };

        var sshSecret = new UserSecret
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Owner = alice.Value,
            Name = "DEPLOY_SSH",
            Kind = UserSecretKind.SshKey,
            AllowedHosts = ["portal.example.com"],
        };

        var personCtx = MakeTurnContext(org, roomId, alice, [alice], agent, [Initiators.Person(alice)]);
        var multiAudienceCtx = MakeTurnContext(org, roomId, alice, [alice, bob], agent, [Initiators.Person(alice)]);
        var jobCtx = MakeTurnContext(org, roomId, alice, [alice], agent, [Initiators.Job(jobId)]);

        // Private 1:1 allowed.
        var ok = VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, personCtx, null, loginSecret, "https://portal.example.com/login");
        ok.Allowed.ShouldBeTrue(ok.Error);
        ok.DerivedOrigins.ShouldBe(["https://portal.example.com:443"]);

        // Private job WITH explicit job.Secrets authorization allowed.
        var authorizedJob = new Job { Id = jobId, OrgId = org.Value, Owner = alice.Value, Agent = agent.Value, TargetRoomId = null, Secrets = ["PORTAL_LOGIN"] };
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, jobCtx, authorizedJob, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeTrue();

        // Private job WITHOUT secret in job.Secrets denied.
        var unauthorizedJob = new Job { Id = jobId, OrgId = org.Value, Owner = alice.Value, Agent = agent.Value, TargetRoomId = null, Secrets = [] };
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, jobCtx, unauthorizedJob, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();

        // Shared-room job denied even if secret listed.
        var sharedJob = new Job { Id = jobId, OrgId = org.Value, Owner = alice.Value, Agent = agent.Value, TargetRoomId = Guid.NewGuid(), Secrets = ["PORTAL_LOGIN"] };
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, jobCtx, sharedJob, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();

        // Shared room, direct room, archived room, multi-audience denied.
        VaultFillTool.EvaluateSavedSecretPolicy(sharedRoom, personCtx, null, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();
        VaultFillTool.EvaluateSavedSecretPolicy(directRoom, personCtx, null, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();
        VaultFillTool.EvaluateSavedSecretPolicy(archivedRoom, personCtx, null, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, multiAudienceCtx, null, loginSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();

        // Wildcard AllowedHosts, SSH key kind, and origin mismatch denied.
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, personCtx, null, wildcardSecret, "https://sub.example.com/login").Allowed.ShouldBeFalse();
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, personCtx, null, sshSecret, "https://portal.example.com/login").Allowed.ShouldBeFalse();
        VaultFillTool.EvaluateSavedSecretPolicy(privateRoom, personCtx, null, loginSecret, "https://evil.example.com/login").Allowed.ShouldBeFalse();
    }

    private static TurnContext MakeTurnContext(
        OrgId org,
        RoomId room,
        PersonId speaker,
        IReadOnlyCollection<PersonId> audience,
        AgentId agent,
        IReadOnlyList<Initiator> initiatedBy) =>
        new(
            Org: org,
            Room: room,
            Thread: new ThreadId(Guid.NewGuid()),
            Speaker: speaker,
            Audience: audience.ToHashSet(),
            Agent: agent,
            ActingAgent: null,
            InitiatedBy: initiatedBy,
            Turn: new TurnId(Guid.NewGuid()));
}
