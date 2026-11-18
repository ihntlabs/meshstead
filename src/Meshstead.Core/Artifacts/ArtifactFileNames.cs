namespace Meshstead.Artifacts;

/// <summary>
/// The extension a shared file keeps, and the name a download gets. A shared file's title is the agent's words for it, and on
/// its own it can lose the extension the file needs to open (<c>Headlines — Tuesday</c> for an <c>.html</c> file), so the
/// extension, and only the extension, is kept beside the title when the file is shared. The rest of the file's name is not
/// kept.
/// </summary>
public static class ArtifactFileNames
{
    /// <summary>The longest extension kept, in characters, without the dot.</summary>
    public const int MaxExtensionLength = 10;

    /// <summary>
    /// The extension of the file at <paramref name="path"/>, lower-cased and without the dot, or null for none. It is the text
    /// after the final dot of the path's last segment, and it is kept only when <see cref="Normalize"/> accepts it: a name with
    /// no dot, a name that starts with its only dot (<c>.env</c>), a trailing dot, and anything that is not 1 to 10 ASCII
    /// letters and digits have none.
    /// </summary>
    public static string? Extension(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? null : Normalize(name[(dot + 1)..]);
    }

    /// <summary>
    /// <paramref name="extension"/> lower-cased when it is 1 to <see cref="MaxExtensionLength"/> ASCII letters and digits, otherwise
    /// null. Applied to a value as it is kept and again as it is read, so a stored value that is not plain is never used in a name.
    /// </summary>
    public static string? Normalize(string? extension) =>
        extension is { Length: >= 1 and <= MaxExtensionLength } && extension.All(char.IsAsciiLetterOrDigit)
            ? extension.ToLowerInvariant()
            : null;

    /// <summary>
    /// The name a download gets: <paramref name="title"/> and <c>.</c> and the extension, unless there is no (plain) extension or the
    /// title already ends with it in any case. The title is returned as it is in both of those.
    /// </summary>
    public static string DownloadName(string title, string? extension) =>
        Normalize(extension) is not { } plain || title.EndsWith("." + plain, StringComparison.OrdinalIgnoreCase) ? title : $"{title}.{plain}";
}
