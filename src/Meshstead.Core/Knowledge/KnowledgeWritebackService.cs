using System.Text;
using Meshstead.Secrets;
using Microsoft.Extensions.Options;

namespace Meshstead.Knowledge;

/// <summary>Outcome of an optional Inbox writeback attempt for an upserted <see cref="KnowledgeDocument"/>.</summary>
public sealed record KnowledgeWritebackResult(bool Attempted, bool Succeeded, string? Error = null);

/// <summary>
/// Writes back documents created/updated under a collection's configured <see cref="KnowledgeSourceConfig.WritebackSubfolder"/>
/// to the backing Directory or Git repository.
/// </summary>
public interface IKnowledgeWriteback
{
    Task<KnowledgeWritebackResult> TryWritebackAsync(KnowledgeCollection collection, KnowledgeDocument document, CancellationToken ct);
}

public sealed class KnowledgeWritebackService(
    IOptions<KnowledgeSyncOptions> options,
    GitKnowledgeSyncer gitSyncer,
    ISecretProtector protector,
    IKnowledgeGitUrlValidator urlValidator) : IKnowledgeWriteback
{
    public async Task<KnowledgeWritebackResult> TryWritebackAsync(
        KnowledgeCollection collection,
        KnowledgeDocument document,
        CancellationToken ct)
    {
        if (collection.Source.Kind == KnowledgeSourceKind.Manual)
            return new KnowledgeWritebackResult(false, true);

        if (!KnowledgeSyncOptions.TryNormalizeWritebackSubfolder(collection.Source.WritebackSubfolder, out var subfolder, out var subErr))
            return new KnowledgeWritebackResult(true, false, subErr);

        if (string.IsNullOrEmpty(subfolder))
            return new KnowledgeWritebackResult(false, true);

        if (!KnowledgeDocument.TryNormalizePath(document.Path, out var docPath, out var pathErr))
            return new KnowledgeWritebackResult(true, false, pathErr);

        if (!docPath.StartsWith(subfolder + "/", StringComparison.Ordinal))
            return new KnowledgeWritebackResult(false, true);

        return collection.Source.Kind switch
        {
            KnowledgeSourceKind.Directory => await WritebackDirectoryAsync(collection, docPath, document.Content, ct),
            KnowledgeSourceKind.Git => await WritebackGitAsync(collection, docPath, document.Content, ct),
            _ => new KnowledgeWritebackResult(false, true),
        };
    }

    private async Task<KnowledgeWritebackResult> WritebackDirectoryAsync(
        KnowledgeCollection collection,
        string docPath,
        string content,
        CancellationToken ct)
    {
        if (!options.Value.TryValidateDirectoryPath(collection.Source.DirectoryPath, out var canonicalRoot, out var dirErr))
            return new KnowledgeWritebackResult(true, false, dirErr);

        var targetPath = Path.GetFullPath(Path.Combine(canonicalRoot, docPath));
        if (!KnowledgeSyncOptions.IsWithinRoot(targetPath, canonicalRoot))
            return new KnowledgeWritebackResult(true, false, "Writeback target escapes allowed directory root.");

        var parentDir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(parentDir);

        // Re-verify canonical parent & target after directory creation to block symlink escapes.
        var canonicalParent = KnowledgeSyncOptions.ResolveCanonicalPath(parentDir);
        if (!KnowledgeSyncOptions.IsWithinRoot(canonicalParent, canonicalRoot))
            return new KnowledgeWritebackResult(true, false, "Writeback parent directory symlink escapes allowed root.");

        if (File.Exists(targetPath) && !KnowledgeSyncOptions.IsEntryInsideRoot(targetPath, canonicalRoot, out _))
            return new KnowledgeWritebackResult(true, false, "Writeback target symlink escapes allowed root.");

        await WriteFileAtomicAsync(targetPath, content, ct);
        return new KnowledgeWritebackResult(true, true);
    }

    private async Task<KnowledgeWritebackResult> WritebackGitAsync(
        KnowledgeCollection collection,
        string docPath,
        string content,
        CancellationToken ct)
    {
        var repoUrl = collection.Source.GitRepoUrl?.Trim();
        var validation = await urlValidator.ValidateAsync(collection.OrgId, repoUrl, ct);
        if (!validation.Allowed)
            return new KnowledgeWritebackResult(true, false, validation.Error ?? "Invalid Git repository URL.");

        string? token = null;
        if (!string.IsNullOrEmpty(collection.Source.EncryptedAuthToken))
        {
            if (!protector.TryUnprotect(collection.Source.EncryptedAuthToken, out var plain))
                return new KnowledgeWritebackResult(true, false, "Unable to decrypt Git auth token.");
            token = plain;
        }

        string? prefix = null;
        if (!string.IsNullOrWhiteSpace(collection.Source.PathPrefix))
        {
            if (!KnowledgeDocument.TryNormalizePath(collection.Source.PathPrefix.Trim().Trim('/', '\\'), out prefix, out var prefixErr))
                return new KnowledgeWritebackResult(true, false, $"Invalid path prefix: {prefixErr}");
        }

        var repoRelPath = prefix is null ? docPath : $"{prefix}/{docPath}";
        var repoDir = gitSyncer.GetRepoDirectory(collection.Id);
        var branch = string.IsNullOrWhiteSpace(collection.Source.GitBranch) ? null : collection.Source.GitBranch.Trim();
        if (!GitKnowledgeSyncer.TryValidateBranch(branch, out var branchErr))
            return new KnowledgeWritebackResult(true, false, branchErr!);

        var curloptResolve = GitKnowledgeSyncer.FormatCurloptResolve(validation.Host, validation.Port, validation.PinnedIp);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, options.Value.GitTimeoutSeconds)));
        var gitCt = timeoutCts.Token;

        try
        {
            await gitSyncer.EnsureClonedOrPulledAsync(repoDir, repoUrl!, branch, token, gitCt, curloptResolve);

            var canonicalRepoRoot = KnowledgeSyncOptions.ResolveCanonicalPath(Path.GetFullPath(repoDir));
            var targetPath = Path.GetFullPath(Path.Combine(canonicalRepoRoot, repoRelPath));
            if (!KnowledgeSyncOptions.IsWithinRoot(targetPath, canonicalRepoRoot))
                return new KnowledgeWritebackResult(true, false, "Writeback target escapes repository root.");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await WriteFileAtomicAsync(targetPath, content, gitCt);

            var (arc, _, aerr) = await GitKnowledgeSyncer.RunGitAsync(repoDir, null, ["add", "--", repoRelPath], gitCt);
            if (arc != 0)
                return new KnowledgeWritebackResult(true, false, $"git add failed: {aerr}");

            // Check if there are staged changes before committing.
            var (drc, _, _) = await GitKnowledgeSyncer.RunGitAsync(repoDir, null, ["diff", "--cached", "--quiet", "--", repoRelPath], gitCt);
            if (drc == 0)
                return new KnowledgeWritebackResult(true, true);

            var (crc, _, cerr) = await GitKnowledgeSyncer.RunGitAsync(
                repoDir,
                null,
                ["-c", "user.name=Meshstead", "-c", "user.email=meshstead@local", "commit", "-m", $"knowledge: writeback {docPath}"],
                gitCt);
            if (crc != 0)
                return new KnowledgeWritebackResult(true, false, $"git commit failed: {cerr}");

            var pushRef = branch is not null ? $"HEAD:{branch}" : "HEAD";
            var (prc, _, perr) = await GitKnowledgeSyncer.RunGitAsync(repoDir, token, ["push", "origin", pushRef], gitCt, curloptResolve);
            if (prc != 0)
                return new KnowledgeWritebackResult(true, false, $"git push failed: {perr}");

            return new KnowledgeWritebackResult(true, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new KnowledgeWritebackResult(true, false, ex.Message);
        }
    }

    private static async Task WriteFileAtomicAsync(string targetPath, string content, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        var tempPath = Path.Combine(dir, $".meshstead-tmp-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort */ }
            }
        }
    }
}
