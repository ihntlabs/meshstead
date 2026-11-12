using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Tracking;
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
    public static async Task<Artifact> SeedArtifactAsync(this MeshsteadFixture f, Guid org, string scope, string text,
        string[]? tags = null, string? id = null, Guid[]? sharedWith = null)
    {
        var artifact = new Artifact
        {
            Id = id ?? $"{Guid.NewGuid():N}:seeded",
            OrgId = org,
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

    /// <summary>
    /// Test-only: a running turn on <paramref name="thread"/> whose step 1 asked for calls <c>c1</c> and <c>c2</c>, so that a reply to
    /// one leaves it running. Returns the turn's id.
    /// </summary>
    public static async Task<Guid> StartTurnWithTwoOpenCallsAsync(this MeshsteadFixture f, Guid thread, Guid asker, params Guid[] audience)
    {
        var trigger = await f.SeedMessageAsync(thread, asker, "share it");
        var turn = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread,
            new TurnStarted(turn, asker, "jules", trigger, At: now, Audience: [.. audience]),
            new TurnStepDecided(turn, 1, trigger, "jules", null,
                [new RequestedCall("c1", "file_tool", "{}"), new RequestedCall("c2", "file_tool", "{}")], null, [], now));
        await session.SaveChangesAsync();
        return turn;
    }

    /// <summary>Test-only: a file part as a tool result carries it.</summary>
    public static PartOutput FilePartOutput(string id, string title = "notes.txt") =>
        new(id, TurnPartKinds.File, TurnPartKinds.FileVersion, $"File: {title}, 12 bytes, fetched by file_tool",
            new FilePartData(id, title, "text/plain", 12, new string('a', 64), FileDisplay.Text, Source: true, FileProvenance.FromTool("file_tool")).ToJson());

    /// <summary>Test-only: delivers a tool reply carrying exactly <paramref name="parts"/> and waits until everything it set going has finished.</summary>
    public static async Task ReplyWithPartsAsync(this MeshsteadFixture f, Guid thread, Guid turn, string callId, string scope, params PartOutput[] parts) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new ToolExecuted(thread, turn, 1, callId, ToolOutcome.Succeeded, "made it", scope, [], [], false, false, [.. parts]));

    /// <summary>Test-only: delivers a tool reply carrying <paramref name="partIds"/> and waits until everything it set going has finished.</summary>
    public static async Task ReplyWithFilesAsync(this MeshsteadFixture f, Guid thread, Guid turn, string callId, string scope, params string[] partIds) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new ToolExecuted(thread, turn, 1, callId, ToolOutcome.Succeeded, "made it", scope, [], [], false, false, [.. partIds.Select(i => FilePartOutput(i))]));
}
