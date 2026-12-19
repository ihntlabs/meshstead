using Marten;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Sole reader and SecretBox custodian for <see cref="SshWorkspaceTarget"/> documents and their sealed SSH private keys.
/// </summary>
public sealed class SshWorkspaceTargetStore(IDocumentStore store, SecretKey key)
{
    public const string SecretBindingKind = "ssh-workspace-target";

    public static SecretBinding BindOf(SshWorkspaceTarget t) =>
        new(
            t.OrgId,
            t.OwnerPersonId ?? Guid.Empty,
            t.Id,
            SecretBindingKind,
            $"{t.Username}@{t.Host}:{t.Port}",
            [$"ssh://{t.Host}:{t.Port}"]);

    public async Task<SshWorkspaceTarget?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<SshWorkspaceTarget>(id, ct);
    }

    public async Task<SshWorkspaceTarget?> GetAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var target = await q.LoadAsync<SshWorkspaceTarget>(id, ct);
        return target is not null && target.OrgId == orgId ? target : null;
    }

    public async Task<SshWorkspaceTargetContext?> LoadContextAsync(WorkspaceBinding binding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.SshTargetId is not { } targetId)
            return null;

        await using var q = store.QuerySession();
        var target = await q.LoadAsync<SshWorkspaceTarget>(targetId, ct);
        if (target is null || target.OrgId != binding.OrgId)
            return null;

        var org = await q.LoadAsync<Meshstead.Orgs.Organization>(target.OrgId, ct);
        Meshstead.Rooms.Room? room = null;
        if (binding.RoomId is { } roomId)
        {
            room = await q.LoadAsync<Meshstead.Rooms.Room>(roomId, ct);
        }
        else if (Meshstead.Sandbox.Protocol.WorkspaceKey.PersonOf(binding.WorkspaceKey) is { } personId
            && Meshstead.Sandbox.Protocol.WorkspaceKey.AgentOf(binding.WorkspaceKey) is { } agentId)
        {
            room = await q.LoadAsync<Meshstead.Rooms.Room>(
                Meshstead.Rooms.Room.PrivateRoomId(new PersonId(personId), new AgentId(agentId)),
                ct);
        }

        var ownerIsActive = true;
        if (target.OwnerPersonId is { } ownerId)
        {
            var owner = await q.LoadAsync<Meshstead.Orgs.Person>(ownerId, ct);
            ownerIsActive = owner is { IsActive: true } && owner.OrgId == target.OrgId;
        }

        return new SshWorkspaceTargetContext(target, org, room, ownerIsActive);
    }

    public async Task<IReadOnlyList<SshWorkspaceTarget>> ListOrgSharedAsync(Guid orgId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<SshWorkspaceTarget>()
            .Where(t => t.OrgId == orgId && t.OwnerPersonId == null)
            .ToListAsync(ct);
        return [.. list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Host, StringComparer.Ordinal)];
    }

    public async Task<IReadOnlyList<SshWorkspaceTarget>> ListPersonalAsync(Guid orgId, Guid ownerPersonId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<SshWorkspaceTarget>()
            .Where(t => t.OrgId == orgId && t.OwnerPersonId == ownerPersonId)
            .ToListAsync(ct);
        return [.. list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Host, StringComparer.Ordinal)];
    }

    public SecretBlob SealKey(SshWorkspaceTarget target, string privateKeyPem, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!key.Present)
            throw new InvalidOperationException("There is no secrets key, so SSH private keys cannot be sealed.");

        var sealedSecret = SecretBox.Seal(privateKeyPem, BindOf(target), key);
        return new SecretBlob
        {
            Id = target.SecretBlobId,
            OrgId = target.OrgId,
            Owner = target.OwnerPersonId ?? Guid.Empty,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
            CreatedAt = now,
        };
    }

    public async Task<string?> OpenPrivateKeyAsync(SshWorkspaceTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!key.Present || target.SecretBlobId == Guid.Empty)
            return null;

        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(target.SecretBlobId, ct);
        return blob is not null && SecretBox.TryOpen(blob.ToSealed(), BindOf(target), key, out var pem)
            ? pem
            : null;
    }

    /// <summary>
    /// Validates target inputs, generates an Ed25519 keypair (when <paramref name="generateKey"/> is true) or validates
    /// a pasted unencrypted private key, parses it with <see cref="SshSignerKey"/> to fail fast on unsupported formats,
    /// and seals the private key into a <see cref="SecretBlob"/>.
    /// </summary>
    public bool TryBuildTargetWithSealedKey(
        Guid orgId,
        Guid? ownerPersonId,
        string? name,
        string? host,
        int port,
        string? username,
        string? rootPath,
        bool generateKey,
        string? privateKeyPem,
        string? pinnedHostKeyType,
        string? pinnedHostKeyBase64,
        bool isInternalHost,
        bool allowSelfHost,
        IReadOnlyList<string> pinnedAddresses,
        WorkspaceHostScope? hostScope,
        DateTimeOffset now,
        out SshWorkspaceTarget? target,
        out SecretBlob? blob,
        out string? error)
    {
        target = null;
        blob = null;
        error = null;

        if (!SshWorkspaceTarget.TryNormalizeName(name, out var normName, out error))
            return false;
        if (!SshWorkspaceTarget.TryNormalizeHost(host, out var normHost, out error))
            return false;
        if (GuardedConnector.NormaliseHost(normHost) is not { } guardedHost || !SshWorkspaceTarget.IsValidHost(guardedHost))
        {
            error = "Host is not a valid hostname or IPv4 address.";
            return false;
        }
        if (!SshWorkspaceTarget.IsValidPort(port))
        {
            error = "Port must be between 1 and 65535.";
            return false;
        }
        if (!SshWorkspaceTarget.TryValidateUsername(username, out var normUser, out error))
            return false;
        if (!SshWorkspaceTarget.TryNormalizeRootPath(rootPath, out var normRoot, out error))
            return false;
        if (!SshWorkspaceTarget.TryValidateHostKey(pinnedHostKeyType, pinnedHostKeyBase64, out var fingerprint, out error))
            return false;

        string normalizedPem;
        string publicKeyLine;
        if (generateKey)
        {
            (normalizedPem, publicKeyLine) = SshKeyGen.GenerateEd25519($"meshstead-{normName.ToLowerInvariant().Replace(' ', '-')}");
        }
        else
        {
            if (!SshKeyGen.TryValidatePrivateKey(privateKeyPem, out normalizedPem, out error))
                return false;
            if (!SshKeyGen.TryExtractPublicKey(normalizedPem, out var extracted) || string.IsNullOrWhiteSpace(extracted))
            {
                error = "Could not derive the public key from the provided private key.";
                return false;
            }
            publicKeyLine = extracted;
        }

        if (!SshSignerKey.TryParse(normalizedPem, "meshstead", out var signer) || signer is null)
        {
            error = "Unsupported or malformed SSH private key. Use an unencrypted Ed25519, ECDSA, or RSA OpenSSH/PEM key.";
            return false;
        }
        signer.Dispose();

        if (!key.Present)
        {
            error = "Secrets encryption key is not available.";
            return false;
        }

        var targetId = Guid.NewGuid();
        var blobId = Guid.NewGuid();
        target = new SshWorkspaceTarget
        {
            Id = targetId,
            OrgId = orgId,
            OwnerPersonId = ownerPersonId,
            Name = normName,
            Host = guardedHost,
            Port = port,
            Username = normUser,
            RootPath = normRoot,
            SecretBlobId = blobId,
            PublicKeyLine = publicKeyLine,
            PinnedHostKeyType = pinnedHostKeyType!,
            PinnedHostKeyBase64 = pinnedHostKeyBase64!,
            PinnedHostKeyFingerprint = fingerprint,
            IsInternalHost = isInternalHost,
            AllowSelfHost = ownerPersonId is null && allowSelfHost,
            PinnedAddresses = [.. pinnedAddresses.Distinct(StringComparer.Ordinal)],
            HostScope = ownerPersonId is null ? (hostScope ?? new WorkspaceHostScope()) : null,
            CreatedAt = now,
            UpdatedAt = now,
        };
        blob = SealKey(target, normalizedPem, now);
        return true;
    }

    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];
        await using var q = store.QuerySession();
        var targets = await q.Query<SshWorkspaceTarget>()
            .Where(t => t.SecretBlobId != Guid.Empty)
            .ToListAsync(ct);
        if (targets.Count == 0) return [];

        var blobIds = targets.Select(t => t.SecretBlobId).Distinct().ToList();
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, blobIds)).ToDictionary(b => b.Id);
        var secrets = new List<string>();
        foreach (var target in targets)
        {
            if (blobs.TryGetValue(target.SecretBlobId, out var blob)
                && SecretBox.TryOpen(blob.ToSealed(), BindOf(target), key, out var pem))
            {
                secrets.AddRange(SshKeyGen.ScrubFragments(pem));
            }
        }
        return secrets;
    }
}
