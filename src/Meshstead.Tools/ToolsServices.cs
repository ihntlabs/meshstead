using Meshstead.Advisors;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.MailCalendar;
using Meshstead.Plugins;
using Meshstead.Subagents;
using Meshstead.Tools.Advisors;
using Meshstead.Tools.Boards;
using Meshstead.Tools.CodeMode;
using Meshstead.Tools.Devices;
using Meshstead.Tools.Mcp;
using Meshstead.Tools.Webhooks;
using Meshstead.Tools.Subagents;
using Meshstead.Tools.Vault;
using Meshstead.Turns;
using Meshstead.Vault;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

public static class ToolsServices
{
    /// <summary>
    /// Registers <see cref="ToolSettings"/> and the <see cref="ToolRegistry"/> (also as <see cref="IToolCatalog"/>),
    /// built from every <see cref="ITool"/> registered with the container. Tools are singletons and keep no scoped
    /// service; each call hands them the scope of the message being handled.
    /// Also registers the built-in tools, <c>current_time</c> and <c>web_fetch</c>, with what <c>web_fetch</c> needs:
    /// its settings from <c>Meshstead:Tools:WebFetch</c>, DNS lookups, the <see cref="GuardFloor"/> from <c>Meshstead:Egress</c>
    /// (the addresses no allowed host may be), its guarded transport, and the sandbox token and the orgs' search
    /// keys as secrets it won't send (<see cref="SandboxTokenSecret"/>, <see cref="SearchKeySecret"/>, which needs an
    /// <see cref="Meshstead.Secrets.ISecretProtector"/> and a Marten store from the host). And <c>web_search</c>, always, with its
    /// <see cref="ISearchTransport"/> and the two services' adapters (<see cref="BraveSearch"/>, <see cref="SearxngSearch"/>); it
    /// too needs the host's <see cref="Meshstead.Secrets.ISecretProtector"/>, and reads the org's setting through each call's scope. And the list tools
    /// (<c>list_read</c>, <c>list_add</c>, <c>list_done</c>, <c>list_clear</c>) with their <see cref="ListStore"/>, scoped,
    /// which needs a Marten session and an <see cref="Meshstead.Orgs.IOrgSnapshotSource"/> from the host. And
    /// <c>artifact_read</c>, always, with its <see cref="ArtifactStore"/>, scoped, where a result too long for the prompt is kept. And
    /// <c>skill_view</c> and <c>skill_manage</c>, always; their <c>SkillStore</c> comes from the host. And <see cref="InternalDestinations"/>,
    /// scoped, the one reader of the org's internal destinations, which needs a Marten session from the host. And the connections core: the
    /// <see cref="SecretKey"/> (loaded when the host starts), the <see cref="ConnectionStore"/> and <see cref="ConnectionSecrets"/>, which need a Marten store from the host,
    /// and <see cref="IConnectionAccess"/> (<see cref="ConnectionAccess"/>, scoped) over the guarded <see cref="IConnectionTransport"/>.
    /// And the egress gate's <see cref="EgressWindows"/>, always, with <see cref="EgressOptions"/> from <c>Meshstead:Egress</c> (checked at
    /// start by <see cref="EgressOptionsCheck"/>) and the egress token as a known secret (<see cref="EgressTokenSecret"/>); its
    /// <see cref="IEgressPolicySource"/> is the host's, and <see cref="NoEgressPolicySource"/> (everything off) when the host registers none.
    /// The sandbox client's <see cref="IMachineFlags"/> is the host's too, and <see cref="NoMachineFlags"/> (no header sent) when the host registers none.
    /// With both a sandbox <c>Url</c> and <c>Meshstead:Egress:Token</c>, the gate's <see cref="EgressListener"/> too, dialling through
    /// <see cref="EgressDial.Tcp"/> and serving only the sandbox service at that <c>Url</c>'s host (<see cref="EgressPeers"/>).
    /// Binds <see cref="SandboxOptions"/> from <c>Meshstead:Sandbox</c>. With a <c>Url</c> there, <see cref="ISandboxClient"/>
    /// is a <see cref="SandboxClient"/> and the sandbox tools (<c>terminal</c>, <c>execute_code</c>, <c>read_file</c>, <c>write_file</c>, <c>list_files</c>, <c>share_file</c>) are registered; without one it is a client that says the
    /// sandbox isn't set up, and no sandbox tool exists for an admin to tick.
    /// </summary>
    public static IServiceCollection AddMeshsteadTools(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<ToolSettings>();
        services.TryAddSingleton<IAgentProviderCatalog, NoAgentProviderCatalog>();
        services.AddSingleton(sp => new ToolRegistry(sp.GetServices<ITool>()));
        services.AddSingleton<IToolCatalog>(sp => sp.GetRequiredService<ToolRegistry>());
        services.AddSingleton<IPluginCatalog>(sp => new PluginCatalog(
            sp.GetServices<RegisteredPlugin>(),
            sp.GetServices<ITool>(),
            sp.GetServices<IConnectionKind>()));
        services.Configure<McpStdioOptions>(config.GetSection(McpStdioOptions.Section));
        services.TryAddSingleton<IMcpHealthTracker, McpHealthTracker>();
        services.TryAddSingleton<IMcpElicitationNotifier, NullMcpElicitationNotifier>();
        services.TryAddSingleton<ITurnLeaseExtender, McpTurnLeaseExtender>();
        services.TryAddSingleton<IMcpElicitationCoordinator, McpElicitationCoordinator>();
        services.TryAddSingleton<IMcpClient, McpHttpClient>();
        services.TryAddSingleton<IMcpStdioClient, McpStdioClient>();
        services.AddHostedService<McpStdioIdleReaper>();
        services.TryAddSingleton<IMcpRegistryClient, McpRegistryClient>();
        services.AddScoped<McpServerStore>();
        services.AddScoped<McpOAuthTokenStore>();
        services.AddScoped<InboundWebhookStore>();
        services.TryAddSingleton<IMcpOAuthClient, McpOAuthClient>();
        services.TryAddSingleton<McpOAuthTokenManager>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, McpServerKnownSecrets>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, McpOAuthKnownSecrets>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, InboundWebhookKnownSecrets>();
        services.AddSingleton<ITool, McpSearchRegistryTool>();
        services.AddSingleton<ITool, McpRegisterServerTool>();
        services.AddSingleton<ITool, McpEnableToolsTool>();
        services.AddSingleton<ITool, ToolSearchTool>();
        // The call a tool is running, filled by ExecuteToolHandler in each message's scope.
        services.AddScoped<ToolCallScope>();

        services.AddOptions<WebFetchOptions>().Bind(config.GetSection(WebFetchOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        // Read once: the subnets of this machine's interfaces only when Meshstead:Egress:FloorFromInterfaces says so. A bad
        // Meshstead:Egress:HostAddresses stops the host at start (every tool depends on the floor through web_fetch).
        services.AddOptions<GuardFloorOptions>().Bind(config.GetSection(GuardFloor.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<GuardFloorOptions>, GuardFloorOptionsCheck>();
        services.TryAddSingleton(sp => GuardFloor.From(sp.GetRequiredService<IOptions<GuardFloorOptions>>().Value));
        services.TryAddSingleton<IWebFetchTransport, WebFetchTransport>();
        // web_fetch refuses an address carrying any secret a registered IKnownSecrets holds; the host adds its own.
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, SandboxTokenSecret>();
        // The orgs' search keys: the agent scrubs them from every call's arguments too, as it does every held secret.
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, SearchKeySecret>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, ExternalMemoryKeySecret>();
        services.AddSingleton<ITool, CurrentTimeTool>();
        services.AddSingleton<ITool, ScratchpadTool>();
        services.AddSingleton<ITool, RenderCardTool>();
        services.AddSingleton<ITool, WebFetchTool>();
        // A job's check fetches with web_fetch's own path (RunCheckHandler takes it by its type), and job_manage checks a check's addresses with it.
        services.AddSingleton<WebFetchTool>();
        // web_search, always (an admin ticks it per agent; with no org setting it answers that search isn't set up). Uses
        // AdminGuardedConnector for live DNS pinning while allowing explicit loopback/container-gateway/LAN SearXNG endpoints.
        services.TryAddSingleton<ISearchTransport, SearchTransport>();
        services.AddSingleton<ISearchProvider, BraveSearch>();
        services.AddSingleton<ISearchProvider, SearxngSearch>();
        services.AddSingleton<ITool, WebSearchTool>();

        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.ImageGen.ImageGenKeySecret>();
        services.TryAddSingleton<Meshstead.ImageGen.IImageGenTransport, GuardedImageGenTransport>();
        services.TryAddSingleton<Meshstead.ImageGen.IImageGenProviderResolver, Meshstead.ImageGen.NoImageGenProviderResolver>();
        services.TryAddSingleton<Meshstead.ImageGen.IChatGptImageGenAccess, Meshstead.ImageGen.NoChatGptImageGenAccess>();
        services.AddSingleton<Meshstead.ImageGen.IImageGenProvider, Meshstead.ImageGen.OpenAiImageGenProvider>();
        services.AddSingleton<Meshstead.ImageGen.IImageGenProvider, Meshstead.ImageGen.GeminiImageGenProvider>();
        services.AddSingleton<Meshstead.ImageGen.IImageGenProvider, Meshstead.ImageGen.ChatGptAccountImageGenProvider>();
        services.AddSingleton<ITool, GenerateImageTool>();

        services.AddScoped<ListStore>();
        // Checkpoint records, undo and redo (Task 13): the store needs an ISandboxClient, which is always registered below.
        services.AddSingleton<CheckpointLocks>();
        services.AddScoped<CheckpointStore>();
        services.AddSingleton<ITool, ListReadTool>();
        services.AddSingleton<ITool, ListAddTool>();
        services.AddSingleton<ITool, ListDoneTool>();
        services.AddSingleton<ITool, ListClearTool>();
        services.AddScoped<Meshstead.Memories.MemoryStore>();
        services.AddScoped<Meshstead.Memories.LearnedStore>();
        services.AddScoped<Meshstead.Knowledge.KnowledgeStore>();
        services.AddSingleton<ITool, Meshstead.Tools.Knowledge.KnowledgeSearchTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Knowledge.KnowledgeListTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Knowledge.KnowledgeReadTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Knowledge.KnowledgeWriteTool>();
        services.TryAddSingleton<Meshstead.Providers.ILocalProviderDiscovery, Meshstead.Providers.NoLocalProviderDiscovery>();
        services.TryAddSingleton<Meshstead.Providers.OllamaPullCancellationRegistry>();
        services.TryAddSingleton<Meshstead.Providers.IOllamaTransport, GuardedOllamaTransport>();
        services.TryAddSingleton<Meshstead.Providers.IOllamaAdminClient, Meshstead.Providers.OllamaHttpAdminClient>();
        services.TryAddSingleton<Meshstead.Tools.Admin.IChannelConfigReloadNotifier, Meshstead.Tools.Admin.NoChannelConfigReloadNotifier>();
        services.AddScoped<Meshstead.Tools.Admin.AdminConfigRequestStore>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageAgentTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminInspectHarnessTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageRoomTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageGroupTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageSettingsTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminRequestConfigTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminDiscoverLocalProvidersTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageCapabilitiesTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageMcpTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Admin.AdminManageBoardsTool>();
        services.TryAddSingleton<Meshstead.Memories.IEmbedder, Meshstead.Memories.NoEmbedder>();
        services.TryAddSingleton<Meshstead.Memories.TurnQueryEmbeddings>();
        services.AddSingleton<ITool, MemorySaveTool>();
        services.AddSingleton<ITool, MemorySearchTool>();
        services.AddSingleton<ITool, MemoryForgetTool>();
        services.AddSingleton<ITool, SessionSearchTool>();

        // The org's internal destinations, read (the addresses on its network Meshstead may reach). It needs a Marten session from the host.
        services.AddScoped<InternalDestinations>();
        services.AddScoped<INetworkDestinationReader, InternalDestinations>();
        services.AddSingleton<ITool, NetworkAllowEndpointsTool>();
        services.AddSingleton<ITool, SshKeyGenerateTool>();

        // Connections: the secrets key, read once at start (or auto-generated in the data folder when no external key dir is
        // configured/mounted and strict mode is not enabled), the store that is the only reader of connections and their sealed
        // secrets, and every readable connection's secret as a known secret.
        services.AddSingleton(sp =>
        {
            var strict = string.Equals(config["Meshstead:Strict"], "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(config["Meshstead:Secrets:AutoGenerate"], "false", StringComparison.OrdinalIgnoreCase);
            return SecretKey.Resolve(
                config["Meshstead:Secrets:KeyDir"],
                config["Meshstead:DataDir"] ?? "/data",
                strict,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<SecretKey>());
        });
        services.AddHostedService<SecretKeyStartup>();
        services.AddScoped<ConnectionStore>();
        services.AddScoped<OAuthRevocationStore>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, ConnectionSecrets>();
        services.AddScoped<Meshstead.Secrets.UserSecretStore>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, Meshstead.Secrets.UserSecretKnownSecrets>();
        services.AddScoped<VaultRequestStore>();
        services.AddScoped<Meshstead.Tools.BrowserProfiles.BrowserProfileStore>();
        services.AddScoped<Meshstead.Tools.BrowserProfiles.BrowserProfileSessionManager>();
        services.AddScoped<Meshstead.Tools.BrowserProfiles.BrowserWorkflowRecorder>();
        services.AddScoped<SshWorkspaceTargetStore>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, SshTargetKnownSecrets>();
        services.TryAddSingleton<ISshHostProber>(sp => new SshHostProber(
            sp.GetRequiredService<IHostResolver>(),
            sp.GetRequiredService<GuardFloor>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<ISshWorkspaceSandboxClient>(sp => new SshSandboxClient(
            sp.GetRequiredService<ISshHostProber>(),
            async (target, ct) =>
            {
                await using var scope = sp.CreateAsyncScope();
                var store = scope.ServiceProvider.GetService<SshWorkspaceTargetStore>();
                if (store is null) return null;
                return await store.OpenPrivateKeyAsync(target, ct);
            },
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddScoped<IVaultBrowserBridge, McpVaultFillBridge>();
        services.AddSingleton<ITool, RequestCredentialsTool>();
        services.AddSingleton<ITool, VaultFillTool>();
        // A tool reaches its speaker's connection through ConnectionAccess, and each use's requests go out through a guarded handler of
        // their own: web_fetch's connector, with the floor, and no allowed host but the use's own internal destinations.
        services.TryAddSingleton<IConnectionTransport>(sp => new GuardedConnectionTransport(new GuardedConnector(
            sp.GetRequiredService<IHostResolver>(), new HashSet<string>(), GuardedConnector.DialAsync, sp.GetRequiredService<GuardFloor>())));
        services.AddScoped<IConnectionAccess, ConnectionAccess>();
        // The Git broker's resolver: a command's scoped read of the speaker's Git transports, over the same store and secrets box.
        services.AddScoped<Meshstead.Tools.Git.IGitBrokerAccess, Meshstead.Tools.Git.GitBrokerAccess>();
        // The Git broker's provider catalog: every registered kind that is a Git provider, validated once when it is made (canonical
        // host, exact https://{host}/ prefix, unique kind id and host). Provider-neutral, so it asks a kind for no name.
        services.AddSingleton<Meshstead.Tools.Git.GitProviderCatalog>();
        services.AddSingleton(Meshstead.MailCalendar.Providers.GoogleMailCalOAuth.Descriptor);
        services.AddSingleton<IOAuthAppCatalog, Meshstead.Tools.Connections.OAuthAppCatalog>();

        // The egress gate's windows. A host that registers no policy source gets one that reads everything as off: missing is closed.
        // A setting the gate cannot use stops the host at start; the egress token is a secret no request may carry, always.
        services.AddOptions<EgressOptions>().Bind(config.GetSection(EgressOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EgressOptions>, EgressOptionsCheck>();
        services.TryAddSingleton<IEgressPolicySource, NoEgressPolicySource>();
        services.AddSingleton<EgressWindows>();
        services.AddScoped<Meshstead.Egress.WorkspaceEgressGrantStore>();
        services.AddScoped<Meshstead.Egress.EgressApprovalRequestStore>();
        // What each command that connected did, kept 30 days under its result's label; the only reader and writer of NetworkUse.
        services.AddSingleton<NetworkUseStore>();
        services.AddSingleton(sp => new BackgroundProcessEgressTracker(
            sp.GetRequiredService<ISandboxClient>(),
            sp.GetService<Marten.IDocumentStore>() is not null ? sp.GetRequiredService<NetworkUseStore>() : null,
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<BackgroundProcessEgressTracker>>()));
        services.AddHostedService(sp => sp.GetRequiredService<BackgroundProcessEgressTracker>());
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, EgressTokenSecret>();
        services.AddSingleton<CodeModeToolPolicy>();
        services.AddSingleton<CodeModeResultSanitizer>();
        services.AddSingleton<CodeModeBroker>();
        services.AddSingleton<ILoopbackMcpToolExecutor, LoopbackMcpToolExecutor>();
        // The gate's listener, only with a sandbox to serve and a token to check: without both it does not listen at all.
        if (!string.IsNullOrWhiteSpace(config[$"{SandboxOptions.Section}:{nameof(SandboxOptions.Url)}"])
            && !string.IsNullOrWhiteSpace(config[$"{EgressOptions.Section}:{nameof(EgressOptions.Token)}"]))
        {
            services.TryAddSingleton(EgressDial.Tcp);
            // It serves only the sandbox service, at the host of Meshstead:Sandbox:Url.
            services.TryAddSingleton(sp => EgressPeers.ForSandboxUrl(
                sp.GetRequiredService<IOptions<SandboxOptions>>().Value.Url!, sp.GetRequiredService<TimeProvider>()));
            // The Git broker's upstream: web_fetch's guarded handler with decompression forced off, every provider request over a
            // fresh verified HTTPS connection. The broker itself is the listener's plain-http branch for admitted Git transports.
            services.TryAddSingleton<Meshstead.Tools.Git.IGitUpstreamTransport>(sp => new Meshstead.Tools.Git.GuardedGitUpstreamTransport(
                new GuardedConnector(sp.GetRequiredService<IHostResolver>(), new HashSet<string>(), GuardedConnector.DialAsync,
                    sp.GetRequiredService<GuardFloor>())));
            // One dialer for the listener and for the redirects the broker follows: one attempt cap per workspace.
            services.AddSingleton<EgressDialer>();
            services.TryAddSingleton<Meshstead.Tools.Git.IApiHopTransport, Meshstead.Tools.Git.EgressHopTransport>();
            services.AddSingleton<Meshstead.Tools.Git.GitHttpBroker>();
            services.AddSingleton<Meshstead.Secrets.SecretHttpBroker>();
            services.AddSingleton<SshAgentBroker>();
            services.AddSingleton<EgressListener>();
            services.AddHostedService(sp => sp.GetRequiredService<EgressListener>());
        }

        services.AddScoped<ArtifactStore>();
        services.AddScoped<Meshstead.Artifacts.IToolOutputArchiver, ArtifactStore>();
        services.AddSingleton<ITool, ArtifactReadTool>();
        services.AddSingleton<ITool, ReactToMessageTool>();

        // The skill tools, always (an admin ticks them per agent). Their SkillStore is registered by the host, scoped.
        services.AddSingleton<ITool, SkillViewTool>();
        services.AddSingleton<ITool, SkillManageTool>();

        // The job tools, always (an admin ticks them per agent): jobs_list, and job_manage with its card (scheduling S1, Task 5). The
        // JobSettings they read is registered by the host.
        services.AddSingleton<ITool, JobsListTool>();
        services.AddSingleton<ITool, JobManageTool>();
        // job_check (Task 8b): offered only to a turn a job's check woke (JobTools.OfferedTo), which reads that check's output.
        services.AddSingleton<ITool, JobCheckTool>();

        // Standards-first Mail & Calendar (Phase 4a): sealed credentials, guarded HTTP/TCP-TLS transport, providers, and scoped tools.
        services.AddScoped<MailCalAccountStore>();
        services.AddScoped<MailCalConfigRequestStore>();
        services.AddScoped<IMailCalCapabilityProbe, MailCalCapabilityProbe>();
        services.AddSingleton<Meshstead.Secrets.IKnownSecrets, MailCalKnownSecrets>();
        services.TryAddSingleton<IMailCalTransport>(sp => new GuardedMailCalTransport(
            sp.GetRequiredService<IHostResolver>(), sp.GetRequiredService<GuardFloor>()));
        services.AddScoped<MailCalProviderFactory>();
        services.AddScoped<MailCalAccess>();
        services.AddSingleton<Meshstead.Tools.Extensions.ExtensionPackStore>();
        services.TryAddSingleton<Meshstead.Tools.Vetting.IExtensionVettingRunner, Meshstead.Tools.Vetting.ExtensionVettingRunner>();

        // Subagent delegation (Phase 4b): isolated child turn spawning & unattended tool execution.
        services.TryAddSingleton<Meshstead.Rooms.IThreadActivityNotifier, Meshstead.Rooms.NullThreadActivityNotifier>();
        services.TryAddSingleton<ISubagentWorktreeManager, SubagentWorktreeManager>();
        services.TryAddSingleton<SubagentWorktreeManager>();
        services.TryAddSingleton<ISubagentToolRunner, SubagentToolRunner>();
        services.AddSingleton<ITool, DelegateTaskTool>();

        // Read-only advisor tool (PR B): host registers real AdvisorService in Meshstead.Agent.
        services.TryAddSingleton<IAdvisorService, NoAdvisorService>();
        services.TryAddSingleton<Meshstead.Orgs.ISpendCapEnforcer>(Meshstead.Orgs.NoSpendCapEnforcer.Instance);
        services.AddSingleton<ITool, AskAdvisorTool>();

        // Kanban work boards & cards (Phase 4b).
        services.TryAddSingleton<Meshstead.Boards.IBoardChangeNotifier, Meshstead.Boards.NullBoardChangeNotifier>();
        services.AddScoped<BoardStore>();
        services.AddSingleton<ITool, BoardListTool>();
        services.AddSingleton<ITool, CardCreateTool>();
        services.AddSingleton<ITool, CardUpdateTool>();
        services.AddSingleton<ITool, CardMoveTool>();
        services.AddSingleton<ITool, CardAssignTool>();
        services.AddSingleton<ITool, CardCommentTool>();
        services.AddSingleton<ITool, CardDispatchTool>();

        // Meshstead Apps (self-contained HTML/multi-file apps + KV state store + isolated per-app SQLite).
        services.TryAddSingleton<Meshstead.Apps.AppStorageSettings>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppPublishTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppListTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppReadStateTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppWriteStateTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppSqlQueryTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppSqlExecTool>();
        services.AddSingleton<ITool, Meshstead.Tools.Apps.AppGetBundleTool>();

        // Local companion device tools (meshstead-node): dormant/hidden until private room + online non-paused paired device.
        services.TryAddSingleton<INodeBridge>(NullNodeBridge.Instance);
        services.TryAddSingleton<INodeApprovalNotifier>(NullNodeApprovalNotifier.Instance);
        services.AddSingleton<ITool, DeviceStatusTool>();
        services.AddSingleton<ITool, DeviceListFilesTool>();
        services.AddSingleton<ITool, DeviceReadFileTool>();
        services.AddSingleton<ITool, DeviceEditFileTool>();
        services.AddSingleton<ITool, DeviceWriteFileTool>();
        services.AddSingleton<ITool, DeviceExecTool>();
        services.AddSingleton<ITool, DeviceScreenshotTool>();
        services.AddSingleton<ITool, DeviceCuaTool>();

        services.Configure<SandboxOptions>(config.GetSection(SandboxOptions.Section));
        services.TryAddSingleton<IMachineFlags, NoMachineFlags>();
        // What the sandbox is, for the workspace block and the admin page (T12); with no sandbox set up it is always false.
        services.AddSingleton<ISandboxShape>(sp => new SandboxShape(sp.GetRequiredService<ISandboxClient>().StatusAsync, sp.GetRequiredService<TimeProvider>()));
        if (!string.IsNullOrWhiteSpace(config[$"{SandboxOptions.Section}:{nameof(SandboxOptions.Url)}"]))
        {
            services.AddSingleton<ISandboxClient>(sp => new RoutingSandboxClient(
                new SandboxClient(
                    NewSandboxHttpClient(sp.GetRequiredService<IOptions<SandboxOptions>>().Value, sp.GetRequiredService<IMachineFlags>(), sp.GetService<ILogger<MachineHeaderHandler>>()),
                    sp.GetRequiredService<IOptions<SandboxOptions>>(),
                    sp.GetRequiredService<TimeProvider>()),
                sp.GetRequiredService<INodeBridge>(),
                BuildWorkspaceBindingLookup(sp),
                sp.GetRequiredService<ISshWorkspaceSandboxClient>(),
                BuildSshTargetContextLookup(sp)));
            // The sandbox tools are added here, and only here (Tasks 10 and 11).
            services.AddSingleton<ITool, TerminalTool>();
            services.AddSingleton<ITool, ExecuteCodeTool>();
            services.AddSingleton<ITool, SkillRunScriptTool>();
            services.AddSingleton<ITool, ReadFileTool>();
            services.AddSingleton<ITool, WriteFileTool>();
            services.AddSingleton<ITool, EditFileTool>();
            services.AddSingleton<ITool, ListFilesTool>();
            services.AddSingleton<ITool, SearchFilesTool>();
            services.AddSingleton<ITool, ProcessTool>();
            services.AddSingleton<IWorkspaceInstructionReader, SandboxWorkspaceInstructionReader>();
            // Shares a file or live web preview from the workspace into the chat; never registered without a sandbox.
            services.AddSingleton<ITool, ShareFileTool>();
            services.AddSingleton<ITool, WorkspacePreviewTool>();
            services.AddSingleton<ITool, BrowserTool>();
        }
        else
        {
            services.AddSingleton<ISandboxClient>(sp => new RoutingSandboxClient(
                new NoSandboxClient(),
                sp.GetRequiredService<INodeBridge>(),
                BuildWorkspaceBindingLookup(sp),
                sp.GetRequiredService<ISshWorkspaceSandboxClient>(),
                BuildSshTargetContextLookup(sp)));
            services.AddSingleton<IWorkspaceInstructionReader, NoWorkspaceInstructionReader>();
        }

        return services;
    }

    private static Func<string, CancellationToken, Task<WorkspaceBinding?>> BuildWorkspaceBindingLookup(IServiceProvider sp)
    {
        var store = sp.GetService<Marten.IDocumentStore>();
        if (store is null)
            return static (_, _) => Task.FromResult<WorkspaceBinding?>(null);

        return async (workspaceKey, ct) =>
        {
            await using var query = store.QuerySession();
            return await new WorkspaceBindingStore(query).GetByWorkspaceKeyAsync(workspaceKey, ct);
        };
    }

    private static Func<WorkspaceBinding, CancellationToken, Task<SshWorkspaceTargetContext?>> BuildSshTargetContextLookup(IServiceProvider sp)
    {
        if (sp.GetService<Marten.IDocumentStore>() is null)
            return static (_, _) => Task.FromResult<SshWorkspaceTargetContext?>(null);

        return async (binding, ct) =>
        {
            await using var scope = sp.CreateAsyncScope();
            var targetStore = scope.ServiceProvider.GetService<SshWorkspaceTargetStore>();
            if (targetStore is null)
                return null;
            return await targetStore.LoadContextAsync(binding, ct);
        };
    }

    /// <summary>
    /// Registers what <paramref name="plugin"/> brings: each of its tools as a singleton <see cref="ITool"/>, and each of its connection
    /// kinds, made once here, as a singleton <see cref="IConnectionKind"/>. Stops the host at start, naming the type, for a kind that is
    /// not one of the two shapes (catalog hosts and no address field, or an address label and help and no hosts), and for a kind id that
    /// is already registered (naming both types).
    /// </summary>
    public static IServiceCollection AddMeshsteadPlugin(this IServiceCollection services, IMeshsteadPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        foreach (var tool in plugin.Tools)
            services.AddSingleton(typeof(ITool), tool);

        var kindIds = new List<string>();
        foreach (var type in plugin.ConnectionKinds)
        {
            // A kind is a description: made here, once, with the constructor that takes nothing.
            var kind = (IConnectionKind)Activator.CreateInstance(type)!;

            var catalog = kind.Hosts.Count > 0 && kind.AddressLabel is null && kind.AddressHelp is null;
            var asksForAddress = kind.Hosts.Count == 0 && !string.IsNullOrWhiteSpace(kind.AddressLabel) && !string.IsNullOrWhiteSpace(kind.AddressHelp);
            if (!catalog && !asksForAddress)
                throw new InvalidOperationException(
                    $"The connection kind {type.FullName} must have either catalog hosts and no address field, or an address label and help and no hosts.");

            var taken = services
                .Where(d => d.ServiceType == typeof(IConnectionKind))
                .Select(d => d.ImplementationInstance as IConnectionKind)
                .FirstOrDefault(k => k is not null && string.Equals(k.Id, kind.Id, StringComparison.Ordinal));
            if (taken is not null)
                throw new InvalidOperationException(
                    $"The connection kind id {kind.Id} is registered twice: by {taken.GetType().FullName} and by {type.FullName}.");

            kindIds.Add(kind.Id);
            services.AddSingleton<IConnectionKind>(kind);
        }
        services.AddSingleton<IMeshsteadPlugin>(plugin);
        services.AddSingleton(new RegisteredPlugin(
            plugin.Id,
            plugin.Name,
            plugin.Description,
            plugin.Category,
            plugin.DefaultEnabled,
            plugin.Tools,
            kindIds,
            plugin.OAuthAppIds));
        return services;
    }

    /// <summary>
    /// The sandbox's own connection pool. Its timeout is infinite because every request carries its own deadline; redirects
    /// are not followed (the sandbox never redirects); pooled connections are renewed so a moved sandbox is found again.
    /// </summary>
    private static HttpClient NewSandboxHttpClient(SandboxOptions options, IMachineFlags flags, ILogger<MachineHeaderHandler>? log)
    {
        var url = options.Url!.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{SandboxOptions.Section}:{nameof(SandboxOptions.Url)} must be an absolute http or https address.");
        // The machine header goes on every request for a workspace, whichever route the client takes.
        return new HttpClient(new MachineHeaderHandler(flags, log)
        {
            InnerHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            },
        })
        {
            // A trailing slash keeps a path prefix in the URL when the client's relative routes are added to it.
            BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }
}
