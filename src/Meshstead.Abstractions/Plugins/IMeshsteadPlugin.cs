namespace Meshstead.Plugins;

/// <summary>
/// Everything a plugin brings, as types: its tools (each an <see cref="Meshstead.Tools.ITool"/>) and its connection kinds (each an
/// <see cref="Meshstead.Connections.IConnectionKind"/> with a public constructor that takes nothing). The core's
/// <c>AddMeshsteadPlugin</c> registers them, which is all a later loader has to call once it has found the plugin's type.
/// <para>
/// A plugin runs in the core's process and is trusted code: it references only <c>Meshstead.Abstractions</c>, reaches a connection only
/// through <see cref="Meshstead.Connections.IConnectionAccess"/>, and never holds a secret, but nothing at run time stops it doing more.
/// The boundary is the compile-time rules and review.
/// </para>
/// </summary>
public interface IMeshsteadPlugin
{
    /// <summary>The plugin's id, such as <c>mail</c>.</summary>
    string Id { get; }

    /// <summary>The plugin's tools; an admin gives them to an agent, one by one.</summary>
    IReadOnlyList<Type> Tools { get; }

    /// <summary>The services the plugin can connect.</summary>
    IReadOnlyList<Type> ConnectionKinds { get; }
}
