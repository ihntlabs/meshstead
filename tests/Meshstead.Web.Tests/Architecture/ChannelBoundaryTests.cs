using Meshstead.Channels.Telegram;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Keeps messaging channel adapters decoupled from Core/Web/database assemblies, matching plugin boundaries.
/// </summary>
public class ChannelBoundaryTests
{
    private const string TelegramProject = "Meshstead.Channels.Telegram";

    [Fact]
    public void telegram_adapter_references_only_abstractions()
    {
        var references = typeof(TelegramChannel).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", TelegramProject, TelegramProject + ".csproj"));

        references.ShouldContain("Meshstead.Abstractions");
        references.Where(n => n is not ("Meshstead.Abstractions" or "System" or "netstandard" or "mscorlib")
                && !n.StartsWith("System.", StringComparison.Ordinal))
            .ShouldBeEmpty();

        foreach (var forbidden in new[] { "PackageReference", "FrameworkReference", "<Reference " })
            csproj.ShouldNotContain(forbidden, Case.Insensitive);
    }

    [Fact]
    public void only_the_composition_root_references_the_telegram_adapter()
    {
        var referencing = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => Path.GetFileNameWithoutExtension(p) != TelegramProject)
            .Where(p => File.ReadAllText(p).Contains(TelegramProject, StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        referencing.ShouldBe(["Meshstead.Web"]);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
