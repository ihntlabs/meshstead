using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Delete the workspace: its container, its files and its checkpoints. Published when a room, chat, or stdio MCP server
/// that owned it is gone. Safe to run again, and sent again when it must be: a second delete of a workspace that is not there
/// succeeds, and removes the empty one a usage call racing the first may have made.
/// </summary>
[MessageIdentity("meshstead.workspace.remove.v1")]
public sealed record RemoveWorkspace(string Workspace);
