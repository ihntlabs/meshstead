using System.Runtime.Versioning;
using System.Text;
using Meshstead.Connections;

namespace Meshstead.Web.Tests.Connections;

// The secrets key file: 32 bytes, readable by its owner only, outside the data folder. Anything else leaves connections
// off, with one warning that names the problem and nothing of the key.
[UnsupportedOSPlatform("windows")]
public sealed class SecretKeyTests : IDisposable
{
    private readonly SecretKeyFiles _files = new();

    public void Dispose() => _files.Dispose();

    // Printable bytes, so a leak of the raw key into a message would be visible as text too.
    private static byte[] KeyBytes(int length) => Encoding.ASCII.GetBytes(new string('K', length / 2) + new string('q', length - length / 2));

    [Fact]
    public void a_32_byte_owner_only_file_is_present()
    {
        // Given a 32-byte key file with mode 0400, outside the data folder
        var bytes = KeyBytes(32);
        var dir = _files.Write(bytes);
        var logs = new CapturedLogs();

        // When it is loaded
        var key = SecretKey.Load(dir, _files.DataDir, logs.CreateLogger("keys"));

        // Then it is present, holds those bytes, and nothing was warned
        key.Present.ShouldBeTrue(key.Problem);
        key.Problem.ShouldBeNull();
        key.Bytes.ToArray().ShouldBe(bytes);
        logs.Entries.ShouldNotContain(e => e.StartsWith("Warning", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing", "missing")]
    [InlineData("no key folder", "missing")]
    [InlineData("unreadable", "unreadable")]
    [InlineData("31 bytes", "the wrong size")]
    [InlineData("33 bytes", "the wrong size")]
    [InlineData("empty", "the wrong size")]
    [InlineData("mode 0440", "readable by others")]
    [InlineData("mode 0404", "readable by others")]
    [InlineData("under the data folder", "under the data folder")]
    [InlineData("a link into the data folder", "under the data folder")]
    [InlineData("a relative path into the data folder", "under the data folder")]
    [InlineData("a path through .. into the data folder", "under the data folder")]
    public void these_files_leave_connections_off(string file, string problem)
    {
        // Given a key folder whose file is wrong in one way
        var good = KeyBytes(32);
        string dir;
        switch (file)
        {
            case "missing":
                dir = Path.Combine(_files.Root, "keys");
                Directory.CreateDirectory(dir);
                break;
            case "no key folder":
                dir = Path.Combine(_files.Root, "absent");
                break;
            case "unreadable":
                dir = _files.Write(good, mode: UnixFileMode.None);
                if (CanOpen(Path.Combine(dir, "kek"))) Assert.Skip("running as root: every file is readable");
                break;
            case "31 bytes": dir = _files.Write(KeyBytes(31)); break;
            case "33 bytes": dir = _files.Write(KeyBytes(33)); break;
            case "empty": dir = _files.Write([]); break;
            case "mode 0440": dir = _files.Write(good, mode: UnixFileMode.UserRead | UnixFileMode.GroupRead); break;
            case "mode 0404": dir = _files.Write(good, mode: UnixFileMode.UserRead | UnixFileMode.OtherRead); break;
            case "under the data folder":
                dir = _files.Write(good, name: Path.Combine("data", "keys"));
                break;
            case "a link into the data folder":
                var inside = _files.Write(good, name: Path.Combine("data", "keys"));
                dir = Path.Combine(_files.Root, "linked-keys");
                Directory.CreateSymbolicLink(dir, inside);
                break;
            case "a relative path into the data folder":
                dir = Path.GetRelativePath(Environment.CurrentDirectory, _files.Write(good, name: Path.Combine("data", "keys")));
                dir.ShouldNotStartWith("/");
                break;
            case "a path through .. into the data folder":
                _files.Write(good, name: Path.Combine("data", "keys"));
                Directory.CreateDirectory(Path.Combine(_files.Root, "elsewhere"));
                dir = _files.Root + "/elsewhere/../data/keys";
                break;
            default: throw new ArgumentOutOfRangeException(nameof(file));
        }
        var logs = new CapturedLogs();

        // When it is loaded
        var key = SecretKey.Load(dir, _files.DataDir, logs.CreateLogger("keys"));

        // Then connections are off, the problem is named, no byte of the key is held, and exactly one warning says so,
        // holding no path and no byte of the key
        key.Present.ShouldBeFalse();
        key.Problem.ShouldBe(problem);
        key.Bytes.Length.ShouldBe(0);
        var warnings = logs.Entries.Where(e => e.StartsWith("Warning", StringComparison.Ordinal)).ToList();
        warnings.Count.ShouldBe(1, string.Join("\n", logs.Entries));
        var warning = warnings[0];
        warning.ShouldContain(problem);
        warning.ShouldNotContain("/");
        warning.ShouldNotContain(Path.GetFileName(_files.Root));
        foreach (var length in new[] { 31, 32, 33 })
        {
            var bytes = KeyBytes(length);
            warning.ShouldNotContain(Encoding.ASCII.GetString(bytes));
            warning.ShouldNotContain(Convert.ToHexString(bytes), Case.Insensitive);
            warning.ShouldNotContain(Convert.ToBase64String(bytes));
        }
    }

    [Fact]
    public void a_link_to_a_key_outside_the_data_folder_is_present()
    {
        // Given a key folder that is a link to a good key folder outside the data folder (the control for the link row)
        var outside = _files.Write(KeyBytes(32), name: "real-keys");
        var dir = Path.Combine(_files.Root, "linked-keys");
        Directory.CreateSymbolicLink(dir, outside);

        // When it is loaded
        var key = SecretKey.Load(dir, _files.DataDir, new CapturedLogs().CreateLogger("keys"));

        // Then it is present
        key.Present.ShouldBeTrue(key.Problem);
    }

    [Fact]
    public void a_folder_beside_the_data_folder_whose_name_starts_the_same_is_not_under_it()
    {
        // Given a key folder "data-keys" beside the data folder "data": a prefix of its name, not a folder inside it
        var dir = _files.Write(KeyBytes(32), name: "data-keys");

        // When it is loaded
        var key = SecretKey.Load(dir, _files.DataDir, new CapturedLogs().CreateLogger("keys"));

        // Then it is present
        key.Present.ShouldBeTrue(key.Problem);
    }

    private static bool CanOpen(string path)
    {
        try
        {
            using var _ = File.OpenRead(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
