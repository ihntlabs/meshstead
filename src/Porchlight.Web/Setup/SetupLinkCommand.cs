using JasperFx.CommandLine;

namespace Porchlight.Web.Setup;

public sealed class SetupLinkInput;

/// <summary>
/// <c>dotnet Porchlight.Web.dll setup-link</c>: prints the first-run setup link again from the token file.
/// It takes only configuration; it does not start the web host or Wolverine.
/// </summary>
[JasperFx.CommandLine.Description("Print the first-run setup link again (only before Porchlight has been set up)", Name = "setup-link")]
public sealed class SetupLinkCommand : JasperFxCommand<SetupLinkInput>
{
    [InjectService]
    public IConfiguration Configuration { get; set; } = null!;

    [IgnoreOnCommandLine]
    public TextWriter Output { get; set; } = Console.Out;

    public override bool Execute(SetupLinkInput input)
    {
        // A configured token wins, as it does at startup, and works until setup is done.
        var configured = Configuration["Porchlight:SetupToken"] is { Length: > 0 } c ? c : null;
        var path = Path.Combine(Configuration["Porchlight:DataDir"] ?? "/data", "setup-token");
        var token = configured ?? (File.Exists(path) ? File.ReadAllText(path).Trim() : "");
        if (token.Length == 0)
        {
            Output.WriteLine("No setup link: Porchlight is already set up, or hasn't started yet.");
            return false;
        }

        try
        {
            Output.WriteLine(SetupToken.Link(PublicUrl.Read(Configuration), token));
            if (configured is not null) Output.WriteLine("This link works until setup is done.");
            return true;
        }
        catch (InvalidOperationException e) // PublicUrl missing or malformed: say why, not a stack trace
        {
            Output.WriteLine(e.Message);
            return false;
        }
    }
}
