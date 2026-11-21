using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// The workspace's manifest as a turn's first changing call found it, kept until the turn settles (its diff is stored and this
/// is deleted in the same save), an undo takes the turn with it, the chat or room goes, or <see cref="Retention"/> passes with
/// the turn never settled (the hourly sweep). The id is the turn's id. The bytes are the whole <see cref="WorkspaceManifest"/>
/// as JSON, gzipped: well under the listing's own 1 MB cap. Written only by <see cref="CheckpointStore"/>.
/// </summary>
public sealed class TurnBaseline
{
    /// <summary>How long an unsettled baseline is kept: a turn that never ends, or whose settle never lands, is swept after this.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The turn's id (<see cref="WorkspaceCheckpoint.TurnId"/>).</summary>
    public Guid Id { get; set; }
    /// <summary>The complete manifest, JSON (<see cref="Json"/>), gzipped.</summary>
    public byte[] GzipJson { get; set; } = [];
    /// <summary>When the turn's first change was recorded; the sweep deletes <c>CreatedAt &lt;= now - <see cref="Retention"/></c>.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    public static TurnBaseline For(Guid turn, WorkspaceManifest manifest, DateTimeOffset createdAt) => new()
    {
        Id = turn,
        GzipJson = Gzip(JsonSerializer.Serialize(manifest, Json)),
        CreatedAt = createdAt,
    };

    /// <summary>The manifest this baseline holds.</summary>
    public WorkspaceManifest Manifest()
    {
        using var gzip = new GZipStream(new MemoryStream(GzipJson), CompressionMode.Decompress);
        using var text = new StreamReader(gzip, Encoding.UTF8);
        return JsonSerializer.Deserialize<WorkspaceManifest>(text.ReadToEnd(), Json) ?? new WorkspaceManifest([], TooMany: true);
    }

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            gzip.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }
}
