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
            ProviderKind = ExternalMemoryProviderKind.GenericHttp,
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
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            using var doc = JsonDocument.Parse(body);
            var bankKey = doc.RootElement.GetProperty("bankKey").GetString()!;

            if (req.RequestUri!.AbsolutePath == "/recall")
            {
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

            if (req.RequestUri.AbsolutePath == "/retain")
            {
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
