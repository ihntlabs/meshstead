using System.Text.RegularExpressions;

namespace Porchlight.Web.Tests;

public partial class LayoutTests
{
    [GeneratedRegex(@"\[Wolverine(Get|Post|Put|Delete|Patch)\b")]
    private static partial Regex HttpAttribute();

    [Fact]
    public void each_http_endpoint_lives_in_its_own_file()
    {
        var root = RepoRoot();
        var crowded = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(f => (File: Path.GetRelativePath(root, f), Count: HttpAttribute().Count(File.ReadAllText(f))))
            .Where(x => x.Count > 1)
            .Select(x => $"{x.File} ({x.Count} endpoints)")
            .Order(StringComparer.Ordinal)
            .ToList();

        crowded.ShouldBeEmpty("Each HTTP endpoint belongs in its own file; these hold several:\n" + string.Join("\n", crowded));
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Porchlight.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Porchlight.slnx not found above " + AppContext.BaseDirectory);
    }
}
