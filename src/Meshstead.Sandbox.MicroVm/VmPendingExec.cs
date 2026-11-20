using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// Phase one of an exec in a microVM, done (<see cref="MicroVmBackend.PrepareExecAsync"/>): the connection to the guest's agent is
/// open, its <c>CONNECT</c> answered and the boot's secret sent, and nothing runs until <see cref="StartAsync"/> sends the command. A
/// service exec (<see cref="ExecKind.Service"/>) gets no stdin: its end is sent with the command, so the command reads nothing. A
/// prepared exec that is never started runs nothing; disposing it closes the connection.
/// </summary>
internal sealed class VmPendingExec(IPendingExec guest, ExecKind kind) : IPendingExec
{
    public async Task<IExecSession> StartAsync(CancellationToken deadline)
    {
        var session = await guest.StartAsync(deadline);
        if (kind != ExecKind.Service) return session;
        try
        {
            await session.CloseStdinAsync(deadline);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The command ended (or the guest went) before its stdin's end got there: it read nothing either way.
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
        return session;
    }

    public ValueTask DisposeAsync() => guest.DisposeAsync();
}
