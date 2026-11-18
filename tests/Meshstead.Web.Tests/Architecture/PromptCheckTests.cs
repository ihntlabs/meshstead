using System.Text.RegularExpressions;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Every chat client the core makes is checked for held secrets before each call (<c>SecretScrubbingChatClient</c>): a client is made
/// only by <c>IAgentChatClientFactory.CreateAsync</c>, and every call of it outside a factory is wrapped where it is made. A new caller
/// that forgets the wrap fails here, not in production.
/// </summary>
public partial class PromptCheckTests
{
    [GeneratedRegex(@"\.CreateAsync\(")]
    private static partial Regex CreateCall();

    [Fact]
    public void every_chat_client_the_core_makes_is_wrapped_where_it_is_made()
    {
        // Given every C# file of the core that is handed the factory, but the factories themselves and their interface
        var files = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.EndsWith("ClientFactory.cs", StringComparison.Ordinal)
                        && File.ReadAllText(f).Contains("IAgentChatClientFactory", StringComparison.Ordinal))
            .ToList();

        // When each line of them that calls a CreateAsync is read
        var calls = files.SelectMany(f => File.ReadLines(f).Select(line => (File: Path.GetFileName(f), Line: line.Trim())))
            .Where(x => !x.Line.StartsWith("///", StringComparison.Ordinal) && CreateCall().IsMatch(x.Line))
            .ToList();

        // Then there are the two known ones (the control: the search finds them), and each is wrapped on its line
        calls.Select(c => c.File).Order(StringComparer.Ordinal).ShouldBe(["CompactThreadHandler.cs", "DecideNextHandler.cs"]);
        calls.Where(c => !c.Line.Contains("SecretScrubbingChatClient.Wrap(", StringComparison.Ordinal))
            .Select(c => $"{c.File}: {c.Line}").ShouldBeEmpty();
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
