using Marten;
using Meshstead.Connections;
using Meshstead.Tools;
using Wolverine.Marten;

namespace Meshstead.Secrets;

/// <summary>
/// Persists and unseals a person's saved <see cref="UserSecret"/> entries in Marten using <see cref="SecretBox"/> and
/// <see cref="SecretBlob"/>. Values are bound to the secret's org, owner, id, kind, normalized name, and optional username so a blob
/// cannot be swapped across records or people.
/// </summary>
public sealed class UserSecretStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueIndex = "user_secret_org_owner_name";

    public static SecretBinding BindOf(UserSecret s)
    {
        var extra = new List<string>();
        if (!string.IsNullOrEmpty(s.Username)) extra.Add(s.Username);
        if (s.AllowedHosts is { Count: > 0 })
        {
            extra.Add("hosts");
            foreach (var host in s.AllowedHosts) extra.Add(host);
        }
        if (s.AllowUrlSubstitution) extra.Add("allow-url");
        if (s.AllowBodySubstitution) extra.Add("allow-body");
        return new(s.OrgId, s.Owner, s.Id, $"user-secret:{UserSecretRules.ToWireKind(s.Kind)}", s.Name, extra);
    }

    public async Task<IReadOnlyList<UserSecret>> ListAsync(OrgId org, PersonId owner, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var all = await q.Query<UserSecret>()
            .Where(s => s.OrgId == org.Value && s.Owner == owner.Value)
            .ToListAsync(ct);
        return [.. all.OrderBy(s => s.Name, StringComparer.Ordinal)];
    }

    public async Task<UserSecret?> FindAsync(OrgId org, PersonId owner, string name, CancellationToken ct)
    {
        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out _)) return null;
        await using var q = store.QuerySession();
        return await q.Query<UserSecret>()
            .Where(s => s.OrgId == org.Value && s.Owner == owner.Value && s.Name == normalized)
            .SingleOrDefaultAsync(ct);
    }

    public Task<UserSecret> SaveAsync(
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        DateTimeOffset now,
        CancellationToken ct) =>
        SaveAsync(org, owner, name, kind, description, username, value, publicKey: null, now, ct);

    public Task<UserSecret> SaveAsync(
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        string? publicKey,
        DateTimeOffset now,
        CancellationToken ct) =>
        SaveAsync(org, owner, name, kind, description, username, value, publicKey, allowedHosts: null, now, ct);

    public Task<UserSecret> SaveAsync(
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        string? publicKey,
        IReadOnlyList<string>? allowedHosts,
        DateTimeOffset now,
        CancellationToken ct) =>
        SaveAsync(org, owner, name, kind, description, username, value, publicKey, allowedHosts, allowUrlSubstitution: null, allowBodySubstitution: null, now, ct);

    public async Task<UserSecret> SaveAsync(
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        string? publicKey,
        IReadOnlyList<string>? allowedHosts,
        bool? allowUrlSubstitution,
        bool? allowBodySubstitution,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var next = await SaveInSessionAsync(
            session, org, owner, name, kind, description, username, value, publicKey, allowedHosts,
            allowUrlSubstitution, allowBodySubstitution, now, ct);
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (StoreRaces.IsUniqueViolationOn(e, UniqueIndex))
        {
            throw new UserSecretRaceException(e);
        }
        return next;
    }

    public Task<UserSecret> SaveInSessionAsync(
        IDocumentSession session,
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        string? publicKey,
        DateTimeOffset now,
        CancellationToken ct) =>
        SaveInSessionAsync(session, org, owner, name, kind, description, username, value, publicKey, allowedHosts: null, allowUrlSubstitution: null, allowBodySubstitution: null, now, ct);

    public Task<UserSecret> SaveInSessionAsync(
        IDocumentSession session,
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        string? publicKey,
        IReadOnlyList<string>? allowedHosts,
        DateTimeOffset now,
        CancellationToken ct) =>
        SaveInSessionAsync(session, org, owner, name, kind, description, username, value, publicKey, allowedHosts, allowUrlSubstitution: null, allowBodySubstitution: null, now, ct);

    /// <summary>
    /// Validates, seals, and stages a <see cref="UserSecret"/> and its <see cref="SecretBlob"/> onto the caller-owned
    /// <paramref name="session"/> without committing, so enclosing endpoints can share a single Marten transaction.
    /// </summary>
    public async Task<UserSecret> SaveInSessionAsync(
        IDocumentSession session,
        OrgId org,
        PersonId owner,
        string name,
        UserSecretKind kind,
        string description,
        string? username,
        string? value,
        string? publicKey,
        IReadOnlyList<string>? allowedHosts,
        bool? allowUrlSubstitution,
        bool? allowBodySubstitution,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present) throw new InvalidOperationException("There is no secrets key, so no secret can be stored.");
        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out var nameError))
            throw new ArgumentException(nameError, nameof(name));
        List<string>? explicitHosts = null;
        if (allowedHosts is not null)
        {
            if (!UserSecretRules.TryNormalizeAllowedHosts(allowedHosts, kind, out explicitHosts, out var hostsError))
                throw new ArgumentException(hostsError, nameof(allowedHosts));
        }
        var desc = (description ?? "").Trim();
        var user = kind switch
        {
            UserSecretKind.Login => (username ?? "").Trim(),
            UserSecretKind.SshKey => string.IsNullOrWhiteSpace(username) ? null : username.Trim(),
            _ => null,
        };
        if (kind == UserSecretKind.Login && string.IsNullOrEmpty(user))
            throw new ArgumentException("A username is required for login credentials.", nameof(username));

        var existing = await session.Query<UserSecret>()
            .Where(s => s.OrgId == org.Value && s.Owner == owner.Value && s.Name == normalized)
            .SingleOrDefaultAsync(ct);

        if (existing is null)
        {
            var count = await session.Query<UserSecret>()
                .CountAsync(s => s.OrgId == org.Value && s.Owner == owner.Value, ct);
            if (count >= UserSecretRules.MaxPerPerson)
                throw new InvalidOperationException($"At most {UserSecretRules.MaxPerPerson} saved secrets are allowed per person.");
        }

        string plainValue;
        string? storedPublicKey;
        if (!string.IsNullOrEmpty(value))
        {
            if (kind == UserSecretKind.SshKey)
            {
                if (!SshKeyGen.TryValidatePrivateKey(value, out var validKey, out var keyError))
                    throw new ArgumentException(keyError, nameof(value));
                plainValue = validKey;
                storedPublicKey = publicKey ?? (SshKeyGen.TryExtractPublicKey(validKey, out var extracted) ? extracted : null);
            }
            else
            {
                plainValue = value;
                storedPublicKey = null;
            }
        }
        else if (existing is not null)
        {
            var oldBlob = await session.LoadAsync<SecretBlob>(existing.SecretBlobId, ct);
            if (oldBlob is null || !SecretBox.TryOpen(oldBlob.ToSealed(), BindOf(existing), key, out var kept))
                throw new InvalidOperationException("The existing secret value could not be read; enter a new value to overwrite it.");
            plainValue = kept;
            storedPublicKey = kind == UserSecretKind.SshKey && existing.Kind == UserSecretKind.SshKey
                ? (publicKey ?? existing.PublicKey)
                : null;
        }
        else
        {
            throw new ArgumentException(
                kind == UserSecretKind.SshKey
                    ? "Paste an SSH private key or click Generate SSH key."
                    : "A secret value is required.",
                nameof(value));
        }

        var normalizedHosts = explicitHosts ??
            (existing is not null && kind != UserSecretKind.SshKey && existing.AllowedHosts is { Count: > 0 }
                ? [.. existing.AllowedHosts]
                : []);

        var effectiveAllowUrl = allowUrlSubstitution ?? (existing is not null && existing.AllowUrlSubstitution);
        var effectiveAllowBody = allowBodySubstitution ?? (existing is not null && existing.AllowBodySubstitution);

        if (kind == UserSecretKind.SshKey || normalizedHosts.Count == 0)
        {
            if (allowUrlSubstitution == true || allowBodySubstitution == true)
            {
                throw new ArgumentException(
                    kind == UserSecretKind.SshKey
                        ? "URL and body substitution apply only to host-bound token and login secrets."
                        : "Pin at least one allowed host before enabling URL or body substitution.");
            }
            effectiveAllowUrl = false;
            effectiveAllowBody = false;
        }

        var next = new UserSecret
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            Owner = owner.Value,
            Name = normalized,
            Kind = kind,
            Description = desc,
            Username = user,
            PublicKey = storedPublicKey,
            SecretBlobId = Guid.NewGuid(),
            UpdatedAt = now,
            AllowedHosts = normalizedHosts,
            AllowUrlSubstitution = effectiveAllowUrl,
            AllowBodySubstitution = effectiveAllowBody,
        };
        var sealedSecret = SecretBox.Seal(plainValue, BindOf(next), key);
        var blob = new SecretBlob
        {
            Id = next.SecretBlobId,
            OrgId = next.OrgId,
            Owner = next.Owner,
            CreatedAt = now,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
        };

        if (existing is not null)
        {
            session.Delete(existing);
            session.Delete<SecretBlob>(existing.SecretBlobId);
        }
        session.Insert(blob);
        session.Insert(next);
        return next;
    }

    public static IEnumerable<IMartenOp> RemoveOps(IEnumerable<UserSecret> secrets)
    {
        foreach (var secret in secrets)
        {
            yield return MartenOps.Delete<UserSecret>(secret.Id);
            if (secret.SecretBlobId != Guid.Empty)
                yield return MartenOps.Delete<SecretBlob>(secret.SecretBlobId);
        }
    }

    public async Task<bool> DeleteAsync(OrgId org, PersonId owner, string name, CancellationToken ct)
    {
        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out _)) return false;
        await using var session = store.LightweightSession();
        var existing = await session.Query<UserSecret>()
            .Where(s => s.OrgId == org.Value && s.Owner == owner.Value && s.Name == normalized)
            .SingleOrDefaultAsync(ct);
        if (existing is null) return false;
        session.Delete(existing);
        session.Delete<SecretBlob>(existing.SecretBlobId);
        await session.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Resolves and unseals a single saved secret's primary token/password value for the caller.</summary>
    public async Task<(string? Value, string? MissingReason)> TryOpenSecretValueAsync(OrgId org, PersonId owner, string name, CancellationToken ct)
    {
        if (!key.Present) return (null, "There is no secrets key configured to open saved secrets.");
        var secret = await FindAsync(org, owner, name, ct);
        if (secret is null) return (null, $"You have no saved secret named \"{name}\" in Settings > Secrets.");
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(secret.SecretBlobId, ct);
        if (blob is null || !SecretBox.TryOpen(blob.ToSealed(), BindOf(secret), key, out var plain))
            return (null, $"The saved secret \"{secret.Name}\" could not be read.");
        return (plain, null);
    }

    /// <summary>
    /// Generates a new Ed25519 SSH keypair server-side, sealing the private key and storing its OpenSSH public key line.
    /// </summary>
    public async Task<UserSecret> GenerateSshKeyAsync(
        OrgId org,
        PersonId owner,
        string name,
        string description,
        string? username,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present) throw new InvalidOperationException("There is no secrets key, so no secret can be stored.");
        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out var nameError))
            throw new ArgumentException(nameError, nameof(name));
        var (privatePem, publicKeyLine) = SshKeyGen.GenerateEd25519($"meshstead-{normalized.ToLowerInvariant()}");
        return await SaveAsync(org, owner, normalized, UserSecretKind.SshKey, description, username, privatePem, publicKeyLine, now, ct);
    }

    /// <summary>Resolves and unseals the requested secret names for a single private command execution.</summary>
    public async Task<(IReadOnlyDictionary<string, string> Env, IReadOnlyList<string> RawSecrets, string? MissingName)>
        ResolveEnvironmentAsync(OrgId org, PersonId owner, IReadOnlyList<string> names, CancellationToken ct)
    {
        var (env, raw, _, missing) = await ResolveCommandEnvironmentAsync(org, owner, names, ct);
        return (env, raw, missing);
    }

    /// <summary>Resolves and unseals the requested secret names, also listing any SSH key variable names needing ephemeral files.</summary>
    public async Task<(IReadOnlyDictionary<string, string> Env, IReadOnlyList<string> RawSecrets, IReadOnlyList<string> SshKeyEnvVars, string? MissingName)>
        ResolveCommandEnvironmentAsync(OrgId org, PersonId owner, IReadOnlyList<string> names, CancellationToken ct)
    {
        using var resolved = await ResolveCommandSecretsAsync(org, owner, names, ct);
        return (resolved.Env, resolved.RawSecrets, resolved.LegacySshKeyEnvVars, resolved.MissingName);
    }

    /// <summary>
    /// Resolves and unseals the requested secret names for a single command/process execution. Parseable SSH keys are kept
    /// strictly inside <see cref="ResolvedCommandSecrets.SshAgentLease"/> (never placed into <see cref="ResolvedCommandSecrets.Env"/>),
    /// while any unparseable legacy keys fall back to ephemeral file env vars.
    /// </summary>
    public async Task<ResolvedCommandSecrets> ResolveCommandSecretsAsync(
        OrgId org, PersonId owner, IReadOnlyList<string> names, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var raw = new List<string>();
        var legacySshKeys = new List<string>();
        var brokeredSshKeys = new List<BrokeredSshKey>();
        var signers = new List<SshSignerKey>();
        var secretInjections = new List<SecretInjectionEntry>();
        if (names.Count == 0)
            return new ResolvedCommandSecrets(env, raw, legacySshKeys, brokeredSshKeys, null, null);
        if (!key.Present)
            return new ResolvedCommandSecrets(env, raw, legacySshKeys, brokeredSshKeys, null, names[0]);

        await using var q = store.QuerySession();
        var docs = await q.Query<UserSecret>()
            .Where(s => s.OrgId == org.Value && s.Owner == owner.Value)
            .ToListAsync(ct);
        var byName = docs.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

        var selected = new List<UserSecret>(names.Count);
        foreach (var requested in names)
        {
            if (!byName.TryGetValue(requested, out var doc))
                return new ResolvedCommandSecrets(new Dictionary<string, string>(StringComparer.Ordinal), [], [], [], null, requested);
            selected.Add(doc);
        }

        var blobIds = selected.Select(s => s.SecretBlobId).Distinct().ToList();
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, blobIds)).ToDictionary(b => b.Id);

        try
        {
            foreach (var s in selected)
            {
                if (!blobs.TryGetValue(s.SecretBlobId, out var blob) || !SecretBox.TryOpen(blob.ToSealed(), BindOf(s), key, out var plain))
                {
                    DisposeAll(signers);
                    return new ResolvedCommandSecrets(new Dictionary<string, string>(StringComparer.Ordinal), [], [], [], null, s.Name);
                }

                if (s.Kind == UserSecretKind.SshKey)
                {
                    raw.AddRange(SshKeyGen.ScrubFragments(plain));
                    if (SshSignerKey.TryParse(plain, $"meshstead-{s.Name.ToLowerInvariant()}", out var signer) && signer is not null)
                    {
                        signers.Add(signer);
                        brokeredSshKeys.Add(new BrokeredSshKey(s.Name, signer.PublicKeyLine, s.Username));
                        if (!string.IsNullOrWhiteSpace(s.Username))
                            env[$"{s.Name}_USERNAME"] = s.Username;
                    }
                    else
                    {
                        legacySshKeys.Add(s.Name);
                        foreach (var (envKey, envValue) in UserSecretRules.BuildEnvironment(s, plain))
                            env[envKey] = envValue;
                    }
                }
                else
                {
                    raw.Add(plain);
                    if (s.AllowedHosts is { Count: > 0 })
                    {
                        var placeholder = SecretInjectionLease.NewPlaceholder();
                        foreach (var (envKey, envValue) in UserSecretRules.BuildEnvironment(s, placeholder))
                            env[envKey] = envValue;
                        secretInjections.Add(new SecretInjectionEntry(
                            s.Name, placeholder, plain, s.AllowedHosts, s.AllowUrlSubstitution, s.AllowBodySubstitution));
                    }
                    else
                    {
                        foreach (var (envKey, envValue) in UserSecretRules.BuildEnvironment(s, plain))
                            env[envKey] = envValue;
                    }
                }
            }

            var lease = signers.Count > 0 ? new SshAgentLease(signers) : null;
            var secretLease = secretInjections.Count > 0 ? new SecretInjectionLease(secretInjections) : null;
            return new ResolvedCommandSecrets(env, raw, legacySshKeys, brokeredSshKeys, lease, null, secretLease);
        }
        catch
        {
            DisposeAll(signers);
            throw;
        }
    }

    private static void DisposeAll(List<SshSignerKey> signers)
    {
        foreach (var signer in signers)
            signer.Dispose();
        signers.Clear();
    }

    /// <summary>Returns every readable saved secret value install-wide for scrubbing and host-leak checks.</summary>
    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];
        await using var q = store.QuerySession();
        var secrets = await q.Query<UserSecret>().ToListAsync(ct);
        if (secrets.Count == 0) return [];
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, secrets.Select(s => s.SecretBlobId).Distinct().ToList()))
            .ToDictionary(b => b.Id);
        var result = new List<string>();
        foreach (var s in secrets)
        {
            if (blobs.TryGetValue(s.SecretBlobId, out var blob) && SecretBox.TryOpen(blob.ToSealed(), BindOf(s), key, out var plain))
            {
                if (s.Kind == UserSecretKind.SshKey)
                    result.AddRange(SshKeyGen.ScrubFragments(plain));
                else
                    result.Add(plain);
            }
        }
        return result;
    }
}

public sealed class UserSecretRaceException(Exception inner)
    : Exception("A secret with this name was saved at the same moment.", inner);

public sealed record BrokeredSshKey(string Name, string PublicKeyLine, string? Username);

public sealed record ResolvedCommandSecrets(
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyList<string> RawSecrets,
    IReadOnlyList<string> LegacySshKeyEnvVars,
    IReadOnlyList<BrokeredSshKey> BrokeredSshKeys,
    SshAgentLease? SshAgentLease,
    string? MissingName,
    SecretInjectionLease? SecretInjectionLease = null) : IDisposable
{
    public void Dispose()
    {
        SshAgentLease?.Dispose();
        SecretInjectionLease?.Dispose();
    }
}
