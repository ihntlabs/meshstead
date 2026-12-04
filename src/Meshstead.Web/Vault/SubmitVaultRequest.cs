using Marten;
using Meshstead.Addressing;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Vault;

public sealed record SubmitVaultRequest(
    string? Username = null,
    string? Password = null,
    string? Token = null)
{
    public override string ToString() => nameof(SubmitVaultRequest);
}

public static class SubmitVaultRequestEndpoint
{
    public const string AlreadyResolvedTitle = "This vault request has already been resolved.";

    public static Task<(ProblemDetails, VaultActionScene?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        VaultRequestStore vaultStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        VaultRequestLoading.LoadActionAsync(id, caller, session, vaultStore, snapshots, ct);

    public static ProblemDetails Validate(
        SubmitVaultRequest? body,
        [NotBody] VaultActionScene scene,
        SecretKey key)
    {
        if (!scene.CanSubmit)
            return Refusals.Forbidden();
        if (scene.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (scene.Request.Status != VaultRequestStatus.Pending)
            return Refusals.Conflict(AlreadyResolvedTitle);
        if (!key.Present)
            return new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Secrets encryption key is not configured on this server.",
            };
        if (body is null)
            return Refusals.BadRequest("Send the credential fields to submit.");

        var fields = scene.Request.Fields;
        var wantsToken = fields.Contains(VaultRequestRules.FieldToken, StringComparer.Ordinal);
        var wantsUsername = fields.Contains(VaultRequestRules.FieldUsername, StringComparer.Ordinal);

        if (wantsToken)
        {
            var tokenVal = string.IsNullOrEmpty(body.Token) ? body.Password : body.Token;
            if (string.IsNullOrEmpty(tokenVal))
                return Refusals.BadRequest("Enter the token value.");
            if (tokenVal.Contains('\0', StringComparison.Ordinal))
                return Refusals.BadRequest("Secret value contains an invalid character.");
            if (System.Text.Encoding.UTF8.GetByteCount(tokenVal) > UserSecretRules.MaxValueBytes)
                return Refusals.BadRequest($"Secret value must be at most {UserSecretRules.MaxValueBytes} bytes.");
        }
        else
        {
            var username = (body.Username ?? "").Trim();
            if (wantsUsername && string.IsNullOrEmpty(username))
                return Refusals.BadRequest("Enter a username.");
            if (username.Length > UserSecretRules.MaxUsernameLength)
                return Refusals.BadRequest($"Username must be at most {UserSecretRules.MaxUsernameLength} characters.");

            var password = body.Password;
            if (string.IsNullOrEmpty(password))
                return Refusals.BadRequest("Enter a password.");
            if (password.Contains('\0', StringComparison.Ordinal))
                return Refusals.BadRequest("Secret value contains an invalid character.");
            if (System.Text.Encoding.UTF8.GetByteCount(password) > UserSecretRules.MaxValueBytes)
                return Refusals.BadRequest($"Secret value must be at most {UserSecretRules.MaxValueBytes} bytes.");
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/vault-requests/{id}/submit")]
    public static async Task<(Results<Ok<VaultRequestView>, ProblemHttpResult>, OutgoingMessages)> Post(
        Guid id,
        SubmitVaultRequest body,
        [NotBody] Person caller,
        [NotBody] VaultActionScene scene,
        IDocumentSession session,
        UserSecretStore secrets,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var req = scene.Request;
        var now = clock.GetUtcNow();
        var wantsToken = req.Fields.Contains(VaultRequestRules.FieldToken, StringComparer.Ordinal);
        var username = wantsToken ? null : string.IsNullOrWhiteSpace(body.Username) ? null : body.Username.Trim();
        var plainValue = wantsToken
            ? (string.IsNullOrEmpty(body.Token) ? body.Password! : body.Token!)
            : body.Password!;
        var kind = VaultRequestRules.ResolveSecretKind(req.Fields, username);
        var desc = $"Vault credential for {req.ServiceName} ({string.Join(", ", req.AllowedOrigins)})";
        if (desc.Length > UserSecretRules.MaxDescriptionLength)
            desc = desc[..UserSecretRules.MaxDescriptionLength];

        var mention = !string.IsNullOrWhiteSpace(req.Agent) && scene.Room.Agents.Contains(req.Agent)
            ? $"@{req.Agent} "
            : "";
        var confirmationText = $"{mention}Saved credentials for {req.ServiceName} to vault (vault_ref: {req.Id:D}, secret: {req.SecretName}).";

        var (messageId, postCascade, _) = await ThreadPosting.PostAsync(
            session, scene.Room, req.ThreadId, caller, confirmationText, clock, engagement, ct);
        if (messageId is null)
        {
            session.EjectAllPendingChanges();
            var notFound = Refusals.NotFound();
            return (TypedResults.Problem(notFound), []);
        }

        await secrets.SaveInSessionAsync(
            session,
            new OrgId(req.OrgId),
            new PersonId(req.TargetPersonId),
            req.SecretName,
            kind,
            desc,
            username,
            plainValue,
            publicKey: null,
            now,
            ct);

        req.Status = VaultRequestStatus.Submitted;
        req.SubmittedAt = now;
        req.DecidedBy = caller.Id;
        VaultRequestStore.StageUpdate(session, req);

        var cascade = new OutgoingMessages();
        cascade.AddRange(postCascade);
        cascade.Add(new VaultRequestUpdated(req.Id, req.ThreadId));

        return (TypedResults.Ok(VaultRequestView.Of(req, scene.TargetPersonName, canSubmit: false, canCancel: false)), cascade);
    }
}
