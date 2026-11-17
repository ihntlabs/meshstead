using Wolverine.Attributes;

namespace Meshstead.Jobs;

/// <summary>
/// A message about one job. Its span carries the job's id (<c>job.id</c>, Program.cs's Audit policy), so a run, its turn and its end
/// are found together. Ids only: nothing else of a job goes on a span. Every message implementing it runs on the <c>jobs</c> queue
/// (Program.cs routes them by this interface). Here, in the messages module, because the tools module sends one (<see cref="CheckDone"/>).
/// </summary>
public interface IJobMessage
{
    Guid JobId { get; }
}

/// <summary>
/// Runs one claimed run's check (scheduling design §5) on the <c>job-checks</c> queue: fetches <paramref name="Fetch"/> (each with
/// <c>web_fetch</c>'s own guards), then, with a <paramref name="Script"/>, runs it on what they returned in a scratch sandbox workspace,
/// and answers <see cref="CheckDone"/>. It carries what the run decided on arrival, under the job's version, so the tools module reads no
/// job: the job's org, who may read the output (<paramref name="Scope"/>, as text: <c>JobChecks.OutputScope</c>, the one rule for it), the
/// turn a woken run will start (<paramref name="TurnId"/>, which names the stored output; null for a job with no instruction, whose output
/// is posted, not read), and the digest the job last accepted.
/// Not an <see cref="IJobMessage"/>: that interface routes a message to the <c>jobs</c> queue, and a check must run on its own
/// (Program.cs audits its job id by name).
/// </summary>
[MessageIdentity("meshstead.job.run-check.v1")]
public sealed record RunCheck(Guid JobId, Guid RunId, Guid OrgId, string Scope, Guid? TurnId, string? Digest, List<string> Fetch, string? Script);

/// <summary>
/// A run's check is done (the tools module's answer to <see cref="RunCheck"/>). Either <paramref name="Output"/> (at most 16,000
/// characters), or a <paramref name="Fault"/> (one of <see cref="CheckFaults"/>) with <paramref name="Error"/>, a fixed sentence from code
/// that a person may read (never text from a page or a script), and, for a site that was down, <paramref name="Source"/>, the host of the
/// approved address that failed. The agent module hashes the output itself (<c>JobChecks.Digest</c>). <paramref name="Note"/>: one plain
/// line naming the host a page was read from when a redirect took it off its approved host; shown before the output, never hashed.
/// </summary>
[MessageIdentity("meshstead.job.check-done.v1")]
public sealed record CheckDone(Guid JobId, Guid RunId, string? Output, string? Fault = null, string? Error = null, string? Source = null,
    string? Note = null) : IJobMessage;

/// <summary>Whose fault a check that did not finish was, as <see cref="CheckDone.Fault"/> says it (spec §6).</summary>
public static class CheckFaults
{
    /// <summary>The job's own: an address that can't be fetched as it is (a 4xx, a refused address, a key in it, a redirect loop, not
    /// text), or a script that failed, timed out or ran out of memory, or a check past its two minutes. Counted; five in a row pause it.</summary>
    public const string Own = "own";

    /// <summary>A site the check reads could not be reached or answered with a server error: nothing new, and an outage of that site.</summary>
    public const string SourceDown = "source-down";

    /// <summary>The check could not be run at all (the sandbox can't be reached, or the keys an address must not carry could not be
    /// listed): not the job's fault, and not a site's. The owner's outage with the agent.</summary>
    public const string Unavailable = "unavailable";
}
