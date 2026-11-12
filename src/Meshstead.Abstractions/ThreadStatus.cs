namespace Meshstead;

/// <summary>
/// Whether a thread still takes writes, for the modules that must not read the thread itself (the tools module sees threads only
/// through contracts like this one). A thread that does not exist is not open.
/// </summary>
public interface IThreadStatus
{
    /// <summary>True when the thread exists and has not been closed (deleted).</summary>
    Task<bool> IsOpenAsync(Guid threadId, CancellationToken ct);
}
