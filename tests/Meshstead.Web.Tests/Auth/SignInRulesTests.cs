using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Meshstead.Web.Tests.Auth;

[Collection("meshstead")]
public class SignInRulesTests(MeshsteadFixture f)
{
    [Fact]
    public void a_name_is_3_to_32_of_the_alphabet_starting_with_a_letter_or_digit()
    {
        foreach (var ok in new[] { "jeff", "j.j-2_x", "abc", new string('z', 32) })
            SignInRules.NameProblem(ok).ShouldBeNull(ok);
        foreach (var bad in new[] { "ab", new string('a', 33), ".jeff", "jeff!", "jé", "", null, Guid.NewGuid().ToString("N") })
            SignInRules.NameProblem(bad).ShouldBe(SignInRules.NameRuleTitle, bad ?? "null");
    }

    [Fact]
    public void a_password_is_10_to_128_not_common_not_the_name()
    {
        SignInRules.PasswordProblem("123456789", "jeff").ShouldBe(SignInRules.PasswordLengthTitle);
        SignInRules.PasswordProblem(new string('x', 129), "jeff").ShouldBe(SignInRules.PasswordLengthTitle);
        SignInRules.PasswordProblem(new string('x', 128), "jeff").ShouldBeNull();
        SignInRules.PasswordProblem("1234567890", "jeff").ShouldBe(SignInRules.PasswordCommonTitle);
        SignInRules.PasswordProblem("Jeff.J1234", "jeff.j1234").ShouldBe(SignInRules.PasswordIsNameTitle);
        SignInRules.PasswordProblem(new string(' ', 10), "jeff").ShouldBe(SignInRules.PasswordCommonTitle);
        SignInRules.PasswordProblem("correct horse battery", "jeff").ShouldBeNull();
    }

    [Fact]
    public void suggest_makes_a_name_from_a_display_name()
    {
        SignInRules.Suggest("Amanda Johnson").ShouldBe("amanda.johnson");
        SignInRules.Suggest("Gus!").ShouldBe("gus");
        SignInRules.Suggest("Zoë").ShouldBe("zo");
    }

    [Fact]
    public void identity_is_configured_as_the_spec_says()
    {
        var identity = f.Host.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;
        identity.Lockout.MaxFailedAccessAttempts.ShouldBe(5);
        identity.Lockout.DefaultLockoutTimeSpan.ShouldBe(TimeSpan.FromMinutes(15));
        identity.Lockout.AllowedForNewUsers.ShouldBeTrue();
        identity.Password.RequiredLength.ShouldBe(10);
        identity.Password.RequiredUniqueChars.ShouldBe(1);
        identity.Password.RequireDigit.ShouldBeFalse();
        identity.Password.RequireLowercase.ShouldBeFalse();
        identity.Password.RequireUppercase.ShouldBeFalse();
        identity.Password.RequireNonAlphanumeric.ShouldBeFalse();

        f.Host.Services.GetRequiredService<IOptions<SecurityStampValidatorOptions>>().Value
            .ValidationInterval.ShouldBe(TimeSpan.FromMinutes(1));
    }
}
