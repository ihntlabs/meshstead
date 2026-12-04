using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record PutJobSecretsRequest(IReadOnlyList<string>? Secrets);

public static class PutJobSecretsEndpoint
{
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        PutJobSecretsRequest? req,
        [NotBody] Job job,
        [NotBody] Person caller,
        UserSecretStore secretStore,
        CancellationToken ct)
    {
        if (req?.Secrets is null)
            return Refusals.BadRequest("Give the list of saved secret names for this job.");

        if (req.Secrets.Count > 0 && job.TargetRoomId is not null)
            return Refusals.BadRequest("Saved secrets cannot be granted to a job targeting a shared room.");

        if (req.Secrets.Count > 0 && job.State == JobState.Done)
            return Refusals.Conflict("That job has already run.");

        var normalized = new List<string>(req.Secrets.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in req.Secrets)
        {
            if (!UserSecretRules.TryNormalizeName(raw, out var name, out var error))
                return Refusals.BadRequest(error!);
            if (!seen.Add(name)) continue;
            if (normalized.Count >= UserSecretRules.MaxPerCommand)
                return Refusals.BadRequest($"At most {UserSecretRules.MaxPerCommand} secrets can be granted to a job.");
            normalized.Add(name);
        }

        if (normalized.Count > 0)
        {
            var owned = await secretStore.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
            var ownedNames = owned.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in normalized)
            {
                if (!ownedNames.Contains(name))
                    return Refusals.BadRequest($"No saved secret named \"{name}\". Save it in Settings → Secrets first.");
            }
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/jobs/{jobId}/secrets"), EmptyResponse]
    public static Update<Job> Put(PutJobSecretsRequest req, [NotBody] Job job)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in req.Secrets!)
        {
            if (UserSecretRules.TryNormalizeName(raw, out var name, out _) && seen.Add(name))
                list.Add(name);
        }
        job.Secrets = list;
        return Storage.Update(job);
    }
}
