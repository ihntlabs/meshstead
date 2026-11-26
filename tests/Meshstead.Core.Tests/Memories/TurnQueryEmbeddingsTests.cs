using Meshstead.Memories;
using Meshstead.Secrets;

namespace Meshstead.Core.Tests.Memories;

public class TurnQueryEmbeddingsTests
{
    private sealed class CountingEmbedder(Func<EmbeddingBatch?> answer) : IEmbedder
    {
        public int Calls { get; private set; }

        public Task<EmbeddingBatch?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }

    private sealed class MutableSecrets(params string[] initial) : IKnownSecrets
    {
        public List<string> Values { get; } = [.. initial];
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([.. Values]);
    }

    [Fact]
    public async Task same_turn_embeds_once_different_turn_embeds_again()
    {
        var cache = new TurnQueryEmbeddings();
        var embedder = new CountingEmbedder(() => new EmbeddingBatch("p/m/2", [[1f, 0f]]));
        var secrets = new[] { new MutableSecrets() };

        var turn1 = Guid.NewGuid();
        var first = await cache.GetOrEmbedAsync(turn1, "when does Ella start college?", embedder, secrets, CancellationToken.None);
        var second = await cache.GetOrEmbedAsync(turn1, "when does Ella start college?", embedder, secrets, CancellationToken.None);

        embedder.Calls.ShouldBe(1);
        first.Key.ShouldBe("p/m/2");
        second.Vector.ShouldBe(first.Vector);

        var turn2 = Guid.NewGuid();
        await cache.GetOrEmbedAsync(turn2, "when does Ella start college?", embedder, secrets, CancellationToken.None);
        embedder.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task null_embedder_result_is_cached_for_same_turn()
    {
        var cache = new TurnQueryEmbeddings();
        var embedder = new CountingEmbedder(() => null);
        var secrets = Array.Empty<IKnownSecrets>();
        var turn = Guid.NewGuid();

        (await cache.GetOrEmbedAsync(turn, "hello", embedder, secrets, CancellationToken.None)).Vector.ShouldBeNull();
        (await cache.GetOrEmbedAsync(turn, "hello", embedder, secrets, CancellationToken.None)).Vector.ShouldBeNull();
        embedder.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task secret_added_mid_turn_fails_closed_even_after_first_step_cached_vector()
    {
        var cache = new TurnQueryEmbeddings();
        var embedder = new CountingEmbedder(() => new EmbeddingBatch("p/m/2", [[1f, 0f]]));
        var secrets = new MutableSecrets();
        var turn = Guid.NewGuid();
        var text = "deploy token my-live-secret-12345";

        var step1 = await cache.GetOrEmbedAsync(turn, text, embedder, [secrets], CancellationToken.None);
        step1.Vector.ShouldNotBeNull();

        secrets.Values.Add("my-live-secret-12345");
        var step2 = await cache.GetOrEmbedAsync(turn, text, embedder, [secrets], CancellationToken.None);
        step2.Vector.ShouldBeNull();
        step2.Key.ShouldBeNull();
    }
}
