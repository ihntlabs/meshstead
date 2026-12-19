using System.Text;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence;

namespace Meshstead.Tools;

/// <summary>
/// What a check came to: its output (capped), with <paramref name="Note"/>, the line naming where a redirected page was read from (shown
/// before the output, never hashed); or whose fault it was that there is none, and why, and which site.
/// </summary>
public sealed record CheckResult(string? Output, string? Fault, string? Error, string? Source, string? Note = null)
{
    public static CheckResult Found(string output, string? note = null) => new(output, null, null, null, note);
    public static CheckResult Failed(string fault, string error, string? source = null) => new(null, fault, error, source);
}

/// <summary>
/// A job's check (scheduling design §5), on its own <c>job-checks</c> queue (A-frame: skill wolverine-handlers-a-frame-architecture,
/// "What is the A-Frame Architecture?": Load "fetch[es] data from databases, APIs"). <see cref="LoadAsync"/> does the outside work, all of
/// it under the check's two minutes (<see cref="JobLimits.CheckTimeout"/>; the handler's own execution timeout sits above it, Program.cs):
/// each approved address is fetched with <c>web_fetch</c>'s own path (<see cref="WebFetchTool.FetchAsync"/>: its transport, redirect guard,
/// key checks against the same known secrets, 2 MB cap and 30-second timer), and then, with a script, the pages are written into a scratch
/// sandbox workspace of this attempt's own (no network, no checkpoint, deleted by the sandbox when its run ends) and the script is run there.
/// It never throws for a failure of the check itself: every way a check can end is an answer, so a run is never left waiting for one.
/// <see cref="Handle"/> is pure: it keeps a new output for the turn that will read it, and answers <see cref="CheckDone"/>.
/// </summary>
public static class RunCheckHandler
{
    // Every sentence a person may read (the Jobs page, a notice): plain, naming no tool, saying what happened.
    internal const string TookTooLong = "The check took longer than 2 minutes, so it was stopped.";
    internal const string OutOfMemory = "The check's script ran out of memory, so it was stopped.";
    internal const string SandboxDown = "The sandbox that runs the check's script couldn't be reached.";
    internal const string SandboxLost = "The sandbox didn't finish running the check's script.";
    internal const string KeysUnchecked = "The check's addresses couldn't be checked for keys, so nothing was fetched.";
    internal static string ExitedWith(int code) => $"The check's script ended with exit code {code}.";
    internal static string CantFetch(string host) => $"The check can't fetch its address on {host} as it is.";
    internal static string Unreachable(string host) => $"{host} couldn't be reached.";

    /// <summary>The command a check's script runs as: the file itself, so a first line such as <c>#!/usr/bin/env python3</c> picks the language; bash otherwise.</summary>
    internal const string ScriptCommand = "chmod +x ./script && ./script";

    // Idiom deviation: this Load does more than load. It fetches the pages, and with a script it writes them into a scratch sandbox
    // workspace, runs the script there and, when the run never answered, deletes the workspace: all outside work, kept here so Handle stays
    // pure (skill wolverine-handlers-pure-functions, "When pure functions aren't possible": external calls go in the A-frame's Load; an
    // ISideEffect is "a poor fit when the result feeds the rest of the method", and Handle needs the output). A cancel: the check's own
    // 120 s timer is answered here as the job's own fault. Only the 150 s step timeout (Program.cs) or an unexpected exception escapes; no
    // error rule matches an OperationCanceledException (DatabaseFaults.IsTransient is false for it), so the RunCheck is dead-lettered and
    // the claim closes the run at its lease, 15 minutes later, as "didn't start" (the owner's outage).
    public static async Task<CheckResult> LoadAsync(RunCheck check, WebFetchTool web, ISandboxClient sandbox, TimeProvider clock, ILogger logger,
        CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(JobLimits.CheckTimeout, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await RunAsync(check, web, sandbox, logger, bounded.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            // Past the two minutes, whatever surfaced (a cancelled fetch, or the sandbox client giving up): the check took too long.
            return CheckResult.Failed(CheckFaults.Own, TookTooLong);
        }
    }

    /// <summary>
    /// A new output (not <see cref="JobTools.Silent"/>, and not the digest the job last accepted) of a run that will wake its turn is kept
    /// as an artifact under that turn (<see cref="JobCheckTool.ArtifactId"/>), for whom <see cref="RunCheck.Scope"/> says (the job's owner
    /// alone: <c>JobChecks.OutputScope</c>), in the commit that sends the answer; <c>job_check</c> reads it through the guarded
    /// <see cref="ArtifactStore"/>. A note naming a redirect's host leads the kept text; the digest is of the output alone. Anything else
    /// keeps nothing.
    /// </summary>
    public static (IStorageAction<Artifact>, CheckDone) Handle(RunCheck check, CheckResult result, TimeProvider clock)
    {
        if (result.Output is not { } output)
            return (Storage.Nothing<Artifact>(), new CheckDone(check.JobId, check.RunId, null, result.Fault, result.Error, result.Source));

        var digest = JobChecks.Digest(output);
        var done = new CheckDone(check.JobId, check.RunId, output, Note: result.Note);
        var text = result.Note is { } note ? $"{note}\n{output}" : output;
        if (check.TurnId is not { } turn || JobChecks.NothingNew(output, digest, check.Digest)) return (Storage.Nothing<Artifact>(), done);
        return (Storage.Store(new Artifact
        {
            Id = JobCheckTool.ArtifactId(turn), OrgId = check.OrgId, Kind = Artifact.CheckOutput, Name = JobTools.Check,
            Scope = check.Scope, Text = text, Length = text.Length, Cut = false,
            CreatedInTurn = turn, CreatedAt = clock.GetUtcNow(),
        }), done);
    }

    private static async Task<CheckResult> RunAsync(RunCheck check, WebFetchTool web, ISandboxClient sandbox, ILogger logger, CancellationToken ct)
    {
        IReadOnlyList<string> known;
        HeldSecrets content;
        try
        {
            (known, content) = await web.SecretsAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Job {JobId}'s check couldn't list the known secrets ({Error}); nothing was fetched.", check.JobId, e.GetType().Name);
            return CheckResult.Failed(CheckFaults.Unavailable, KeysUnchecked);
        }

        var pages = new List<string>();
        var moved = new List<string>();
        foreach (var url in check.Fetch)
        {
            string? landed = null;
            var answer = await web.FetchAsync(url, known, ct, host => landed = host);
            if (answer.Fault is { } fault) return Fetchless(fault, url, answer.Error);
            pages.Add(answer.Text!);
            // Redirects are followed off the approved host (as web_fetch follows them), each hop checked again: the owner is shown where.
            if (landed is { } host && host != JobChecks.Host(url) && !moved.Contains(host)) moved.Add(host);
        }
        var note = moved.Count == 0 ? null : $"Fetched from {string.Join(", ", moved)}.";
        // The note is shown first, in the same 16,000 characters, so what is kept of the output is what is left.
        var room = JobLimits.MaxCheckOutputChars - (note is null ? 0 : note.Length + 1);

        // What the check brought in is cleaned as a tool's answer is (AnswerText), before it is cut, hashed, kept or posted. A script reads
        // the pages as they came: its output is what is cleaned.
        string Clean(string text) => AnswerText.Clean(text, content, out _, out _);
        if (check.Script is not { } script) return CheckResult.Found(Shared(check.Fetch, [.. pages.Select(Clean)], room), note);
        var ran = await ScriptAsync(check, script, pages, sandbox, logger, room, Clean, ct);
        return ran.Output is null ? ran : ran with { Note = note };
    }

    /// <summary>
    /// The page's own words when they name no tool (a status, a timeout: <c>"{host} answered with status 404."</c>), else a plain sentence
    /// of the check's own about the approved address's host, which is what a site's outage is keyed by.
    /// </summary>
    private static CheckResult Fetchless(FetchFault fault, string url, string? error)
    {
        var host = JobChecks.Host(url);
        var plain = error is not null && !error.Contains(WebFetchTool.Name, StringComparison.Ordinal) ? error : null;
        return fault == FetchFault.SourceDown
            ? CheckResult.Failed(CheckFaults.SourceDown, plain ?? Unreachable(host), host)
            : CheckResult.Failed(CheckFaults.Own, plain ?? CantFetch(host));
    }

    /// <summary>
    /// One page as it is, capped at <paramref name="room"/>; several, each after its address, in the order they were approved, joined. The
    /// rule: nothing is cut while they fit in <paramref name="room"/> together; when they don't, a page shorter than an equal share of what
    /// is left keeps its whole length, and the longer pages split the rest equally (each cut at its end), so every page is in what is hashed
    /// and read and no room is wasted. The joined text is hashed as one string: a change in any kept part wakes the model, one only in a cut
    /// tail does not.
    /// </summary>
    internal static string Shared(IReadOnlyList<string> urls, IReadOnlyList<string> pages, int room)
    {
        if (pages.Count == 1) return Cap(pages[0], room);
        const string Between = "\n\n";
        var parts = pages.Select((p, i) => $"{urls[i]}\n{p}").ToList();
        var left = room - Between.Length * (parts.Count - 1);
        if (parts.Sum(p => p.Length) <= left) return string.Join(Between, parts);

        var shares = new int[parts.Count];
        var waiting = Enumerable.Range(0, parts.Count).OrderBy(i => parts[i].Length).ToList();
        while (waiting.Count > 0)
        {
            var share = left / waiting.Count;
            var shortest = waiting[0];
            if (parts[shortest].Length > share)
            {
                // Every page still waiting is longer than an equal share of what is left: each gets that share.
                foreach (var i in waiting) shares[i] = share;
                break;
            }
            shares[shortest] = parts[shortest].Length;
            left -= parts[shortest].Length;
            waiting.RemoveAt(0);
        }
        return string.Join(Between, parts.Select((p, i) => Cap(p, shares[i])));
    }

    /// <summary>
    /// The script, in a scratch workspace of this attempt's own: a retried check never shares one with an earlier attempt, whose end
    /// deletes its workspace. The pages are written just before the run (after every fetch), so no wait between them can outlast the
    /// sandbox's idle time. The sandbox deletes the workspace when the run ends, however it ends; when the run never answered (it was
    /// stopped, or the sandbox failed after the files were written), the workspace is deleted here too, as best it can be.
    /// </summary>
    private static async Task<CheckResult> ScriptAsync(RunCheck check, string script, IReadOnlyList<string> pages, ISandboxClient sandbox,
        ILogger logger, int room, Func<string, string> clean, CancellationToken ct)
    {
        // No sandbox is set up on this install: the job asks for what it can't have (job_manage refuses such a script before its card).
        if (sandbox is NoSandboxClient or Meshstead.WorkspaceBindings.RoutingSandboxClient { HasManagedSandbox: false }) return CheckResult.Failed(CheckFaults.Own, NoSandboxClient.NotSetUp);
        var key = WorkspaceKey.ForScratch(Guid.NewGuid());
        var answered = false;
        try
        {
            for (var i = 0; i < pages.Count; i++)
                await sandbox.WriteFileAsync(key, $"input/{i + 1}.txt", new WriteFileRequest(Fit(pages[i])), ct);
            await sandbox.WriteFileAsync(key, "script", new WriteFileRequest(script), ct);
            var run = await sandbox.RunAsync(key, new RunRequest(ScriptCommand, null, (int)JobLimits.CheckTimeout.TotalSeconds), ct);
            answered = true;
            return run.End switch
            {
                RunEnd.Exited when run.ExitCode == 0 => CheckResult.Found(Cap(clean(run.Stdout), room)),
                RunEnd.Exited => CheckResult.Failed(CheckFaults.Own, ExitedWith(run.ExitCode)),
                RunEnd.TimedOut => CheckResult.Failed(CheckFaults.Own, TookTooLong),
                RunEnd.OutOfMemory => CheckResult.Failed(CheckFaults.Own, OutOfMemory),
                // Lost, never started, never answered: the sandbox's trouble, not the script's.
                _ => CheckResult.Failed(CheckFaults.Unavailable, SandboxLost),
            };
        }
        catch (SandboxUnavailableException e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Job {JobId}'s check couldn't use the sandbox ({Error}).", check.JobId, e.GetType().Name);
            return CheckResult.Failed(CheckFaults.Unavailable, SandboxDown);
        }
        finally
        {
            if (!answered) await ForgetAsync(key, sandbox, check, logger);
        }
    }

    /// <summary>Deletes a scratch workspace whose run never answered, within a fixed bound of its own (the check's may be spent).</summary>
    private static async Task ForgetAsync(string key, ISandboxClient sandbox, RunCheck check, ILogger logger)
    {
        try
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await sandbox.DeleteWorkspaceAsync(key, bound.Token);
        }
        catch (Exception e)
        {
            // The sandbox sweeps stray scratch workspaces when idle and at start (Task 8a): this is only the early way.
            logger.LogWarning("Job {JobId}'s check couldn't delete its scratch workspace ({Error}); the sandbox's sweep will.", check.JobId,
                e.GetType().Name);
        }
    }

    /// <summary>Text as it is kept and hashed: at most <paramref name="room"/> characters, never cut inside a character.</summary>
    internal static string Cap(string output, int room) => output.Length <= room ? output : output[..TextCuts.End(output, room)];

    /// <summary>A page as an input file: at most what the sandbox writes in one file, cut at a whole character.</summary>
    private static string Fit(string page)
    {
        if (Encoding.UTF8.GetByteCount(page) <= SandboxLimits.MaxFileBytes) return page;
        var bytes = Encoding.UTF8.GetBytes(page);
        return Encoding.UTF8.GetString(bytes, 0, SandboxLimits.MaxFileBytes).TrimEnd('\uFFFD');
    }
}
