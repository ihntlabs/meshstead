using System.Net.Sockets;
using System.Runtime.Versioning;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests.Egress;

/// <summary>
/// The mode a just-bound egress socket is given is never set through a link: the socket folder can be written from the machine's side,
/// which could swap the socket for a link between the bind and the mode change (the plan's row 16, the egress listener's half).
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SocketModeTests
{
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0700 = Mode0600 | UnixFileMode.UserExecute;

    [Fact]
    public void a_socket_s_mode_is_set_and_a_link_s_target_is_never_touched()
    {
        var folder = SandboxEgressArgs.NewFolder();
        try
        {
            // Control: a socket gets its mode.
            var path = Path.Join(folder, "s");
            using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                socket.Bind(new UnixDomainSocketEndPoint(path));
                SocketMode.Set(path, Mode0700);
                File.GetUnixFileMode(path).ShouldBe(Mode0700);
            }

            // The socket swapped for a link to a file of the service's: refused, and the file keeps its mode.
            var target = Path.Join(folder, "target");
            File.WriteAllText(target, "keep");
            File.SetUnixFileMode(target, Mode0600);
            File.Delete(path);
            File.CreateSymbolicLink(path, target);

            Should.Throw<IOException>(() => SocketMode.Set(path, Mode0700));

            File.GetUnixFileMode(target).ShouldBe(Mode0600, "the mode of the file a link named was changed");
            File.ReadAllText(target).ShouldBe("keep");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
