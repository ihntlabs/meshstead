using System.Diagnostics;
using System.Text;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// Runs one program by absolute path, with its arguments as a list (no shell), a time bound and bounded output. The child gets an
/// empty environment and then only the variables the caller names: the service's own environment (its tokens among it) never
/// reaches a child.
/// </summary>
internal static class HostCommand
{
    private const int MaxOutput = 64 * 1024;

    public sealed record Outcome(int ExitCode, string Stdout, string Stderr);

    public static async Task<Outcome> RunAsync(string program, IReadOnlyList<string> args, TimeSpan limit, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (!Path.IsPathFullyQualified(program)) throw new ArgumentException("The program must be named by its full path.", nameof(program));
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        process.StandardInput.Close();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(limit);
        var stdout = ReadBoundedAsync(process.StandardOutput, bound.Token);
        var stderr = ReadBoundedAsync(process.StandardError, bound.Token);
        try
        {
            await process.WaitForExitAsync(bound.Token);
            return new Outcome(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(program)} did not finish within {limit.TotalSeconds:0} s.");
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int n;
        while ((n = await reader.ReadAsync(buffer, ct)) > 0)
            if (text.Length < MaxOutput) text.Append(buffer, 0, Math.Min(n, MaxOutput - text.Length));
        return text.ToString();
    }
}
