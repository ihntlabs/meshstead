using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.MailCalendar;

/// <summary>
/// <c>request_mail_calendar_config</c>: emits an inline encrypted <see cref="MailCalConfigRequest"/> card into a
/// private 1:1 chat thread so the user can enter their personal mail/calendar app password or credentials directly
/// into Meshstead's sealed <c>MailCalAccountStore</c> — NEVER passing secrets through chat transcripts or LLM context.
/// Strictly requires: private 1:1 room + <see cref="Initiators.BySpeaker"/> + sole audience == speaker.
/// </summary>
public sealed class RequestMailCalConfigTool : ITool
{
    public const string Name = MailCalConfigTools.RequestConfig;
    public const string PresetOverrideRefusal = "Custom endpoints cannot override a pinned hosted preset. Omit custom endpoints or use preset \"custom\".";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string Schema = """
        {
          "type": "object",
          "required": ["target"],
          "properties": {
            "target": {
              "type": "string",
              "enum": ["fastmail", "imap_smtp", "caldav"],
              "description": "What to connect: \"fastmail\" (single app password connects Fastmail IMAP/SMTP and optional CalDAV calendar), \"imap_smtp\" (IMAP/SMTP mail), or \"caldav\" (CalDAV calendar)."
            },
            "preset": {
              "type": "string",
              "enum": ["fastmail", "icloud", "custom"],
              "description": "Server preset. Defaults to \"fastmail\" for target=\"fastmail\" and \"custom\" otherwise. Never pass custom endpoints with a pinned preset."
            },
            "label": {
              "type": "string",
              "maxLength": 64,
              "description": "Optional short lowercase account label slug (e.g. \"fastmail\", \"personal\", \"work\")."
            },
            "account_address": {
              "type": "string",
              "maxLength": 254,
              "description": "Optional email address or username hint if the user already mentioned it (never a password)."
            },
            "imap_endpoint": {
              "type": "string",
              "description": "For custom imap_smtp only: IMAP server host:port (e.g. imap.example.com:993)."
            },
            "imap_use_tls": {
              "type": "boolean",
              "description": "For custom imap_smtp only: true for implicit TLS (993), false for STARTTLS (143). Default true."
            },
            "smtp_endpoint": {
              "type": "string",
              "description": "For custom imap_smtp only: optional SMTP server host:port (e.g. smtp.example.com:465)."
            },
            "smtp_use_tls": {
              "type": "boolean",
              "description": "For custom imap_smtp only: true for implicit TLS (465), false for STARTTLS (587). Default true."
            },
            "caldav_url": {
              "type": "string",
              "description": "For custom caldav only: CalDAV server origin (e.g. https://caldav.example.com)."
            },
            "mail_access_mode": {
              "type": "string",
              "enum": ["full", "draft_only", "read_only"],
              "description": "Default mail permission pre-selected on the card (default \"full\")."
            },
            "description": {
              "type": "string",
              "maxLength": 200,
              "description": "Optional short note shown on the card explaining what will be connected."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Present an inline encrypted Mail & Calendar setup card in a private 1:1 chat so the user can connect their personal Fastmail, iCloud, IMAP/SMTP, or CalDAV account directly without pasting passwords or app passwords into chat.",
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(20),
        Group: ToolGroups.Mail);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await ValidateAndBuildAsync(call.ArgumentsJson, ctx, services, ct);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Scope.Person(ctx.Speaker));
        var (request, error) = await ValidateAndBuildAsync(call.ArgumentsJson, ctx, services, ct);
        if (error is not null || request is null)
            return ToolResult.Fail(error ?? "Could not create mail/calendar configuration request.", vis);

        var db = services.GetRequiredService<IDocumentStore>();
        var notice = new MailCalConfigRequestCreated(request.Id, request.ThreadId);

        var committed = false;
        if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
        {
            await using var outboxScope = scopeFactory.CreateAsyncScope();
            if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
            {
                await using var session = db.LightweightSession();
                outbox.Enroll(session);
                MailCalConfigRequestStore.StageInsert(session, request);
                await outbox.PublishAsync(notice);
                await session.SaveChangesAsync(ct);
                committed = true;
            }
        }
        if (!committed)
        {
            await using var session = db.LightweightSession();
            MailCalConfigRequestStore.StageInsert(session, request);
            await session.SaveChangesAsync(ct);
            if (services.GetService<IMessageBus>() is { } bus)
                await bus.PublishAsync(notice);
        }

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            mail_cal_config_request_id = request.Id,
            target = MailCalConfigRequestRules.ToWireTarget(request.Target),
            preset = request.PresetId,
            title = request.Title,
            is_pinned_preset = request.IsPinnedPreset,
            status = MailCalConfigRequestRules.ToWireStatus(request.Status),
            message = "Inline encrypted Mail & Calendar card shown to the user. The inline card tests the connection live before saving and automatically posts a secret-free confirmation back into this thread once submitted. Do not ask the user to paste passwords or app passwords into chat.",
        }, JsonOptions), vis);
    }

    private static async Task<(MailCalConfigRequest? Request, string? Error)> ValidateAndBuildAsync(
        string rawJson,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        // Strict Wall 1: interactive turn initiated solely by the speaker (NEVER jobs, webhooks, board cards, subagents, or other people).
        if (!Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker))
            return (null, "Inline mail/calendar setup cards can only be shown during an interactive turn initiated by the speaking user, never from jobs, webhooks, or subagents.");

        // Strict Wall 2: private 1:1 room with sole audience == speaker ONLY (NEVER shared rooms).
        if (ctx.Room.Value != Room.PrivateRoomId(ctx.Speaker, ctx.Agent)
            || ctx.Audience.Count != 1
            || !ctx.Audience.Contains(ctx.Speaker))
        {
            return (null, "Inline mail/calendar setup cards can only be presented in a private 1:1 chat, never in shared rooms.");
        }

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();
        var person = await q.LoadAsync<Person>(ctx.Speaker.Value, ct);
        if (person is null || person.OrgId != ctx.Org.Value || person.DisabledAt is not null)
            return (null, "Only an active organization member can open an inline mail/calendar setup card.");

        if (!MailCalToolSupport.TryParseObject(rawJson, out var root))
            return (null, "Arguments must be a JSON object.");

        // Refuse ANY LLM-supplied secret parameter.
        foreach (var prop in root.EnumerateObject())
        {
            if (MailCalConfigRequestRules.ForbiddenSecretKeys.Contains(prop.Name))
                return (null, $"Never pass raw secret parameter \"{prop.Name}\" to {Name}. The user will enter credentials directly in the encrypted browser card.");
        }

        var rawTarget = MailCalToolSupport.OptionalString(root, "target", out var targetInvalid);
        if (targetInvalid || !MailCalConfigRequestRules.TryParseTarget(rawTarget, out var target))
            return (null, "Parameter \"target\" must be one of: fastmail, imap_smtp, caldav.");

        var rawPreset = MailCalToolSupport.OptionalString(root, "preset", out var presetInvalid);
        if (presetInvalid)
            return (null, "Parameter \"preset\" must be a string.");

        var rawLabel = MailCalToolSupport.OptionalString(root, "label", out var labelInvalid);
        if (labelInvalid)
            return (null, "Parameter \"label\" must be a string.");

        var rawAddress = MailCalToolSupport.OptionalString(root, "account_address", out var addrInvalid);
        if (addrInvalid)
            return (null, "Parameter \"account_address\" must be a string.");
        if (!MailCalConfigRequestRules.TryNormalizeSuggestedAddress(rawAddress, out var suggestedAddress, out var addrErr))
            return (null, addrErr);

        var rawDesc = MailCalToolSupport.OptionalString(root, "description", out var descInvalid);
        if (descInvalid)
            return (null, "Parameter \"description\" must be a string.");
        if (!MailCalConfigRequestRules.TryNormalizeDescription(rawDesc, out var description, out var descErr))
            return (null, descErr);

        var rawImap = MailCalToolSupport.OptionalString(root, "imap_endpoint", out var imapInvalid);
        if (imapInvalid) return (null, "Parameter \"imap_endpoint\" must be a string.");

        var rawSmtp = MailCalToolSupport.OptionalString(root, "smtp_endpoint", out var smtpInvalid);
        if (smtpInvalid) return (null, "Parameter \"smtp_endpoint\" must be a string.");

        var rawCalDav = MailCalToolSupport.OptionalString(root, "caldav_url", out var calDavInvalid);
        if (calDavInvalid) return (null, "Parameter \"caldav_url\" must be a string.");

        if (!TryGetOptionalBool(root, "imap_use_tls", out var imapUseTlsOpt, out var imapTlsErr))
            return (null, imapTlsErr);
        if (!TryGetOptionalBool(root, "smtp_use_tls", out var smtpUseTlsOpt, out var smtpTlsErr))
            return (null, smtpTlsErr);

        var rawAccessMode = MailCalToolSupport.OptionalString(root, "mail_access_mode", out var modeInvalid);
        if (modeInvalid) return (null, "Parameter \"mail_access_mode\" must be a string.");
        var defaultAccessMode = MailAccessMode.Full;
        if (!string.IsNullOrWhiteSpace(rawAccessMode) && !MailCalRules.TryParseAccessMode(rawAccessMode, out defaultAccessMode))
            return (null, "Parameter \"mail_access_mode\" must be one of: full, draft_only, read_only.");

        var configStore = services.GetRequiredService<MailCalConfigRequestStore>();
        var pendingCount = await configStore.CountPendingForThreadAsync(ctx.Thread.Value, ct);
        if (pendingCount >= MailCalConfigRequestRules.MaxPendingPerThread)
            return (null, $"This thread already has {MailCalConfigRequestRules.MaxPendingPerThread} pending mail/calendar setup cards. Submit or cancel an existing card first.");

        string presetId;
        bool isPinnedPreset;
        string? imapEndpoint = null;
        var imapUseTls = true;
        string? smtpEndpoint = null;
        var smtpUseTls = true;
        string? calDavUrl = null;
        var offerCalDav = false;
        string fallbackLabel;

        if (target == MailCalConfigTarget.Fastmail)
        {
            if (!string.IsNullOrWhiteSpace(rawPreset) && !string.Equals(rawPreset, MailCalPresets.Fastmail.Id, StringComparison.OrdinalIgnoreCase))
                return (null, "Target \"fastmail\" only supports preset \"fastmail\".");

            var preset = MailCalPresets.Fastmail;
            if (!MailCalPresets.MatchesImapEndpoint(preset, rawImap, imapUseTlsOpt)
                || !MailCalPresets.MatchesSmtpEndpoint(preset, rawSmtp, smtpUseTlsOpt)
                || !MailCalPresets.MatchesCalDavUrl(preset, rawCalDav))
            {
                return (null, PresetOverrideRefusal);
            }

            presetId = preset.Id;
            isPinnedPreset = true;
            imapEndpoint = preset.ImapEndpoint;
            imapUseTls = preset.ImapUseTls;
            smtpEndpoint = preset.SmtpEndpoint;
            smtpUseTls = preset.SmtpUseTls;
            calDavUrl = preset.CalDavUrl;
            offerCalDav = true;
            fallbackLabel = preset.DefaultLabel;
        }
        else if (!string.IsNullOrWhiteSpace(rawPreset) && !string.Equals(rawPreset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            if (!MailCalPresets.TryGetPreset(rawPreset, out var preset))
                return (null, "Parameter \"preset\" must be one of: fastmail, icloud, custom.");

            if (!MailCalPresets.MatchesImapEndpoint(preset, rawImap, imapUseTlsOpt)
                || !MailCalPresets.MatchesSmtpEndpoint(preset, rawSmtp, smtpUseTlsOpt)
                || !MailCalPresets.MatchesCalDavUrl(preset, rawCalDav))
            {
                return (null, PresetOverrideRefusal);
            }

            presetId = preset.Id;
            isPinnedPreset = true;
            fallbackLabel = preset.DefaultLabel;

            if (target == MailCalConfigTarget.ImapSmtp)
            {
                imapEndpoint = preset.ImapEndpoint;
                imapUseTls = preset.ImapUseTls;
                smtpEndpoint = preset.SmtpEndpoint;
                smtpUseTls = preset.SmtpUseTls;
            }
            else
            {
                calDavUrl = preset.CalDavUrl;
            }
        }
        else
        {
            presetId = "custom";
            isPinnedPreset = false;
            fallbackLabel = target == MailCalConfigTarget.CalDav ? "calendar" : "personal";
            var destinations = services.GetRequiredService<InternalDestinations>();
            var resolver = services.GetRequiredService<IHostResolver>();
            var floor = services.GetRequiredService<GuardFloor>();
            var callerIsAdmin = person.Role == OrgRole.Admin;

            if (target == MailCalConfigTarget.ImapSmtp)
            {
                imapUseTls = imapUseTlsOpt ?? true;
                smtpUseTls = smtpUseTlsOpt ?? true;

                if (!string.IsNullOrWhiteSpace(rawImap))
                {
                    var check = await MailCalEndpointGuard.ValidateCustomHostPortAsync(
                        rawImap, imapUseTls ? 993 : 143, ctx.Org, callerIsAdmin, destinations, resolver, floor, ct);
                    if (!check.Allowed)
                        return (null, check.Error ?? "Invalid IMAP endpoint.");
                    imapEndpoint = check.Canonical;
                }

                if (!string.IsNullOrWhiteSpace(rawSmtp))
                {
                    var check = await MailCalEndpointGuard.ValidateCustomHostPortAsync(
                        rawSmtp, smtpUseTls ? 465 : 587, ctx.Org, callerIsAdmin, destinations, resolver, floor, ct);
                    if (!check.Allowed)
                        return (null, check.Error ?? "Invalid SMTP endpoint.");
                    smtpEndpoint = check.Canonical;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(rawCalDav))
                {
                    var check = await MailCalEndpointGuard.ValidateCustomCalDavUrlAsync(
                        rawCalDav, ctx.Org, callerIsAdmin, destinations, resolver, floor, ct);
                    if (!check.Allowed)
                        return (null, check.Error ?? "Invalid CalDAV URL.");
                    calDavUrl = check.Canonical;
                }
            }
        }

        string normalizedLabel;
        if (!string.IsNullOrWhiteSpace(rawLabel))
        {
            if (!MailCalRules.TryNormalizeLabel(rawLabel, out normalizedLabel, out var labelErr))
                return (null, labelErr ?? "Invalid account label.");
        }
        else
        {
            normalizedLabel = fallbackLabel;
        }

        var clock = services.GetRequiredService<TimeProvider>();
        var request = new MailCalConfigRequest
        {
            Id = Guid.NewGuid(),
            OrgId = ctx.Org.Value,
            RoomId = ctx.Room.Value,
            ThreadId = ctx.Thread.Value,
            TurnId = ctx.Turn.Value,
            Agent = ctx.Agent.Value,
            TargetPersonId = ctx.Speaker.Value,
            Audience = [ctx.Speaker.Value],
            Target = target,
            Title = MailCalConfigRequestRules.BuildServerTitle(target, presetId, imapEndpoint, calDavUrl),
            Description = description,
            PresetId = presetId,
            IsPinnedPreset = isPinnedPreset,
            DefaultLabel = normalizedLabel,
            SuggestedAddress = suggestedAddress,
            ImapEndpoint = imapEndpoint,
            ImapUseTls = imapUseTls,
            SmtpEndpoint = smtpEndpoint,
            SmtpUseTls = smtpUseTls,
            CalDavUrl = calDavUrl,
            OfferCalDav = offerCalDav,
            DefaultAccessMode = defaultAccessMode,
            Status = MailCalConfigRequestStatus.Pending,
            CreatedAt = clock.GetUtcNow(),
        };

        return (request, null);
    }

    private static bool TryGetOptionalBool(JsonElement root, string name, out bool? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }
        error = $"Parameter \"{name}\" must be a boolean.";
        return false;
    }
}
