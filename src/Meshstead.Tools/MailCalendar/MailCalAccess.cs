using Meshstead.Connections;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.MailCalendar;

/// <summary>
/// Scoped accessor that resolves a speaker's own <see cref="MailCalAccount"/> and opens a provider session strictly inside
/// their own private chat or their own scheduled job run (<see cref="IsOwnPrivateTurn"/>). Fails closed everywhere else.
/// </summary>
public sealed class MailCalAccess(
    ToolCallScope call,
    MailCalAccountStore store,
    MailCalProviderFactory factory,
    IEnumerable<IKnownSecrets> secrets)
{
    public sealed record OpenedAccount(
        MailCalAccount Account,
        MailCalProviderFactory.ProviderSession Session) : IDisposable
    {
        public void Dispose() => Session.Dispose();
    }

    public static bool IsOwnPrivateTurn(TurnContext ctx) =>
        ctx.Audience.Count == 1
        && ctx.Audience.Contains(ctx.Speaker)
        && ctx.InitiatedBy is [var only]
        && (only == Initiators.Person(ctx.Speaker) || only.Kind == InitiatorKind.Job);

    public async Task<(IReadOnlyList<MailCalAccount>? Accounts, string? Refusal)> ListForSpeakerAsync(CancellationToken ct)
    {
        if (call.Context is not { } ctx || !IsOwnPrivateTurn(ctx))
            return (null, "I can only access your mail and calendar accounts in your private chat with me.");

        var list = await store.ListAsync(ctx.Org, ctx.Speaker, ct);
        return (list, null);
    }

    public async Task<(MailCalAccount? Account, string? Refusal)> ResolveAccountForSpeakerAsync(
        string? selector,
        bool needMail,
        bool needCalendar,
        CancellationToken ct)
    {
        if (call.Context is not { } ctx || !IsOwnPrivateTurn(ctx))
            return (null, "I can only access your mail and calendar accounts in your private chat with me.");

        return await store.ResolveAsync(ctx.Org, ctx.Speaker, selector, needMail, needCalendar, ct);
    }

    public async Task<(OpenedAccount? Opened, string? Refusal)> OpenForSpeakerAsync(
        string? selector,
        bool needMail,
        bool needCalendar,
        CancellationToken ct)
    {
        var (account, refusal) = await ResolveAccountForSpeakerAsync(selector, needMail, needCalendar, ct);
        if (account is null) return (null, refusal);

        var secret = await store.OpenSecretAsync(account, ct);
        if (secret is null)
            return (null, $"Your '{account.Label}' credentials can't be read anymore. Reconnect it in Settings > Mail & Calendar.");

        var session = await factory.OpenAsync(account, secret, ct);
        return (new OpenedAccount(account, session), null);
    }

    public async Task<string> CleanAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var held = new List<string>();
        foreach (var src in secrets)
        {
            var list = await src.ListAsync(ct);
            held.AddRange(src.ForContent(list));
        }
        return held.Count == 0 ? text : AnswerText.Clean(text, HeldSecrets.Of(held), out _, out _);
    }
}

internal static class MailCalToolSupport
{
    public static Visibility PersonVisibility(TurnContext ctx) => Visibility.Of(Scope.Person(ctx.Speaker));

    public static bool TryParseObject(string json, out System.Text.Json.JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public static string? OptionalString(System.Text.Json.JsonElement root, string name, out bool invalid)
    {
        invalid = false;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == System.Text.Json.JsonValueKind.Null) return null;
        if (el.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            invalid = true;
            return null;
        }
        var s = el.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static IReadOnlyList<string>? OptionalStringArray(System.Text.Json.JsonElement root, string name, out bool invalid)
    {
        invalid = false;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == System.Text.Json.JsonValueKind.Null) return null;
        if (el.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var single = el.GetString()?.Trim();
            return string.IsNullOrEmpty(single) ? [] : [single];
        }
        if (el.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            invalid = true;
            return null;
        }
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                invalid = true;
                return null;
            }
            var s = item.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s)) list.Add(s);
        }
        return list;
    }

    public static async Task<ToolResult> RunSafeAsync(
        Func<Task<string>> action,
        MailCalAccess access,
        Visibility vis,
        CancellationToken ct)
    {
        try
        {
            var raw = await action();
            var clean = await access.CleanAsync(raw, ct);
            return ToolResult.Ok(clean, vis);
        }
        catch (MailCalProviderException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }
        catch (FetchRefusedException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }
        catch (ConnectionNotAllowedException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }
        catch (ConnectionFailedException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.IO.IOException or System.Net.Sockets.SocketException)
        {
            return ToolResult.Fail("Could not complete the mail/calendar request right now.", vis);
        }
    }
}
