using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class EgressOptionsTests
{
    private const string Short = "short-token-0123456789-abcdefgh"; // 31 characters

    [Theory]
    [InlineData("the defaults with no token (control)", null)]
    [InlineData("a token of 32 characters (control)", null)]
    [InlineData("port 0", "Meshstead:Egress:Port must be from 1 to 65535.")]
    [InlineData("port 65536", "Meshstead:Egress:Port must be from 1 to 65535.")]
    [InlineData("an open limit of 0", "Meshstead:Egress:MaxOpenPerWorkspace must be from 1 to 65535.")]
    [InlineData("70,000 connect seconds", "Meshstead:Egress:ConnectSeconds must be from 1 to 65535.")]
    [InlineData("0 idle seconds", "Meshstead:Egress:IdleSeconds must be at least 1.")]
    [InlineData("0 preamble seconds", "Meshstead:Egress:PreambleSeconds must be at least 1.")]
    [InlineData("0 attempts a second", "Meshstead:Egress:AttemptsPerSecond must be at least 1.")]
    [InlineData("a burst of 0", "Meshstead:Egress:AttemptBurst must be at least 1.")]
    [InlineData("no waiting preambles", "Meshstead:Egress:MaxWaitingPreambles must be at least 1.")]
    [InlineData("a token of 31 characters", "Meshstead:Egress:Token must be at least 32 and at most 256 printable characters with no spaces, or unset.")]
    [InlineData("a token with a space", "Meshstead:Egress:Token must be at least 32 and at most 256 printable characters with no spaces, or unset.")]
    [InlineData("a token of 256 characters (control)", null)]
    [InlineData("a token of 257 characters", "Meshstead:Egress:Token must be at least 32 and at most 256 printable characters with no spaces, or unset.")]
    public void settings_the_gate_cannot_use_are_refused_naming_the_setting(string row, string? expected)
    {
        var options = new EgressOptions();
        switch (row)
        {
            case "a token of 32 characters (control)": options.Token = Short + "j"; break;
            case "port 0": options.Port = 0; break;
            case "port 65536": options.Port = 65536; break;
            case "an open limit of 0": options.MaxOpenPerWorkspace = 0; break;
            case "70,000 connect seconds": options.ConnectSeconds = 70_000; break;
            case "0 idle seconds": options.IdleSeconds = 0; break;
            case "0 preamble seconds": options.PreambleSeconds = 0; break;
            case "0 attempts a second": options.AttemptsPerSecond = 0; break;
            case "a burst of 0": options.AttemptBurst = 0; break;
            case "no waiting preambles": options.MaxWaitingPreambles = 0; break;
            case "a token of 31 characters": options.Token = Short; break;
            case "a token with a space": options.Token = Short[..20] + " " + Short[20..]; break;
            case "a token of 256 characters (control)": options.Token = Short + new string('j', 256 - Short.Length); break;
            case "a token of 257 characters": options.Token = Short + new string('j', 257 - Short.Length); break;
        }

        var result = new EgressOptionsCheck().Validate(null, options);

        if (expected is null)
        {
            result.Succeeded.ShouldBeTrue(row);
            return;
        }
        result.Failures.ShouldBe([expected], row);
        result.FailureMessage!.ShouldNotContain(Short[..10]);
    }
}
