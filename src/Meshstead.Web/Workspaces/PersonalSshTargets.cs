using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.WorkspaceBindings;

public static class ListPersonalSshTargetsEndpoint
{
    public sealed record Loaded(Organization? Org, IReadOnlyList<SshWorkspaceTarget> Targets);

    public static async Task<Loaded> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        SshWorkspaceTargetStore targets,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var list = await targets.ListPersonalAsync(caller.OrgId, caller.Id, ct);
        return new Loaded(org, list);
    }

    [NonTransactional]
    [WolverineGet("/api/me/ssh-targets")]
    public static PersonalSshTargetsResponse Get([NotBody] Loaded loaded) =>
        new(
            loaded.Org?.AllowSshWorkspaces ?? true,
            loaded.Org?.AllowPersonalSshWorkspaces ?? true,
            [.. loaded.Targets.Select(PersonalSshTargetView.From)]);
}

public static class ProbePersonalSshTargetEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(ProbePersonalSshTargetRequest? cmd, [NotBody] Organization? org)
    {
        if (org is not { AllowSshWorkspaces: true })
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.DisabledRefusal };
        if (!org.AllowPersonalSshWorkspaces)
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.PersonalDisabledRefusal };
        if (cmd is null)
            return Refusals.BadRequest("Host is required.");
        if (!SshWorkspaceTarget.TryNormalizeHost(cmd.Host, out _, out var hostErr))
            return Refusals.BadRequest(hostErr ?? "Host is required.");
        var port = cmd.Port ?? 22;
        if (!SshWorkspaceTarget.IsValidPort(port))
            return Refusals.BadRequest("Port must be between 1 and 65535.");
        return WolverineContinue.NoProblems;
    }

    public static async Task<(ProblemDetails, SshHostProbeView?)> BeforeAsync(
        ProbePersonalSshTargetRequest cmd,
        [NotBody] Person caller,
        ISshHostProber prober,
        CancellationToken ct)
    {
        var port = cmd.Port ?? 22;
        try
        {
            // Personal probes NEVER allow self-host bypass — public or admin-approved InternalDestination only.
            var result = await prober.ProbeAsync(caller.OrgId, cmd.Host, port, isPersonal: true, allowSelfHost: false, ct);
            return (WolverineContinue.NoProblems, SshHostProbeView.From(result));
        }
        catch (FetchRefusedException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
        catch (SandboxUnavailableException ex)
        {
            return (new ProblemDetails { Status = StatusCodes.Status502BadGateway, Title = ex.Message }, null);
        }
    }

    [WolverinePost("/api/me/ssh-targets/probe")]
    public static SshHostProbeView Post(ProbePersonalSshTargetRequest cmd, [NotBody] SshHostProbeView view) => view;
}

public static class CreatePersonalSshTargetEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(CreatePersonalSshTargetRequest? cmd, [NotBody] Organization? org)
    {
        if (org is not { AllowSshWorkspaces: true })
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.DisabledRefusal };
        if (!org.AllowPersonalSshWorkspaces)
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.PersonalDisabledRefusal };
        if (cmd is null)
            return Refusals.BadRequest("SSH target payload is required.");
        if (!SshWorkspaceTarget.TryNormalizeName(cmd.Name, out _, out var nameErr))
            return Refusals.BadRequest(nameErr!);
        if (!SshWorkspaceTarget.TryNormalizeHost(cmd.Host, out _, out var hostErr))
            return Refusals.BadRequest(hostErr!);
        if (!SshWorkspaceTarget.IsValidPort(cmd.Port))
            return Refusals.BadRequest("Port must be between 1 and 65535.");
        if (!SshWorkspaceTarget.TryValidateUsername(cmd.Username, out _, out var userErr))
            return Refusals.BadRequest(userErr!);
        if (!SshWorkspaceTarget.TryNormalizeRootPath(cmd.RootPath, out _, out var rootErr))
            return Refusals.BadRequest(rootErr!);
        if (!SshWorkspaceTarget.TryValidateHostKey(cmd.PinnedHostKeyType, cmd.PinnedHostKeyBase64, out _, out var keyErr))
            return Refusals.BadRequest(keyErr!);
        return WolverineContinue.NoProblems;
    }

    public static async Task<(ProblemDetails, PersonalSshTargetView?, SshWorkspaceTarget?, SecretBlob?)> BeforeAsync(
        CreatePersonalSshTargetRequest cmd,
        [NotBody] Person caller,
        ISshHostProber prober,
        SshWorkspaceTargetStore store,
        TimeProvider clock,
        CancellationToken ct)
    {
        ResolvedSshAddress resolved;
        try
        {
            resolved = await prober.ResolveAndCheckAsync(
                caller.OrgId,
                cmd.Host,
                cmd.Port,
                isPersonal: true,
                allowSelfHost: false,
                pinnedAddresses: null,
                ct);
        }
        catch (FetchRefusedException ex)
        {
            return (Refusals.BadRequest(ex.Message), null, null, null);
        }

        var now = clock.GetUtcNow();
        if (!store.TryBuildTargetWithSealedKey(
                caller.OrgId,
                ownerPersonId: caller.Id,
                cmd.Name,
                resolved.NormalizedHost,
                resolved.Port,
                cmd.Username,
                cmd.RootPath,
                cmd.GenerateKey,
                cmd.PrivateKeyPem,
                cmd.PinnedHostKeyType,
                cmd.PinnedHostKeyBase64,
                resolved.IsInternalHost,
                allowSelfHost: false,
                resolved.AllAddresses,
                hostScope: null,
                now,
                out var target,
                out var blob,
                out var buildError)
            || target is null
            || blob is null)
        {
            return (Refusals.BadRequest(buildError ?? "Could not create personal SSH workspace target."), null, null, null);
        }

        return (WolverineContinue.NoProblems, PersonalSshTargetView.From(target), target, blob);
    }

    [WolverinePost("/api/me/ssh-targets")]
    public static (PersonalSshTargetView, IEnumerable<IMartenOp>) Post(
        CreatePersonalSshTargetRequest cmd,
        [NotBody] PersonalSshTargetView view,
        [NotBody] SshWorkspaceTarget target,
        [NotBody] SecretBlob blob) =>
        (view, [MartenOps.Insert(blob), MartenOps.Insert(target)]);
}

public static class TestPersonalSshTargetEndpoint
{
    public static async Task<(ProblemDetails, SshWorkspaceTarget?)> LoadAsync(
        Guid targetId,
        [NotBody] Person caller,
        SshWorkspaceTargetStore targets,
        CancellationToken ct)
    {
        var target = await targets.GetAsync(caller.OrgId, targetId, ct);
        // Owner-only: 404 for every other user including admins.
        if (target is null || target.OwnerPersonId != caller.Id)
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, target);
    }

    [WolverinePost("/api/me/ssh-targets/{targetId:guid}/test")]
    public static async Task<(SshTargetTestView, IMartenOp)> Post(
        [NotBody] SshWorkspaceTarget target,
        SshWorkspaceTargetStore targets,
        ISshHostProber prober,
        TimeProvider clock,
        CancellationToken ct)
    {
        var pem = await targets.OpenPrivateKeyAsync(target, ct);
        if (string.IsNullOrEmpty(pem))
            return (new SshTargetTestView(false, "Saved SSH private key could not be decrypted.", null), MartenOps.Nothing());

        var result = await prober.TestConnectionAsync(target, pem, ct);
        if (!result.Ok)
            return (SshTargetTestView.From(result), MartenOps.Nothing());

        var verifiedAt = result.VerifiedAt ?? clock.GetUtcNow();
        target.LastVerifiedAt = verifiedAt;
        target.UpdatedAt = verifiedAt;
        return (new SshTargetTestView(true, result.Message, verifiedAt), MartenOps.Update(target));
    }
}

public static class DeletePersonalSshTargetEndpoint
{
    public sealed record Loaded(SshWorkspaceTarget? Target, IReadOnlyList<WorkspaceBinding> Bindings);

    public static async Task<(ProblemDetails, Loaded?)> LoadAsync(
        Guid targetId,
        [NotBody] Person caller,
        SshWorkspaceTargetStore targets,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var target = await targets.GetAsync(caller.OrgId, targetId, ct);
        // Owner-only: 404 for every other user including admins.
        if (target is null || target.OwnerPersonId != caller.Id)
            return (Refusals.NotFound(), null);
        var bound = await bindings.ListBySshTargetAsync(caller.OrgId, target.Id, ct);
        return (WolverineContinue.NoProblems, new Loaded(target, bound));
    }

    [WolverineDelete("/api/me/ssh-targets/{targetId:guid}"), EmptyResponse]
    public static IEnumerable<IMartenOp> Delete([NotBody] Loaded loaded)
    {
        var target = loaded.Target!;
        List<IMartenOp> ops = [MartenOps.Delete<SshWorkspaceTarget>(target.Id)];
        if (target.SecretBlobId != Guid.Empty)
            ops.Add(MartenOps.Delete<SecretBlob>(target.SecretBlobId));
        foreach (var b in loaded.Bindings)
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
        return ops;
    }
}
