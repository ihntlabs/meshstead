using Meshstead.Sandbox;

// First of all, before any child and any probe: this process is not dumpable, so nothing else running as its user (a machine's
// VMM among them) can read its memory or its /proc environment (where its tokens are) or attach to it.
if (!ServiceProcess.MakeNonDumpable()) return ServiceProcess.Fail("the service could not make itself non-dumpable");
try
{
    var app = SandboxHost.CreateBuilder(args).Build();
    SandboxHost.Configure(app);
    await app.RunAsync();
    return 0;
}
catch (Exception e)
{
    // A failed start ends the process with a code (compose restarts it), never an abort; the reason is the start's own sentence.
    return ServiceProcess.Fail(e.Message);
}
