using JasperFx;
using JasperFx.CodeGeneration;
using Marten;
using Npgsql;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddWolverineHttp();

builder.Services.AddMarten(sp =>
    {
        var config = sp.GetRequiredService<IConfiguration>();
        var connectionString = config.GetConnectionString("Porchlight")
            ?? throw new InvalidOperationException("ConnectionStrings:Porchlight is not configured.");

        var opts = new StoreOptions();
        opts.Connection(connectionString);
        opts.DatabaseSchemaName = "porchlight";

        var maintenance = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString;
        opts.CreateDatabasesForTenants(c => c.MaintenanceDatabase(maintenance).ForTenant().CheckAgainstPgDatabase());

        opts.Events.UseMandatoryStreamTypeDeclaration = true;
        opts.DisableNpgsqlLogging = true;
        return opts;
    })
    .ApplyAllDatabaseChangesOnStartup()
    .UseLightweightSessions()
    .IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    opts.Policies.AutoApplyTransactions();
});

builder.Services.CritterStackDefaults(x =>
{
    x.Development.GeneratedCodeMode = TypeLoadMode.Dynamic;
    x.Development.ResourceAutoCreate = AutoCreate.CreateOrUpdate;

    x.Production.GeneratedCodeMode = TypeLoadMode.Static;
    x.Production.ResourceAutoCreate = AutoCreate.None;
    x.Production.AssertAllPreGeneratedTypesExist = true;
});

var app = builder.Build();

app.MapGet("/health", () => "ok");
app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);

public partial class Program { }
