using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Tools;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests;

/// <summary>Helpers for artifacts: seeding one straight into the store, reading them back, and an <c>artifact_read</c> call.</summary>
public static class ArtifactTestData
{
    /// <summary>The text <c>artifact_read</c> answers for an artifact this turn may not read, and for one that isn't there.</summary>
    public const string NoArtifact = "There is no artifact with that id here.";

    /// <summary>
    /// <paramref name="count"/> numbered ten-character pieces ("000000017|"), so any slice of the text says where it came from.
    /// </summary>
    public static string Numbered(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"{i:D9}|"));

    /// <summary>Test-only: stores an artifact straight into the store, bypassing the spill.</summary>
    public static async Task<Artifact> SeedArtifactAsync(this MeshsteadFixture f, Guid circle, string scope, string text,
        string[]? tags = null, string? id = null, Guid[]? sharedWith = null)
    {
        var artifact = new Artifact
        {
            Id = id ?? $"{Guid.NewGuid():N}:seeded",
            CircleId = circle,
            Kind = Artifact.ToolResult,
            Name = "seeded",
            Scope = scope,
            Tags = [.. tags ?? []],
            SharedWith = [.. sharedWith ?? []],
            Text = text,
            Length = text.Length,
            CreatedInTurn = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(artifact);
        await session.SaveChangesAsync();
        return artifact;
    }

    public static async Task<List<Artifact>> AllArtifactsAsync(this MeshsteadFixture f)
    {
        await using var q = f.Query();
        return [.. await q.Query<Artifact>().ToListAsync()];
    }

    public static string ReadArgs(string id, int? offset = null) =>
        offset is { } o ? JsonSerializer.Serialize(new { id, offset = o }) : JsonSerializer.Serialize(new { id });

    /// <summary><c>artifact_read</c> from <paramref name="where"/>.</summary>
    public static Task<ToolExecuted> ReadArtifactAsync(this MeshsteadFixture f, Where where, string id, int? offset = null) =>
        f.ExecutedListAsync(where.ListCall("artifact_read", ReadArgs(id, offset)));
}
