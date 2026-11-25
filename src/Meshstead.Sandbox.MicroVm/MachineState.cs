using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// What the service keeps about one machine on disk, in the machine's <c>host/</c> folder, which only the service writes (no VMM's
/// landlock rules reach it): the workspace key the folder is for (<see cref="MachineKeyFile"/>), the machine's record
/// (<see cref="MachineRecord"/>) and a quarantine (<see cref="MachineQuarantine"/>). All are small, written whole (a <c>.partial</c> beside them, synced, then renamed over them), read
/// with a size bound and checked; nothing a guest writes is ever among them.
/// </summary>
internal static class HostFiles
{
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="path"/> whole: a 0600 <c>.partial</c>, synced, renamed over it, the folder synced.</summary>
    public static void WriteWhole(string path, ReadOnlySpan<byte> bytes)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        var partial = path + ".partial";
        File.Delete(partial);
        using (var file = new FileStream(partial, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = Mode0600,
        }))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        File.Move(partial, path, overwrite: true);
        MachineFolders.FsyncFolder(Path.GetDirectoryName(path)!);
    }

    /// <summary>The file's bytes, or null when it is not there. A file over <paramref name="max"/> bytes, or not a plain file, throws.</summary>
    public static byte[]? ReadBounded(string path, int max)
    {
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        using (file)
        {
            if (new FileInfo(path).LinkTarget is not null) throw new IOException($"{Path.GetFileName(path)} is a link.");
            var buffer = new byte[max + 1];
            var n = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (n > max) throw new IOException($"{Path.GetFileName(path)} is larger than {max} bytes.");
            return buffer[..n];
        }
    }
}

/// <summary>A machine folder whose stored key is another key's: the folder's name is a hash, so two keys' folders can only meet by a fault.</summary>
public sealed class ForeignMachineFolderException()
    : Exception("This workspace's machine folder belongs to another workspace, so nothing was done in it.");

/// <summary>The workspace key a machine folder is for (<c>host/key</c>): the key's own text, nothing else.</summary>
internal static class MachineKeyFile
{
    private const int MaxBytes = 128;

    /// <summary>The key stored in the folder, or null when none is. One that is not a workspace key throws.</summary>
    public static string? Read(MachineFolders folders)
    {
        if (HostFiles.ReadBounded(folders.KeyFile, MaxBytes) is not { } bytes) return null;
        var key = Encoding.ASCII.GetString(bytes);
        return WorkspaceKey.IsValid(key) ? key : throw new ForeignMachineFolderException();
    }

    /// <summary>
    /// Refuses (<see cref="ForeignMachineFolderException"/>) a folder whose stored key is not <paramref name="key"/>; true when the
    /// folder has the key stored, false when it has none.
    /// </summary>
    public static bool Check(MachineFolders folders, string key)
    {
        string? stored;
        try
        {
            stored = Read(folders);
        }
        catch (IOException)
        {
            throw new ForeignMachineFolderException();
        }
        if (stored is null) return false;
        return stored == key ? true : throw new ForeignMachineFolderException();
    }

    public static void Write(MachineFolders folders, string key)
    {
        if (!WorkspaceKey.IsValid(key)) throw new ArgumentException("Not a workspace key.", nameof(key));
        HostFiles.WriteWhole(folders.KeyFile, Encoding.ASCII.GetBytes(key));
    }
}

/// <summary>
/// A key's quarantine (<c>host/compromised</c>, <see cref="MachineFolders.CompromisedFile"/>): one line, when and why, written whole.
/// Its presence is what counts: while it is there nothing is booted for the key, after a restart as before; an administrator
/// removes it once the log has been looked at. It is the workspace's, so only deleting the workspace removes it otherwise.
/// </summary>
internal static class MachineQuarantine
{
    public static bool IsThere(MachineFolders folders) => File.Exists(folders.CompromisedFile);

    public static void Write(MachineFolders folders, DateTimeOffset at, string why) =>
        HostFiles.WriteWhole(folders.CompromisedFile, Encoding.ASCII.GetBytes(
            at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + " " + why + "\n"));
}

/// <summary>
/// The record of a machine (<c>host/machine.json</c>): the root image it was made from (its 64-hex id, from <c>root.json</c>), its
/// kind, and when it was made. Written once the machine's first boot has answered, so a folder with a record holds a machine that
/// has booted, and a folder without one holds a workspace only. Removed with the machine (its layer).
/// </summary>
public sealed record MachineRecord(string ImageId, string Kind, DateTimeOffset Created)
{
    private const int MaxBytes = 4096;

    /// <summary>
    /// The kind's name in the record. A room's machine that gives root (<paramref name="roomRoot"/>) has a name of its own, so a layer root
    /// may have written is never a machine's that gives none.
    /// </summary>
    public static string KindName(MachineKind kind, bool roomRoot) => kind switch
    {
        MachineKind.Person => "person",
        MachineKind.Room => roomRoot ? "room-root" : "room",
        _ => "scratch",
    };

    public bool IsValid() => RootImage.IsImageId(ImageId) && Kind is "person" or "room" or "room-root" or "scratch";

    /// <summary>The folder's record; null when it has none; <see cref="Invalid"/> when it has one that cannot be read.</summary>
    public static MachineRecord? Read(MachineFolders folders)
    {
        byte[]? bytes;
        try
        {
            bytes = HostFiles.ReadBounded(folders.RecordFile, MaxBytes);
        }
        catch (IOException)
        {
            return Invalid;
        }
        if (bytes is null) return null;
        try
        {
            return JsonSerializer.Deserialize(bytes, MachineRecordJson.Default.MachineRecord) is { } record && record.IsValid() ? record : Invalid;
        }
        catch (JsonException)
        {
            return Invalid;
        }
    }

    /// <summary>A record that is there but cannot be read: the machine differs from anything wanted, and is replaced.</summary>
    public static readonly MachineRecord Invalid = new("", "", DateTimeOffset.MinValue);

    public void Write(MachineFolders folders) =>
        HostFiles.WriteWhole(folders.RecordFile, JsonSerializer.SerializeToUtf8Bytes(this, MachineRecordJson.Default.MachineRecord));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MachineRecord))]
internal sealed partial class MachineRecordJson : JsonSerializerContext;
