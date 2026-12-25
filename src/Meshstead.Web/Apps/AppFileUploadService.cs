using System.Collections.Concurrent;
using Marten;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Microsoft.AspNetCore.Mvc;

namespace Meshstead.Web.Apps;

/// <summary>Result of an atomic quota-checked app file upload.</summary>
public sealed record AppFileUploadOutcome(AppFileView? File, ProblemDetails? Error)
{
    public static AppFileUploadOutcome Ok(AppFileView file) => new(file, null);
    public static AppFileUploadOutcome Fail(ProblemDetails error) => new(null, error);
}

/// <summary>
/// Singleton upload coordinator backed by <see cref="IDocumentStore"/> and a per-app semaphore so concurrent
/// uploads can never exceed <see cref="AppStorageSettings.MaxFilesPerApp"/> or
/// <see cref="AppStorageSettings.MaxTotalFileBytesPerApp"/>. Cleans up orphaned blobs if persistence fails.
/// </summary>
public sealed class AppFileUploadService(
    IDocumentStore store,
    IArtifactFileStore files,
    AppStorageSettings settings,
    TimeProvider clock)
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public async Task<AppFileUploadOutcome> UploadAsync(
        MeshsteadApp app,
        Guid uploadedBy,
        string sanitizedFileName,
        string contentType,
        byte[] bytes,
        CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(app.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var session = store.LightweightSession();
            var existing = await session.Query<AppFileDocument>()
                .Where(d => d.AppId == app.Id)
                .Select(d => d.SizeBytes)
                .ToListAsync(ct);

            if (existing.Count >= settings.MaxFilesPerApp)
                return AppFileUploadOutcome.Fail(Refusals.Conflict(
                    $"This app has reached the maximum of {settings.MaxFilesPerApp} stored files."));

            var currentTotal = existing.Sum();
            if (currentTotal + bytes.Length > settings.MaxTotalFileBytesPerApp)
                return AppFileUploadOutcome.Fail(Refusals.Conflict(
                    $"This upload exceeds the app's {AppStorageSettings.FormatBytes(settings.MaxTotalFileBytesPerApp)} total file storage limit."));

            var artifactId = ArtifactIds.New();
            StoredFile? stored;
            await using (var ms = new MemoryStream(bytes, writable: false))
            {
                stored = await files.WriteAsync(app.Id, artifactId, ms, settings.MaxFileBytes, ct);
            }

            if (stored is null)
                return AppFileUploadOutcome.Fail(Refusals.BadRequest(
                    $"Uploaded file exceeds the {AppStorageSettings.FormatBytes(settings.MaxFileBytes)} limit."));

            var doc = new AppFileDocument
            {
                Id = Guid.NewGuid(),
                OrgId = app.OrgId,
                AppId = app.Id,
                ArtifactId = artifactId,
                FileName = sanitizedFileName,
                ContentType = contentType,
                SizeBytes = stored.Size,
                Sha256 = stored.Sha256,
                UploadedBy = uploadedBy,
                CreatedAt = clock.GetUtcNow(),
            };

            try
            {
                session.Store(doc);
                await session.SaveChangesAsync(ct);
            }
            catch
            {
                // Compensating cleanup so failed Marten commits do not orphan blob bytes.
                try
                {
                    await files.DeleteAsync(app.Id, artifactId);
                }
                catch
                {
                }
                throw;
            }

            return AppFileUploadOutcome.Ok(AppFileView.Of(doc));
        }
        finally
        {
            gate.Release();
        }
    }
}
