using System.Diagnostics;
using System.Net;
using System.Text;
using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Meshstead.Knowledge;

/// <summary>
/// Syncs a <see cref="KnowledgeCollection"/> from an external Git repository using shallow clones,
/// SSRF/network validation, <c>GIT_TERMINAL_PROMPT=0</c>, disabled hooks, and a temporary <c>GIT_ASKPASS</c> script.
/// </summary>
public sealed class GitKnowledgeSyncer(
    IOptions<KnowledgeSyncOptions> options,
    IConfiguration config,
    ISecretProtector protector,
    IKnowledgeGitUrlValidator urlValidator,
    TimeProvider clock,
    IKnowledgeEmbeddingDispatcher? embedder = null)
{
    public string GetRepoDirectory(Guid collectionId)
    {
        var dataDir = config["Meshstead:DataDir"] ?? "/data";
        return Path.Combine(dataDir, "knowledge-git", collectionId.ToString("D"));
    }

    public async Task<KnowledgeSyncResult> SyncAsync(
        IDocumentSession session,
        KnowledgeStore store,
        KnowledgeCollection collection,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var opts = options.Value;
        var repoUrl = collection.Source.GitRepoUrl?.Trim();

        var validation = await urlValidator.ValidateAsync(collection.OrgId, repoUrl, ct);
        if (!validation.Allowed)
            return await RecordFailureAsync(session, collection, validation.Error ?? "Invalid Git repository URL.", now, ct);

        string? prefix = null;
        if (!string.IsNullOrWhiteSpace(collection.Source.PathPrefix))
        {
            if (!KnowledgeDocument.TryNormalizePath(collection.Source.PathPrefix.Trim().Trim('/', '\\'), out prefix, out var prefixErr))
                return await RecordFailureAsync(session, collection, $"Invalid path prefix: {prefixErr}", now, ct);
        }

        var branch = string.IsNullOrWhiteSpace(collection.Source.GitBranch) ? null : collection.Source.GitBranch.Trim();
        if (!TryValidateBranch(branch, out var branchErr))
            return await RecordFailureAsync(session, collection, branchErr!, now, ct);

        string? token = null;
        if (!string.IsNullOrEmpty(collection.Source.EncryptedAuthToken))
        {
            if (!protector.TryUnprotect(collection.Source.EncryptedAuthToken, out var plain))
                return await RecordFailureAsync(session, collection, "Unable to decrypt Git auth token. Re-enter the token.", now, ct);
            token = plain;
        }

        var repoDir = GetRepoDirectory(collection.Id);
        var curloptResolve = FormatCurloptResolve(validation.Host, validation.Port, validation.PinnedIp);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, opts.GitTimeoutSeconds)));
        var gitCt = timeoutCts.Token;

        try
        {
            await EnsureClonedOrPulledAsync(repoDir, repoUrl!, branch, token, gitCt, curloptResolve);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var msg = ex is OperationCanceledException
                ? $"Git operation timed out after {opts.GitTimeoutSeconds}s."
                : ex.Message;
            return await RecordFailureAsync(session, collection, msg, now, ct);
        }

        var canonicalRepoRoot = KnowledgeSyncOptions.ResolveCanonicalPath(Path.GetFullPath(repoDir));
        var scanRoot = prefix is null
            ? canonicalRepoRoot
            : KnowledgeSyncOptions.ResolveCanonicalPath(Path.GetFullPath(Path.Combine(canonicalRepoRoot, prefix)));

        if (!KnowledgeSyncOptions.IsWithinRoot(scanRoot, canonicalRepoRoot))
            return await RecordFailureAsync(session, collection, "PathPrefix escapes the repository root.", now, ct);

        if (!Directory.Exists(scanRoot))
            return await RecordFailureAsync(session, collection, $"PathPrefix directory '{prefix}' does not exist in repository.", now, ct);

        return await KnowledgeDirectoryScanner.ScanAndSyncAsync(
            session, store, collection, scanRoot, opts, embedder, now, ct);
    }

    public static bool TryValidateBranch(string? branch, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(branch))
            return true;

        var trimmed = branch.Trim();
        if (trimmed.StartsWith('-'))
        {
            error = "Git branch name must not start with '-'.";
            return false;
        }

        if (trimmed.StartsWith('/') || trimmed.EndsWith('/')
            || trimmed.StartsWith('.') || trimmed.EndsWith('.')
            || trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains("@{", StringComparison.Ordinal)
            || trimmed.Contains("//", StringComparison.Ordinal))
        {
            error = "Git branch name is not a valid ref name.";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                error = "Git branch name contains invalid characters.";
                return false;
            }
        }

        return true;
    }

    public static string? FormatCurloptResolve(string? host, int? port, string? pinnedIp)
    {
        if (string.IsNullOrWhiteSpace(host) || port is not { } p || p <= 0 || p > 65535 || string.IsNullOrWhiteSpace(pinnedIp))
            return null;

        var trimmedHost = host.Trim();
        if (IPAddress.TryParse(trimmedHost, out _))
            return null;

        var trimmedIp = pinnedIp.Trim();
        if (!IPAddress.TryParse(trimmedIp, out var ip))
            return null;

        var formattedIp = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{ip}]"
            : ip.ToString();
        return $"+{trimmedHost}:{p}:{formattedIp}";
    }

    internal async Task EnsureClonedOrPulledAsync(
        string repoDir,
        string repoUrl,
        string? branch,
        string? token,
        CancellationToken ct,
        string? curloptResolve = null)
    {
        if (!TryValidateBranch(branch, out var branchErr))
            throw new InvalidOperationException(branchErr);

        var gitDir = Path.Combine(repoDir, ".git");
        if (Directory.Exists(gitDir))
        {
            // Verify remote URL matches; if changed, re-clone cleanly.
            var (rc, currentRemote, _) = await RunGitAsync(repoDir, null, ["config", "--get", "remote.origin.url"], ct);
            if (rc == 0 && string.Equals(currentRemote.Trim(), repoUrl, StringComparison.Ordinal))
            {
                var fetchArgs = new List<string> { "fetch", "--depth", "1", "origin" };
                if (branch is not null) fetchArgs.Add(branch);
                var (frc, _, ferr) = await RunGitAsync(repoDir, token, fetchArgs, ct, curloptResolve);
                if (frc != 0)
                    throw new InvalidOperationException($"git fetch failed: {ScrubToken(ferr, token)}");

                var (rrc, _, rerr) = await RunGitAsync(repoDir, null, ["reset", "--hard", "FETCH_HEAD"], ct);
                if (rrc != 0)
                    throw new InvalidOperationException($"git reset failed: {rerr}");
                return;
            }

            Directory.Delete(repoDir, recursive: true);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(repoDir)!);
        if (Directory.Exists(repoDir))
            Directory.Delete(repoDir, recursive: true);

        var cloneArgs = new List<string> { "clone", "--depth", "1", "--single-branch" };
        if (branch is not null)
        {
            cloneArgs.Add("--branch");
            cloneArgs.Add(branch);
        }
        cloneArgs.Add("--");
        cloneArgs.Add(repoUrl);
        cloneArgs.Add(repoDir);

        var (crc, _, cerr) = await RunGitAsync(Path.GetDirectoryName(repoDir)!, token, cloneArgs, ct, curloptResolve);
        if (crc != 0)
            throw new InvalidOperationException($"git clone failed: {ScrubToken(cerr, token)}");
    }

    internal static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(
        string workingDirectory,
        string? token,
        IReadOnlyList<string> args,
        CancellationToken ct,
        string? curloptResolve = null)
    {
        string? askPassPath = null;
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["GCM_INTERACTIVE"] = "never";

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.hooksPath=/dev/null");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("credential.helper=");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("http.followRedirects=false");
            if (!string.IsNullOrWhiteSpace(curloptResolve))
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add($"http.curloptResolve={curloptResolve}");
            }

            if (!string.IsNullOrEmpty(token))
            {
                askPassPath = CreateAskPassScript();
                psi.Environment["GIT_ASKPASS"] = askPassPath;
                psi.Environment["MESHSTEAD_GIT_PASSWORD"] = token;
            }

            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        finally
        {
            if (askPassPath is not null)
            {
                try { File.Delete(askPassPath); } catch { /* best-effort cleanup */ }
            }
        }
    }

    private static string CreateAskPassScript()
    {
        var path = Path.Combine(Path.GetTempPath(), $"meshstead-askpass-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\ncase \"$1\" in\n  *Username*|*username*) printf '%s\\n' 'x-access-token' ;;\n  *) printf '%s\\n' \"$MESHSTEAD_GIT_PASSWORD\" ;;\nesac\n", Encoding.ASCII);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string ScrubToken(string text, string? token) =>
        string.IsNullOrEmpty(token) ? text : text.Replace(token, "***", StringComparison.Ordinal);

    private static async Task<KnowledgeSyncResult> RecordFailureAsync(
        IDocumentSession session,
        KnowledgeCollection collection,
        string error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        collection.Source.LastSyncedAt = now;
        collection.Source.LastSyncError = error;
        collection.Source.LastSyncSummary = $"Failed: {error}";
        collection.UpdatedAt = now;
        KnowledgeStore.StoreCollection(session, collection);
        await session.SaveChangesAsync(ct);
        return new KnowledgeSyncResult(0, 0, 0, [error], now);
    }
}
