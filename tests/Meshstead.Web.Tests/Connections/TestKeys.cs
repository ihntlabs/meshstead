using System.Runtime.Versioning;
using Meshstead.Connections;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Web.Tests.Connections;

/// <summary>Test-only: a secrets key that is not the host's.</summary>
[UnsupportedOSPlatform("windows")]
internal static class TestKeys
{
    /// <summary>A key whose folder holds no file: not present.</summary>
    public static SecretKey None() => SecretKey.Load(Path.Combine(Path.GetTempPath(), "meshstead-no-key-" + Guid.NewGuid().ToString("N")), "/nowhere", NullLogger.Instance);
}
