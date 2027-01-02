using JasperFx.CommandLine;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Meshstead.Identity;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Delivery;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using Testcontainers.PostgreSql;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

[CollectionDefinition("meshstead")]
public sealed class MeshsteadCollection : ICollectionFixture<MeshsteadFixture>;

public sealed class MeshsteadFixture : IAsyncLifetime
{
    public const string SetupToken = "test-setup-token";
    public const string KnownProxy = "10.0.0.5";

    private PostgreSqlContainer? _container;

    public IAlbaHost Host { get; private set; } = null!;
    public FakeChatClient Model { get; } = new();
    public TestTools Tools { get; } = new();
    public TestSecrets Secrets { get; } = new();
    public TestWebFetch WebFetch { get; } = new();
    public Delivery.TestWebPushTransport WebPush { get; } = new();
    public Fakes.FakeSystemEmailSender SystemEmail { get; } = new();
    public Channels.TestTelegramBotApi Telegram { get; } = new();
    public Channels.TestDiscordBotApi Discord { get; } = new();
    public Channels.TestSlackApi Slack { get; } = new();
    /// <summary>The service on the LAN a connection reaches: the production connection transport over a scripted lookup and a loopback dial.</summary>
    public HomeAssistant.FakeHa Ha { get; } = new();
    /// <summary>The GitHub API a connection's candidate check reaches in the test host: a scripted arm of the connection transport.</summary>
    public Connections.GitHubApiStub GitHubApi { get; } = new();
    /// <summary>The search service <c>web_search</c> reaches: every request recorded, every answer scripted.</summary>
    public TestSearch Search { get; } = new();
    public TestKlipy Klipy { get; } = new();
    public TestImageGen ImageGen { get; } = new();
    public TestDecisionTransport Decisions { get; } = new();
    public TestOllamaTransport Ollama { get; } = new();
    public TestOAuthTokenRevoker OAuthRevoker { get; } = new();
    /// <summary>Holds two list saves so that they collide (see <see cref="SaveGate{T}"/>). Disarmed unless a test arms it.</summary>
    public SaveGate<Meshstead.Tools.SharedList> ListGate { get; } = new();
    /// <summary>Holds two room saves so that they collide. Disarmed unless a test arms it.</summary>
    public SaveGate<Meshstead.Rooms.Room> RoomGate { get; } = new();
    /// <summary>Holds two skill saves so that they collide. Disarmed unless a test arms it.</summary>
    public SaveGate<Meshstead.Skills.Skill> SkillGate { get; } = new();
    /// <summary>Holds two job saves so that they collide (two claims of one job, say). Disarmed unless a test arms it.</summary>
    public SaveGate<Meshstead.Jobs.Job> JobSaveGate { get; } = new();
    /// <summary>Holds two outage saves so that they collide (two jobs opening one outage at once). Disarmed unless a test arms it.</summary>
    public SaveGate<Meshstead.Jobs.JobOutage> OutageGate { get; } = new();
    /// <summary>Holds two org saves so that they collide (the switch against another org setting). Disarmed unless a test arms it.</summary>
    public SaveGate<Meshstead.Orgs.Organization> OrgGate { get; } = new();
    /// <summary>Fails one matching commit, once (see <see cref="CommitFailure"/>). Disarmed unless a test arms it.</summary>
    public CommitFailure CommitFailure { get; } = new();
    /// <summary>Fails one provider lookup or prompt read of a turn, as a database blip would. Disarmed unless a test arms it.</summary>
    public DatabaseBlips Blips { get; } = new();
    /// <summary>Everything the host logs, cleared in <see cref="ResetAsync"/>.</summary>
    public CapturedLogs Logs { get; } = new();
    /// <summary>The HTTP answer every openai-compatible provider gets from the test host's factory.</summary>
    public ProviderStub Provider { get; } = new();
    /// <summary>OpenAI's auth server as the host's ChatGPT sign-in and refresh reach it.</summary>
    public TestChatGptAuth ChatGptAuth { get; } = new();
    /// <summary>The sandbox the test host's ISandboxClient resolves to.</summary>
    public FakeSandbox Sandbox { get; } = new();
    /// <summary>Optional test override for <see cref="Meshstead.WorkspaceBindings.ISshHostProber"/>; null delegates to the real <c>SshHostProber</c>.</summary>
    public Meshstead.WorkspaceBindings.ISshHostProber? SshProberOverride { get; set; }
    /// <summary>Optional test override for <see cref="Meshstead.Agents.IA2aAgentClient"/>; null delegates to the real <c>A2aAgentClient</c>.</summary>
    public Meshstead.Agents.IA2aAgentClient? A2aClientOverride { get; set; }
    /// <summary>The host's clock: real time, plus whatever a test moves it forward by. Reset to real time in <see cref="ResetAsync"/>.</summary>
    public TestClock Clock { get; } = new();
    /// <summary>The spans the host's tracer provider ends, while a test records them (see <see cref="SpanRecorder"/>).</summary>
    public SpanRecorder Spans { get; } = new();
    /// <summary>What an OTLP exporter in the host would send through. No endpoint is configured, so it must see nothing.</summary>
    public OtlpTrap Otlp { get; } = new();

    /// <summary>The one host an admin allowed <c>web_fetch</c> to reach on the LAN, in the test host's settings.</summary>
    public const string AllowedLanHost = "nas.test";
    public string ConnectionString { get; private set; } = "";

    /// <summary>
    /// The host's Npgsql command timeout. Marten waits on a held stream lock until the command times out and
    /// then throws StreamLockedException, so with the default 30 s a lock conflict is a long stall. A short
    /// timeout makes it a quick, faithful failure. Only the host's connection string carries it.
    /// </summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(2);

    private string HostConnectionString => new NpgsqlConnectionStringBuilder(ConnectionString)
        { CommandTimeout = (int)CommandTimeout.TotalSeconds }.ConnectionString;

    public string WebRoot { get; private set; } = "";
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "meshstead-tests-" + Guid.NewGuid().ToString("N"));
    /// <summary>The secrets key's folder, outside <see cref="DataDir"/>: the host finds a present key there (<c>Meshstead:Secrets:KeyDir</c>), as it does at <c>/run/meshstead-keys</c> in production.</summary>
    public string KeyDir { get; } = Path.Combine(Path.GetTempPath(), "meshstead-test-keys-" + Guid.NewGuid().ToString("N"));
    /// <summary>Where the test host keeps shared files' bytes: its own temporary folder, deleted when the fixture is disposed.</summary>
    public string ArtifactsRoot { get; } = Path.Combine(Path.GetTempPath(), "meshstead-artifacts-" + Guid.NewGuid().ToString("N"));

    public async ValueTask InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_PG");
        if (string.IsNullOrWhiteSpace(external))
        {
            _container = new PostgreSqlBuilder("pgvector/pgvector:pg17")
                .WithDatabase("meshstead_test")
                // Default Postgres max_connections=100 is exhausted during long test runs and Wolverine teardown
                // when the host, helper queries, and secondary test hosts hold separate Npgsql pools.
                .WithCommand("-c", "max_connections=250")
                .Build();
            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }
        else
        {
            ConnectionString = external;
        }

        JasperFxEnvironment.AutoStartHost = true;

        // A secrets key of 32 random bytes, owner-readable only, as keys.sh makes one.
        Directory.CreateDirectory(KeyDir);
        var keyFile = Path.Combine(KeyDir, Meshstead.Connections.SecretKey.FileName);
        await File.WriteAllBytesAsync(keyFile, System.Security.Cryptography.RandomNumberGenerator.GetBytes(Meshstead.Connections.SecretKey.Length));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead);

        // A stand-in for the built web app, so SPA hosting is testable without running pnpm.
        WebRoot = Directory.CreateTempSubdirectory("meshstead-webroot-").FullName;
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "index.html"), "<!doctype html><title>Meshstead</title><div id=\"app\"></div>");
        Directory.CreateDirectory(Path.Combine(WebRoot, "assets"));
        await File.WriteAllTextAsync(Path.Combine(WebRoot, "assets", "app.js"), "console.log('meshstead')");

        Host = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", HostConnectionString);
            x.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.WebRootKey, WebRoot);
            x.UseSetting("Meshstead:SetupToken", SetupToken);
            x.UseSetting("Meshstead:Providers:echo:Kind", "echo");
            x.UseSetting("Meshstead:Proxy:KnownProxies:0", KnownProxy);
            x.UseSetting("Meshstead:DataDir", DataDir);
            x.UseSetting("Meshstead:Secrets:KeyDir", KeyDir);
            x.UseSetting("Meshstead:Artifacts:Root", ArtifactsRoot);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:Preview:PublicUrl", "https://*.preview.meshstead.test");
            x.UseSetting("Meshstead:Tools:WebFetch:AllowHosts:0", AllowedLanHost);
            x.UseSetting("Meshstead:Sandbox:Url", "http://sandbox.test");
            x.UseSetting("Meshstead:Sandbox:Token", "test-sandbox-token-0123456789abcdef");
            // The machine's own address, as a deployment sets it: Admin -> Sandbox warns while it is empty.
            x.UseSetting("Meshstead:Egress:HostAddresses", "192.168.1.20");
            x.UseSetting("Meshstead:Channels:Telegram:PollingEnabled", "false");
            x.UseSetting("Meshstead:Channels:Discord:GatewayEnabled", "false");
            x.UseSetting("Meshstead:Channels:Slack:SocketEnabled", "false");
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.AddSingleton<IAgentChatClientFactory>(sp => new FakeAwareChatClientFactory(
                    new OpenAiCompatibleClientFactory(sp.GetRequiredService<ProviderDirectory>(), new HttpClient(Provider),
                        accounts: sp.GetRequiredService<Meshstead.Providers.ChatGpt.ChatGptAccounts>()),
                    Model, Blips));
                services.AddSingleton<IProviderConnectionTester>(sp => new OpenAiCompatibleClientFactory(
                    sp.GetRequiredService<ProviderDirectory>(), new HttpClient(Provider),
                    accounts: sp.GetRequiredService<Meshstead.Providers.ChatGpt.ChatGptAccounts>()));
                services.AddSingleton<Meshstead.Tools.SystemMail.ISystemEmailSender>(SystemEmail);
                services.AddSingleton(Blips);
                services.AddSingleton(sp => new Meshstead.Providers.ChatGpt.ChatGptAuth(new HttpClient(ChatGptAuth),
                    sp.GetRequiredService<ILogger<Meshstead.Providers.ChatGpt.ChatGptAuth>>()));
                services.AddScoped<MartenConversationReader>();
                services.AddScoped<IConversationReader, BlippingConversationReader>();
                services.AddSingleton<ILoggerProvider>(Logs);
                services.AddLogging(b => b.AddFilter<CapturedLogs>(null, LogLevel.Debug));
                services.RunWolverineInSoloMode();
                foreach (var tool in Tools.All) services.AddSingleton(tool);
                services.AddScoped<TestTools.ScopeProbe>();
                services.AddSingleton<Meshstead.Secrets.IKnownSecrets>(Secrets);
                services.ConfigureMarten(o => { o.Listeners.Add(ListGate); o.Listeners.Add(RoomGate); o.Listeners.Add(SkillGate); o.Listeners.Add(JobSaveGate); o.Listeners.Add(OrgGate); o.Listeners.Add(CommitFailure); });
                services.ConfigureMarten(o => o.Listeners.Add(OutageGate));
                // web_fetch's handler and guard, with a scripted lookup and a dial that lands on loopback.
                services.AddSingleton<IWebFetchTransport>(WebFetch);
                services.AddSingleton<IWebPushTransport>(WebPush);
                services.AddSingleton<Meshstead.Channels.Telegram.ITelegramBotApi>(Telegram);
                services.AddSingleton<Meshstead.Channels.Discord.IDiscordBotApi>(Discord);
                services.AddSingleton<Meshstead.Channels.Slack.ISlackApi>(Slack);
                services.AddSingleton<IHostResolver>(Ha.Resolver);
                // A connection's transport: the production one, held to the host's floor, with a scripted lookup and a dial that lands on loopback,
                // with the scripted GitHub API arm in front of it (the GitHub catalog kind checks over https, which the loopback server
                // does not terminate).
                services.AddSingleton<Meshstead.Connections.IConnectionTransport>(sp =>
                {
                    // The arm wraps the guarded transport, which exists only once the container builds it.
                    GitHubApi.Fallback = Ha.TransportOver(sp.GetRequiredService<GuardFloor>()).Create;
                    return GitHubApi;
                });
                services.AddSingleton<Meshstead.MailCalendar.IMailCalTransport>(sp =>
                    new TestMailCalTransport(this, Ha.TransportOver(sp.GetRequiredService<GuardFloor>()), Ha.Resolver, sp.GetRequiredService<GuardFloor>()));
                // web_search's transport: a recorder with a scripted answer, so no search leaves the machine.
                services.AddSingleton<ISearchTransport>(Search);
                services.AddSingleton<Meshstead.Web.Chat.IKlipyClient>(Klipy);
                services.AddSingleton<Meshstead.ImageGen.IImageGenTransport>(ImageGen);
                services.AddSingleton<Meshstead.Decisions.IDecisionTransport>(Decisions);
                services.AddSingleton<IOllamaTransport>(Ollama);
                services.AddSingleton<Meshstead.Web.OAuth.IOAuthTokenRevoker>(OAuthRevoker);
                services.AddSingleton<ISandboxClient>(Sandbox);
                services.AddSingleton<Meshstead.WorkspaceBindings.ISshHostProber>(sp =>
                    new DelegatingSshHostProber(
                        this,
                        new Meshstead.WorkspaceBindings.SshHostProber(
                            sp.GetRequiredService<IHostResolver>(),
                            sp.GetRequiredService<GuardFloor>(),
                            sp.GetRequiredService<IServiceScopeFactory>(),
                            sp.GetRequiredService<TimeProvider>())));
                services.AddSingleton<Meshstead.Agents.IA2aAgentClient>(sp =>
                    new DelegatingA2aAgentClient(
                        this,
                        new Meshstead.Tools.A2a.A2aAgentClient(
                            sp.GetRequiredService<IHostResolver>(),
                            sp.GetRequiredService<GuardFloor>())));
                services.AddSingleton<TimeProvider>(Clock);
                // Telemetry as the host configured it (no OTLP endpoint): the spans it would export, and where an exporter would send.
                services.ConfigureOpenTelemetryTracerProvider(b => b.AddProcessor(Spans));
                services.Configure<OtlpExporterOptions>(o => o.HttpClientFactory = () => new HttpClient(Otlp, disposeHandler: false));
                services.AddAuthentication(o =>
                    {
                        o.DefaultScheme = TestAuthHandler.SchemeName;
                        o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });
        await PauseTheJobsTickAsync();
        await using var pg = new NpgsqlConnection(HostConnectionString);
        await pg.OpenAsync();
        await using var ext = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector;", pg);
        await ext.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The jobs tick runs every minute on real time; a test sweeps the jobs itself, by invoking <see cref="Meshstead.Jobs.JobsTick"/>
    /// under <see cref="Clock"/>, so the schedule is paused. Asked again after each reset wipes Wolverine's storage, which holds the
    /// pause's mark; the call is idempotent.
    /// </summary>
    private Task PauseTheJobsTickAsync() =>
        Host.Services.GetRequiredService<Wolverine.Runtime.Recurring.IRecurringScheduleControl>().PauseAsync(Meshstead.Jobs.JobRuns.TickSchedule);

    /// <summary>The longest <see cref="ResetAsync"/> waits for work an earlier test left running to finish.</summary>
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A test that held a tool at a gate leaves a turn behind: once the tool is let go, its result, the turn's next step
    /// and its closing writes all run in the background. Left running into <see cref="ResetAsync"/>, that work writes
    /// while every table is wiped (a deadlock, or a lock wait that times out) and into the next test's fresh data. So
    /// this lets go of every gate and waits, until <see cref="SettleTimeout"/>, for no run to be inside a gate and for
    /// Wolverine's inbox to hold no envelope that is neither handled nor scheduled. The host's local queues are durable,
    /// so an envelope stays in the inbox from the moment it is sent until its handler has committed, and a handler's
    /// cascaded messages are written in the same transaction: there is no gap between one handler and the next in which
    /// the inbox reads empty. (Scheduled envelopes, a watchdog due in minutes, are not work in flight; the wipe clears
    /// them.) When the bound is hit it throws, saying what had not settled. A tracked session cannot do this: it sees
    /// only the envelopes sent after it began, not the ones already running.
    /// </summary>
    private async Task SettleHeldWorkAsync()
    {
        var used = Tools.Gates.Where(g => g.Gate.Started > 0).ToList();
        if (used.Count == 0) return;
        Tools.ReleaseHeld();

        var admin = Host.GetRuntime().Storage.Admin;
        var until = DateTime.UtcNow + SettleTimeout;
        while (true)
        {
            var unsettled = used.Where(g => g.Gate.Inside > 0).Select(g => $"{g.Gate.Inside} run(s) of {g.Name} still inside its gate").ToList();
            if (unsettled.Count == 0)
            {
                var incoming = await admin.AllIncomingAsync();
                unsettled.AddRange(incoming.Where(e => e.Status is not (EnvelopeStatus.Handled or EnvelopeStatus.Scheduled))
                    .Select(e => $"{e.MessageType} ({e.Id}) {e.Status} at {e.Destination}"));
            }
            if (unsettled.Count == 0) return;
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Work an earlier test left running had not settled after {SettleTimeout.TotalSeconds:0} s: {string.Join("; ", unsettled)}.");
            await Task.Delay(25);
        }
    }

    public async Task ResetAsync()
    {
        await SettleHeldWorkAsync();
        Model.Reset();
        Clock.Reset();
        Logs.Clear();
        Provider.Reset();
        ChatGptAuth.Reset();
        Tools.Reset();
        Secrets.Fails = false;
        Secrets.Held = [];
        Secrets.FailsWhen = null;
        Secrets.Transient = false;
        WebFetch.Reset();
        WebPush.Reset();
        SystemEmail.Reset();
        Telegram.Reset();
        Discord.Reset();
        Slack.Reset();
        Ha.Reset();
        SshProberOverride = null;
        A2aClientOverride = null;
        GitHubApi.Reset();
        Search.Reset();
        Klipy.Reset();
        ImageGen.Reset();
        Decisions.Reset();
        Ollama.Reset();
        OAuthRevoker.Reset();
        Sandbox.Reset();
        MailCalTcpOverride = null;
        MailCalHttpOverride = null;
        Host.Services.GetRequiredService<Meshstead.Web.Preview.PreviewSessionStore>().Clear();
        ListGate.Disarm();
        RoomGate.Disarm();
        SkillGate.Disarm();
        JobSaveGate.Disarm();
        OrgGate.Disarm();
        OutageGate.Disarm();
        CommitFailure.Disarm();
        Blips.Reset();
        Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = new ToolSettings().MaxResultChars;
        Host.Services.GetRequiredService<ToolSettings>().MaxArtifactChars = new ToolSettings().MaxArtifactChars;
        var artifacts = Host.Services.GetRequiredService<Meshstead.Artifacts.ArtifactSettings>();
        var artifactDefaults = new Meshstead.Artifacts.ArtifactSettings();
        artifacts.MaxFileBytes = artifactDefaults.MaxFileBytes;
        artifacts.MaxFilesPerTurn = artifactDefaults.MaxFilesPerTurn;
        artifacts.MaxThreadBytes = artifactDefaults.MaxThreadBytes;
        artifacts.MaxUploadBytes = artifactDefaults.MaxUploadBytes;
        artifacts.MaxAttachmentsPerMessage = artifactDefaults.MaxAttachmentsPerMessage;
        artifacts.MaxPromptAttachmentBytes = artifactDefaults.MaxPromptAttachmentBytes;
        artifacts.MaxPromptAttachments = artifactDefaults.MaxPromptAttachments;
        var appStorage = Host.Services.GetRequiredService<Meshstead.Apps.AppStorageSettings>();
        var appStorageDefaults = new Meshstead.Apps.AppStorageSettings();
        appStorage.MaxDatabaseBytes = appStorageDefaults.MaxDatabaseBytes;
        appStorage.MaxFileBytes = appStorageDefaults.MaxFileBytes;
        appStorage.MaxFilesPerApp = appStorageDefaults.MaxFilesPerApp;
        appStorage.MaxTotalFileBytesPerApp = appStorageDefaults.MaxTotalFileBytesPerApp;
        var turns = Host.Services.GetRequiredService<TurnSettings>();
        turns.Timeout = TurnSettings.DefaultTimeout;
        turns.CommitDelays = CommitRetry.ProductionDelays;
        // One attempt per provider call unless a test asks for retries, so failure tests see one failure.
        turns.RetryDelays = [];
        var turnDefaults = new TurnSettings();
        turns.MaxSteps = turnDefaults.MaxSteps;
        turns.MaxTurnDuration = turnDefaults.MaxTurnDuration;
        turns.MaxTurnTokens = turnDefaults.MaxTurnTokens;
        turns.DoomLoopNudgeThreshold = turnDefaults.DoomLoopNudgeThreshold;
        turns.DoomLoopBreakThreshold = turnDefaults.DoomLoopBreakThreshold;
        turns.ToolStartWindow = TurnSettings.DefaultToolStartWindow;
        turns.ApprovalLifetime = TurnSettings.DefaultApprovalLifetime;
        var subagents = Host.Services.GetRequiredService<Meshstead.Subagents.SubagentSettings>();
        var subagentDefaults = new Meshstead.Subagents.SubagentSettings();
        subagents.MaxDepth = subagentDefaults.MaxDepth;
        subagents.DefaultSteps = subagentDefaults.DefaultSteps;
        subagents.MaxSteps = subagentDefaults.MaxSteps;
        subagents.MaxConcurrentPerTurn = subagentDefaults.MaxConcurrentPerTurn;
        subagents.Timeout = subagentDefaults.Timeout;
        var engagement = Host.Services.GetRequiredService<Meshstead.Addressing.EngagementSettings>();
        engagement.Idle = Meshstead.Addressing.EngagementSettings.DefaultIdle;
        engagement.DriftMessages = Meshstead.Addressing.EngagementSettings.DefaultDriftMessages;
        engagement.Debounce = TimeSpan.Zero; // tests that exercise the debounce set it themselves
        var compaction = Host.Services.GetRequiredService<CompactionSettings>();
        var defaults = new CompactionSettings();
        compaction.Threshold = defaults.Threshold;
        compaction.AssumedWindow = defaults.AssumedWindow;
        compaction.TailShare = defaults.TailShare;
        compaction.MaxSummaryTokens = defaults.MaxSummaryTokens;
        compaction.MaxInputChars = defaults.MaxInputChars;
        compaction.Provider = defaults.Provider;
        compaction.Model = defaults.Model;
        compaction.PruneOldToolOutputs = defaults.PruneOldToolOutputs;
        compaction.PruneThreshold = defaults.PruneThreshold;
        compaction.PruneKeepRecentSteps = defaults.PruneKeepRecentSteps;
        compaction.PruneMinOutputChars = defaults.PruneMinOutputChars;
        compaction.EnableMcpToolFolding = defaults.EnableMcpToolFolding;
        compaction.McpFoldMinTools = defaults.McpFoldMinTools;
        compaction.McpFoldContextShare = defaults.McpFoldContextShare;
        compaction.MaxCompactionWindow = defaults.MaxCompactionWindow;
        // What an overflow taught about a model's window lasts until restart; one test's lesson must not reach the next.
        Host.Services.GetRequiredService<ContextWindows>().Clear();
        // A backstop, not the isolation: SettleHeldWorkAsync waits for the work a test left running. Anything it cannot
        // see (a watchdog, a write that was in flight) can still touch a table while this wipes every one, and then
        // Postgres picks one side as a deadlock (40P01), or the wipe waits on a lock until the command times out.
        // Only this reset retries; app code never runs it.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Host.CleanAllMartenDataAsync();
                break;
            }
            catch (Exception e) when (IsLockContention(e) && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
        // And Wolverine's persisted envelopes: a watchdog or backstop scheduled by an earlier test must not
        // come due inside a later test's tracked session.
        await Host.GetRuntime().Storage.Admin.ClearAllAsync();
        await PauseTheJobsTickAsync();

        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        var tables = db.Model.GetEntityTypes()
            .Select(t => $"\"{t.GetSchema()}\".\"{t.GetTableName()}\"")
            .Distinct();
#pragma warning disable EF1002 // table names come from our own EF model, not input
        await db.Database.ExecuteSqlRawAsync($"TRUNCATE {string.Join(", ", tables)} CASCADE");
#pragma warning restore EF1002
    }

    /// <summary>A deadlock (40P01), or a wait on a lock that ran into the command timeout.</summary>
    private static bool IsLockContention(Exception e) => e switch
    {
        PostgresException p => p.SqlState == PostgresErrorCodes.DeadlockDetected,
        NpgsqlException { InnerException: TimeoutException } => true,
        _ => false,
    };

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Host is not null) await Host.DisposeAsync();
        }
        finally
        {
            try
            {
                await WebFetch.DisposeAsync();
                await Ha.DisposeAsync();
                if (Directory.Exists(ArtifactsRoot)) Directory.Delete(ArtifactsRoot, recursive: true);
                if (Directory.Exists(KeyDir)) Directory.Delete(KeyDir, recursive: true);
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrEmpty(ConnectionString))
                    {
                        using var admin = new NpgsqlConnection(ConnectionString);
                        NpgsqlConnection.ClearPool(admin);
                        using var host = new NpgsqlConnection(HostConnectionString);
                        NpgsqlConnection.ClearPool(host);
                    }
                }
                finally
                {
                    if (_container is not null) await _container.DisposeAsync();
                }
            }
        }
    }

    /// <summary>Optional test hook to intercept IMAP/SMTP TCP connections during verification tests (cleared on ResetAsync).</summary>
    public Func<string, int, bool, IReadOnlyList<ApprovedDestination>, CancellationToken, Task<Stream>>? MailCalTcpOverride { get; set; }

    /// <summary>Optional test hook to intercept Mail/CalDAV HTTP requests during verification tests (cleared on ResetAsync).</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? MailCalHttpOverride { get; set; }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class TestMailCalTransport(
        MeshsteadFixture fixture,
        Meshstead.Connections.IConnectionTransport httpTransport,
        IHostResolver resolver,
        GuardFloor floor) : Meshstead.MailCalendar.IMailCalTransport
    {
        private readonly Meshstead.MailCalendar.GuardedMailCalTransport _tcp = new(resolver, floor);

        public HttpClient CreateHttpClient(IReadOnlyList<ApprovedDestination> destinations) =>
            fixture.MailCalHttpOverride is { } overrideSend
                ? new HttpClient(new DelegateHttpHandler(overrideSend), disposeHandler: true)
                {
                    Timeout = Meshstead.Connections.ConnectionAccess.Timeout,
                    MaxResponseContentBufferSize = Meshstead.Connections.ConnectionAccess.MaxResponseBytes,
                }
                : new HttpClient(httpTransport.Create(destinations), disposeHandler: true)
                {
                    Timeout = Meshstead.Connections.ConnectionAccess.Timeout,
                    MaxResponseContentBufferSize = Meshstead.Connections.ConnectionAccess.MaxResponseBytes,
                };

        public Task<Stream> ConnectTcpAsync(string host, int port, bool useTls, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            fixture.MailCalTcpOverride is { } overrideConnect
                ? overrideConnect(host, port, useTls, destinations, ct)
                : _tcp.ConnectTcpAsync(host, port, useTls, destinations, ct);

        public Task<Stream> UpgradeToTlsAsync(Stream plainStream, string targetHost, CancellationToken ct) =>
            fixture.MailCalTcpOverride is not null
                ? Task.FromResult(plainStream)
                : _tcp.UpgradeToTlsAsync(plainStream, targetHost, ct);
    }
}

internal sealed class DelegatingSshHostProber(MeshsteadFixture fixture, Meshstead.WorkspaceBindings.ISshHostProber inner)
    : Meshstead.WorkspaceBindings.ISshHostProber
{
    public Task<Meshstead.WorkspaceBindings.ResolvedSshAddress> ResolveAndCheckAsync(
        Guid orgId, string host, int port, bool isPersonal, bool allowSelfHost, IReadOnlyList<string>? pinnedAddresses, CancellationToken ct) =>
        (fixture.SshProberOverride ?? inner).ResolveAndCheckAsync(orgId, host, port, isPersonal, allowSelfHost, pinnedAddresses, ct);

    public Task<Meshstead.WorkspaceBindings.SshHostProbeResult> ProbeAsync(
        Guid orgId, string host, int port, bool isPersonal, bool allowSelfHost, CancellationToken ct) =>
        (fixture.SshProberOverride ?? inner).ProbeAsync(orgId, host, port, isPersonal, allowSelfHost, ct);

    public Task<Meshstead.WorkspaceBindings.SshConnectionTestResult> TestConnectionAsync(
        Meshstead.WorkspaceBindings.SshWorkspaceTarget target, string privateKeyPem, CancellationToken ct) =>
        (fixture.SshProberOverride ?? inner).TestConnectionAsync(target, privateKeyPem, ct);
}

internal sealed class DelegatingA2aAgentClient(MeshsteadFixture fixture, Meshstead.Agents.IA2aAgentClient inner)
    : Meshstead.Agents.IA2aAgentClient
{
    public Task<Meshstead.Agents.A2aDiscoveredCard> DiscoverAsync(Meshstead.Agents.A2aDiscoveryRequest request, CancellationToken ct) =>
        (fixture.A2aClientOverride ?? inner).DiscoverAsync(request, ct);

    public Task<Meshstead.Agents.A2aTurnResult> SendTurnAsync(
        Meshstead.Agents.A2aTurnRequest request, Func<Meshstead.Agents.A2aTurnUpdate, CancellationToken, ValueTask> onUpdate, CancellationToken ct) =>
        (fixture.A2aClientOverride ?? inner).SendTurnAsync(request, onUpdate, ct);

    public Task CancelTaskAsync(Meshstead.Agents.A2aAgentConfig config, string taskId, Meshstead.Agents.A2aAuthCredentials? auth, CancellationToken ct) =>
        (fixture.A2aClientOverride ?? inner).CancelTaskAsync(config, taskId, auth, ct);
}
