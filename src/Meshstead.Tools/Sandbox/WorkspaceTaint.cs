namespace Meshstead.Tools;

/// <summary>
/// What a workspace has been given: the union of the tags of every turn that made a changing call in it, and whether
/// any of those turns had no guest in its audience. Keyed by the workspace's key. It only ever grows: undo does not
/// shrink it. Read and written only by <see cref="Workspaces"/>.
/// </summary>
public sealed class WorkspaceTaint
{
    /// <summary>The workspace's key (<see cref="Workspace.Key"/>).</summary>
    public string Id { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public bool WrittenWithoutGuest { get; set; }
}
