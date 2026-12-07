using System.Net;
using Meshstead.Memories;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Core.Tests;

public sealed class MemoryReconciliationPlannerTests
{
    private sealed class StubProtector : ISecretProtector
    {
        public string Protect(string plaintext) => $"enc:{plaintext}";
        public bool TryUnprotect(string ciphertext, out string plaintext)
        {
            if (ciphertext.StartsWith("enc:", StringComparison.Ordinal))
            {
                plaintext = ciphertext["enc:".Length..];
                return true;
            }
            plaintext = "";
            return false;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Url, string? Auth)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            return respond(request, cancellationToken);
        }
    }

    [Fact]
    public void find_duplicate_notes_keeps_newest_per_scope_agent_and_normalized_text()
    {
        var orgId = Guid.NewGuid();
        var otherOrgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var oldest = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{personId:N}",
            Agent = "jules", AllAgents = false, Text = "Prefers   dark mode", At = t0,
        };
        var middle = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{personId:N}",
            Agent = "jules", AllAgents = false, Text = "prefers dark mode", At = t0.AddHours(1),
        };
        var newest = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{personId:N}",
            Agent = "jules", AllAgents = false, Text = "PREFERS DARK MODE", At = t0.AddHours(2),
        };
        // Different agent with AllAgents=false in private scope -> NOT a duplicate
        var otherAgentPrivate = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"person:{personId:N}",
            Agent = "aria", AllAgents = false, Text = "Prefers dark mode", At = t0,
        };
        // Room scope -> shared across agents, so different agent IS a duplicate
        var roomOld = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"room:{roomId:N}",
            Agent = "jules", AllAgents = false, Text = "Deploy on Fridays", At = t0,
        };
        var roomNew = new Memory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Scope = $"room:{roomId:N}",
            Agent = "aria", AllAgents = false, Text = "deploy on fridays", At = t0.AddMinutes(5),
        };
        // Different org -> NOT a duplicate
        var otherOrg = new Memory
        {
            Id = Guid.NewGuid(), OrgId = otherOrgId, Scope = $"person:{personId:N}",
            Agent = "jules", AllAgents = false, Text = "Prefers dark mode", At = t0,
        };

        var duplicates = MemoryReconciliationPlanner.FindDuplicateNotes(
            [oldest, middle, newest, otherAgentPrivate, roomOld, roomNew, otherOrg]);

        duplicates.Select(d => d.Id).ShouldBe([middle.Id, oldest.Id, roomOld.Id], ignoreOrder: true);
    }

    [Fact]
    public void find_duplicate_learned_marks_older_active_duplicates_and_ignores_already_superseded()
    {
        var orgId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var older = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules",
            Text = "Uses   Neovim", At = t0,
        };
        var newest = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules",
            Text = "uses neovim", At = t0.AddDays(1),
        };
        var alreadySuperseded = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules",
            Text = "uses neovim", At = t0.AddDays(-1), ReplacedBy = Guid.NewGuid(),
        };
        var otherAgent = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "aria",
            Text = "uses neovim", At = t0,
        };

        var result = MemoryReconciliationPlanner.FindDuplicateLearned([older, newest, alreadySuperseded, otherAgent]);

        result.Count.ShouldBe(1);
        result[0].OlderId.ShouldBe(older.Id);
        result[0].NewerId.ShouldBe(newest.Id);
    }

    [Fact]
    public void validate_supersessions_rejects_invalid_ids_timestamps_already_superseded_and_cycles()
    {
        var orgId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        var a = new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules", Text = "A", At = t0 };
        var b = new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules", Text = "B", At = t0.AddDays(1) };
        var c = new LearnedMemory { Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules", Text = "C", At = t0.AddDays(2) };
        var alreadyReplaced = new LearnedMemory
        {
            Id = Guid.NewGuid(), OrgId = orgId, Home = "person:1", Agent = "jules", Text = "D",
            At = t0.AddDays(3), ReplacedBy = Guid.NewGuid(),
        };

        var cluster = new[] { a, b, c, alreadyReplaced };
        var missingId = Guid.NewGuid();

        var proposed = new List<MemorySupersession>
        {
            new(missingId, b.Id),              // missing older
            new(a.Id, missingId),              // missing newer
            new(a.Id, a.Id),                   // self-supersession
            new(b.Id, a.Id),                   // newer.At < older.At
            new(alreadyReplaced.Id, c.Id),     // older already superseded
            new(a.Id, alreadyReplaced.Id),     // newer already superseded
            new(a.Id, b.Id),                   // valid!
            new(b.Id, c.Id),                   // rejected: b is already a target in this batch
            new(a.Id, c.Id),                   // rejected: a is already superseded in this batch
        };

        var validated = MemoryReconciliationPlanner.ValidateSupersessions(cluster, proposed);

        validated.Count.ShouldBe(1);
        validated[0].OlderId.ShouldBe(a.Id);
        validated[0].NewerId.ShouldBe(b.Id);
    }

    [Fact]
    public async Task consolidate_async_posts_to_hindsight_and_degrades_gracefully_on_errors()
    {
        var orgId = Guid.NewGuid();
        var config = new ExternalMemoryConfig
        {
            OrgId = orgId,
            ProviderKind = ExternalMemoryProviderKind.Hindsight,
            BaseUrl = "https://hindsight.example.test",
            EncryptedApiKey = "enc:secret-key",
            TimeoutSeconds = 5,
        };

        var statusToReturn = HttpStatusCode.OK;
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusToReturn)));
        var provider = new HttpExternalMemoryProvider(
            (_, _) => Task.FromResult<ExternalMemoryConfig?>(config),
            new StubProtector(),
            () => new HttpClient(handler, disposeHandler: false),
            TimeProvider.System,
            NullLogger<HttpExternalMemoryProvider>.Instance);

        var ok = await provider.ConsolidateAsync(orgId, "org:1:private:2", CancellationToken.None);
        ok.ShouldBeTrue();
        handler.Requests.Count.ShouldBe(1);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        handler.Requests[0].Url.ToString().ShouldBe("https://hindsight.example.test/v1/default/banks/org%3A1%3Aprivate%3A2/consolidate");
        handler.Requests[0].Auth.ShouldBe("Bearer secret-key");

        statusToReturn = HttpStatusCode.NotFound;
        (await provider.ConsolidateAsync(orgId, "org:1:private:2", CancellationToken.None)).ShouldBeFalse();

        statusToReturn = HttpStatusCode.MethodNotAllowed;
        (await provider.ConsolidateAsync(orgId, "org:1:private:2", CancellationToken.None)).ShouldBeFalse();

        config.ProviderKind = ExternalMemoryProviderKind.Honcho;
        (await provider.ConsolidateAsync(orgId, "org:1:private:2", CancellationToken.None)).ShouldBeFalse();
    }
}
