using Meshstead.Knowledge;
using Meshstead.Messages;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Knowledge;

public static class DeleteKnowledgeCloneHandler
{
    public static readonly TimeSpan[] Retries =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<IOException>().Or<UnauthorizedAccessException>().ScheduleRetry(Retries);

    public static void Handle(
        DeleteKnowledgeClone message,
        GitKnowledgeSyncer syncer,
        ILogger<DeleteKnowledgeClone> log)
    {
        var dir = Path.GetFullPath(syncer.GetRepoDirectory(message.CollectionId));
        var parent = Path.GetDirectoryName(dir);
        if (string.IsNullOrEmpty(parent)
            || !dir.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            log.LogWarning("Refusing to delete unexpected knowledge clone path {Path} for collection {CollectionId}",
                dir, message.CollectionId);
            return;
        }

        if (!Directory.Exists(dir))
            return;

        // Git pack/index files on some platforms are marked read-only; clear attributes before recursive delete.
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(dir, recursive: true);
    }
}
