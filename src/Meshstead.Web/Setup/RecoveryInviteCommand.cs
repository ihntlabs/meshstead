using System.Globalization;
using JasperFx.CommandLine;
using Marten;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Setup;

public sealed class RecoveryInviteInput
{
    [JasperFx.CommandLine.Description("Person ID, sign-in name, or exact display name")]
    public string Target { get; set; } = "";
}

/// <summary>
/// <c>dotnet Meshstead.Web.dll recovery-invite &lt;target&gt;</c>: issues a 1-hour single-use recovery invite
/// for an active person so an operator with host access can recover an account (even under SSO-only).
/// </summary>
[JasperFx.CommandLine.Description("Issue a 1-hour recovery invite link for a person", Name = "recovery-invite")]
public sealed class RecoveryInviteCommand : JasperFxAsyncCommand<RecoveryInviteInput>
{
    [InjectService]
    public IServiceProvider Services { get; set; } = null!;

    [InjectService]
    public IConfiguration Configuration { get; set; } = null!;

    [IgnoreOnCommandLine]
    public TextWriter Output { get; set; } = Console.Out;

    public override async Task<bool> Execute(RecoveryInviteInput input)
    {
        var target = input.Target?.Trim() ?? "";
        if (target.Length == 0)
        {
            Output.WriteLine("Specify a Person ID, sign-in name, or exact display name.");
            return false;
        }

        PublicUrl publicUrl;
        try
        {
            publicUrl = PublicUrl.Read(Configuration);
        }
        catch (InvalidOperationException e)
        {
            Output.WriteLine(e.Message);
            return false;
        }

        await using var scope = Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();

        Person? person = null;
        await using (var q = store.QuerySession())
        {
            if (Guid.TryParse(target, out var personId))
            {
                person = await q.LoadAsync<Person>(personId, CancellationToken.None);
            }

            if (person is null)
            {
                var login = await users.FindByNameAsync(SignInRules.Normalize(target));
                if (login is not null)
                    person = await q.LoadAsync<Person>(login.PersonId, CancellationToken.None);
            }

            if (person is null)
            {
                var matches = await q.Query<Person>()
                    .Where(p => p.DisplayName.Equals(target, StringComparison.OrdinalIgnoreCase))
                    .ToListAsync(CancellationToken.None);
                if (matches.Count > 1)
                {
                    Output.WriteLine($"Multiple people match \"{target}\"; specify their Person ID or sign-in name instead.");
                    return false;
                }
                if (matches.Count == 1)
                    person = matches[0];
            }
        }

        if (person is null)
        {
            Output.WriteLine($"No person found matching \"{target}\".");
            return false;
        }

        if (person.ErasedAt is not null)
        {
            Output.WriteLine("This account has been erased and cannot be recovered.");
            return false;
        }

        if (person.DisabledAt is not null)
        {
            Output.WriteLine("This account is deactivated; reactivate it in Admin first.");
            return false;
        }

        var now = clock.GetUtcNow();
        var (invite, inviteCode) = Invite.Issue(person.Id, now, isRecovery: true);
        await using (var s = store.LightweightSession())
        {
            s.DeleteWhere<Invite>(i => i.PersonId == person.Id && i.UsedAt == null);
            s.Insert(invite);
            s.Insert(OrgAudit.Of(person.OrgId, OrgAuditKind.RecoveryInviteIssued, Guid.Empty, now, subject: person.Id));
            await s.SaveChangesAsync(CancellationToken.None);
        }

        var baseUrl = publicUrl.Value.ToString().TrimEnd('/');
        Output.WriteLine($"{baseUrl}/register?code={Uri.EscapeDataString(inviteCode)}");
        Output.WriteLine($"Expires in 1 hour ({invite.ExpiresAt.ToString("O", CultureInfo.InvariantCulture)}).");
        Output.WriteLine("Note: under SSO-only this is a single local sign-in; disable SSO-only or link SSO before signing out.");
        return true;
    }
}
