using System.Security.Cryptography;
using System.Text.Json;
using Alba;
using Meshstead.Artifacts;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests;

/// <summary>A file to seed: its bytes and how the part describes them.</summary>
public sealed record SeedFile(byte[] Bytes, string MediaType, FileDisplay Display, bool Source = false, string Title = "notes.txt", string? FileExtension = null)
{
    public static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    public static SeedFile Png(string title = "chart.png") => new(PngBytes, "image/png", FileDisplay.Image, Title: title);
    public static SeedFile Text(string text = "hello, room\n", string title = "notes.txt") =>
        new(System.Text.Encoding.UTF8.GetBytes(text), "text/plain", FileDisplay.Text, Title: title);
}

/// <summary>Helpers for the file routes: a file stored and its part appended, and the two GETs as a person.</summary>
public static class FileFetchTestData
{
    /// <summary>
    /// Test-only: writes <paramref name="file"/>'s bytes through <see cref="IArtifactFileStore"/> and appends its part straight to
    /// <paramref name="thread"/>'s stream (the inline projection makes the <see cref="ChatArtifact"/>). Returns the artifact id.
    /// </summary>
    public static async Task<string> SeedFileAsync(this MeshsteadFixture f, Guid thread, string scope, SeedFile? file = null,
        List<string>? tags = null, bool guestVisible = false, bool writeBytes = true, bool writtenWithoutGuest = false)
    {
        file ??= SeedFile.Text();
        var id = ArtifactIds.New();
        if (writeBytes)
            await f.Host.Services.GetRequiredService<IArtifactFileStore>()
                .WriteAsync(thread, id, new MemoryStream(file.Bytes), 1_000_000, CancellationToken.None);
        var data = new FilePartData(id, file.Title, file.MediaType, file.Bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(file.Bytes)), file.Display, file.Source, FileProvenance.Workspace(), file.FileExtension);
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, new TurnPartAdded(Guid.NewGuid(), 1, id, TurnPartKinds.File, TurnPartKinds.FileVersion, "c1",
            data.Summary(), data.ToJson(), scope, tags ?? [], [], guestVisible, DateTimeOffset.UtcNow, writtenWithoutGuest));
        await session.SaveChangesAsync();
        return id;
    }

    /// <summary>GET the artifact as <paramref name="person"/>, whatever the status.</summary>
    public static Task<IScenarioResult> FetchAsync(this MeshsteadFixture f, Guid person, Guid thread, string id) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/artifacts/{id}"); s.IgnoreStatusCode(); });

    /// <summary>GET <paramref name="url"/> as <paramref name="person"/>, whatever the status: for a path no Guid can build.</summary>
    public static Task<IScenarioResult> FetchUrlAsync(this MeshsteadFixture f, Guid person, string url) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.IgnoreStatusCode(); });

    /// <summary>
    /// Test-only: stores a <see cref="ChatArtifact"/> record straight into Marten, bypassing the part and its parser, with its
    /// bytes, for a record no well-formed part could make. Returns the artifact id.
    /// </summary>
    public static async Task<string> SeedArtifactRecordAsync(this MeshsteadFixture f, Guid thread, string scope, byte[] bytes,
        string mediaType, string display, string title, string? fileExtension = null)
    {
        var id = ArtifactIds.New();
        await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .WriteAsync(thread, id, new MemoryStream(bytes), 1_000_000, CancellationToken.None);
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(new ChatArtifact
        {
            Id = id, ThreadId = thread, TurnId = Guid.NewGuid(), Step = 1, Seq = 1, Title = title, FileExtension = fileExtension, MediaType = mediaType,
            Size = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), Display = display,
            Summary = $"File: {title}", DataJson = "{}", Scope = scope, At = DateTimeOffset.UtcNow,
        });
        await session.SaveChangesAsync();
        return id;
    }

    public static int Status(this IScenarioResult r) => r.Context.Response.StatusCode;

    /// <summary>The thread's file listing as <paramref name="person"/>: the items when 200, null otherwise.</summary>
    public static async Task<List<JsonElement>?> ListFilesAsync(this MeshsteadFixture f, Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/files"); s.IgnoreStatusCode(); });
        if (r.Status() != 200) return null;
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return [.. json.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A part view as one canonical JSON text, however it was written: read as a <see cref="Meshstead.Web.Chat.TurnPartView"/> and
    /// written again, so two JSON texts that differ only in escaping (an apostrophe as <c>\u0027</c>) compare equal.
    /// </summary>
    public static string Normalized(JsonElement json) => Normalized(json.Deserialize<Meshstead.Web.Chat.TurnPartView>(Web)!);
    public static string Normalized(Meshstead.Web.Chat.TurnPartView view) => JsonSerializer.Serialize(view, Web);

    public static string PartIdOf(this JsonElement item) => item.GetProperty("part").GetProperty("partId").GetString()!;

    /// <summary>Sets the org's "guests see earlier files" option, as the admin.</summary>
    public static Task SetGuestsSeeEarlierFilesAsync(this MeshsteadFixture f, Guid admin, bool on) =>
        f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(new { guestsSeeEarlierFiles = on }).ToUrl("/api/admin/room-settings"); s.StatusCodeShouldBe(204); });

    /// <summary>Test-only: replaces a shared room's people, as the admin.</summary>
    public static Task SetRoomPeopleAsync(this MeshsteadFixture f, Guid admin, Guid room, params Guid[] people) =>
        f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
}
