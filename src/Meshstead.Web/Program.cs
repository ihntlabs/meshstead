using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using JasperFx;
using JasperFx.Core;
using JasperFx.CodeGeneration;
using Marten;
using Marten.Schema;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Meshstead;
using Meshstead.Agent.Boards;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Messages;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Jobs;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Connections;
using Meshstead.Turns;
using Meshstead.Web;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Meshstead.Web.Chat;
using Meshstead.Web.Delivery;
using Meshstead.Web.Preview;
using Meshstead.Web.Setup;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Marten;

var builder = WebApplication.CreateBuilder(args);

var quickstartSecretsDir = builder.Configuration["Meshstead:QuickstartSecretsDir"];
if (!string.IsNullOrWhiteSpace(quickstartSecretsDir))
{
    var defaults = new Dictionary<string, string?>();
    if (string.IsNullOrWhiteSpace(builder.Configuration["Meshstead:Sandbox:Token"]))
        defaults["Meshstead:Sandbox:Token"] = Meshstead.Protocol.QuickstartTokenFile.GetOrCreate(quickstartSecretsDir, "sandbox.token");
    if (string.IsNullOrWhiteSpace(builder.Configuration["Meshstead:Egress:Token"]))
        defaults["Meshstead:Egress:Token"] = Meshstead.Protocol.QuickstartTokenFile.GetOrCreate(quickstartSecretsDir, "egress.token");
    if (defaults.Count > 0)
        builder.Configuration.AddInMemoryCollection(defaults);
}

builder.Services.AddWolverineHttp();
// Wolverine's, Marten's and ASP.NET Core's spans and metrics; sent out only when OTEL_EXPORTER_OTLP_ENDPOINT is set.
builder.Services.AddMeshsteadTelemetry(builder.Configuration);

// Required; the singleton is built when the host starts, so a missing value stops startup with its message.
builder.Services.AddSingleton(sp => PublicUrl.Read(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddHostedService<PublicUrlCheck>();
// Isolated live-preview origin (optional); must never match or encompass PublicUrl so auth cookies stay isolated.
builder.Services.AddSingleton(sp => PreviewUrl.Read(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<PublicUrl>()));
builder.Services.AddHostedService<PreviewUrlCheck>();
builder.Services.AddSingleton<PreviewSessionStore>();
// Likewise the turn limits: a timeout too short for a tool call to end inside its turn's lease stops startup.
builder.Services.AddHostedService<TurnSettingsCheck>();
// And the sandbox: a URL with a token too short to be a token stops startup.
builder.Services.AddHostedService<SandboxSettingsCheck>();

// TLS ends at Traefik on another LAN host. Trust X-Forwarded-* only from the addresses in
// Meshstead:Proxy:KnownProxies — not even loopback by default — and with none named, not at all.
builder.Services.AddOptions<ForwardedHeadersOptions>().Configure<IConfiguration>(Program.ConfigureForwardedHeaders);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddMeshsteadIdentity(builder.Configuration);
PasswordRateLimit.Add(builder.Services);

// The container's filesystem is read-only; keep the Data Protection keys in the data volume so sign-ins
// survive restarts and upgrades, and stored provider keys stay readable.
builder.Services.AddDataProtection().SetApplicationName("Meshstead");
builder.Services.AddOptions<KeyManagementOptions>().Configure<IConfiguration>((o, config) =>
    o.XmlRepository = new FileSystemXmlRepository(
        new DirectoryInfo(Path.Combine(config["Meshstead:DataDir"] ?? "/data", "keys")), NullLoggerFactory.Instance));
builder.Services.AddMeshsteadAuthorization();

builder.Services.AddSingleton<SetupToken>();
builder.Services.AddScoped<IOrgSnapshotSource, MartenOrgSnapshotSource>();
builder.Services.AddScoped<Meshstead.IThreadStatus, MartenThreadStatus>();
builder.Services.AddScoped<IConversationReader, MartenConversationReader>();
// One configured value feeds both the turn's own timeout and Wolverine's execution timeout for DecideNext
// (which sits 30 s above it), so the two cannot drift.
var turnSettings = TurnConfiguration.Read(builder.Configuration);
var turnTimeoutSeconds = (int)turnSettings.Timeout.TotalSeconds;
builder.Services.AddSingleton(turnSettings);
var turnDrainTimeoutSeconds = Math.Clamp(
    builder.Configuration.GetValue("Meshstead:Turns:DrainTimeoutSeconds", TurnDrainCoordinator.DefaultDrainTimeoutSeconds),
    TurnDrainCoordinator.MinDrainTimeoutSeconds,
    TurnDrainCoordinator.MaxDrainTimeoutSeconds);
var turnDrainTimeout = TimeSpan.FromSeconds(turnDrainTimeoutSeconds);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = turnDrainTimeout + TimeSpan.FromSeconds(5));
builder.Services.AddSingleton(sp => new TurnDrainCoordinator(turnDrainTimeout, sp.GetRequiredService<TimeProvider>()));
builder.Services.AddHostedService<Meshstead.Web.Turns.TurnDrainHostedService>();
var subagentSettings = TurnConfiguration.ReadSubagents(builder.Configuration);
builder.Services.AddSingleton(subagentSettings);
builder.Services.AddSingleton(TurnConfiguration.ReadPromptCache(builder.Configuration));
builder.Services.AddSingleton(TurnConfiguration.ReadReviews(builder.Configuration));
builder.Services.AddSingleton(TurnConfiguration.ReadMemoryLearning(builder.Configuration));
builder.Services.AddSingleton<TurnWriter>();
// Where shared files' bytes live and how big they may be; a bad limit stops the host here, not on the first share.
var artifactSettings = new ArtifactSettings();
var artifactSection = builder.Configuration.GetSection(ArtifactSettings.Section);
artifactSettings.Root = artifactSection.GetValue<string?>("Root") is { Length: > 0 } artifactRoot
    ? artifactRoot
    : Path.Combine(builder.Configuration["Meshstead:DataDir"] ?? "/data", "artifacts");
artifactSettings.MaxFileBytes = artifactSection.GetValue("MaxFileBytes", artifactSettings.MaxFileBytes);
artifactSettings.MaxFilesPerTurn = artifactSection.GetValue("MaxFilesPerTurn", artifactSettings.MaxFilesPerTurn);
artifactSettings.MaxThreadBytes = artifactSection.GetValue("MaxThreadBytes", artifactSettings.MaxThreadBytes);
artifactSettings.MaxUploadBytes = artifactSection["MaxUploadBytes"] is { Length: > 0 }
    ? artifactSection.GetValue("MaxUploadBytes", artifactSettings.MaxUploadBytes)
    : Math.Min(artifactSettings.MaxUploadBytes, artifactSettings.MaxFileBytes);
artifactSettings.MaxAttachmentsPerMessage = artifactSection.GetValue("MaxAttachmentsPerMessage", artifactSettings.MaxAttachmentsPerMessage);
artifactSettings.MaxPromptAttachmentBytes = artifactSection.GetValue("MaxPromptAttachmentBytes", artifactSettings.MaxPromptAttachmentBytes);
artifactSettings.MaxPromptAttachments = artifactSection.GetValue("MaxPromptAttachments", artifactSettings.MaxPromptAttachments);
var artifactS3Section = artifactSection.GetSection("S3");
artifactSettings.S3.Endpoint = artifactS3Section.GetValue<string?>("Endpoint");
artifactSettings.S3.Bucket = artifactS3Section.GetValue<string?>("Bucket");
artifactSettings.S3.Region = artifactS3Section.GetValue<string?>("Region") is { Length: > 0 } s3Region
    ? s3Region
    : artifactSettings.S3.Region;
artifactSettings.S3.AccessKeyId = artifactS3Section.GetValue<string?>("AccessKeyId");
artifactSettings.S3.SecretAccessKey = artifactS3Section.GetValue<string?>("SecretAccessKey");
artifactSettings.S3.KeyPrefix = artifactS3Section["KeyPrefix"] is not null
    ? artifactS3Section["KeyPrefix"]!
    : artifactSettings.S3.KeyPrefix;
artifactSettings.S3.ForcePathStyle = artifactS3Section.GetValue("ForcePathStyle", artifactSettings.S3.ForcePathStyle);
artifactSettings.Validate();
builder.Services.AddSingleton(artifactSettings);
var appStorageSettings = new Meshstead.Apps.AppStorageSettings();
var appStorageSection = builder.Configuration.GetSection(Meshstead.Apps.AppStorageSettings.Section);
appStorageSettings.MaxDatabaseBytes = appStorageSection.GetValue("MaxDatabaseBytes", appStorageSettings.MaxDatabaseBytes);
appStorageSettings.MaxFileBytes = appStorageSection.GetValue("MaxFileBytes", appStorageSettings.MaxFileBytes);
appStorageSettings.MaxFilesPerApp = appStorageSection.GetValue("MaxFilesPerApp", appStorageSettings.MaxFilesPerApp);
appStorageSettings.MaxTotalFileBytesPerApp = appStorageSection.GetValue("MaxTotalFileBytesPerApp", appStorageSettings.MaxTotalFileBytesPerApp);
appStorageSettings.Validate();
builder.Services.AddSingleton(appStorageSettings);
if (artifactSettings.IsS3Configured)
{
    builder.Services.AddHttpClient("s3-artifacts")
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        .RemoveAllLoggers();
    builder.Services.AddSingleton<IArtifactFileStore>(sp => new Meshstead.Artifacts.S3.S3ArtifactFileStore(
        artifactSettings,
        () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("s3-artifacts"),
        sp.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Artifacts.S3.S3ArtifactKnownSecrets>();
}
else
{
    builder.Services.AddSingleton<IArtifactFileStore, FileSystemArtifactFileStore>();
}
// How long backups keep a deleted chat: the delete dialog says it, and dead letters expire after it too.
var backupSettings = BackupSettings.Read(builder.Configuration);
builder.Services.AddSingleton(backupSettings);
// Erases a deleted chat from the database (DeleteThreadHandler); a deleted room erases each of its chats this way (DeleteRoomHandler).
builder.Services.AddScoped<Meshstead.Web.Lifecycle.ThreadEraser>();
// The files shared into chats, read only through here (visibility and the thread checked on every read).
builder.Services.AddScoped<ChatArtifactStore>();
builder.Services.AddScoped<Meshstead.Apps.AppStore>();
builder.Services.AddSingleton<Meshstead.Apps.AppSqliteService>();
builder.Services.AddSingleton<Meshstead.Web.Apps.AppFileUploadService>();
builder.Services.AddScoped<ThreadActivityReader>();
// Skills, read only through here (SkillReach decides what a conversation may use).
builder.Services.AddScoped<SkillStore>();
// A singleton, as TurnWriter is: it opens a scope of its own for each read and write.
builder.Services.AddSingleton<Meshstead.Skills.SkillReviewer>();
builder.Services.AddSingleton<Meshstead.Memories.MemoryLearner>();
builder.Services.AddSingleton<Meshstead.Memories.MemoryReconciler>();
builder.Services.TryAddSingleton<IBundledSkills, MeshsteadBundledSkills>();
// When a long thread is summarised; provider and model default to the agent's own.
builder.Services.AddSingleton(_ =>
{
    var s = builder.Configuration.GetSection("Meshstead:Compaction");
    var defaults = new CompactionSettings();
    return new CompactionSettings
    {
        Threshold = s.GetValue("Threshold", defaults.Threshold),
        AssumedWindow = s.GetValue("AssumedWindow", defaults.AssumedWindow),
        TailShare = s.GetValue("TailShare", defaults.TailShare),
        MaxSummaryTokens = s.GetValue("MaxSummaryTokens", defaults.MaxSummaryTokens),
        MaxInputChars = s.GetValue("MaxInputChars", defaults.MaxInputChars),
        Provider = s.GetValue<string?>("Provider"),
        Model = s.GetValue<string?>("Model"),
        PruneOldToolOutputs = s.GetValue("PruneOldToolOutputs", defaults.PruneOldToolOutputs),
        PruneThreshold = s.GetValue("PruneThreshold", defaults.PruneThreshold),
        PruneKeepRecentSteps = s.GetValue("PruneKeepRecentSteps", defaults.PruneKeepRecentSteps),
        PruneMinOutputChars = s.GetValue("PruneMinOutputChars", defaults.PruneMinOutputChars),
        EnableMcpToolFolding = s.GetValue("EnableMcpToolFolding", defaults.EnableMcpToolFolding),
        McpFoldMinTools = s.GetValue("McpFoldMinTools", defaults.McpFoldMinTools),
        McpFoldContextShare = s.GetValue("McpFoldContextShare", defaults.McpFoldContextShare),
        MaxCompactionWindow = s.GetValue("MaxCompactionWindow", defaults.MaxCompactionWindow),
    };
});
// What overflow errors taught about models' windows; kept until restart.
builder.Services.AddSingleton<ContextWindows>();
builder.Services.AddSingleton<ProviderSkips>();
builder.Services.AddMeshsteadTools(builder.Configuration);
builder.Services.AddSingleton<Meshstead.Advisors.IAdvisorService, Meshstead.Agent.Advisors.AdvisorService>();
builder.Services.AddSingleton<Meshstead.Tools.Mcp.IMcpElicitationNotifier, Meshstead.Web.Mcp.HubMcpElicitationNotifier>();
builder.Services.AddSingleton<Meshstead.ImageGen.IImageGenProviderResolver, Meshstead.Web.ImageGen.ProviderDirectoryImageGenResolver>();
builder.Services.AddSingleton<Meshstead.ImageGen.IChatGptImageGenAccess, Meshstead.Web.ImageGen.ChatGptAccountImageGenAccess>();
builder.Services.AddSingleton<Meshstead.Decisions.IDecisionTransport, Meshstead.Tools.GuardedDecisionTransport>();
builder.Services.AddSingleton<Meshstead.Decisions.IDecisionProvider, Meshstead.Decisions.GeminiDecisionProvider>();
builder.Services.AddSingleton<Meshstead.Decisions.IDecisionProvider, Meshstead.Decisions.JevDecisionProvider>();
builder.Services.AddSingleton<Meshstead.Decisions.IDecisionProviderResolver, Meshstead.Web.Decisions.ProviderDirectoryDecisionResolver>();
builder.Services.AddSingleton<Meshstead.Decisions.IDecisionClassifier, Meshstead.Decisions.DecisionClassifierService>();
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Decisions.DecisionClassifierKeySecret>();
// The plugins in the box, each named here once and nowhere else in the core.
builder.Services.AddMeshsteadPlugin(new Meshstead.Plugins.HomeAssistant.HomeAssistantPlugin());
builder.Services.AddMeshsteadPlugin(new Meshstead.Plugins.GitHub.GitHubPlugin());
builder.Services.AddMeshsteadPlugin(new Meshstead.MailCalendar.MailCalendarPlugin());
// The egress gate reads the org's switch and the room's kind from the store: AddSingleton, so it replaces the tools module's closed
// default (which TryAdd'ed one that reads everything as off). A singleton with a query session of its own per read.
builder.Services.AddSingleton<IEgressPolicySource, Meshstead.Web.Egress.MartenEgressPolicySource>();
// The sandbox client sends the agent's container flag with every request for its workspace: from the store, so AddSingleton replaces the
// tools module's default (which TryAdd'ed one that sends nothing). A singleton with a query session of its own per read.
builder.Services.AddSingleton<Meshstead.Tools.IMachineFlags, Meshstead.Web.Admin.MartenMachineFlags>();
builder.Services.AddSingleton(_ =>
{
    var s = builder.Configuration.GetSection("Meshstead:Engagement");
    return new Meshstead.Addressing.EngagementSettings
    {
        Idle = TimeSpan.FromMinutes(s.GetValue("IdleMinutes", Meshstead.Addressing.EngagementSettings.DefaultIdle.TotalMinutes)),
        DriftMessages = s.GetValue("DriftMessages", Meshstead.Addressing.EngagementSettings.DefaultDriftMessages),
        Debounce = TimeSpan.FromSeconds(s.GetValue("DebounceSeconds", Meshstead.Addressing.EngagementSettings.DefaultDebounce.TotalSeconds)),
    };
});
// The one job setting: the most tokens one job may spend on a day in its owner's zone.
builder.Services.AddSingleton(_ => JobConfiguration.Read(builder.Configuration));
builder.Services.AddSignalR()
    .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
    .AddHubOptions<Meshstead.Web.Devices.NodeHub>(o =>
    {
        o.KeepAliveInterval = TimeSpan.FromSeconds(Meshstead.NodeProtocol.NodeLimits.KeepAliveSeconds);
        o.MaximumReceiveMessageSize = Meshstead.NodeProtocol.NodeLimits.MaxHubFrameBytes;
    });
builder.Services.AddSingleton<ConnectionRegistry>();
builder.Services.AddScoped<Meshstead.Devices.UserDeviceStore>();
builder.Services.AddScoped<Meshstead.WorkspaceBindings.WorkspaceBindingStore>();
builder.Services.AddScoped<Meshstead.Agents.ExternalAgentSessionStore>();
builder.Services.AddSingleton<Meshstead.WorkspaceBindings.IWorkspaceBindingReader, Meshstead.WorkspaceBindings.StoreWorkspaceBindingReader>();
builder.Services.AddSingleton<Meshstead.Agents.IExternalAgentSessionAccess, Meshstead.Agents.StoreExternalAgentSessionAccess>();
builder.Services.AddSingleton<Meshstead.Agents.A2aTurnCancellationRegistry>();
builder.Services.AddSingleton<Meshstead.Agents.IA2aAgentClient, Meshstead.Tools.A2a.A2aAgentClient>();
builder.Services.AddScoped<Meshstead.Tools.A2a.A2aAgentSecretStore>();
builder.Services.AddScoped<Meshstead.Agents.IA2aAgentSecretReader, Meshstead.Tools.A2a.A2aAgentSecretStore>();
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Tools.A2a.A2aKnownSecrets>();
builder.Services.AddSingleton<Meshstead.Web.Devices.NodeConnectionRegistry>();
builder.Services.AddSingleton<Meshstead.Web.Devices.HubNodeApprovalNotifier>();
builder.Services.AddSingleton<Meshstead.Devices.INodeApprovalNotifier>(sp => sp.GetRequiredService<Meshstead.Web.Devices.HubNodeApprovalNotifier>());
builder.Services.AddSingleton<Meshstead.Web.Devices.NodeBridge>();
builder.Services.AddSingleton<Meshstead.Devices.INodeBridge>(sp => sp.GetRequiredService<Meshstead.Web.Devices.NodeBridge>());
builder.Services.AddSingleton<Meshstead.Turns.IAcpPermissionCoordinator>(sp => sp.GetRequiredService<Meshstead.Web.Devices.NodeBridge>());
builder.Services.AddSingleton(sp => RoomMembershipCache.For(sp.GetRequiredService<IDocumentStore>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<HubTurnNotifier>();
builder.Services.AddSingleton<ChannelTurnNotifier>();
builder.Services.AddSingleton<Meshstead.Web.OpenAiApi.OpenAiTurnTap>();
builder.Services.AddSingleton<HubRoomNotifier>();
builder.Services.AddSingleton<Meshstead.Boards.IBoardChangeNotifier, Meshstead.Web.Boards.HubBoardChangeNotifier>();
builder.Services.AddSingleton<Meshstead.Tools.IListChangeNotifier, Meshstead.Web.Lists.HubListChangeNotifier>();
builder.Services.AddSingleton<IThreadActivityNotifier, HubThreadActivityNotifier>();
builder.Services.AddSingleton<ITurnNotifier>(sp => sp.GetRequiredService<Meshstead.Web.OpenAiApi.OpenAiTurnTap>());
builder.Services.AddHttpClient("voice")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton(_ => Meshstead.Voice.VoiceDefaults.Read(builder.Configuration));
builder.Services.AddSingleton(sp =>
    new Meshstead.Voice.OpenAiVoiceClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("voice")));
builder.Services.AddSingleton(sp =>
    new Meshstead.Voice.ElevenLabsVoiceClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("voice")));
builder.Services.AddSingleton<Meshstead.Voice.EdgeTtsClient>();
builder.Services.AddSingleton<Meshstead.Voice.IVoiceClient, Meshstead.Voice.CompositeVoiceClient>();
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Voice.VoiceKeySecret>();
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Gifs.GifKeySecret>();
builder.Services.AddHttpClient(Meshstead.Web.Chat.KlipyClient.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton<Meshstead.Web.Chat.IKlipyClient, Meshstead.Web.Chat.KlipyClient>();
builder.Services.AddSingleton<Meshstead.Web.Voice.VoiceService>();
// Core delivery & Web Push: install-wide VAPID keys, strict allow-listed client (no redirects), and Web Push channel marker.
builder.Services.AddSingleton<VapidKeyStore>();
builder.Services.AddSingleton<IDeliveryChannel, WebPushChannel>();
builder.Services.AddHttpClient("web-push").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
});
builder.Services.AddSingleton<IWebPushTransport, WebPushTransport>();
builder.Services.AddHttpClient("external-memory")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton(sp =>
    new Meshstead.Memories.HttpExternalMemoryProvider(
        sp.GetRequiredService<IDocumentStore>(),
        sp.GetRequiredService<Meshstead.Secrets.ISecretProtector>(),
        () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("external-memory"),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Meshstead.Memories.HttpExternalMemoryProvider>>()));
builder.Services.AddSingleton<Meshstead.Tools.Memories.McpExternalMemoryProvider>();
builder.Services.AddSingleton<Meshstead.Memories.IExternalMemoryProvider, Meshstead.Tools.Memories.CompositeExternalMemoryProvider>();
// Messaging channels: shared channel contract, Telegram Bot API adapter, secret scrubbing, inbound processor, and polling worker.
builder.Services.AddHttpClient("telegram")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton<ITelegramBotApi>(sp => new TelegramBotApiClient(
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("telegram")));
builder.Services.AddSingleton<TelegramChannel>();
builder.Services.AddSingleton<IMessagingChannel>(sp => sp.GetRequiredService<TelegramChannel>());
builder.Services.AddSingleton<IDeliveryChannel>(sp => sp.GetRequiredService<TelegramChannel>());
builder.Services.AddHttpClient("discord")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton<IDiscordBotApi>(sp => new DiscordBotApiClient(
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("discord")));
builder.Services.AddSingleton<IDiscordGatewayClient, DiscordGatewayClient>();
builder.Services.AddSingleton<DiscordChannel>();
builder.Services.AddSingleton<IMessagingChannel>(sp => sp.GetRequiredService<DiscordChannel>());
builder.Services.AddSingleton<IDeliveryChannel>(sp => sp.GetRequiredService<DiscordChannel>());
builder.Services.AddHttpClient("slack")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton<ISlackApi>(sp => new SlackApiClient(
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("slack")));
builder.Services.AddSingleton<ISlackSocketClient, SlackSocketClient>();
builder.Services.AddSingleton<SlackChannel>();
builder.Services.AddSingleton<IMessagingChannel>(sp => sp.GetRequiredService<SlackChannel>());
builder.Services.AddSingleton<IDeliveryChannel>(sp => sp.GetRequiredService<SlackChannel>());
builder.Services.AddSingleton<Meshstead.Web.Channels.Bridges.IBridgeHttpSender>(sp =>
    new Meshstead.Web.Channels.Bridges.GuardedBridgeHttpSender(sp.GetRequiredService<Meshstead.Tools.GuardFloor>()));
builder.Services.AddSingleton<ChannelDirectory>();
builder.Services.AddHostedService<Meshstead.Web.Channels.Bridges.BridgeDirectoryWarmupService>();
builder.Services.AddSingleton<ChannelSecretStore>();
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets>(sp => sp.GetRequiredService<ChannelSecretStore>());
builder.Services.AddSingleton<IChannelInboundSink, ChannelInboundProcessor>();
builder.Services.AddSingleton<TelegramPollingSignal>();
builder.Services.AddHostedService<TelegramPollingService>();
builder.Services.AddSingleton<DiscordGatewaySignal>();
builder.Services.AddHostedService<DiscordGatewayService>();
builder.Services.AddSingleton<SlackSocketSignal>();
builder.Services.AddHostedService<SlackSocketService>();
builder.Services.AddSingleton<Meshstead.Tools.Admin.IChannelConfigReloadNotifier, ChannelConfigReloadNotifier>();
// Providers come from configuration and from what admins store in the app (keys encrypted with Data
// Protection, so they are readable only by this install); configuration wins.
builder.Services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
builder.Services.AddSingleton<Meshstead.Auth.ITotpSecretProtector, DataProtectionTotpSecretProtector>();
builder.Services.AddSingleton(sp => new ProviderDirectory(ProviderConfiguration.Read(sp.GetRequiredService<IConfiguration>()),
    sp.GetRequiredService<IDocumentStore>(), sp.GetRequiredService<ISecretProtector>()));
builder.Services.AddSingleton<OpenAiCompatibleClientFactory>(sp => new OpenAiCompatibleClientFactory(sp.GetRequiredService<ProviderDirectory>(),
    accounts: sp.GetRequiredService<Meshstead.Providers.ChatGpt.ChatGptAccounts>()));
builder.Services.AddSingleton<IAgentChatClientFactory>(sp => sp.GetRequiredService<OpenAiCompatibleClientFactory>());
builder.Services.AddSingleton<IProviderConnectionTester>(sp => sp.GetRequiredService<OpenAiCompatibleClientFactory>());
builder.Services.AddHttpClient(LocalProviderDiscovery.HttpClientName, client => client.Timeout = LocalProviderDiscovery.ProbeTimeout)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton(sp => new LocalProviderDiscovery(
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient(LocalProviderDiscovery.HttpClientName)));
builder.Services.AddSingleton<ILocalProviderDiscovery>(sp => sp.GetRequiredService<LocalProviderDiscovery>());
builder.Services.AddSingleton<Meshstead.Tools.SystemMail.ISystemEmailSender, Meshstead.Tools.SystemMail.SmtpSystemEmailSender>();
builder.Services.AddSingleton<Meshstead.Agents.IAgentProviderCatalog>(sp =>
    new Meshstead.Web.Admin.AgentRules.ChatClientProviderCatalog(
        sp.GetRequiredService<IAgentChatClientFactory>(),
        sp.GetRequiredService<ProviderDirectory>()));
// Every provider key is a secret web_fetch won't send out in an address.
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets>(sp => sp.GetRequiredService<ProviderDirectory>());
builder.Services.AddSingleton<Meshstead.Orgs.IProviderPricingHints>(sp =>
    new Meshstead.Providers.ProviderDirectoryPricingHints(sp.GetRequiredService<ProviderDirectory>()));
builder.Services.AddSingleton<Meshstead.Orgs.ISpendCapEnforcer, Meshstead.Orgs.MartenSpendCapEnforcer>();
// A linked ChatGPT account: its tokens are held secrets too, kept out of prompts and tool output like keys.
builder.Services.AddSingleton(sp => new Meshstead.Providers.ChatGpt.ChatGptAuth(new HttpClient(),
    sp.GetRequiredService<ILogger<Meshstead.Providers.ChatGpt.ChatGptAuth>>()));
builder.Services.AddSingleton(sp => new Meshstead.Providers.ChatGpt.ChatGptAccounts(sp.GetRequiredService<IDocumentStore>(),
    sp.GetRequiredService<ISecretProtector>(), sp.GetRequiredService<Meshstead.Providers.ChatGpt.ChatGptAuth>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets>(sp => sp.GetRequiredService<Meshstead.Providers.ChatGpt.ChatGptAccounts>());
builder.Services.AddSingleton<Meshstead.Web.Admin.ChatGptSignIns>();
builder.Services.AddHttpClient(Meshstead.Auth.OidcClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton(sp => new Meshstead.Auth.OidcClient(
    () => sp.GetRequiredService<IHttpClientFactory>().CreateClient(Meshstead.Auth.OidcClient.HttpClientName),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Auth.OidcKnownSecrets>();
builder.Services.Configure<Meshstead.Connections.OAuthClientFallbackOptions>(opts =>
    builder.Configuration.GetSection(Meshstead.Connections.OAuthClientFallbackOptions.Section).Bind(opts.Providers));
builder.Services.AddSingleton<Meshstead.Connections.IOAuthClientResolver, Meshstead.Connections.OAuthClientResolver>();
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Connections.OAuthClientsKnownSecrets>();
builder.Services.AddHttpClient("oauth-connect", client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .RemoveAllLoggers();
builder.Services.AddSingleton<Meshstead.Web.OAuth.IOAuthCodeExchanger, Meshstead.Web.OAuth.HttpOAuthCodeExchanger>();
builder.Services.AddScoped<Meshstead.Web.OAuth.IOAuthTokenRevoker, Meshstead.Web.OAuth.HttpOAuthTokenRevoker>();
builder.Services.AddSingleton<Meshstead.Secrets.EphemeralSecretRefresher>();
builder.Services.AddSingleton<Meshstead.Connections.IConnectionOAuthRefresher, Meshstead.Web.OAuth.OAuthCodeExchangerAdapter>();
builder.Services.AddSingleton<Meshstead.Connections.ConnectionTokenRefresher>();
builder.Services.Configure<Meshstead.Knowledge.KnowledgeSyncOptions>(
    builder.Configuration.GetSection(Meshstead.Knowledge.KnowledgeSyncOptions.Section));
builder.Services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Knowledge.KnowledgeSourceKnownSecrets>();
builder.Services.AddScoped<Meshstead.Knowledge.IKnowledgeEmbeddingDispatcher, Meshstead.Web.Knowledge.WolverineKnowledgeEmbeddingDispatcher>();
builder.Services.AddScoped<Meshstead.Knowledge.IKnowledgeGitUrlValidator, Meshstead.Web.Knowledge.KnowledgeGitUrlValidator>();
builder.Services.AddScoped<Meshstead.Knowledge.DirectoryKnowledgeSyncer>();
builder.Services.AddScoped<Meshstead.Knowledge.GitKnowledgeSyncer>();
builder.Services.AddScoped<Meshstead.Knowledge.IKnowledgeWriteback, Meshstead.Knowledge.KnowledgeWritebackService>();
builder.Services.AddSingleton<Meshstead.Web.Knowledge.KnowledgeSyncCoordinator>();
var embeddingSettings = new Meshstead.Memories.EmbeddingSettings();
builder.Configuration.GetSection(Meshstead.Memories.EmbeddingSettings.Section).Bind(embeddingSettings);
builder.Services.AddSingleton(embeddingSettings);
builder.Services.AddSingleton(sp => new DynamicEmbedder(
    sp.GetRequiredService<IDocumentStore>(),
    sp.GetRequiredService<ProviderDirectory>(),
    sp.GetRequiredService<Meshstead.Memories.EmbeddingSettings>(),
    clock: sp.GetRequiredService<TimeProvider>(),
    spendCaps: sp.GetRequiredService<Meshstead.Orgs.ISpendCapEnforcer>()));
builder.Services.AddSingleton<Meshstead.Memories.IEmbedder>(sp => sp.GetRequiredService<DynamicEmbedder>());
builder.Services.AddSingleton<Meshstead.Memories.IEmbeddingCacheInvalidator>(sp => sp.GetRequiredService<DynamicEmbedder>());

builder.Services.AddMarten(sp =>
    {
        var config = sp.GetRequiredService<IConfiguration>();
        var connectionString = config.GetConnectionString("Meshstead")
            ?? throw new InvalidOperationException("ConnectionStrings:Meshstead is not configured.");

        var opts = new Marten.StoreOptions();
        opts.Connection(connectionString);
        // Persistent: an install created under an older name keeps its schema through this setting.
        opts.DatabaseSchemaName = DatabaseSettings.Schema(config);
        if (embeddingSettings.Configured)
            opts.Storage.ExtendedSchemaObjects.Add(new Weasel.Postgresql.Extension("vector"));

        var maintenance = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString;
        opts.CreateDatabasesForTenants(c => c.MaintenanceDatabase(maintenance).ForTenant().CheckAgainstPgDatabase());

        opts.Events.UseMandatoryStreamTypeDeclaration = true;
        // Rich append: inline projections need IEvent.Version (MessageRecord.Version is the thread order).
        opts.Events.AppendMode = EventAppendMode.Rich;
        opts.Events.AddMaskingRuleForProtectedInformation<MessagePosted>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<MessageEdited>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<TurnStepDecided>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<ToolCallCompleted>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<TurnPartAdded>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<TurnSteered>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<TurnChecklistUpdated>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<ApprovalRequested>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<TurnFailed>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<TurnStepRetried>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<ThreadCompacted>(MessageRedaction.Mask);
        opts.Events.AddMaskingRuleForProtectedInformation<ThreadContinuedFrom>(MessageRedaction.Mask);
        opts.DisableNpgsqlLogging = true;

        opts.Schema.For<Person>().Index(p => p.OrgId).Index(p => p.Email, idx => idx.Casing = Marten.Schema.ComputedIndex.Casings.Lower);
        opts.Schema.For<Meshstead.Core.SystemMail.SystemEmailSetting>().Identity(s => s.OrgId);
        opts.Schema.For<Meshstead.Core.SystemMail.AdminAlertCooldown>().Identity(c => c.Id);
        opts.Schema.For<OrgGroup>().Index(g => g.OrgId);
        opts.Schema.For<Meshstead.Auth.OidcProviderConfig>().Identity(c => c.OrgId);
        opts.Schema.For<Meshstead.Auth.ExternalLoginLink>()
            .Index(l => l.PersonId)
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Auth.ExternalLoginLink.UniqueIndex, l => l.OrgId, l => l.Issuer, l => l.Subject);
        opts.Schema.For<Meshstead.Auth.OidcFlowState>().Index(s => s.ExpiresAt);
        opts.Schema.For<Meshstead.Connections.OAuthClientsConfig>().Identity(c => c.OrgId);
        opts.Schema.For<Meshstead.Connections.OAuthConnectFlowState>().Index(s => s.ExpiresAt);
        opts.Schema.For<Meshstead.Auth.UserSession>().Index(s => s.PersonId).Index(s => s.ExpiresAt);
        opts.Schema.For<Meshstead.Auth.UserTotp>()
            .Index(t => t.OrgId)
            .Index(t => t.PersonId)
            .UseOptimisticConcurrency(true);
        // Two registrations with one invite can race; the claim is version-checked, so the loser is refused, never a second login.
        opts.Schema.For<Invite>().Index(i => i.PersonId).UseOptimisticConcurrency(true);
        opts.Schema.For<EmailVerificationToken>()
            .Index(t => t.PersonId)
            .Index(t => t.ExpiresAt)
            .UseOptimisticConcurrency(true);
        // Leave, the people list and a transfer can race; the loser gets a 409, never a last write that puts someone back.
        opts.Schema.For<Room>().Index(r => r.OrgId).UseOptimisticConcurrency(true);
        // Ids only, never a name (see RoomRecords). The audit outlives the room; notices go with it.
        opts.Schema.For<RoomNotice>().Index(n => n.RoomId);
        opts.Schema.For<RoomAudit>().Index(a => a.RoomId).Index(a => a.OrgId).Index(a => a.At);
        // An admin's acts on the org's jobs: ids only, never a name (see OrgAudit). Read by org.
        opts.Schema.For<OrgAudit>().Index(a => a.OrgId).Index(a => a.At);
        // An admin's acts on one agent's settings (containers in its machine): ids only, never a name (see AgentAudit). Read by org.
        opts.Schema.For<AgentAudit>().Index(a => a.OrgId).Index(a => a.At);
        // The addresses on an org's network Meshstead may reach: one per org, host and port, so of two admins listing one new address at
        // the same moment one loses (a 409), under a fixed index name so the writer can tell this violation from any other. Read by org
        // and by (org, host, port), both on this index, which leads with the org.
        opts.Schema.For<InternalDestination>()
            .UniqueIndex(UniqueIndexType.Computed, InternalDestinations.UniqueIndex, d => d.OrgId, d => d.Host, d => d.Port);
        opts.Schema.For<Meshstead.Egress.WorkspaceEgressGrant>()
            .Index(g => g.OrgId)
            .Index(g => g.WorkspaceKey)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Egress.EgressApprovalRequest>()
            .Index(r => r.ThreadId)
            .Index(r => r.OrgId)
            .UseOptimisticConcurrency(true);
        // Who allowed or removed one, and when: kept after the entry goes. Read by org.
        opts.Schema.For<DestinationAudit>().Index(a => a.OrgId).Index(a => a.At);
        // A person's connection and its sealed secret: one connection per org, owner and kind, so connecting again replaces it and two
        // saves at the same moment leave one (the loser is a ConnectionRaceException, a 409), under a fixed index name so the writer can
        // tell this violation from any other. Found and listed by org and owner, both on this index. The blob has no
        // index: it is loaded by the id its connection holds. Both are read and written only by ConnectionStore.
        opts.Schema.For<Meshstead.Connections.Connection>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Connections.ConnectionStore.UniqueIndex, c => c.OrgId, c => c.Owner, c => c.Kind)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Connections.PendingOAuthRevocation>()
            .Index(r => r.CreatedAt)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Secrets.UserSecret>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Secrets.UserSecretStore.UniqueIndex, s => s.OrgId, s => s.Owner, s => s.Name);
        opts.Schema.For<Meshstead.Vault.VaultRequest>()
            .Index(v => v.ThreadId)
            .Index(v => v.OrgId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Config.AdminConfigRequest>()
            .Index(r => r.ThreadId)
            .Index(r => r.OrgId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.MailCalendar.MailCalConfigRequest>()
            .Index(r => r.ThreadId)
            .Index(r => r.OrgId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Mcp.McpServer>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Tools.Mcp.McpServerStore.UniqueIndex, m => m.OrgId, m => m.Slug)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Extensions.ExtensionPack>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Tools.Extensions.ExtensionPackStore.UniqueIndex, p => p.OrgId, p => p.Slug)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Mcp.McpOAuthToken>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Tools.Mcp.McpOAuthTokenStore.UniqueIndex, t => t.OrgId, t => t.PersonId, t => t.ServerId)
            .Index(t => new { t.OrgId, t.ServerId })
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.MailCalendar.MailCalAccount>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.MailCalendar.MailCalAccountStore.UniqueIndex, a => a.OrgId, a => a.Owner, a => a.NormalizedLabel);
        opts.Schema.For<Meshstead.Webhooks.InboundWebhook>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Tools.Webhooks.InboundWebhookStore.UniqueSlugIndex, w => w.Slug)
            .Index(w => w.OrgId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Webhooks.InboundWebhookStats>()
            .Index(s => s.OrgId);
        opts.Schema.For<Meshstead.Webhooks.WebhookDeliveryReceipt>()
            .Index(r => r.ExpiresAt)
            .Index(r => r.WebhookId);
        opts.Schema.For<Meshstead.Webhooks.WebhookPayloadDoc>()
            .Index(p => p.ExpiresAt)
            .Index(p => p.WebhookId);
        opts.Schema.For<Meshstead.Connections.SecretBlob>();
        opts.Schema.For<Meshstead.WorkspaceBindings.SshWorkspaceTarget>()
            .UseOptimisticConcurrency(true)
            .Index(x => x.OrgId)
            .Index(x => x.OwnerPersonId);
        opts.Schema.For<Meshstead.BrowserProfiles.BrowserProfile>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Tools.BrowserProfiles.BrowserProfileStore.UniqueIndex, p => p.OrgId, p => p.Owner, p => p.ScopeKey)
            .UseOptimisticConcurrency(true);
        // Every writer of the org (the jobs switch, workspace network) loads it and stores the whole document. Without a
        // version check the last write wins: two identical switch requests each leave an audit row, and an unrelated save can put the
        // switch back behind the row that says it changed. The loser of a race is a 409 (MapMartenConcurrencyFailuresToConflict).
        opts.Schema.For<Organization>().UseOptimisticConcurrency(true);
        opts.Schema.For<ConversationThread>().Index(t => t.RoomId);
        opts.Schema.For<MessageRecord>().Index(m => new { m.ThreadId, m.Version });
        opts.Schema.For<MessageRecord>().Index(m => new { m.OrgId, m.RoomId, m.At });
        opts.Schema.For<MessageRecord>().FullTextIndex(m => m.Text);
        opts.Schema.For<TurnStepRecord>().Index(s => s.ThreadId);
        // Erased by thread when a chat is deleted.
        opts.Schema.For<TurnRecord>().Index(t => t.ThreadId);
        opts.Schema.For<TurnLeaseRecord>()
            .Index(l => l.ThreadId)
            .Index(l => l.UpdatedAt)
            .UseOptimisticConcurrency(true);
        // A person's "Hide for me": deleted with the chat.
        opts.Schema.For<HiddenThread>().Index(h => h.ThreadId).Index(h => h.PersonId);
        opts.Schema.For<ThreadReadCursor>().Index(c => c.ThreadId).Index(c => c.PersonId).Index(c => new { c.PersonId, c.RoomId });
        opts.Schema.For<ThreadNotificationPref>().Index(p => p.ThreadId).Index(p => p.PersonId).Index(p => new { p.PersonId, p.RoomId });
        opts.Schema.For<RoomNotificationPref>().Index(p => p.RoomId).Index(p => p.PersonId);
        // A deleted chat's record: ids, times and a flag, never a title, text or count. Kept; the org's admins are told only how many.
        opts.Schema.For<ThreadDeletion>().Index(d => d.OrgId);
        // A deleted room's record: ids, times and counts only, never a name. Kept; a retry finds what is left of the room by it.
        // Two closing steps at once must not write over each other's counts: the loser rolls back and finds it complete.
        opts.Schema.For<RoomDeletion>().Index(d => d.OrgId).UseOptimisticConcurrency(true);
        opts.Schema.For<PersonErasure>().Index(d => d.OrgId).UseOptimisticConcurrency(true);
        // Idiom deviation: marten-advanced-indexes-and-query-optimization says a computed index does not work on a DateTimeOffset
        // and to use .Duplicate(). On Marten 9.59.0 it does: this is a computed index on mt_immutable_timestamptz(data ->> 'At'),
        // and the usage report's `c.At >= since` is generated against that same expression, so Postgres plans it on the index
        // (checked when it was added). .Duplicate() would add a column and rewrite every row to backfill it, for nothing.
        opts.Schema.For<ProviderCallRecord>().Index(c => c.At).Index(c => c.OrgId).Index(c => c.PersonId);
        opts.Schema.For<BackgroundProviderCallRecord>().Index(c => c.At).Index(c => c.OrgId).Index(c => c.PersonId);
        opts.Schema.For<ProviderCallDailyRollup>()
            .UseOptimisticConcurrency(true)
            .Index(r => r.OrgId)
            .Index(r => r.DayStartUtc)
            .Index(r => new { r.OrgId, r.PersonId, r.DayStartUtc });
        opts.Schema.For<CostGovernanceConfig>().Identity(c => c.OrgId).UseOptimisticConcurrency(true);
        // Read on every turn step (the org's agents by name); a computed index, as for Person.OrgId above.
        opts.Schema.For<AgentDefinition>().Index(a => a.OrgId);
        opts.Schema.For<ThreadSummaryRecord>().Index(s => s.ThreadId);
        opts.Schema.For<ToolRun>().Index(r => r.ThreadId);
        // A file shared into a chat: loaded by id, listed by thread, counted by turn. Read only through ChatArtifactStore.
        opts.Schema.For<ChatArtifact>().Index(a => a.ThreadId).Index(a => a.TurnId);
        // User-uploaded multimodal chat attachments: indexed by thread, message, and creation time (for draft sweeping), version-checked so claims cannot race.
        opts.Schema.For<ChatAttachment>().Index(a => a.ThreadId).Index(a => a.MessageId).Index(a => a.CreatedAt).UseOptimisticConcurrency(true);
        // A tool result too long to inline on events/steps, kept once here and read only through ArtifactStore.
        opts.Schema.For<Artifact>().Index(a => a.ThreadId).Index(a => new { a.OrgId, a.CreatedAt });
        // A turn's checkpoint record: listed by thread, undone by workspace. A changing call recording its undo point and
        // an undo stamping the same record must not lose each other's write (CheckpointStore retries the loser).
        opts.Schema.For<WorkspaceCheckpoint>().Index(c => c.ThreadId).Index(c => c.Workspace).UseOptimisticConcurrency(true);
        // A turn's before-manifest: found by the turn's id, deleted with its measurement, its undo, its chat or room, or the
        // hourly sweep. Immutable once written: nothing here turns a write into an update.
        opts.Schema.For<TurnBaseline>();
        // What each command that connected did, kept 30 days: insert only. Listed by scope and time (the page, with the scope arm in the
        // query), pruned by time for the whole install, erased by chat when a chat is deleted and by room when a room is.
        // Read and written only by NetworkUseStore.
        opts.Schema.For<NetworkUse>().Index(n => new { n.Scope, n.ClosedAt }).Index(n => n.ClosedAt).Index(n => n.ThreadId).Index(n => n.RoomId);
        opts.Schema.For<StoredProvider>();
        opts.Schema.For<OllamaModelPull>()
            .Index(p => new { p.OrgId, p.ProviderName })
            .Index(p => p.UpdatedAt)
            .UniqueIndex(UniqueIndexType.Computed, OllamaModelPull.UniqueActiveIndex, p => p.OrgId, p => p.ActiveKey)
            .UseOptimisticConcurrency(true);
        // A linked ChatGPT account's tokens, encrypted; one per org.
        opts.Schema.For<Meshstead.Providers.ChatGpt.ChatGptAccountTokens>().UniqueIndex(t => t.OrgId);
        // Personal API keys: looked up by SHA-256 hash on Bearer auth, listed by person.
        opts.Schema.For<Meshstead.ApiKeys.PersonalApiKey>()
            .UniqueIndex(k => k.KeyHash)
            .Index(k => k.PersonId);
        // The org's web search setting: one per org, loaded by the org's id. Its key is encrypted, as a stored provider's is.
        opts.Schema.For<SearchSetting>();
        // The org's image generation setting: one per org, loaded by the org's id.
        opts.Schema.For<Meshstead.ImageGen.ImageGenSetting>();
        // The org's opt-in System-One decision classifier setting: one per org, loaded by the org's id.
        opts.Schema.For<Meshstead.Decisions.DecisionClassifierSetting>().UseOptimisticConcurrency(true);
        // Bounded per-org recent decision classifier audit log (zero prompt content).
        opts.Schema.For<Meshstead.Decisions.DecisionLogRecord>().Index(x => x.OrgId).Index(x => x.At);
        // The org's KLIPY GIF setting: one per org, loaded by the org's id.
        opts.Schema.For<Meshstead.Gifs.GifSetting>();
        // The org's voice (STT & TTS) setting: one per org, loaded by org id.
        opts.Schema.For<Meshstead.Voice.VoiceSettings>();
        // The org's runtime embeddings configuration: one per org, loaded by org id.
        opts.Schema.For<Meshstead.Memories.EmbeddingConfig>().Identity(c => c.OrgId);
        // Skills: a small head found by agent; live names are unique within a reach (LiveKey), under a fixed index name so the
        // conflict handler can tell this violation from any other. A version is found by skill, thread and reach.
        opts.Schema.For<Skill>()
            .Index(s => s.Agent)
            .UniqueIndex(UniqueIndexType.Computed, SkillStore.LiveKeyIndex, s => s.OrgId, s => s.Agent, s => s.LiveKey)
            .UseOptimisticConcurrency(true);
        // One per conversation and agent: what is claimed before a skills review runs.
        opts.Schema.For<SkillReview>().Index(r => r.ThreadId).Index(r => r.RoomId).UseOptimisticConcurrency(true);
        opts.Schema.For<SkillVersion>().Index(v => v.SkillId).Index(v => v.ThreadId).Index(v => v.Reach);
        // When a person last read an agent's recent skill changes: loaded by its id (person and agent), so it needs no index. Registered
        // as every document is, so its table is made with the others at startup rather than on its first use.
        opts.Schema.For<Meshstead.Web.Skills.SkillDigestRead>();
        // Lists are found by owner (Scope) and name. One owner never has two lists of one name, which is also what
        // turns two first adds at the same moment into one list; and two writes to one list can't lose an item.
        opts.Schema.For<SharedList>()
            .Index(l => l.Scope)
            .UniqueIndex(UniqueIndexType.Computed, ListStore.UniqueListIndex, l => l.OrgId, l => l.Scope, l => l.NameKey)
            .UseOptimisticConcurrency(true);
        // What agents remember: found by whose it is. Version-checked, so an edit never brings back one forgotten meanwhile.
        opts.Schema.For<Meshstead.Memories.Memory>().Index(m => new { m.OrgId, m.Scope }).UseOptimisticConcurrency(true);
        // What agents learned from chats: found by org, agent and home; deleted with its chat or room.
        opts.Schema.For<Meshstead.Memories.LearnedMemory>()
            .Index(m => new { m.OrgId, m.Agent, m.Home })
            .Index(m => m.ThreadId)
            .FullTextIndex(m => m.Text)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Memories.ForgottenSource>().Index(f => f.ThreadId);
        opts.Schema.For<Meshstead.Memories.MemoryLearning>().Index(l => l.ThreadId).UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Memories.ExternalMemoryConfig>().Identity(c => c.OrgId);

        opts.Schema.For<Meshstead.Knowledge.KnowledgeCollection>()
            .Index(c => c.OrgId)
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Knowledge.KnowledgeStore.CollectionUniqueIndex, c => c.OrgId, c => c.Slug)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Knowledge.KnowledgeDocument>()
            .Index(d => new { d.OrgId, d.CollectionId })
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Knowledge.KnowledgeStore.DocumentUniqueIndex, d => d.CollectionId, d => d.Path)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Knowledge.KnowledgeChunk>()
            .Index(c => new { c.OrgId, c.CollectionId })
            .Index(c => c.DocumentId)
            .FullTextIndex(c => c.DocumentTitle, c => c.HeadingPath, c => c.Text);

        opts.Schema.For<Meshstead.Apps.MeshsteadApp>()
            .Index(a => a.OrgId)
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Apps.AppStore.SlugUniqueIndex, a => a.OrgId, a => a.Slug)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Apps.AppStateDocument>()
            .Index(d => d.AppId)
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Apps.AppStore.StateKeyUniqueIndex, d => d.AppId, d => d.Key)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Apps.AppFileDocument>()
            .Index(d => d.AppId)
            .UseOptimisticConcurrency(true);

        // A scheduled job: found by owner (the Jobs page), and by what is due (the tick). Postgres plans the due query, lease arm
        // included, on the (state, next run) index by its state prefix, so a Run.ClaimedAt index was dropped: it was never chosen
        // (checked when it was added). Two writers of one job (the tick's claim, a pause, a run ending) must not lose each other's write.
        // Idiom deviation: a computed index on a DateTimeOffset, as ProviderCallRecord's above. The skill says use .Duplicate(); on
        // Marten 9.59.0 the computed index works (mt_immutable_timestamptz).
        opts.Schema.For<Job>().Index(j => j.Owner).Index(j => new { j.State, j.NextRunAt }).UseOptimisticConcurrency(true);
        // A person's jobs failing for a reason not their own (JobFailures): one row per owner and cause, every write version-checked, so
        // of two runs that open or close one outage only one posts its notice.
        opts.Schema.For<JobOutage>().Index(o => o.Owner).UseOptimisticConcurrency(true);
        opts.Schema.For<JobInboxState>().Index(s => s.OrgId).UseOptimisticConcurrency(true);
        opts.Schema.For<PersonChatOrganization>().Index(o => o.OrgId).UseOptimisticConcurrency(true);
        opts.Schema.For<BackgroundProcessWatch>().Index(w => w.ThreadId).UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Subagents.SubagentRun>()
            .Index(r => r.ParentThreadId)
            .Index(r => r.ParentTurnId)
            .Index(r => r.ParentSubagentRunId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Subagents.SubagentStepRecord>()
            .Index(s => new { s.RunId, s.Step })
            .Index(s => s.ParentThreadId);
        opts.Schema.For<Meshstead.Boards.WorkBoard>()
            .Index(b => b.OrgId)
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.Boards.BoardStore.UniqueBoardIndex, b => b.OrgId, b => b.Scope, b => b.LiveNameKey)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Boards.WorkCard>()
            .Index(c => c.OrgId)
            .Index(c => c.BoardId)
            .Index(c => new { c.BoardId, c.Column })
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Boards.WorkCardCommentRecord>()
            .Index(c => c.OrgId)
            .Index(c => c.BoardId)
            .Index(c => c.CardId)
            .Index(c => new { c.CardId, c.CreatedAt });
        // Wolverine.Saga declares `int Version`, so Marten enforces numeric-revision optimistic concurrency automatically
        // (calling UseOptimisticConcurrency(true) on a Saga throws InvalidDocumentException in Marten 9).
        opts.Schema.For<CardWorkflowSaga>();

        // A person's standing rules ("always allow"): one stream each, found by id (StandingApprovals.IdFor), listed by owner.
        opts.Schema.For<StandingApprovalRule>().Index(r => r.Owner).Index(r => r.OrgId)
            // What an admin names a rule by (never its id, which a guessed key would confirm); one rule per handle.
            .Index(r => r.Handle, i => i.IsUnique = true);

        // Delivery & Web Push: install-wide VAPID keys, per-browser push devices, and channel-agnostic delivery records.
        opts.Schema.For<VapidKeys>();
        opts.Schema.For<PushDevice>().Index(d => d.PersonId);
        opts.Schema.For<Meshstead.Delivery.Delivery>()
            .Index(d => d.PersonId)
            .Index(d => d.CreatedAt)
            .Index(d => new { d.ThreadId, d.MessageId })
            .UseOptimisticConcurrency(true);
        // Messaging channels: org bot configs, linked accounts, one-time link codes, message correlation, and button actions.
        opts.Schema.For<ChannelConfig>().Index(c => c.OrgId);
        opts.Schema.For<ChannelBridgeConfig>()
            .UniqueIndex(UniqueIndexType.Computed, ChannelBridgeConfig.UniqueIndex, c => c.OrgId, c => c.Slug)
            .Index(c => c.OrgId)
            .Index(c => c.Slug)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<ChannelAccount>().Index(a => a.PersonId).UniqueIndex(a => a.ChannelId, a => a.ExternalUserId);
        opts.Schema.For<ChannelLinkCode>().Index(c => c.PersonId).UseOptimisticConcurrency(true);
        // Personal companion devices (meshstead-node): looked up by token hash on NodeDevice auth and listed by person/org.
        opts.Schema.For<Meshstead.Devices.UserDevice>()
            .UniqueIndex(d => d.TokenHash)
            .Index(d => d.PersonId)
            .Index(d => d.OrgId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.WorkspaceBindings.WorkspaceBinding>()
            .UniqueIndex(UniqueIndexType.Computed, Meshstead.WorkspaceBindings.WorkspaceBindingStore.UniqueIndex, b => b.OrgId, b => b.WorkspaceKey)
            .Index(b => b.DeviceId)
            .Index(b => b.OwnerPersonId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.WorkspaceBindings.OrphanedWorkspaceRecord>()
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Agents.ExternalAgentSession>()
            .UniqueIndex(
                UniqueIndexType.Computed,
                Meshstead.Agents.ExternalAgentSessionStore.UniqueIndex,
                s => s.OrgId,
                s => s.ThreadId,
                s => s.AgentId,
                s => s.DeviceId)
            .Index(s => s.DeviceId)
            .Index(s => s.OwnerPersonId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<Meshstead.Devices.DevicePairingCode>()
            .Index(c => c.PersonId)
            .Index(c => c.ExpiresAt)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<ChannelMessageLink>().Index(l => l.ThreadId);
        opts.Schema.For<ChannelTopicLink>().Index(t => new { t.ChannelId, t.BotKey, t.ExternalSpaceId, t.ExternalThreadId }, i => i.Name = "idx_channel_topic_lookup");
        opts.Schema.For<ChannelApprovalAction>().Index(a => a.ExpiresAt);

        opts.Projections.Snapshot<ConversationThread>(SnapshotLifecycle.Inline);
        // Inline, so the turn that uses a rule, and the write that revokes it, read it current.
        opts.Projections.Snapshot<StandingApprovalRule>(SnapshotLifecycle.Inline);
        opts.Projections.Add(new MessageRecordProjection(), ProjectionLifecycle.Inline);
        // Inline, so a turn reads its own record current while it holds the thread lock (TurnWriter).
        opts.Projections.Add(new TurnRecordProjection(), ProjectionLifecycle.Inline);
        opts.Projections.Add(new TurnStepRecordProjection(), ProjectionLifecycle.Inline);
        opts.Projections.Add(new ProviderCallRecordProjection(), ProjectionLifecycle.Inline);
        // Inline, so the next step reads the summary its compaction just wrote.
        opts.Projections.Add(new ThreadSummaryRecordProjection(), ProjectionLifecycle.Inline);
        // Inline, so a file is there to fetch as soon as the part that shared it is.
        opts.Projections.Add(new ChatArtifactProjection(), ProjectionLifecycle.Inline);

        var uniqueConflicts = new Dictionary<string, (string Title, string LogLabel)>(StringComparer.Ordinal)
        {
            [SkillStore.LiveKeyIndex] = (SkillCopy.NameTakenNow, "one skill name"),
            [ConnectionStore.UniqueIndex] = (ConnectionRaceException.Race, "one person's connection of a kind"),
            [InternalDestinations.UniqueIndex] = (Meshstead.Web.Connections.PutServiceConnectionEndpoint.DestinationRace, "one org's internal destination"),
            [Meshstead.Secrets.UserSecretStore.UniqueIndex] = ("A secret with this name was saved at the same moment.", "one person's saved secret"),
            [Meshstead.Tools.Mcp.McpServerStore.UniqueIndex] = ("An MCP server with this slug was saved at the same moment.", "an MCP server slug"),
            [Meshstead.Tools.Extensions.ExtensionPackStore.UniqueIndex] = ("An extension pack with this slug was installed at the same moment.", "an extension pack slug"),
            [Meshstead.Tools.Mcp.McpOAuthTokenStore.UniqueIndex] = ("Your OAuth connection for this MCP server was updated at the same moment.", "one person's MCP OAuth token"),
            [Meshstead.Boards.BoardStore.UniqueBoardIndex] = ("A board with this name was created at the same moment.", "a work board name"),
            [Meshstead.Auth.ExternalLoginLink.UniqueIndex] = (Meshstead.Web.Auth.Oidc.OidcCallbackEndpoint.AlreadyLinkedElsewhereTitle, "an external OIDC login link"),
            [Meshstead.MailCalendar.MailCalAccountStore.UniqueIndex] = ("An account with this label was saved at the same moment.", "a mail/calendar account label"),
            [Meshstead.Knowledge.KnowledgeStore.CollectionUniqueIndex] = ("A knowledge collection with this slug was created at the same moment.", "a knowledge collection slug"),
            [Meshstead.Knowledge.KnowledgeStore.DocumentUniqueIndex] = ("A knowledge document with this path was created at the same moment.", "a knowledge document path"),
            [Meshstead.Apps.AppStore.SlugUniqueIndex] = ("An app with this slug was created at the same moment.", "an app slug"),
            [Meshstead.Apps.AppStore.StateKeyUniqueIndex] = ("This app state key was created at the same moment.", "an app state key"),
            [ListStore.UniqueListIndex] = ("A list with this name was created at the same moment.", "a shared list name"),
            [Meshstead.Tools.Webhooks.InboundWebhookStore.UniqueSlugIndex] = ("A webhook with this slug was saved at the same moment.", "an inbound webhook slug"),
            [ChannelBridgeConfig.UniqueIndex] = ("A channel bridge with this slug was saved at the same moment.", "a channel bridge slug"),
            [Meshstead.Tools.BrowserProfiles.BrowserProfileStore.UniqueIndex] = ("A browser profile for this scope was saved at the same moment.", "a browser profile scope"),
            [Meshstead.WorkspaceBindings.WorkspaceBindingStore.UniqueIndex] = ("A workspace binding for this workspace was saved at the same moment.", "a workspace binding"),
            [Meshstead.Agents.ExternalAgentSessionStore.UniqueIndex] = ("An external agent session for this thread was saved at the same moment.", "an external agent session"),
            [OllamaModelPull.UniqueActiveIndex] = ("This model is already being pulled for this provider.", "an active Ollama model pull"),
        };
        opts.Advanced.ExceptionTransforms.AddTransform(new UniqueConstraintConflictTransform(uniqueConflicts));

        return opts;
    })
    .ApplyAllDatabaseChangesOnStartup()
    .InitializeWith<RoomUpgradeInitialData>()
    .InitializeWith<Meshstead.Web.Skills.SkillUpgradeInitialData>()
    .InitializeWith<Meshstead.Web.Admin.ProviderCallRecordInitialData>()
    .InitializeWith<Meshstead.Web.Lists.ListItemIdUpgradeInitialData>()
    .InitializeWith<GeminiProviderUpgradeInitialData>()
    .InitializeWith<PluginOptInUpgradeInitialData>()
    .InitializeWith<AppsToolsUpgradeInitialData>()
    .InitializeWith<AgentEscalationUpgrade>()
    .InitializeWith<SubagentStepsUpgradeInitialData>()
    .InitializeWith<Meshstead.Web.Boards.WorkCardCommentsUpgradeInitialData>()
    .UseLightweightSessions()
    .IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    opts.Discovery.IncludeAssembly(typeof(RunTurn).Assembly);
    opts.Discovery.IncludeAssembly(typeof(ExecuteToolHandler).Assembly);
    opts.Policies.Add(new StepTimeoutPolicy(turnTimeoutSeconds + 30, typeof(DecideNext), typeof(CompactThread)));
    opts.Policies.Add(new StepTimeoutPolicy(Math.Max(Meshstead.Web.Devices.NodeBridge.MaxAcpTurnTimeoutSeconds + 60, (int)turnSettings.MaxTurnDuration.TotalSeconds + 60), typeof(RunExternalAgentTurn)));
    opts.Policies.Add(new StepTimeoutPolicy(360, typeof(RunA2aAgentTurn)));
    // The backstop above the longest tool (630 s). It is per message type, so it sits above ordinary tools too: they are
    // held to their own timeout by ExecuteToolHandler's token and wait, not by this.
    opts.Policies.Add(new StepTimeoutPolicy((int)TurnSettings.ToolExecutionLimit.TotalSeconds, typeof(ExecuteTool)));
    opts.Policies.Add(new StepTimeoutPolicy((int)SkillReviewSettings.ExecutionLimit(TimeSpan.FromSeconds(turnTimeoutSeconds)).TotalSeconds, typeof(ReviewSkills)));
    opts.Policies.Add(new StepTimeoutPolicy((int)Meshstead.Memories.MemoryLearningSettings.ExecutionLimit(TimeSpan.FromSeconds(turnTimeoutSeconds)).TotalSeconds, typeof(Meshstead.Memories.LearnFromChat), typeof(ReconcileMemories)));
    opts.Policies.Add(new StepTimeoutPolicy(120, typeof(EmbedKnowledgeDocument)));
    opts.Policies.Add(new StepTimeoutPolicy(7260, typeof(RunOllamaModelPull)));
    opts.Policies.Add(new StepTimeoutPolicy(
        120,
        typeof(Meshstead.Web.Lifecycle.DeleteThread),
        typeof(Meshstead.Web.Lifecycle.SweepDeletedThread),
        typeof(Meshstead.Web.Lifecycle.DeleteRoom),
        typeof(Meshstead.Web.Lifecycle.ErasePerson),
        typeof(Meshstead.Web.Lifecycle.EraseIdentityUser)));
    opts.Policies.Add(new StepTimeoutPolicy(90, typeof(Meshstead.Memories.SyncExternalMemory), typeof(Meshstead.Memories.ForgetExternalMemory)));
    opts.Policies.Add(new StepTimeoutPolicy(90, typeof(RedactMessage), typeof(RedactThreadRetentionBatch)));
    opts.Policies.Add(new StepTimeoutPolicy(120, typeof(SweepRoomRetention), typeof(SweepRoomChatRetention)));
    opts.Policies.Add(new StepTimeoutPolicy(90, typeof(RevokeUpstreamOAuthGrant)));
    // A job's check holds itself to its two minutes (RunCheckHandler's own token); this is the backstop above it, well inside the run's
    // 15-minute lease (skill wolverine-messaging-resiliency-policies; without it a local queue cancels a handler at 60 s).
    opts.Policies.Add(new StepTimeoutPolicy((int)(JobLimits.CheckTimeout + TimeSpan.FromSeconds(30)).TotalSeconds, typeof(RunCheck)));
    opts.Policies.Add(new StepTimeoutPolicy((int)(JobLimits.CheckTimeout + TimeSpan.FromSeconds(30)).TotalSeconds, typeof(RunArrivalCheck)));

    // One node. Turns are safe on any number of nodes (each claims its thread under the stream lock),
    // but ordering and live updates are not: see the README, "Running more than one instance".
    opts.Durability.Mode = DurabilityMode.Solo;

    // A dead letter may hold a tool result from a deleted chat: it goes when the backups that might hold that chat do.
    opts.Durability.DeadLetterQueueExpirationEnabled = true;
    opts.Durability.DeadLetterQueueExpiration = TimeSpan.FromDays(backupSettings.Days);

    // Turns survive a restart, and so do their scheduled steps, retries and watchdogs. Every message about a
    // thread goes to that thread's partition, so one thread's turns and steps run in order and off each
    // other's backs in the common case; the claim (ThreadClaim) is what makes overlap impossible.
    opts.Policies.UseDurableLocalQueues();
    opts.Policies.OnException<Marten.Exceptions.StreamLockedException>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds())
        .Then.ScheduleRetry(2.Seconds());
    // A database blip (a dropped connection, a command or commit timeout, a deadlock) re-runs the whole handler, on a fresh
    // session, connection and timeout. Every handler a blip can escape is safe to run again from the top: it escapes
    // before the step's model call or a tool's side effect, after a call that failed and was to be retried anyway, or
    // after a write that its guard (under the thread lock), ToolRun or a deterministic id makes a no-op the second time. A
    // blip after a model call that answered does not come here: the turn's own commit retries it (CommitRetry). Anything
    // not transient (a constraint, a bug) still goes to the error queue at once. The erase and workspace handlers' own
    // rules come first (Configure(HandlerChain)).
    opts.Policies.OnException(DatabaseFaults.IsTransient, "a transient database fault")
        .RetryWithCooldown(250.Milliseconds(), 1.Seconds())
        .Then.ScheduleRetry(5.Seconds(), 30.Seconds());
    // Marten throws JasperFx.ConcurrencyException (not Wolverine.SagaConcurrencyException) on optimistic concurrency conflicts.
    opts.Policies.OnException<JasperFx.ConcurrencyException>()
        .RetryWithCooldown(50.Milliseconds(), 150.Milliseconds(), 500.Milliseconds())
        .Then.ScheduleRetry(2.Seconds())
        .Then.MoveToErrorQueue();
    opts.Policies.OnException<Wolverine.Persistence.Sagas.UnknownSagaException>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds())
        .Then.MoveToErrorQueue();
    // Wolverine logs every failed attempt, retried or not, at Error by default; a retried blip is not one. A message that
    // runs out of attempts still logs at Error as it goes to the error queue.
    opts.Policies.MessageFailureLogLevel(LogLevel.Warning);
    // Every thread message's span carries its thread's id (thread.id), so a slow chat's steps can be found and timed. The
    // id is opaque; nothing else of a message is put on its span.
    opts.Policies.ForMessagesOfType<IThreadMessage>().Audit(x => x.ThreadId);
    // Broadcasts carry their thread too (it partitions them), but are not thread messages: those would go to the turns queues.
    opts.Policies.ForMessagesOfType<IThreadBroadcast>().Audit(x => x.ThreadId);
    opts.Policies.ForMessagesOfType<RequestDelivery>().Audit(x => x.ThreadId);
    opts.Policies.ForMessagesOfType<IChatRedactionMessage>().Audit(x => x.ThreadId);
    // A job's claim, run and end carry the job's id (job.id), so a run is found with the turn it started (which tags its own spans
    // with the job: JobSpans). An opaque id, as thread.id is.
    opts.Policies.ForMessagesOfType<IJobMessage>().Audit(x => x.JobId);
    // A run's check is not an IJobMessage (that would route it to the jobs queue too), so its job id is audited by name.
    opts.Policies.ForMessagesOfType<RunCheck>().Audit(x => x.JobId);
    opts.Policies.ForMessagesOfType<RunArrivalCheck>().Audit(x => x.JobId);
    // A failed attempt's span says the exception's type, not its message, which can hold a tool's result or a model's words.
    opts.Tracking.RecordExceptionsOnSpans = false;
    opts.MessagePartitioning
        .ByMessage<IThreadMessage>(x => x.ThreadId.ToString())
        .PublishToPartitionedLocalMessaging("turns", 16, topology => topology.MessagesImplementing<IThreadMessage>());
    // Tool calls are not thread messages: one turn's calls may run side by side, and a slow tool must not hold
    // up another thread's partition. Durable, so a call survives a restart (a write is then not run twice: ToolRun).
    opts.PublishMessage<ExecuteTool>().ToLocalQueue("tools");
    opts.LocalQueue("tools").UseDurableInbox().MaximumParallelMessages(8);
    // Measuring a turn's files is a sandbox call too, and must not hold up its thread's partition.
    opts.PublishMessage<SettleCheckpoint>().ToLocalQueue("tools");
    opts.PublishMessage<CheckBackgroundProcess>().ToLocalQueue("tools");
    opts.PublishMessage<StartSubagentRun>().ToLocalQueue("subagents");
    opts.PublishMessage<RunSubagentStep>().ToLocalQueue("subagents");
    opts.PublishMessage<CheckSubagentRun>().ToLocalQueue("subagents");
    opts.PublishMessage<ResumeSubagentRun>().ToLocalQueue("subagents");
    opts.LocalQueue("subagents").UseDurableInbox().MaximumParallelMessages(8);
    opts.Policies.Add(new StepTimeoutPolicy((int)(subagentSettings.Timeout + TimeSpan.FromSeconds(30)).TotalSeconds, typeof(RunSubagentStep)));
    // A skills review is a few model calls long: its own queue, two at a time, so it holds up no chat and no tool.
    opts.PublishMessage<ReviewSkills>().ToLocalQueue(SkillReviewSettings.Queue);
    opts.LocalQueue(SkillReviewSettings.Queue).UseDurableInbox().MaximumParallelMessages(2);
    // Quiet-chat memory learning runs on its own durable queue, two at a time.
    opts.PublishMessage<Meshstead.Memories.LearnFromChat>().ToLocalQueue(Meshstead.Memories.MemoryLearningSettings.Queue);
    opts.PublishMessage<Meshstead.Memories.SyncExternalMemory>().ToLocalQueue(Meshstead.Memories.MemoryLearningSettings.Queue);
    opts.PublishMessage<Meshstead.Memories.ForgetExternalMemory>().ToLocalQueue(Meshstead.Memories.MemoryLearningSettings.Queue);
    opts.PublishMessage<ReconcileMemories>().ToLocalQueue(Meshstead.Memories.MemoryLearningSettings.Queue);
    opts.LocalQueue(Meshstead.Memories.MemoryLearningSettings.Queue).UseDurableInbox().MaximumParallelMessages(2);
    opts.Policies.ForMessagesOfType<Meshstead.Memories.LearnFromChat>().Audit(x => x.ThreadId);
    // Knowledge document embedding runs on its own durable queue, two at a time, so bulk uploads don't starve turns or tools.
    opts.PublishMessage<EmbedKnowledgeDocument>().ToLocalQueue("knowledge-embeddings");
    opts.LocalQueue("knowledge-embeddings").UseDurableInbox().MaximumParallelMessages(2);
    // Ollama model pulls stream long downloads on their own durable queue, capped at 3 matching the per-org active pull limit.
    opts.PublishMessage<RunOllamaModelPull>().ToLocalQueue("ollama-pulls");
    opts.LocalQueue("ollama-pulls").UseDurableInbox().MaximumParallelMessages(OllamaModelPull.MaxActivePullsPerOrg);
    // Card workflow sagas are partitioned by CardId so one card's dispatch/turn/comment events serialize cleanly.
    // Note: per-card partitioning does not serialize two different cards racing on board.MaxConcurrentDispatches (soft cap).
    opts.MessagePartitioning
        .ByMessage<ICardSagaMessage>(x => x.CardId.ToString())
        .PublishToPartitionedLocalMessaging("boards", 4, topology =>
        {
            topology.MessagesImplementing<ICardSagaMessage>();
            topology.ConfigureQueues(queue => queue.UseDurableInbox());
        });
    // Long tools (commands) have their own queue, so eight slow commands can't make an ordinary call wait past its start
    // window. Their calls are sent to it by name, in the same outbox (ToolSends); nothing routes to it by type.
    opts.LocalQueue(ToolSends.LongQueue).UseDurableInbox().MaximumParallelMessages(8);

    // Scheduled jobs (scheduling design §1). One static schedule sweeps the jobs every minute; the jobs keep their own next run, so a
    // missed minute costs a minute and never ends a job. On the timer agent (its cadence is under TimerThreshold, and SkipWhileRunning
    // implies it), which under Solo this node starts; SkipWhileRunning invokes each occurrence inline and skips any that comes due
    // while one runs (skill wolverine-messaging-recurring-schedules, "Two execution paths"; WolverineFx 6.64.0's XML docs for
    // RecurringMessage.SkipWhileRunning). Deploy note: this first schedule turns on CompareByHash deduplication and creates
    // wolverine_recurring_messages and wolverine_deduplication_hashed.
    opts.Schedules.ScheduleRecurring(JobRuns.TickSchedule, "* * * * *", occurrence => new JobsTick(occurrence)).SkipWhileRunning();
    // Turn baselines a turn never settled (its end lost, say) are swept an hour after they pass seven days: one static hourly
    // schedule, idempotent on duplicate or early delivery, on the timer agent like the jobs tick. No per-turn scheduling: a
    // settle deletes its baseline in the same save that stores the measurement, and an undo, an erase, or the room or workspace
    // going takes the rest.
    opts.Schedules.ScheduleRecurring(SweepExpiredTurnBaselines.ScheduleName, "0 * * * *", occurrence => new SweepExpiredTurnBaselines(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepExpiredWebhooks.ScheduleName, "0 * * * *", occurrence => new SweepExpiredWebhooks(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepExpiredDevicePairingCodes.ScheduleName, "0 * * * *", occurrence => new SweepExpiredDevicePairingCodes(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(ReconcileMemories.ScheduleName, "15 3 * * *", occurrence => new ReconcileMemories(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepExpiredUserSessions.ScheduleName, "30 3 * * *", occurrence => new SweepExpiredUserSessions(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepExpiredRecords.ScheduleName, "40 3 * * *", occurrence => new SweepExpiredRecords(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(RollupProviderCalls.ScheduleName, "42 3 * * *", occurrence => new RollupProviderCalls(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(ReconcileOrphanedWorkspaces.ScheduleName, "50 3 * * *", occurrence => new ReconcileOrphanedWorkspaces(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepRoomRetention.ScheduleName, SweepRoomRetention.CronSchedule, occurrence => new SweepRoomRetention(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepOrphanedDraftAttachments.ScheduleName, "45 * * * *", occurrence => new SweepOrphanedDraftAttachments(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(SweepOfflineEmailDigests.ScheduleName, "*/15 * * * *", occurrence => new SweepOfflineEmailDigests(occurrence)).SkipWhileRunning();
    opts.Schedules.ScheduleRecurring(CheckOrgSpendAlert.ScheduleName, "*/15 * * * *", _ => new CheckOrgSpendAlert(Guid.Empty)).SkipWhileRunning();
    var knowledgePollSeconds = builder.Configuration.GetSection(Meshstead.Knowledge.KnowledgeSyncOptions.Section)
        .GetValue(nameof(Meshstead.Knowledge.KnowledgeSyncOptions.PollIntervalSeconds), 60);
    opts.Schedules.ScheduleRecurring(
            Meshstead.Web.Knowledge.KnowledgeSyncSchedule.TickScheduleName,
            Meshstead.Web.Knowledge.KnowledgeSyncSchedule.CronForPollIntervalSeconds(knowledgePollSeconds),
            occurrence => new KnowledgeSyncTick(occurrence))
        .SkipWhileRunning();
    opts.MessagePartitioning
        .ByMessage<SyncKnowledgeCollection>(m => m.CollectionId.ToString())
        .PublishToPartitionedLocalMessaging(Meshstead.Web.Knowledge.KnowledgeSyncSchedule.Queue, 2, topology =>
        {
            topology.Message<SyncKnowledgeCollection>();
            topology.ConfigureQueues(q => q.UseDurableInbox());
        });
    // The claims, runs and ends: durable, and off the turns partitions, so a busy chat holds up no job and a job holds up no chat. A
    // manual trigger of the schedule publishes its tick here too. A cascade with no route goes nowhere (skill
    // wolverine-messaging-scheduled-messages, "A scheduled message is a publish"). The routing is checked on the live runtime by
    // JobRunTests.the_job_messages_run_on_the_jobs_queue (skill wolverine-observability-command-line-diagnostics, "Live-runtime
    // verification"): `describe` and `describe-routing` do not start on this app while a recurring schedule is registered (they run in
    // MediatorOnly mode, which refuses one).
    opts.Publish(x =>
    {
        x.MessagesImplementing<IJobMessage>();
        x.Message<JobsTick>();
        x.ToLocalQueue(JobRuns.Queue);
    });
    opts.LocalQueue(JobRuns.Queue).UseDurableInbox().MaximumParallelMessages(4);
    // A job's check (Task 8b) fetches pages and may run a script for up to two minutes, so it has its own queue, two at a time: checks
    // waiting for it never hold up a chat's ordinary tool call on "tools" or a job's claim, run or end on "jobs". Durable, so a check
    // survives a restart. Its answer (CheckDone, an IJobMessage) goes to "jobs" by the rule above. Checked on the live runtime by
    // JobCheckTests.a_check_runs_on_its_own_queue_and_its_answer_on_the_jobs_queue.
    opts.PublishMessage<RunCheck>().ToLocalQueue(JobChecks.Queue);
    opts.PublishMessage<RunArrivalCheck>().ToLocalQueue(JobChecks.Queue);
    opts.PublishMessage<MailCalAccountActivity>().ToLocalQueue(JobRuns.Queue);
    opts.PublishMessage<InboundWebhookReceived>().ToLocalQueue(JobRuns.Queue);
    opts.LocalQueue(JobChecks.Queue).UseDurableInbox().MaximumParallelMessages(2);
    // Turning workspace network off cuts every open relay of the org (E1-8): the message is sent in the commit that stores the switch, and
    // runs on its own durable queue, so a cut waits behind no tool call on "tools" and no command on the long queue. Checked on the live
    // runtime by WorkspaceNetworkTests.the_cut_message_goes_to_the_egress_queue.
    opts.PublishMessage<WorkspaceNetworkTurnedOff>().ToLocalQueue(WorkspaceNetworkTurnedOff.Queue);
    opts.LocalQueue(WorkspaceNetworkTurnedOff.Queue).UseDurableInbox().MaximumParallelMessages(1);
    // Replacing or removing a Git connection revokes its id in the commit that stores the change, on the cut's own queue: a
    // revoked credential is cut behind no tool call. Checked on the live runtime by
    // GitConnectionRevokedRoutingTests.the_revocation_goes_to_the_egress_queue.
    opts.PublishMessage<GitConnectionRevoked>().ToLocalQueue(GitConnectionRevoked.Queue);
    opts.PublishMessage<OrgPersonalDevicesDisabled>().ToLocalQueue(OrgPersonalDevicesDisabled.Queue);
    opts.PublishMessage<OrgDirectNodeWorkspacesDisabled>().ToLocalQueue(OrgDirectNodeWorkspacesDisabled.Queue);
    opts.PublishMessage<OrgExternalNodeAgentsDisabled>().ToLocalQueue(OrgExternalNodeAgentsDisabled.Queue);
    opts.PublishMessage<CleanupNodeWorkspace>().ToLocalQueue(CleanupNodeWorkspace.Queue);
    opts.PublishMessage<OrgLanBridgesDisabled>().ToLocalQueue(OrgLanBridgesDisabled.Queue);
    opts.PublishMessage<OrgWorkspaceHostsDisabled>().ToLocalQueue(OrgWorkspaceHostsDisabled.Queue);
    opts.PublishMessage<OrgSshWorkspacesDisabled>().ToLocalQueue(OrgSshWorkspacesDisabled.Queue);
    opts.PublishMessage<OrgPersonalSshWorkspacesDisabled>().ToLocalQueue(OrgPersonalSshWorkspacesDisabled.Queue);
    opts.PublishMessage<UserDeviceRevoked>().ToLocalQueue(UserDeviceRevoked.Queue);
    // Outbound delivery decisions, per-device Web Push sends, and channel sends share one durable queue off the turns/broadcast lanes.
    opts.PublishMessage<RequestDelivery>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<SendWebPush>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<SendChannelDelivery>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<SendSystemEmail>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<NotifySecurityEvent>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<SendAdminOperationalAlert>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<SweepOfflineEmailDigests>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<SendPersonOfflineDigest>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<RequestBoardCardDelivery>().ToLocalQueue(DeliveryQueues.Queue);
    opts.PublishMessage<CheckOrgSpendAlert>().ToLocalQueue(DeliveryQueues.Queue);
    opts.LocalQueue(DeliveryQueues.Queue).UseDurableInbox().MaximumParallelMessages(4);
    // A person's messages reach open pages in the order they were posted: a page appends what it is sent, and a plain local
    // queue runs its messages side by side. So broadcasts are partitioned by thread: each of the 4 queues sorts what it gets
    // into 5 lanes by thread, and a lane runs one message at a time, so one thread's broadcasts go out in the order they were
    // sent. The trade-off: a broadcast waits for its hub send, which a stalled page (a full send buffer) can hold for up to
    // SignalR's client timeout (30 s), and the broadcasts in that lane wait with it: those of the threads the stalled page is
    // in, and of the others that hash to the same lanes (1 in 20), never all of them. Broadcasts queued before the thread id
    // existed carry an empty one and share one lane. Not on the turns partitions, where they would wait behind model steps.
    // Co-partition all thread broadcasts (post, edit, delete, reactions) by ThreadId so open pages receive updates in commit order.
    // Deploy note: rolling deploys drain in-flight envelopes on the previous shape; all broadcast types carry [MessageIdentity].
    opts.MessagePartitioning
        .ByMessage<IThreadBroadcast>(m => m.ThreadId.ToString())
        .PublishToPartitionedLocalMessaging(BroadcastMessageHandler.Queue, BroadcastMessageHandler.Queues, topology =>
        {
            topology.MessagesImplementing<IThreadBroadcast>();
            topology.ConfigureQueues(queue => queue.UseDurableInbox());
        });
    opts.PublishMessage<SweepRoomRetention>().ToLocalQueue(SweepRoomRetention.Queue);
    opts.PublishMessage<SweepRoomChatRetention>().ToLocalQueue(SweepRoomRetention.Queue);
    opts.LocalQueue(SweepRoomRetention.Queue).UseDurableInbox().MaximumParallelMessages(2);
    opts.MessagePartitioning
        .ByMessage<IChatRedactionMessage>(m => m.ThreadId.ToString())
        .PublishToPartitionedLocalMessaging(RedactMessage.Queue, RedactMessage.Queues, topology =>
        {
            topology.MessagesImplementing<IChatRedactionMessage>();
            topology.ConfigureQueues(queue => queue.UseDurableInbox());
        });

    // Under a test host the entry assembly is the test project; pin discovery to this one.
    opts.ApplicationAssembly = typeof(Program).Assembly;

    // Identity's managers sit on a runtime-configured DbContext (opaque factory registration).
    opts.CodeGeneration.AlwaysUseServiceLocationFor<SignInManager<MeshsteadUser>>();
    opts.CodeGeneration.AlwaysUseServiceLocationFor<UserManager<MeshsteadUser>>();
    opts.CodeGeneration.AlwaysUseServiceLocationFor<IdentityDb>();
    opts.Policies.AutoApplyTransactions();
});

builder.Services.CritterStackDefaults(x =>
{
    x.Development.GeneratedCodeMode = TypeLoadMode.Dynamic;
    x.Development.ResourceAutoCreate = AutoCreate.CreateOrUpdate;

    x.Production.GeneratedCodeMode = TypeLoadMode.Static;
    // Upgrades apply schema changes at startup (Marten, Wolverine storage); the deploy takes a backup first.
    x.Production.ResourceAutoCreate = AutoCreate.CreateOrUpdate;
    x.Production.AssertAllPreGeneratedTypesExist = true;
});

// After Marten's own startup work, so the schema exists before we look for an org.
builder.Services.AddHostedService<SetupTokenStartup>();

var app = builder.Build();

app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseWebSockets();
// Intercept requests to the isolated preview host before static files, auth, API routes, SignalR, or SPA fallback.
app.UseMiddleware<PreviewProxyMiddleware>();
// Reject cross-origin browser requests to /hubs/* and unsafe /api/* methods (protects SameSite=Lax cookies from sibling subdomains).
app.UseMiddleware<OriginValidationMiddleware>();
// Ruling 30: two writers racing to give a skill the same name end in the skills' live-key unique index (two first Shares of a name;
// an Undo bringing a skill back while another write takes its name). That one failure is a 409; Wolverine's mapping of lost version
// checks cannot see it (it is no ConcurrencyException). The filter declines every other exception, a unique violation on any other
// index included, so nothing else is caught, logged or rethrown here: it reaches the host exactly as with no middleware. The race
// itself is logged once, at Information. The skill acts commit before they write their response, so it has not started; one that
// has is left to the host too. The same one-failure-is-a-409 holds for two connects of one person's connection of a kind racing in
// the connections' unique index (credential-brokered Git): the connect endpoint returns its store op instead of calling
// ConnectionStore.SaveAsync, so the unique violation a lost op raises never passes through SaveAsync's catch - this branch is its
// 409. The fixed sentence is ConnectionRaceException.Race; the log line never names the person, the kind or a token.
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (UniqueConstraintConflictException e) when (!context.Response.HasStarted)
    {
        // One line, no stack trace, and never any PII/secret/slug value: so an operator can see how often writes race.
        app.Logger.LogInformation("Two writes raced for {ConflictTarget}; the later one is answered 409 ({Method} {Path})",
            e.LogLabel, context.Request.Method, context.Request.Path);
        context.Response.Clear();
        await Results.Problem(statusCode: StatusCodes.Status409Conflict, title: e.Title).ExecuteAsync(context);
    }
    catch (JasperFx.DocumentAlreadyExistsException) when (context.Request.Path.StartsWithSegments("/api/webhooks") && !context.Response.HasStarted)
    {
        // Concurrent identical webhook delivery lost the atomic WebhookDeliveryReceipt insert race.
        context.Response.Clear();
        await Results.Ok(new { accepted = true, duplicate = true }).ExecuteAsync(context);
    }
    catch (JasperFx.DocumentAlreadyExistsException e) when (!context.Response.HasStarted)
    {
        // Concurrent deterministic-Id insert (e.g. ErasePerson, ExternalLoginLink) lost the race; answer 409 without leaking type/id.
        app.Logger.LogInformation("Concurrent document insert raced ({Method} {Path}); answering 409",
            context.Request.Method, context.Request.Path);
        context.Response.Clear();
        await Results.Problem(Refusals.ConcurrencyConflict(e)).ExecuteAsync(context);
    }
});

// The built web app (wwwroot) is public; it holds no data. Served before authentication.
app.UseDefaultFiles();
var staticContentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
staticContentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticContentTypes,
    OnPrepareResponse = ctx =>
    {
        var path = ctx.Context.Request.Path.Value;
        if (string.Equals(path, "/", StringComparison.Ordinal)
            || string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "/sw.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "/offline.html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "/manifest.webmanifest", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        }
        else if (path is not null && path.StartsWith("/assets/", StringComparison.Ordinal))
        {
            ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        }
    },
});

app.UseAuthentication();
// Run after authentication so ApiV1Policy partitions per authenticated person instead of sharing one IP bucket behind NAT/proxies.
// Anonymous routes (password, invite, webhook, node-pair) still partition by the forwarded client IP.
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/health", () => "ok").AllowAnonymous();
// A writer that cannot take a thread's lock (or loses an optimistic check) is a 409 ProblemDetails, not a 500. Its detail is one fixed
// sentence (Refusals.ConcurrencyConflict), not the exception's message, which names a type and an id and would reach a person's toast.
// The Marten overload also covers Marten's StreamLockedException, which is not a ConcurrencyException.
// Explicit filter: the default (IsTransactional) is evaluated before AutoApplyTransactions marks a chain, so it
// matched nothing here and the lock conflict stayed a 500.
// A query value that does not parse (?last=abc on an int, ?workspace=x on a bool) is a 400 ProblemDetails naming the parameter, as in MVC
// and minimal APIs, not the parameter's default (Wolverine's default through 6.x; it flips in 7). ?clearWorkspace=ys must not delete with false.
// The caller, loaded once from the principal, for every signed-in route that takes a Person (CallerMiddleware.AppliesTo); no
// endpoint loads one itself (CallerMiddlewareTests).
app.MapWolverineEndpoints(opts =>
{
    opts.MapMartenConcurrencyFailuresToConflict(_ => true, Refusals.ConcurrencyConflict);
    opts.RejectUnparseableQueryValues = true;
    opts.AddMiddleware(typeof(CallerMiddleware), CallerMiddleware.AppliesTo);
});
app.MapHub<ChatHub>("/hubs/chat");
app.MapHub<Meshstead.Web.Devices.NodeHub>(Meshstead.NodeProtocol.NodeLimits.HubPath, o =>
{
    o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
    o.ApplicationMaxBufferSize = Meshstead.NodeProtocol.NodeLimits.MaxHubFrameBytes;
    o.TransportMaxBufferSize = Meshstead.NodeProtocol.NodeLimits.MaxHubFrameBytes;
});

// Client-side routes get index.html. Never /api, /hubs, or /v1 (those 404 or 401), and never a missing
// file (nonfile excludes paths with an extension, so a missing asset stays a 404).
app.MapFallbackToFile(
    "{*path:regex(^(?!(api|hubs|v1)(/|$)).*$):nonfile}",
    "index.html",
    new StaticFileOptions
    {
        OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate",
    }).AllowAnonymous();

return await app.RunJasperFxCommands(args);

public partial class Program
{
    /// <summary>
    /// Honors X-Forwarded-For and X-Forwarded-Proto only from the addresses in <c>Meshstead:Proxy:KnownProxies</c>. With none, the
    /// headers are switched off: ASP.NET Core checks the peer only against a list that is not empty, so an empty one would trust
    /// every peer, and the client address the password limit counts would be whatever a caller sent.
    /// </summary>
    public static void ConfigureForwardedHeaders(ForwardedHeadersOptions o, IConfiguration config)
    {
        o.ForwardLimit = 1;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
        foreach (var proxy in config.GetSection("Meshstead:Proxy:KnownProxies").GetChildren())
            if (IPAddress.TryParse(proxy.Value, out var ip)) o.KnownProxies.Add(ip);
        o.ForwardedHeaders = o.KnownProxies.Count > 0 ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto : ForwardedHeaders.None;
    }
}
