namespace Meshstead;

/// <summary>
/// Whether a thread still takes writes. It exists for the architecture rule that the tools module must not read
/// <c>Meshstead.Rooms</c> documents (ToolsModuleTests): Tools asks this contract, and the host answers from the thread itself.
/// A thread that does not exist is not open.
/// </summary>
public interface IThreadStatus
{
    /// <summary>True when the thread exists and has not been closed (deleted).</summary>
    Task<bool> IsOpenAsync(Guid threadId, CancellationToken ct);
}
