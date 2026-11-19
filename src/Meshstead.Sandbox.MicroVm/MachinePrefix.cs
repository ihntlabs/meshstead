using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>The install's prefix (<c>Sandbox:Prefix</c>) as part of a machine's names: a short name that is safe in a file or process name.</summary>
internal static partial class MachinePrefix
{
    /// <summary>A prefix is 1-48 letters, digits, '-', '_' or '.', starting with a letter or digit.</summary>
    public static void Check(string prefix)
    {
        if (!Pattern().IsMatch(prefix)) throw new ArgumentException("The prefix must be 1-48 letters, digits, '-', '_' or '.', starting with a letter or digit.", nameof(prefix));
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,47}$")]
    private static partial Regex Pattern();
}
