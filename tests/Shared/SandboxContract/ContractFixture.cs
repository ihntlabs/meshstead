using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// The sandbox under test, as the core sees it: its HTTP API and nothing else. Every backend's suite runs the same contract rows
/// (<see cref="ExecContract"/>, <see cref="FileContract"/>, <see cref="LimitContract"/>, <see cref="CheckpointContract"/>) against
/// its own binding of this class; a row that needs the engine, the machine or the host to say something is not a contract row.
/// This file and the rows are compiled into each backend's test project (a link in its csproj).
/// <para>
/// What a binding must give the host it starts: <see cref="MemoryMb"/> for each machine, <see cref="KeepCheckpoints"/> undo points
/// kept per workspace, and the rest of the settings at their defaults. It removes everything it made when it is disposed.
/// </para>
/// </summary>
public abstract class ContractFixture : IAsyncDisposable
{
    /// <summary>Each machine's memory, as <c>Sandbox:MemoryMb</c> sets it: the out-of-memory row allocates 2.5 GB in it.</summary>
    public const int MemoryMb = 2048;

    /// <summary>The undo points kept per workspace (<c>Sandbox:KeepCheckpoints</c>): the keep row makes one more.</summary>
    public const int KeepCheckpoints = 3;

    /// <summary>Authenticated as the core is.</summary>
    public abstract HttpClient Client { get; }

    public abstract ValueTask DisposeAsync();

    /// <summary>A new key of the kind: <c>person</c> (a person's own machine), <c>room</c> or <c>scratch</c>.</summary>
    public static string NewKey(string kind) => kind switch
    {
        "person" => WorkspaceKey.ForPerson(Guid.NewGuid(), "agent"),
        "room" => WorkspaceKey.ForRoom(Guid.NewGuid(), "agent"),
        "scratch" => WorkspaceKey.ForScratch(Guid.NewGuid()),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public Task<HttpResponseMessage> PostRunAsync(string key, string command, int seconds = 60, string? stdin = null, string? checkpoint = null,
        CancellationToken ct = default) =>
        Client.PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest(command, stdin, seconds, checkpoint), ct);

    /// <summary>A command run to its answer, which must be a 200.</summary>
    public async Task<RunResult> RunAsync(string key, string command, int seconds = 60, string? stdin = null, string? checkpoint = null)
    {
        using var response = await PostRunAsync(key, command, seconds, stdin, checkpoint);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RunResult>())!;
    }

    /// <summary>How many processes in the workspace match the pattern (a regex that does not match its own text, so the look never counts itself).</summary>
    public async Task<int> CountAsync(string key, string pattern)
    {
        var result = await RunAsync(key, $"pgrep -fc '{pattern}' || true");
        return int.Parse(result.Stdout.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Waits up to <paramref name="within"/> for no process to match; returns how many still do.</summary>
    public async Task<int> GoneWithinAsync(string key, string pattern, TimeSpan within)
    {
        var clock = Stopwatch.StartNew();
        int left;
        while ((left = await CountAsync(key, pattern)) > 0 && clock.Elapsed < within) await Task.Delay(250);
        return left;
    }

    public async Task<HttpResponseMessage> RestoreAsync(string key, string checkpoint) =>
        await Client.PostAsync($"/v1/workspaces/{key}/checkpoints/{checkpoint}/restore", null);

    public async Task WriteAsync(string key, string path, string text, string? checkpoint = null)
    {
        using var response = await Client.PutAsJsonAsync($"/v1/workspaces/{key}/files?path={Uri.EscapeDataString(path)}", new WriteFileRequest(text, checkpoint));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }
}
