using System.Runtime.Versioning;
using System.Security.Cryptography;
using Meshstead.Connections;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// Test-only: key files in a temporary folder, laid out as the app finds them (a key folder holding <c>kek</c>, and a data
/// folder beside it). Disposing removes the folder.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class SecretKeyFiles : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("meshstead-keys-").FullName;

    public string DataDir => Path.Combine(Root, "data");

    public SecretKeyFiles() => Directory.CreateDirectory(DataDir);

    /// <summary>Writes <paramref name="bytes"/> as <c>kek</c> in a new key folder named <paramref name="name"/>, with <paramref name="mode"/>.</summary>
    public string Write(byte[] bytes, string name = "keys", UnixFileMode mode = UnixFileMode.UserRead)
    {
        var dir = Path.Combine(Root, name);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "kek");
        File.WriteAllBytes(file, bytes);
        File.SetUnixFileMode(file, mode);
        return dir;
    }

    /// <summary>A present key of 32 fresh random bytes, in a folder of its own.</summary>
    public SecretKey NewKey()
    {
        var dir = Write(RandomNumberGenerator.GetBytes(32), "keys-" + Guid.NewGuid().ToString("N"));
        var key = SecretKey.Load(dir, DataDir, NullLogger.Instance);
        key.Present.ShouldBeTrue(key.Problem);
        return key;
    }

    /// <summary>A key whose folder holds no file: absent.</summary>
    public SecretKey AbsentKey() => SecretKey.Load(Path.Combine(Root, "none"), DataDir, NullLogger.Instance);

    public void Dispose()
    {
        // A 0400 or 0000 file in it would not stop the delete on Linux (the folder's mode decides), but put modes back anyway.
        foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            try { File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
