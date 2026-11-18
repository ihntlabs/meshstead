using System.Runtime.Versioning;
using System.Security.Cryptography;
using Meshstead.Connections;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Tests.Connections;

/// <summary>Test-only: secrets keys that are not the host's, loaded from a folder that is removed again (the key's bytes stay in memory).</summary>
[UnsupportedOSPlatform("windows")]
internal static class TestKeys
{
    /// <summary>A present key of 32 fresh random bytes: not the host's.</summary>
    public static SecretKey Another()
    {
        var root = Directory.CreateTempSubdirectory("meshstead-test-key-").FullName;
        try
        {
            var file = Path.Combine(root, SecretKey.FileName);
            File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(SecretKey.Length));
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            var key = SecretKey.Load(root, Path.Combine(root, "data"), NullLogger.Instance);
            key.Present.ShouldBeTrue(key.Problem);
            return key;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A key whose folder holds no file: not present.</summary>
    public static SecretKey None() => SecretKey.Load(Path.Combine(Path.GetTempPath(), "meshstead-no-key-" + Guid.NewGuid().ToString("N")), "/nowhere", NullLogger.Instance);
}
