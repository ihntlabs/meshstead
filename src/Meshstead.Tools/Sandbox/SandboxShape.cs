using Meshstead.Agents;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// <see cref="ISandboxShape"/> from the sandbox's status: true when the last status said microVM isolation and a guest that runs
/// compose (<see cref="MachineInfo.GuestCompose"/>; an older guest, with only the containers label, keeps the old texts). Asks at
/// most every <see cref="Fresh"/>, one ask at a time (callers meanwhile get the last answer), each with its own
/// <see cref="Deadline"/>; after a failed ask it keeps the last answer (false before any) and asks again after <see cref="Retry"/>.
/// A caller's own cancellation still throws.
/// </summary>
public sealed class SandboxShape(Func<CancellationToken, Task<SandboxStatus>> status, TimeProvider time) : ISandboxShape
{
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _one = new(1, 1);
    private bool _answer;
    private DateTimeOffset? _askAgainAt;

    public async ValueTask<bool> MicroVmContainersAsync(CancellationToken ct)
    {
        if (_askAgainAt is { } at && time.GetUtcNow() < at) return _answer;
        if (!await _one.WaitAsync(0, ct)) return _answer;
        try
        {
            if (_askAgainAt is { } again && time.GetUtcNow() < again) return _answer;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(Deadline);
            try
            {
                var s = await status(deadline.Token);
                _answer = s.Isolation == SandboxIsolation.MicroVm && s.Machine?.GuestCompose == true;
                _askAgainAt = time.GetUtcNow() + Fresh;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _askAgainAt = time.GetUtcNow() + Retry;
            }
            return _answer;
        }
        finally
        {
            _one.Release();
        }
    }
}
