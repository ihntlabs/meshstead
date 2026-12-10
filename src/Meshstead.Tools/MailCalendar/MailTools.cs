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
        "List connected mail and calendar accounts usable in this conversation (label, scope, protocol, capabilities).",
        """{"type":"object","properties":{},"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(15),
        Group: ToolGroups.Mail);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        var access = services.GetRequiredService<MailCalAccess>();
        var (accounts, refusal) = await access.ListForSpeakerAsync(ct);
        if (accounts is null) return ToolResult.Fail(refusal!, vis);
        if (accounts.Count == 0)
            return ToolResult.Ok("No mail or calendar accounts are connected yet. Connect one in Settings > Mail & Calendar.", vis);

        var isPrivate = MailCalAccess.IsOwnPrivateTurn(ctx);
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
            if (a.SupportsMail && a.MailAccessMode == MailAccessMode.ReadOnly)
                caps += " (read-only)";
            else if (a.SupportsMail && a.MailAccessMode == MailAccessMode.DraftOnly)
                caps += " (draft-only)";
            var scopeTag = MailCalRules.ScopeTag(a);
            if (!isPrivate && a.Scope == MailCalAccountScope.Personal)
            {
                sb.AppendLine($"- {MailCalRules.QualifiedLabel(a)} ({a.Kind}, personal — requires your approval, capabilities: {caps}) [id: {a.Id}]");
            }
            else
            {
                sb.AppendLine($"- {MailCalRules.QualifiedLabel(a)} ({a.Kind}, {scopeTag}, {a.AccountAddress}, capabilities: {caps}) [id: {a.Id}]");
            }
        }
        return ToolResult.Ok(sb.ToString().TrimEnd(), vis);
    }
}

public sealed class MailSearchTool : ITool
{
    public const string Name = "mail_search";

    public ToolDefinition Definition { get; } = new(
        Name,
        "List or search emails in an eligible mail account (personal, org, or agent).",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'work' or 'personal:work') or id."},"folder":{"type":"string","description":"Optional folder/mailbox name such as INBOX, Sent, or Drafts."},"query":{"type":"string","description":"Optional free-text search query."},"from":{"type":"string","description":"Optional sender filter."},"subject":{"type":"string","description":"Optional subject filter."},"unread_only":{"type":"boolean","description":"Only return unread messages."},"since":{"type":"string","description":"Optional ISO-8601 start date/time filter."},"before":{"type":"string","description":"Optional ISO-8601 end date/time filter."},"limit":{"type":"integer","minimum":1,"maximum":50,"description":"Max messages to return (1-50, default 20)."}},"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Mail);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseSearch(call.ArgumentsJson, out var accountSel, out var folder, out var searchQuery, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        if (!MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, account))
            return null;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(folder)) parts.Add($"folder \"{folder}\"");
        if (!string.IsNullOrWhiteSpace(searchQuery.From)) parts.Add($"from \"{searchQuery.From}\"");
        if (!string.IsNullOrWhiteSpace(searchQuery.Subject)) parts.Add($"subject \"{searchQuery.Subject}\"");
        if (!string.IsNullOrWhiteSpace(searchQuery.Query)) parts.Add($"query \"{searchQuery.Query}\"");
        if (searchQuery.UnreadOnly == true) parts.Add("unread only");
        var filterDesc = parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
        return new ApprovalNeed(
            $"Search emails in {MailCalToolSupport.AccountDescriptor(ctx, account)}{filterDesc} for this shared room",
            Scope.Person(ctx.Speaker));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        if (!TryParseSearch(call.ArgumentsJson, out var accountSel, out _, out var searchQuery, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var items = await opened.Session.Mail!.ListMessagesAsync(searchQuery, ct);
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

    private static bool TryParseSearch(
        string json,
        out string? accountSel,
        out string? folder,
        out MailSearchQuery searchQuery,
        out string? error)
    {
        accountSel = null;
        folder = null;
        searchQuery = null!;
        error = null;

        if (!MailCalToolSupport.TryParseObject(json, out var root))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }

        accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        folder = MailCalToolSupport.OptionalString(root, "folder", out var badFld);
        var query = MailCalToolSupport.OptionalString(root, "query", out var badQ);
        var from = MailCalToolSupport.OptionalString(root, "from", out var badFrom);
        var subject = MailCalToolSupport.OptionalString(root, "subject", out var badSub);
        var sinceRaw = MailCalToolSupport.OptionalString(root, "since", out var badSince);
        var beforeRaw = MailCalToolSupport.OptionalString(root, "before", out var badBefore);
        if (badAcc || badFld || badQ || badFrom || badSub || badSince || badBefore)
        {
            error = "String parameters must be text.";
            return false;
        }

        bool? unreadOnly = null;
        if (root.TryGetProperty("unread_only", out var uEl) && uEl.ValueKind != JsonValueKind.Null)
        {
            if (uEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"unread_only\" must be a boolean.";
                return false;
            }
            unreadOnly = uEl.GetBoolean();
        }

        var limit = 20;
        if (root.TryGetProperty("limit", out var limEl) && limEl.ValueKind != JsonValueKind.Null)
        {
            if (!limEl.TryGetInt32(out limit) || limit is < 1 or > 50)
            {
                error = "\"limit\" must be an integer between 1 and 50.";
                return false;
            }
        }

        DateTimeOffset? since = null;
        if (sinceRaw is not null)
        {
            if (!DateTimeOffset.TryParse(sinceRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                error = "\"since\" must be a valid ISO-8601 date/time.";
                return false;
            }
            since = dt;
        }
        DateTimeOffset? before = null;
        if (beforeRaw is not null)
        {
            if (!DateTimeOffset.TryParse(beforeRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                error = "\"before\" must be a valid ISO-8601 date/time.";
                return false;
            }
            before = dt;
        }

        searchQuery = new MailSearchQuery(folder, query, from, subject, unreadOnly, since, before, limit);
        return true;
    }
}

public sealed class MailReadTool : ITool
{
    public const string Name = "mail_read";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read the full headers, body, and attachment metadata of a specific email message by its message_id.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'work' or 'personal:work') or id."},"message_id":{"type":"string","description":"The message id (or IMAP UID) from mail_search."},"folder":{"type":"string","description":"Optional folder name (needed for IMAP folders other than INBOX)."}},"required":["message_id"],"additionalProperties":false}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Mail);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryParseRead(call.ArgumentsJson, out var accountSel, out var messageId, out _, out var err))
            return ApprovalNeed.Fails(err!);

        var access = services.GetRequiredService<MailCalAccess>();
        var (account, refusal) = await access.ResolveAccountForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (account is null) return ApprovalNeed.Fails(refusal!);

        if (!MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, account))
            return null;

        return new ApprovalNeed(
            $"Read email [{messageId}] from {MailCalToolSupport.AccountDescriptor(ctx, account)} in this shared room",
            Scope.Person(ctx.Speaker));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        if (!TryParseRead(call.ArgumentsJson, out var accountSel, out var messageId, out var folder, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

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

    private static bool TryParseRead(string json, out string? accountSel, out string messageId, out string? folder, out string? error)
    {
        accountSel = null;
        messageId = "";
        folder = null;
        error = null;
        if (!MailCalToolSupport.TryParseObject(json, out var root))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }
        accountSel = MailCalToolSupport.OptionalString(root, "account", out var badAcc);
        var id = MailCalToolSupport.OptionalString(root, "message_id", out var badId);
        folder = MailCalToolSupport.OptionalString(root, "folder", out var badFld);
        if (badAcc || badId || badFld || string.IsNullOrWhiteSpace(id))
        {
            error = "\"message_id\" is required.";
            return false;
        }
        messageId = id;
        return true;
    }
}

public sealed class MailDraftTool : ITool
{
    public const string Name = "mail_draft";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create an email draft in an eligible mail account. Requires approval.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'work' or 'personal:work') or id."},"to":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Recipient email addresses."},"cc":{"type":"array","items":{"type":"string"},"description":"Optional CC recipient email addresses."},"subject":{"type":"string","maxLength":500,"description":"Email subject."},"body":{"type":"string","maxLength":50000,"description":"Plain text email body."},"in_reply_to":{"type":"string","description":"Optional Message-ID or thread id being replied to."}},"required":["to","subject","body"],"additionalProperties":false}""",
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
        if (account.MailAccessMode == MailAccessMode.ReadOnly)
            return ApprovalNeed.Fails($"'{account.Label}' is set to read-only mail mode, so drafts cannot be created.");

        var ccNote = req.Cc is { Count: > 0 } ? $" (cc: {string.Join(", ", req.Cc)})" : "";
        var target = MailCalToolSupport.WriteApprovalScope(ctx, account);
        var reason = $"Save draft in {MailCalToolSupport.AccountDescriptor(ctx, account)} to {string.Join(", ", req.To)}{ccNote}: \"{req.Subject}\"";
        if (!MailCalToolSupport.AllowsWidening(ctx, account))
            return new ApprovalNeed(reason, target);

        return new ApprovalNeed(reason, target)
        {
            TurnKey = $"{account.Id:N}:mail_draft",
            TurnLabel = $"Save drafts in '{account.Label}' for this reply",
            StandingKey = $"{account.Id:N}:mail_draft",
            StandingLabel = $"Always allow saving drafts in '{account.Label}'",
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        if (!TryParseDraft(call.ArgumentsJson, out var req, out var accountSel, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (opened.Account.MailAccessMode == MailAccessMode.ReadOnly)
                return ToolResult.Fail($"'{opened.Account.Label}' is set to read-only mail mode, so drafts cannot be created.", vis);
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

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
        "Send an email from an eligible mail account. Always requires explicit per-message approval.",
        """{"type":"object","properties":{"account":{"type":"string","description":"Optional account label (e.g. 'work' or 'personal:work') or id."},"to":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Recipient email addresses."},"cc":{"type":"array","items":{"type":"string"},"description":"Optional CC recipient email addresses."},"subject":{"type":"string","maxLength":500,"description":"Email subject."},"body":{"type":"string","maxLength":50000,"description":"Plain text email body."},"in_reply_to":{"type":"string","description":"Optional Message-ID being replied to."}},"required":["to","subject","body"],"additionalProperties":false}""",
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
        if (account.MailAccessMode == MailAccessMode.ReadOnly)
            return ApprovalNeed.Fails($"'{account.Label}' is set to read-only mail mode, so emails cannot be sent.");
        if (account.MailAccessMode == MailAccessMode.DraftOnly)
            return ApprovalNeed.Fails($"'{account.Label}' is set to draft-only mail mode. Use mail_draft instead.");

        var ccNote = req.Cc is { Count: > 0 } ? $" (cc: {string.Join(", ", req.Cc)})" : "";
        // No TurnKey or StandingKey: every outbound email requires explicit human approval.
        return new ApprovalNeed(
            $"Send email from {MailCalToolSupport.AccountDescriptor(ctx, account)} to {string.Join(", ", req.To)}{ccNote} — Subject: \"{req.Subject}\"",
            MailCalToolSupport.WriteApprovalScope(ctx, account));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = MailCalToolSupport.VisibilityFor(ctx);
        if (!MailDraftTool.TryParseDraft(call.ArgumentsJson, out var req, out var accountSel, out var err))
            return ToolResult.Fail(err!, vis);

        var access = services.GetRequiredService<MailCalAccess>();
        var (opened, refusal) = await access.OpenForSpeakerAsync(accountSel, needMail: true, needCalendar: false, ct);
        if (opened is null) return ToolResult.Fail(refusal!, vis);

        using (opened)
        {
            if (opened.Account.MailAccessMode == MailAccessMode.ReadOnly)
                return ToolResult.Fail($"'{opened.Account.Label}' is set to read-only mail mode, so emails cannot be sent.", vis);
            if (opened.Account.MailAccessMode == MailAccessMode.DraftOnly)
                return ToolResult.Fail($"'{opened.Account.Label}' is set to draft-only mail mode. Use mail_draft instead.", vis);
            if (MailCalToolSupport.NeedsSharedRoomPersonalApproval(ctx, opened.Account) && !access.IsApproved)
                return ToolResult.Fail("Accessing your personal account in a shared room requires your explicit approval.", vis);

            return await MailCalToolSupport.RunSafeAsync(async () =>
            {
                var res = await opened.Session.Mail!.SendMessageAsync(req, ct);
                return $"Sent email from '{opened.Account.Label}' (id: {res.MessageId}) to {string.Join(", ", req.To)} — Subject: {req.Subject}";
            }, access, vis, ct);
        }
    }
}
