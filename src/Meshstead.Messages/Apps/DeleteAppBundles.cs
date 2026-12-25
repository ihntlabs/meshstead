using Wolverine.Attributes;

namespace Meshstead.Messages.Apps;

/// <summary>Deletes all stored HTML bundle versions for a deleted Meshstead App from artifact storage.</summary>
[MessageIdentity("meshstead.apps.delete-bundles.v1")]
public sealed record DeleteAppBundles(Guid AppId);

/// <summary>Deletes a single uploaded file blob for a Meshstead App after its database row is deleted.</summary>
[MessageIdentity("meshstead.apps.delete-file-blob.v1")]
public sealed record DeleteAppFileBlob(Guid AppId, string ArtifactId);
