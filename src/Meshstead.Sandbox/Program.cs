using Meshstead.Sandbox;

var app = SandboxHost.CreateBuilder(args).Build();
SandboxHost.Configure(app);
await app.RunAsync();
