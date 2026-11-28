using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// The root image every microVM boots from, as <c>deploy/vm/build-root.sh</c> describes it in <c>&lt;vm&gt;/shared/root.json</c>
/// beside <c>root.img</c> (both written on the host only, and renamed into place together): the guest image's id, its labels, and its
/// <c>PATH</c> (the one variable of the image's own that every command gets, as a container's does). A machine is made from the image
/// whose id this names, and a kept machine whose record names another is replaced at its next use (the image-id rule).
/// </summary>
public sealed record RootImage(string ImageId, string PathVariable, bool Containers)
{
    /// <summary>The label that carries the guest protocol of the agent in the image (<c>meshstead.guest-protocol</c>), copied into <c>root.json</c>.</summary>
    public const string GuestProtocolLabel = "meshstead.guest-protocol";

    /// <summary>
    /// The guest protocol the image's agent speaks, from its label; null when <c>root.json</c> carries none or not a plain number (an
    /// image built before the label). Not part of <see cref="Read"/>'s checks: the doctor compares it.
    /// </summary>
    public int? GuestProtocol { get; init; }

    /// <summary>The guest runs compose stacks on its own network (label <c>meshstead.guest-compose=1</c>, deploy/vm/guest-root.Dockerfile).</summary>
    public bool Compose { get; init; }

    public const string Outdated = "The runtime image is older than this sandbox; run deploy/build-runtime.sh.";

    private const int MaxBytes = 1 << 20;

    /// <summary>A 64-hex image id, as Podman gives it.</summary>
    public static bool IsImageId(string? id) =>
        id is { Length: 64 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// <c>root.json</c> of <paramref name="vmDirectory"/>, checked: a 64-hex id, a plain absolute <c>PATH</c>, and the labels a guest root
    /// needs (<c>meshstead.guest=1</c>, <c>meshstead.guest-root=1</c>, <c>meshstead.system-paths=root</c>). Throws when it is missing
    /// or is not that (<see cref="Outdated"/> for one written by an older <c>build-root.sh</c>).
    /// </summary>
    public static RootImage Read(string vmDirectory)
    {
        var path = Path.Combine(MachineFolders.Shared(vmDirectory), "root.json");
        var bytes = HostFiles.ReadBounded(path, MaxBytes) ?? throw new FileNotFoundException("The microVMs' root image is not there (no root.json).", path);
        RootJson? json;
        try
        {
            json = JsonSerializer.Deserialize(bytes, RootJsonContext.Default.RootJson);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The microVMs' root.json cannot be read.", e);
        }
        if (json is null || !IsImageId(json.ImageId)) throw new InvalidDataException("The microVMs' root.json names no image id.");
        var labels = json.Labels ?? new Dictionary<string, string>();
        string? Label(string name) => labels.TryGetValue(name, out var value) ? value : null;
        if (Label("meshstead.guest") != "1" || Label("meshstead.guest-root") != "1" || Label("meshstead.system-paths") != "root")
            throw new InvalidDataException("The microVMs' root image is not a guest root with root-owned system paths.");
        var pathVariable = json.Env?.FirstOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal));
        if (pathVariable is null || !IsPlainPathList(pathVariable["PATH=".Length..])) throw new InvalidDataException(Outdated);
        return new RootImage(json.ImageId!, pathVariable, Label("meshstead.containers") == "1")
        {
            Compose = Label("meshstead.guest-compose") == "1",
            GuestProtocol = int.TryParse(Label(GuestProtocolLabel), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var protocol) ? protocol : null,
        };
    }

    /// <summary>A colon-separated list of plain absolute folders (no space, quote or shell character).</summary>
    private static bool IsPlainPathList(string value) =>
        value.Length > 0 && value.Split(':').All(p => p.Length > 1 && p[0] == '/' && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '.' or '-'));

    internal sealed record RootJson(string? ImageId, Dictionary<string, string>? Labels, List<string>? Env);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RootImage.RootJson))]
internal sealed partial class RootJsonContext : JsonSerializerContext;
