using Wolverine.Attributes;

namespace Meshstead.Messages.Apps;

/// <summary>Deletes all stored HTML bundle versions for a deleted Meshstead App from artifact storage.</summary>
[MessageIdentity("meshstead.apps.delete-bundles.v1")]
public sealed record DeleteAppBundles(Guid AppId);
