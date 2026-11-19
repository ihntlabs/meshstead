using System.Diagnostics;

namespace Meshstead.GuestAgent;

/// <summary>
/// Keeps the egress forwarder running: started by the agent as <see cref="Meshstead.GuestProtocol.GuestUsers.Forwarder"/> in
/// <c>infra</c> (<see cref="Heads.Forwarder"/>), and started again a second after it ends, for as long as the agent runs. The
/// agent's commands (10001) can neither signal it nor take its port. It gets an empty environment and no stdin; its output goes
/// where the agent's does (nowhere: guest-init points both at /dev/null).
/// </summary>
internal static class Forwarder
{
    public static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1);

    public static void Start(Heads heads) => _ = Task.Run(() => SuperviseAsync(heads));

    private static async Task SuperviseAsync(Heads heads)
    {
        var argv = heads.Forwarder();
        while (true)
        {
            try
            {
                var start = new ProcessStartInfo(argv[0]) { UseShellExecute = false, RedirectStandardInput = true, WorkingDirectory = "/" };
                foreach (var arg in argv.Skip(1)) start.ArgumentList.Add(arg);
                start.Environment.Clear();
                using var process = Process.Start(start);
                if (process is not null)
                {
                    process.StandardInput.Close();
                    await process.WaitForExitAsync();
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                // Started again below.
            }
            await Task.Delay(RestartDelay);
        }
    }
}
