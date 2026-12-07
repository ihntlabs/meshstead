using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Memories;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Core.Tests;

public sealed class ExternalMemoryBankResolverTests
{
    private static readonly Guid OrgId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PersonId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OtherPersonId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid RoomId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public void Resolve_PrivateWithoutIsolation_UsesSharedPrivateBank()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            BankPrefix = "prod",
            IsolatePrivateByAgent = false,
        };
        var ctx = new ExternalMemoryBankContext(OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: true);

        var resolved = ExternalMemoryBankResolver.Resolve(config, ctx);

        resolved.PrimaryBankKey.ShouldBe($"prod:org:{OrgId:N}:private:{PersonId:N}");
        resolved.AdditionalReadOnlyBankKeys.ShouldBeEmpty();
    }

    [Fact]
    public void Resolve_PrivateWithIsolation_UsesPerAgentPrivateBank()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            BankPrefix = "prod",
            IsolatePrivateByAgent = true,
        };
        var ctx = new ExternalMemoryBankContext(OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: true);

        var resolved = ExternalMemoryBankResolver.Resolve(config, ctx);

        resolved.PrimaryBankKey.ShouldBe(ExternalMemoryScopeKey.ForPrivateAgent(OrgId, PersonId, "jules", "prod"));
        resolved.PrimaryBankKey.ShouldBe($"prod:org:{OrgId:N}:private:{PersonId:N}:agent:jules");
        resolved.AdditionalReadOnlyBankKeys.ShouldBeEmpty();
    }

    [Fact]
    public void Resolve_Room_UsesRoomBankEvenWhenIsolatePrivateIsTrue()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            IsolatePrivateByAgent = true,
        };
        var ctx = new ExternalMemoryBankContext(OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: false);

        var resolved = ExternalMemoryBankResolver.Resolve(config, ctx);

        resolved.PrimaryBankKey.ShouldBe($"org:{OrgId:N}:room:{RoomId:N}");
        resolved.AdditionalReadOnlyBankKeys.ShouldBeEmpty();
    }

    [Fact]
    public void Resolve_ReadOnlyMappings_AppendToAdditionalAndKeepPrimary()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            IsolatePrivateByAgent = true,
            BankMappings =
            [
                new() { Id = "1", TargetKind = "private", TargetId = PersonId, AgentId = null, BankId = "legacy-jeff", ReadOnly = true },
                new() { Id = "2", TargetKind = "private", TargetId = PersonId, AgentId = "jules", BankId = "legacy-jules", ReadOnly = true },
                new() { Id = "3", TargetKind = "private", TargetId = PersonId, AgentId = "other-agent", BankId = "ignored-agent", ReadOnly = true },
                new() { Id = "4", TargetKind = "private", TargetId = OtherPersonId, AgentId = null, BankId = "ignored-person", ReadOnly = true },
            ],
        };
        var ctx = new ExternalMemoryBankContext(OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: true);

        var resolved = ExternalMemoryBankResolver.Resolve(config, ctx);

        resolved.PrimaryBankKey.ShouldBe($"org:{OrgId:N}:private:{PersonId:N}:agent:jules");
        resolved.AdditionalReadOnlyBankKeys.ShouldBe(["legacy-jeff", "legacy-jules"]);
    }

    [Fact]
    public void Resolve_AgentSpecificPrimaryOverride_TakesPrecedenceOverGeneralPrimaryOverride()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            BankPrefix = "prod",
            BankMappings =
            [
                new() { Id = "1", TargetKind = "private", TargetId = PersonId, AgentId = null, BankId = "general-primary", ReadOnly = false },
                new() { Id = "2", TargetKind = "private", TargetId = PersonId, AgentId = "jules", BankId = "jules-primary", ReadOnly = false },
                new() { Id = "3", TargetKind = "private", TargetId = PersonId, AgentId = null, BankId = "legacy-ro", ReadOnly = true },
                new() { Id = "4", TargetKind = "private", TargetId = PersonId, AgentId = null, BankId = "jules-primary", ReadOnly = true },
            ],
        };
        var ctx = new ExternalMemoryBankContext(OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: true);

        var resolved = ExternalMemoryBankResolver.Resolve(config, ctx);

        resolved.PrimaryBankKey.ShouldBe("jules-primary");
        resolved.AdditionalReadOnlyBankKeys.ShouldBe(["legacy-ro"]);
    }

    [Fact]
    public async Task HttpProvider_MultiBankRecall_QueriesConcurrentlyDedupesAndHandles404()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://memory.local",
            IsolatePrivateByAgent = true,
            TimeoutSeconds = 5,
            BankMappings =
            [
                new() { Id = "1", TargetKind = "private", TargetId = PersonId, AgentId = null, BankId = "legacy-bank", ReadOnly = true },
                new() { Id = "2", TargetKind = "private", TargetId = PersonId, AgentId = "jules", BankId = "uninitialized-bank", ReadOnly = true },
            ],
        };

        var primaryKey = ExternalMemoryScopeKey.ForPrivateAgent(OrgId, PersonId, "jules");
        var recalledBanks = new List<string>();
        var retainedBanks = new List<string>();

        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/memories/recall", StringComparison.Ordinal))
            {
                var bankKey = Uri.UnescapeDataString(path.Split('/')[4]);
                lock (recalledBanks) recalledBanks.Add(bankKey);
                if (bankKey == "uninitialized-bank")
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                var json = bankKey == primaryKey
                    ? """{"memories":[{"id":"1","text":"Likes espresso"},{"id":"2","text":"Lives in Boston"}]}"""
                    : """{"memories":[{"id":"3","text":"likes espresso"},{"id":"4","text":"Prefers dark roast"}]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (path.EndsWith("/memories", StringComparison.Ordinal))
            {
                var bankKey = Uri.UnescapeDataString(path.Split('/')[4]);
                lock (retainedBanks) retainedBanks.Add(bankKey);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new NullSecretProtector(),
            () => new HttpClient(handler, disposeHandler: false),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var recallResult = await provider.RecallAsync(
            new ExternalMemoryRecallRequest(OrgId, "fallback", "coffee", Limit: 10, PersonId, RoomId, "jules", IsPrivateChat: true),
            CancellationToken.None);

        recallResult.Configured.ShouldBeTrue();
        recallResult.Succeeded.ShouldBeTrue();
        recallResult.Memories.Select(m => m.Text).ShouldBe(["Likes espresso", "Lives in Boston", "Prefers dark roast"]);
        recalledBanks.ShouldBe([primaryKey, "legacy-bank", "uninitialized-bank"], ignoreOrder: true);

        var retained = await provider.RetainAsync(
            new ExternalMemoryRetainRequest(OrgId, "fallback", "New note", "jules", null, null, PersonId, RoomId, IsPrivateChat: true),
            CancellationToken.None);

        retained.ShouldBeTrue();
        retainedBanks.ShouldBe([primaryKey]);
    }

    [Fact]
    public void Resolve_SharedAgentMemory_UsesAgentBankAndExcludesPrivateWritesWhenConfigured()
    {
        var config = new ExternalMemoryConfig { OrgId = OrgId, BankPrefix = "prod" };

        var roomCtx = new ExternalMemoryBankContext(
            OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: false, SharedAgentMemory: true);
        var roomResolved = ExternalMemoryBankResolver.Resolve(config, roomCtx);
        roomResolved.PrimaryBankKey.ShouldBe($"prod:org:{OrgId:N}:agent:jules");
        roomResolved.AdditionalReadOnlyBankKeys.ShouldBeEmpty();

        var privateCtx = new ExternalMemoryBankContext(
            OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: true,
            SharedAgentMemory: true, ExcludePrivateWritesFromShared: false);
        var privateResolved = ExternalMemoryBankResolver.Resolve(config, privateCtx);
        privateResolved.PrimaryBankKey.ShouldBe($"prod:org:{OrgId:N}:agent:jules");
        privateResolved.AdditionalReadOnlyBankKeys.ShouldBeEmpty();

        var privateExcludedCtx = privateCtx with { ExcludePrivateWritesFromShared = true };
        var privateExcludedResolved = ExternalMemoryBankResolver.Resolve(config, privateExcludedCtx);
        privateExcludedResolved.PrimaryBankKey.ShouldBe($"prod:org:{OrgId:N}:private:{PersonId:N}");
        privateExcludedResolved.AdditionalReadOnlyBankKeys.ShouldBe([$"prod:org:{OrgId:N}:agent:jules"]);
    }

    [Fact]
    public void Resolve_OrgAndGroupMappings_FollowSpecificityAndExcludePrivateWrites()
    {
        var groupId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var otherGroupId = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            BankMappings =
            [
                new() { Id = "1", TargetKind = "org", TargetId = OrgId, AgentId = null, BankId = "org-bank", ReadOnly = false },
                new() { Id = "2", TargetKind = "org", TargetId = OrgId, AgentId = "jules", BankId = "org-jules-bank", ReadOnly = false },
                new() { Id = "3", TargetKind = "group", TargetId = groupId, AgentId = null, BankId = "group-bank", ReadOnly = false },
                new() { Id = "4", TargetKind = "group", TargetId = groupId, AgentId = "jules", BankId = "group-jules-bank", ReadOnly = false, ExcludePrivateWrites = true },
                new() { Id = "5", TargetKind = "group", TargetId = otherGroupId, AgentId = null, BankId = "other-group-bank", ReadOnly = false },
            ],
        };

        // Shared room where audience is in groupId: group+agent wins over group, org+agent, org.
        var groupRoomCtx = new ExternalMemoryBankContext(
            OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: false,
            AudienceGroupIds: new HashSet<Guid> { groupId });
        ExternalMemoryBankResolver.Resolve(config, groupRoomCtx).PrimaryBankKey.ShouldBe("group-jules-bank");

        // Shared room with a different agent in groupId: group wins over org.
        var otherAgentGroupCtx = groupRoomCtx with { AgentId = "other" };
        ExternalMemoryBankResolver.Resolve(config, otherAgentGroupCtx).PrimaryBankKey.ShouldBe("group-bank");

        // Shared room not in groupId: org+agent wins over org.
        var nonGroupCtx = groupRoomCtx with { AudienceGroupIds = new HashSet<Guid>() };
        ExternalMemoryBankResolver.Resolve(config, nonGroupCtx).PrimaryBankKey.ShouldBe("org-jules-bank");

        // Private chat in groupId: group-jules-bank has ExcludePrivateWrites=true so it cannot be primary and becomes read-only;
        // group-bank (ReadOnly=false, ExcludePrivateWrites=false) wins over org+agent!
        var privateGroupCtx = new ExternalMemoryBankContext(
            OrgId, "fallback", PersonId, RoomId, "jules", IsPrivateChat: true,
            AudienceGroupIds: new HashSet<Guid> { groupId });
        var privateResolved = ExternalMemoryBankResolver.Resolve(config, privateGroupCtx);
        privateResolved.PrimaryBankKey.ShouldBe("group-bank");
        privateResolved.AdditionalReadOnlyBankKeys.ShouldContain("group-jules-bank");
    }

    [Fact]
    public void CommonGroupIds_RequiresAllAudienceMembersInGroup()
    {
        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();
        var p1 = new PersonId(PersonId);
        var p2 = new PersonId(OtherPersonId);
        var org = new Meshstead.Orgs.OrgSnapshot(
            new OrgId(OrgId),
            new Dictionary<PersonId, Meshstead.Orgs.OrgRole> { [p1] = Meshstead.Orgs.OrgRole.Member, [p2] = Meshstead.Orgs.OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>(),
            GroupMembers: new Dictionary<Guid, IReadOnlySet<PersonId>>
            {
                [g1] = new HashSet<PersonId> { p1, p2 },
                [g2] = new HashSet<PersonId> { p1 },
            });

        var common = ExternalMemoryBankResolver.CommonGroupIds(new HashSet<PersonId> { p1, p2 }, org);
        common.ShouldBe([g1]);
    }

    [Fact]
    public async Task HttpProvider_ParsesHindsightTimestampFieldsAndLeavesUndatedNull()
    {
        var config = new ExternalMemoryConfig
        {
            OrgId = OrgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://hindsight.test",
            TimeoutSeconds = 5,
        };

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {
                  "results": [
                    {"id":"1","text":"Occurred start","occurred_start":"2026-01-15T10:00:00Z"},
                    {"id":"2","text":"Mentioned at","mentioned_at":"2026-02-20T12:00:00Z"},
                    {"id":"3","text":"Created at","created_at":"2026-03-01T08:30:00Z"},
                    {"id":"4","text":"Undated fact"}
                  ]
                }
                """, Encoding.UTF8, "application/json"),
        });

        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new NullSecretProtector(),
            () => new HttpClient(handler, disposeHandler: false),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var result = await provider.RecallAsync(
            new ExternalMemoryRecallRequest(OrgId, "scope", "query"),
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        result.Memories.Count.ShouldBe(4);
        result.Memories[0].At.ShouldBe(DateTimeOffset.Parse("2026-01-15T10:00:00Z"));
        result.Memories[1].At.ShouldBe(DateTimeOffset.Parse("2026-02-20T12:00:00Z"));
        result.Memories[2].At.ShouldBe(DateTimeOffset.Parse("2026-03-01T08:30:00Z"));
        result.Memories[3].At.ShouldBeNull();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class NullSecretProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public bool TryUnprotect(string protectedText, out string plaintext)
        {
            plaintext = protectedText;
            return true;
        }
    }
}
