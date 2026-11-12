namespace Meshstead.Tools;

/// <summary>
/// SPIKE (spike/dev-workspace): the rooms whose workspace is a dev workspace (<c>Meshstead:Sandbox:DevRooms</c>, comma-
/// separated room ids; the sandbox service is given the same list as <c>Sandbox:DevRooms</c>). A dev room always uses
/// its room workspace (<c>r-…</c>), even for a private conversation, so the preview route can name it by room id.
/// Static because <see cref="Workspaces.For"/> is; set once at startup.
/// </summary>
public static class DevWorkspaces
{
    private static volatile HashSet<Guid> _rooms = [];
    private static volatile bool _all;

    /// <summary>Room ids, or <c>*</c> for every room (the spike's own stack).</summary>
    public static void Configure(string? csv)
    {
        _all = (csv ?? "").Split(',', StringSplitOptions.TrimEntries).Contains("*");
        _rooms = (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();
    }

    public static bool IsDevRoom(Guid room) => _all || _rooms.Contains(room);
}
