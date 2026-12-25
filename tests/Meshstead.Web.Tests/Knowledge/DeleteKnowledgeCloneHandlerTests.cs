using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Secrets;
using Meshstead.Web.Knowledge;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Knowledge;

public sealed class DeleteKnowledgeCloneHandlerTests
{
    [Fact]
    public void handle_deletes_clone_directory_including_readonly_files_and_is_idempotent()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"meshstead-kn-clone-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Meshstead:DataDir"] = tempRoot })
                .Build();
            var syncer = new GitKnowledgeSyncer(
                Options.Create(new KnowledgeSyncOptions()),
                config,
                new NoOpProtector(),
                new AllowNoneValidator(),
                TimeProvider.System);

            var collectionId = Guid.NewGuid();
            var repoDir = syncer.GetRepoDirectory(collectionId);
            var gitObjectsDir = Path.Combine(repoDir, ".git", "objects", "aa");
            Directory.CreateDirectory(gitObjectsDir);
            var packFile = Path.Combine(gitObjectsDir, "packfile");
            File.WriteAllText(packFile, "data");
            File.SetAttributes(packFile, File.GetAttributes(packFile) | FileAttributes.ReadOnly);

            DeleteKnowledgeCloneHandler.Handle(
                new DeleteKnowledgeClone(collectionId),
                syncer,
                NullLogger<DeleteKnowledgeClone>.Instance);

            Directory.Exists(repoDir).ShouldBeFalse();

            // Calling again when directory is already gone must be a safe no-op.
            DeleteKnowledgeCloneHandler.Handle(
                new DeleteKnowledgeClone(collectionId),
                syncer,
                NullLogger<DeleteKnowledgeClone>.Instance);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class NoOpProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public bool TryUnprotect(string ciphertext, out string plaintext) { plaintext = ciphertext; return true; }
    }

    private sealed class AllowNoneValidator : IKnowledgeGitUrlValidator
    {
        public Task<GitUrlValidationResult> ValidateAsync(Guid orgId, string? gitRepoUrl, CancellationToken ct) =>
            Task.FromResult(new GitUrlValidationResult(Allowed: false, Error: "unused"));
    }
}
