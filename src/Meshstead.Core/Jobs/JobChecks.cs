using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Jobs;

/// <summary>
/// The cheap gate's shared rules (scheduling design §5), in one place for the tools side that runs a check and the agent side that
/// decides on its answer: the queue a check runs on, the digest of its output, and the host a fetched address names.
/// </summary>
public static class JobChecks
{
    /// <summary>
    /// The local queue a check runs on (Program.cs): its own, so a check that takes its full two minutes never holds up a chat's
    /// ordinary tool call, which runs on <c>tools</c>.
    /// </summary>
    public const string Queue = "job-checks";

    /// <summary>The SHA-256 of a check's output, as lower-case hex: what <see cref="Job.Digest"/> holds once a run accepts it.</summary>
    public static string Digest(string output) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(output)));

    /// <summary>
    /// Whether a check's output (<paramref name="output"/>, hashed as <paramref name="digest"/>) is nothing new for a job whose last
    /// accepted output hashed as <paramref name="accepted"/>: exactly <see cref="JobTools.Silent"/> once trimmed, or the same hash.
    /// </summary>
    public static bool NothingNew(string output, string digest, string? accepted) => JobTools.IsSilent(output) || digest == accepted;

    /// <summary>
    /// Who may read what a job's check found, wherever it is kept (the artifact its woken turn reads, the post a job with no instruction
    /// makes): its owner alone. The one rule for both, so a wider audience (S3) changes this line only.
    /// </summary>
    public static Scope OutputScope(Job job) =>
        job.TargetRoomId is { } roomId ? Scope.Room(new RoomId(roomId)) : Scope.Person(new PersonId(job.Owner));

    /// <summary>
    /// The host an approved address names, lower-case, as an outage of that site is keyed (<see cref="JobOutageCauses.Source"/>); the
    /// address itself, trimmed, when it is not an absolute address (the card refuses those, so only a stored shape older than the rule could).
    /// </summary>
    public static string Host(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.IdnHost.Length > 0 ? uri.IdnHost.ToLowerInvariant() : url.Trim();
}
