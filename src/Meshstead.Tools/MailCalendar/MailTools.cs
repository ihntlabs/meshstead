using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.MailCalendar;

public sealed class MailListAccountsTool : ITool
{
    public const string Name = "mail_list_accounts";

    public ToolDefinition Definition { get; } = new(
        Name,
        "List your connected mail and calendar accounts (label, protocol, address, capabilities).",
        """{"type":"object","properties":{},"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(15),
        Group: ToolGroups.Mail);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.PersonVisibility(ctx);
        var access = services.GetRequiredService<MailCalAccess>();
        var (accounts, refusal) = await access.ListForSpeakerAsync(ct);
        if (accounts is null) return ToolResult.Fail(refusal!, vis);
        if (accounts.Count == 0)
            return ToolResult.Ok("No mail or calendar accounts are connected yet. Connect one in Settings > Mail & Calendar.", vis);

        var sb = new StringBuilder();
        foreach (var a in accounts)
        {
            var caps = (a.SupportsMail, a.SupportsCalendar) switch
            {
                (true, true) => "mail, calendar",
                (true, false) => "mail",
                (false, true) => "calendar",
                _ => "none",
            };
            sb.AppendLine($"- {a.Label} ({a.Kind}, {a.AccountAddress}, capabilities: {caps}) [id: {a.Id}]");
        }
        return ToolResult.Ok(sb.ToString().TrimEnd(), vis);
    }
}

public sealed class MailSearchTool : ITool
{
    public const string Name = "mail_search";

    public ToolDefinition Definition { get; } = new(
        Name,
        "List or search emails in your connected mail account (JMAP, IMAP, or Gmail).",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label or id if you have more than one."},"folder":{"type":"string","description":"Optional folder/mailbox name such as INBOX, Sent, or Drafts."},"query":{"type":"string","description":"Optional free-text search query."},"from":{"type":"string","description":"Optional sender filter."},"subject":{"type":"string","description":"Optional subject filter."},"unread_only":{"type":"boolean","description":"Only return unread messages."},"since":{"type":"string","description":"Optional ISO-8601 start date/time filter."},"before":{"type":"string","description":"Optional ISO-8601 end date/time filter."},"limit":{"type":"integer","minimum":1,"maximum":50,"description":"Max messages to return (1-50, default 20)."}},"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Mail);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.PersonVisibility(ctx);
        if (!MailCalToolSupport.TryParseObject(call.ArgumentsJson, out var root))
            return ToolResult.Fail("Arguments must be a JSON object.", vis);

        var accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        var folder = MailCalToolSupport.OptionalString(root, "folder", out var badFld);
        var query = MailCalToolSupport.OptionalString(root, "query", out var badQ);
        var from = MailCalToolSupport.OptionalString(root, "from", out var badFrom);
        var subject = MailCalToolSupport.OptionalString(root, "subject", out var badSub);
        var sinceRaw = MailCalToolSupport.OptionalString(root, "since", out var badSince);
        var beforeRaw = MailCalToolSupport.OptionalString(root, "before", out var badBefore);
        if (badAcc || badFld || badQ || badFrom || badSub || badSince || badBefore)
            return ToolResult.Fail("String parameters must be text.", vis);

        bool? unreadOnly = null;
        if (root.TryGetProperty("unread_only", out var uEl) && uEl.ValueKind != JsonValueKind.Null)
        {
            if (uEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return ToolResult.Fail("\"unread_only\" must be a boolean.", vis);
            unreadOnly = uEl.GetBoolean();
        }

        var limit = 20;
        if (root.TryGetProperty("limit", out var limEl) && limEl.ValueKind != JsonValueKind.Null)
        {
            if (!limEl.TryGetInt32(out limit) || limit is < 1 or > 50)
                return ToolResult.Fail("\"limit\" must be an integer between 1 and 50.", vis);
        }

        DateTimeOffset? since = null;
        if (sinceRaw is not null)
        {
            if (!DateTimeOffset.TryParse(sinceRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                return ToolResult.Fail("\"since\" must be a valid ISO-8601 date/time.", vis);
            since = dt;
        }
        DateTimeOffset? before = null;
        if (beforeRaw is not null)
        {
            if (!DateTimeOffset.TryParse(beforeRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                return ToolResult.Fail("\"before\" must be a valid ISO-8601 date/time.", vis);
            before = dt;
        }

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var items = await opened.Session.Mail!.ListMessagesAsync(
                    new MailSearchQuery(folder, query, from, subject, unreadOnly, since, before, limit), ct);
                if (items.Count == 0)
                    return $"No matching messages found in '{opened.Account.Label}'.";

                var sb = new StringBuilder();
                sb.AppendLine($"Messages in {opened.Account.Label} ({items.Count}):");
                foreach (var m in items)
                {
                    var flags = m.IsRead ? "read" : "UNREAD";
                    if (m.IsFlagged) flags += ", flagged";
                    var date = m.Date?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? "unknown date";
                    sb.AppendLine($"- [{m.Id}] ({flags}) {date} | From: {m.From} | Subject: {m.Subject}");
                    if (!string.IsNullOrWhiteSpace(m.Snippet))
                        sb.AppendLine($"  Preview: {m.Snippet}");
                }
                return sb.ToString().TrimEnd();
            }, access, vis, ct);
        }
    }
}

public sealed class MailReadTool : ITool
{
    public const string Name = "mail_read";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read the full headers, body, and attachment metadata of a specific email message by its message_id.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label or id."},"message_id":{"type":"string","description":"The message id (or IMAP UID) from mail_search."},"folder":{"type":"string","description":"Optional folder name (needed for IMAP folders other than INBOX)."}},"required":["message_id"],"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Mail);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.PersonVisibility(ctx);
        if (!MailCalToolSupport.TryParseObject(call.ArgumentsJson, out var root))
            return ToolResult.Fail("Arguments must be a JSON object.", vis);

        var accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        var messageId = MailCalToolSupport.OptionalString(root, "message_id", out var badId);
        var folder = MailCalToolSupport.OptionalString(root, "folder", out var badFld);
        if (badAcc || badId || badFld || string.IsNullOrWhiteSpace(messageId))
            return ToolResult.Fail("\"message_id\" is required.", vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var msg = await opened.Session.Mail!.ReadMessageAsync(messageId, folder, ct);
                var sb = new StringBuilder();
                sb.AppendLine($"Message ID: {msg.Id}");
                if (!string.IsNullOrEmpty(msg.ThreadId)) sb.AppendLine($"Thread ID: {msg.ThreadId}");
                sb.AppendLine($"Subject: {msg.Subject}");
                sb.AppendLine($"From: {msg.From}");
                if (msg.To.Count > 0) sb.AppendLine($"To: {string.Join(", ", msg.To)}");
                if (msg.Cc.Count > 0) sb.AppendLine($"Cc: {string.Join(", ", msg.Cc)}");
                if (!string.IsNullOrEmpty(msg.ReplyTo)) sb.AppendLine($"Reply-To: {msg.ReplyTo}");
                if (msg.Date is { } d) sb.AppendLine($"Date: {d.ToUniversalTime():yyyy-MM-dd HH:mm:ss 'UTC'}");
                sb.AppendLine($"Flags: {(msg.IsRead ? "read" : "unread")}{(msg.IsFlagged ? ", flagged" : "")}");
                if (msg.Attachments.Count > 0)
                    sb.AppendLine($"Attachments: {string.Join(", ", msg.Attachments.Select(a => $"{a.Filename} ({a.ContentType}, {a.SizeBytes} bytes)"))}");
                sb.AppendLine();
                sb.AppendLine(string.IsNullOrWhiteSpace(msg.BodyText) ? "(empty body)" : msg.BodyText);
                return sb.ToString().TrimEnd();
            }, access, vis, ct);
        }
    }
}

public sealed class MailDraftTool : ITool
{
    public const string Name = "mail_draft";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create an email draft in your connected mail account. Requires your approval.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label or id."},"to":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Recipient email addresses."},"cc":{"type":"array","items":{"type":"string"},"description":"Optional CC recipient email addresses."},"subject":{"type":"string","maxLength":500,"description":"Email subject."},"body":{"type":"string","maxLength":50000,"description":"Plain text email body."},"in_reply_to":{"type":"string","description":"Optional Message-ID or thread id being replied to."}},"required":["to","subject","body"],"additionalProperties":false}""",
        ToolEffect.Write,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Mail);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseDraft(call.ArgumentsJson, out var req, out var accountSel, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        return new ApprovalNeed(
            $"Save draft in '{account.Label}' ({account.AccountAddress}) to {string.Join(", ", req.To)}: \"{req.Subject}\"",
            Scope.Person(ctx.Speaker))
        {
            TurnKey = $"{account.Id:N}:mail_draft",
            TurnLabel = $"Save drafts in '{account.Label}' for this reply",
            StandingKey = $"{account.Id:N}:mail_draft",
            StandingLabel = $"Always allow saving drafts in '{account.Label}'",
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.PersonVisibility(ctx);
        if (!TryParseDraft(call.ArgumentsJson, out var req, out var accountSel, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var res = await opened.Session.Mail!.CreateDraftAsync(req, ct);
                return $"Saved draft in '{opened.Account.Label}' (id: {res.MessageId}) to {string.Join(", ", req.To)} — Subject: {req.Subject}";
            }, access, vis, ct);
        }
    }

    internal static bool TryParseDraft(string json, out MailDraftRequest request, out string? accountSelector, out string? error)
    {
        request = null!;
        accountSelector = null;
        error = null;
        if (!MailCalToolSupport.TryParseObject(json, out var root))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }
        accountSelector = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        var to = MailCalToolSupport.OptionalStringArray(root, "to", out var badTo);
        var cc = MailCalToolSupport.OptionalStringArray(root, "cc", out var badCc);
        var subject = MailCalToolSupport.OptionalString(root, "subject", out var badSub);
        var body = MailCalToolSupport.OptionalString(root, "body", out var badBody);
        var inReplyTo = MailCalToolSupport.OptionalString(root, "in_reply_to", out var badReply);

        if (badAcc || badTo || badCc || badSub || badBody || badReply)
        {
            error = "Invalid field types in mail arguments.";
            return false;
        }
        if (to is null || to.Count == 0)
        {
            error = "At least one recipient in \"to\" is required.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(subject))
        {
            error = "\"subject\" is required.";
            return false;
        }
        if (body is null)
        {
            error = "\"body\" is required.";
            return false;
        }

        request = new MailDraftRequest(to, subject, body, cc, inReplyTo);
        return true;
    }
}

public sealed class MailSendTool : ITool
{
    public const string Name = "mail_send";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Send an email from your connected mail account. Always requires explicit per-message approval.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label or id."},"to":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Recipient email addresses."},"cc":{"type":"array","items":{"type":"string"},"description":"Optional CC recipient email addresses."},"subject":{"type":"string","maxLength":500,"description":"Email subject."},"body":{"type":"string","maxLength":50000,"description":"Plain text email body."},"in_reply_to":{"type":"string","description":"Optional Message-ID being replied to."}},"required":["to","subject","body"],"additionalProperties":false}""",
        ToolEffect.Write,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Mail);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!MailDraftTool.TryParseDraft(call.ArgumentsJson, out var req, out var accountSel, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        var ccNote = req.Cc is { Count: > 0 } ? $" (cc: {string.Join(", ", req.Cc)})" : "";
        // No TurnKey or StandingKey: every outbound email requires explicit human approval.
        return new ApprovalNeed(
            $"Send email from '{account.Label}' ({account.AccountAddress}) to {string.Join(", ", req.To)}{ccNote} — Subject: \"{req.Subject}\"",
            Scope.Person(ctx.Speaker));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.PersonVisibility(ctx);
        if (!MailDraftTool.TryParseDraft(call.ArgumentsJson, out var req, out var accountSel, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var res = await opened.Session.Mail!.SendMessageAsync(req, ct);
                return $"Sent email from '{opened.Account.Label}' (id: {res.MessageId}) to {string.Join(", ", req.To)} — Subject: {req.Subject}";
            }, access, vis, ct);
        }
    }
}
