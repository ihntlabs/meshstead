using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;

namespace Meshstead.Core.Tests.Secrets;

public class UserSecretRulesTests
{
    [Theory]
    [InlineData("paperless_token", "PAPERLESS_TOKEN")]
    [InlineData("  Api_Key_2  ", "API_KEY_2")]
    [InlineData("proxmox", "PROXMOX")]
    public void valid_names_are_uppercased_and_accepted(string raw, string expected)
    {
        UserSecretRules.TryNormalizeName(raw, out var normalized, out var error).ShouldBeTrue(error);
        normalized.ShouldBe(expected);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("A")]
    [InlineData("1BAD")]
    [InlineData("BAD-NAME")]
    [InlineData("PATH")]
    [InlineData("HOME")]
    [InlineData("http_proxy")]
    [InlineData("GIT_ASKPASS")]
    [InlineData("MESHSTEAD_TOKEN")]
    [InlineData("LD_PRELOAD")]
    [InlineData("PYTHONPATH")]
    public void invalid_or_reserved_names_are_rejected(string raw)
    {
        UserSecretRules.TryNormalizeName(raw, out var normalized, out var error).ShouldBeFalse();
        normalized.ShouldBeNull();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void token_and_login_expand_to_expected_env_vars()
    {
        var token = new UserSecret { Name = "PROXMOX_TOKEN", Kind = UserSecretKind.Token };
        UserSecretRules.EnvVarsFor(token.Name, token.Kind).ShouldBe(["PROXMOX_TOKEN"]);
        UserSecretRules.BuildEnvironment(token, "tok-123").ShouldBe([("PROXMOX_TOKEN", "tok-123")]);

        var login = new UserSecret { Name = "NAS_LOGIN", Kind = UserSecretKind.Login, Username = "admin" };
        UserSecretRules.EnvVarsFor(login.Name, login.Kind).ShouldBe(["NAS_LOGIN_USERNAME", "NAS_LOGIN_PASSWORD"]);
        UserSecretRules.BuildEnvironment(login, "pw-456")
            .ShouldBe([("NAS_LOGIN_USERNAME", "admin"), ("NAS_LOGIN_PASSWORD", "pw-456")]);
    }

    [Fact]
    public void run_request_to_string_never_leaks_secret_values()
    {
        var req = new RunRequest(
            "echo hi",
            null,
            30,
            SecretEnvironment: new Dictionary<string, string> { ["MY_TOKEN"] = "super-secret-value-xyz" });

        var printed = req.ToString();
        printed.ShouldContain("SecretCount = 1");
        printed.ShouldNotContain("super-secret-value-xyz");
        printed.ShouldNotContain("MY_TOKEN");
    }
}
