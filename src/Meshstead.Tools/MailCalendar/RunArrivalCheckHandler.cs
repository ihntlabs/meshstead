using System.Globalization;
using System.Text;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence;

namespace Meshstead.MailCalendar;

public sealed record ArrivalCheckResult(
    string? Output,
    DateTimeOffset? CheckedAt,
    string? UpdatedCursor,
    List<string>? UpdatedSeenKeys,
    bool ForceWake,
    string? Fault,
    string? Error,
    string? Source)
{
    public static ArrivalCheckResult Found(
        string output,
        DateTimeOffset checkedAt,
        string? cursor,
        List<string>? seenKeys,
        bool forceWake) =>
        new(output, checkedAt, cursor, seenKeys, forceWake, null, null, null);

    public static ArrivalCheckResult Silent(
        DateTimeOffset checkedAt,
        string? cursor,
        List<string>? seenKeys) =>
        new(JobTools.Silent, checkedAt, cursor, seenKeys, false, null, null, null);

    public static ArrivalCheckResult Failed(string fault, string error, string? source = null) =>
        new(null, null, null, null, false, fault, error, source);
}

/// <summary>
/// Evaluates a job's mail/calendar arrival trigger on the <c>job-checks</c> queue (A-frame compound handler:
/// <see cref="LoadAsync"/> performs bounded external provider I/O and secret scrubbing; <see cref="Handle"/> is pure and
/// stores the gated turn's <see cref="Artifact"/> + cascades <see cref="ArrivalCheckDone"/>).
/// </summary>
public static class RunArrivalCheckHandler
{
    private const int MaxSeenKeys = 200;

    public static async Task<ArrivalCheckResult> LoadAsync(
        RunArrivalCheck check,
        IQuerySession session,
        MailCalAccountStore accounts,
        MailCalProviderFactory factory,
        IEnumerable<IKnownSecrets> secrets,
        TimeProvider clock,
        ILogger<RunArrivalCheck> logger,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(check.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return ArrivalCheckResult.Failed(CheckFaults.Own, "Mail & Calendar is disabled for this organization.");

        using var limit = new CancellationTokenSource(JobLimits.CheckTimeout, clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await EvaluateAsync(check, accounts, factory, secrets, clock, logger, bounded.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            return ArrivalCheckResult.Failed(CheckFaults.Own, "The mail/calendar arrival check took longer than 2 minutes, so it was stopped.");
        }
    }

    public static (IStorageAction<Artifact>, ArrivalCheckDone) Handle(
        RunArrivalCheck check,
        ArrivalCheckResult result,
        TimeProvider clock)
    {
        if (result.Output is not { } output)
        {
            return (
                Storage.Nothing<Artifact>(),
                new ArrivalCheckDone(check.JobId, check.RunId, null, Fault: result.Fault, Error: result.Error, Source: result.Source));
        }

        var done = new ArrivalCheckDone(
            check.JobId,
            check.RunId,
            output,
            result.CheckedAt,
            result.UpdatedCursor,
            result.UpdatedSeenKeys,
            result.ForceWake);

        var digest = JobChecks.Digest(output);
        if (check.TurnId is not { } turn || (!result.ForceWake && JobChecks.NothingNew(output, digest, check.Digest)))
            return (Storage.Nothing<Artifact>(), done);

        return (
            Storage.Store(new Artifact
            {
                Id = JobCheckTool.ArtifactId(turn),
                OrgId = check.OrgId,
                Kind = Artifact.CheckOutput,
                Name = JobTools.Check,
                Scope = check.Scope,
                Text = output,
                Length = output.Length,
                Cut = false,
                CreatedInTurn = turn,
                CreatedAt = clock.GetUtcNow(),
            }),
            done);
    }

    private static async Task<ArrivalCheckResult> EvaluateAsync(
        RunArrivalCheck check,
        MailCalAccountStore accounts,
        MailCalProviderFactory factory,
        IEnumerable<IKnownSecrets> secrets,
        TimeProvider clock,
        ILogger<RunArrivalCheck> logger,
        CancellationToken ct)
    {
        var org = new OrgId(check.OrgId);
        var owner = new PersonId(check.Owner);
        List<MailCalAccount> targets;
        if (check.AccountId is { } id)
        {
            var found = await accounts.FindForJobAsync(org, owner, check.Agent ?? "", check.SharedRoom, id, ct);
            targets = found is not null ? [found] : [];
        }
        else if (check.SharedRoom)
        {
            return ArrivalCheckResult.Failed(
                CheckFaults.Own,
                "Shared-room arrival jobs must select an organization or agent mail/calendar account.");
        }
        else
        {
            targets = [.. await accounts.ListAsync(org, owner, ct)];
        }

        if (targets.Count == 0)
        {
            return ArrivalCheckResult.Failed(
                CheckFaults.Own,
                "No connected mail or calendar account was found for this arrival trigger.");
        }

        var heldList = new List<string>();
        foreach (var src in secrets)
        {
            var listed = await src.ListAsync(ct);
            heldList.AddRange(src.ForContent(listed));
        }
        var held = HeldSecrets.Of(heldList);

        var now = clock.GetUtcNow();
        var source = (JobArrivalSource)check.Source;
        var mode = (JobArrivalMode)check.Mode;
        var wantMail = source is JobArrivalSource.Mail or JobArrivalSource.MailAndCalendar;
        var wantCal = source is JobArrivalSource.Calendar or JobArrivalSource.MailAndCalendar;

        var seen = new HashSet<string>(check.SeenKeys ?? [], StringComparer.Ordinal);
        var orderedSeen = new List<string>(check.SeenKeys ?? []);
        var cursors = ParseCursorMap(check.LastCursor);

        var sb = new StringBuilder();
        var newItemCount = 0;
        var hadReachableAccount = false;
        string? lastError = null;
        string? lastErrorHost = null;

        foreach (var account in targets)
        {
            if (wantMail && !account.SupportsMail && !(wantCal && account.SupportsCalendar)) continue;
            if (wantCal && !account.SupportsCalendar && !(wantMail && account.SupportsMail)) continue;

            var payload = await accounts.OpenSecretAsync(account, ct);
            if (payload is null)
            {
                lastError = $"Credentials for '{account.Label}' cannot be opened.";
                continue;
            }

            try
            {
                using var session = await factory.OpenAsync(account, payload, ct);
                hadReachableAccount = true;

                if (wantMail && session.Mail is { } mail)
                {
                    var key = account.Id.ToString("N");
                    cursors.TryGetValue(key, out var accCursor);
                    var batch = await mail.ListNewSinceAsync(
                        check.Folder,
                        check.LastCheckedAt,
                        accCursor,
                        check.FromFilter,
                        check.SubjectFilter,
                        check.UnreadOnly,
                        25,
                        ct);

                    if (!string.IsNullOrWhiteSpace(batch.NextCursor))
                        cursors[key] = batch.NextCursor;

                    var fresh = new List<MailMessageSummary>();
                    foreach (var m in batch.Messages)
                    {
                        var itemKey = $"m:{key}:{m.Id}";
                        if (mode == JobArrivalMode.Always || seen.Add(itemKey))
                        {
                            fresh.Add(m);
                            if (seen.Contains(itemKey) && !orderedSeen.Contains(itemKey))
                                orderedSeen.Add(itemKey);
                        }
                    }

                    if (fresh.Count > 0)
                    {
                        newItemCount += fresh.Count;
                        sb.AppendLine($"### Mail ({account.Label} — {fresh.Count} message(s))");
                        foreach (var m in fresh)
                        {
                            var status = m.IsRead ? "read" : "UNREAD";
                            var date = m.Date?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? "unknown";
                            sb.AppendLine($"- [{m.Id}] ({status}) {date} | From: {m.From} | Subject: {m.Subject}");
                            if (!string.IsNullOrWhiteSpace(m.Snippet))
                                sb.AppendLine($"  {m.Snippet}");
                        }
                        sb.AppendLine();
                    }
                }

                if (wantCal && session.Calendar is { } cal)
                {
                    var key = account.Id.ToString("N");
                    var lookahead = Math.Clamp(check.LookaheadHours, 1, 168);
                    var windowStart = now;
                    var windowEnd = now.AddHours(lookahead);
                    var events = await cal.ListEventsAsync(account.DefaultCalendarId, windowStart, windowEnd, check.SubjectFilter, 30, ct);

                    var fresh = new List<CalendarEventItem>();
                    foreach (var ev in events)
                    {
                        var stamp = ev.Etag ?? ev.LastModified?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? ev.Start.UtcTicks.ToString(CultureInfo.InvariantCulture);
                        var itemKey = $"c:{key}:{ev.Uid}:{stamp}";
                        if (mode == JobArrivalMode.Always || seen.Add(itemKey))
                        {
                            fresh.Add(ev);
                            if (!orderedSeen.Contains(itemKey))
                                orderedSeen.Add(itemKey);
                        }
                    }

                    if (fresh.Count > 0)
                    {
                        newItemCount += fresh.Count;
                        sb.AppendLine($"### Calendar ({account.Label} — next {lookahead}h, {fresh.Count} event(s))");
                        foreach (var ev in fresh)
                        {
                            var when = ev.AllDay
                                ? $"{ev.Start:yyyy-MM-dd} (all day)"
                                : $"{ev.Start.ToUniversalTime():yyyy-MM-dd HH:mm}-{ev.End.ToUniversalTime():HH:mm} UTC";
                            var loc = string.IsNullOrWhiteSpace(ev.Location) ? "" : $" @ {ev.Location}";
                            sb.AppendLine($"- [{ev.Uid}] {when}: {ev.Summary}{loc}");
                        }
                        sb.AppendLine();
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Arrival check failed for account {AccountId} on job {JobId}", account.Id, check.JobId);
                lastError = ex is MailCalProviderException or FetchRefusedException ? ex.Message : $"Could not check '{account.Label}'.";
                lastErrorHost = account.Endpoint;
            }
        }

        if (!hadReachableAccount && lastError is not null)
            return ArrivalCheckResult.Failed(CheckFaults.SourceDown, lastError, lastErrorHost);

        if (orderedSeen.Count > MaxSeenKeys)
            orderedSeen = orderedSeen.Skip(orderedSeen.Count - MaxSeenKeys).ToList();
        var nextCursor = FormatCursorMap(cursors);

        if (newItemCount == 0 && mode == JobArrivalMode.OnArrival)
            return ArrivalCheckResult.Silent(now, nextCursor, orderedSeen);

        var body = sb.Length > 0
            ? sb.ToString().TrimEnd()
            : $"Briefing generated at {now:yyyy-MM-dd HH:mm} UTC: no unread emails or upcoming calendar events.";

        var clean = AnswerText.Clean(body, held, out _, out _);
        var capped = RunCheckHandler.Cap(clean, JobLimits.MaxCheckOutputChars);
        return ArrivalCheckResult.Found(capped, now, nextCursor, orderedSeen, forceWake: mode == JobArrivalMode.Always);
    }

    private static Dictionary<string, string> ParseCursorMap(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return map;
        foreach (var part in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) map[part[..eq]] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return map;
    }

    private static string? FormatCursorMap(Dictionary<string, string> map) =>
        map.Count == 0 ? null : string.Join('|', map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
}
