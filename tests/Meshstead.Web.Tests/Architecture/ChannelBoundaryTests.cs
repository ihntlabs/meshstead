using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Keeps messaging channel adapters decoupled from Core/Web/database assemblies, matching plugin boundaries.
/// </summary>
public class ChannelBoundaryTests
{
    private const string TelegramProject = "Meshstead.Channels.Telegram";
    private const string DiscordProject = "Meshstead.Channels.Discord";
    private const string SlackProject = "Meshstead.Channels.Slack";

    [Theory]
    [InlineData(typeof(TelegramChannel), TelegramProject)]
    [InlineData(typeof(DiscordChannel), DiscordProject)]
    [InlineData(typeof(SlackChannel), SlackProject)]
    public void channel_adapter_references_only_abstractions(Type channelType, string projectName)
    {
        var references = channelType.Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", projectName, projectName + ".csproj"));

        references.ShouldContain("Meshstead.Abstractions");
        references.Where(n => n is not ("Meshstead.Abstractions" or "System" or "netstandard" or "mscorlib")
                && !n.StartsWith("System.", StringComparison.Ordinal))
            .ShouldBeEmpty();

        foreach (var forbidden in new[] { "PackageReference", "FrameworkReference", "<Reference " })
            csproj.ShouldNotContain(forbidden, Case.Insensitive);
    }

    [Theory]
    [InlineData(TelegramProject)]
    [InlineData(DiscordProject)]
    [InlineData(SlackProject)]
    public void only_the_composition_root_references_channel_adapters(string projectName)
    {
        var referencing = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => Path.GetFileNameWithoutExtension(p) != projectName)
            .Where(p => File.ReadAllText(p).Contains(projectName, StringComparison.OrdinalIgnoreCase))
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
