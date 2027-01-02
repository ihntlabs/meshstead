/**
 * Every query key in the app lives here, as a function, so a key is written once and a rename is one edit.
 *
 * Keys are arrays that go from general to specific, because invalidating a key also invalidates every key that starts
 * with it. Add one group per kind of thing the server owns, with a `root()` for the whole group and one function per
 * query inside it. Anything the query needs to tell one answer from another (an id, a filter) is an argument.
 */
export const keys = {
  people: {
    /** Everyone's people list: the people page, and the pick lists on pages that build rooms or agents. */
    root: () => ['people'] as const,
    /** Everyone in the org. */
    all: () => ['people', 'all'] as const,
    /** How each person signs in, for the admin's People page. Under `root`, so adding a person refreshes it. */
    signIns: () => ['people', 'sign-ins'] as const,
  },
  groups: {
    /** Every group query. Invalidate when a group is created, updated, or deleted. */
    root: () => ['groups'] as const,
    /** All groups visible to the signed-in person. */
    all: () => ['groups', 'all'] as const,
  },
  signIn: {
    /** Every query about the signed-in person's own sign-in. Invalidate this when their name or password changes. */
    root: () => ['sign-in'] as const,
    /** How the signed-in person signs in, for Settings → Sign-in. */
    mine: () => ['sign-in', 'mine'] as const,
    /** The signed-in person's registered passkeys. */
    passkeys: () => ['sign-in', 'passkeys'] as const,
    /** The signed-in person's active sessions. */
    sessions: () => ['sign-in', 'sessions'] as const,
    /** The signed-in person's linked OIDC identity. */
    oidc: () => ['sign-in', 'oidc'] as const,
  },
  profile: {
    /** Every query about the signed-in person's profile. */
    root: () => ['profile'] as const,
    /** The signed-in person's editable profile (display name, time zone, location, units, about). */
    mine: () => ['profile', 'mine'] as const,
    /** The signed-in person's email address & SMTP availability. */
    email: () => ['profile', 'email'] as const,
    /** The signed-in person's offline email digest preference. */
    emailDigest: () => ['profile', 'email-digest'] as const,
  },
  adminOrg: {
    root: () => ['admin', 'org'] as const,
    detail: () => ['admin', 'org', 'detail'] as const,
    onboarding: () => ['admin', 'org', 'onboarding'] as const,
    systemEmail: () => ['admin', 'org', 'system-email'] as const,
  },
  adminStorage: {
    root: () => ['admin', 'storage'] as const,
  },
  oidcAdmin: {
    root: () => ['oidc-admin'] as const,
    config: () => ['oidc-admin', 'config'] as const,
  },
  notifications: {
    /** Every notification/device query. Invalidate when enabling, disabling, removing, or testing a device. */
    root: () => ['notifications'] as const,
    /** VAPID public key and the signed-in person's registered push devices. */
    status: () => ['notifications', 'status'] as const,
  },
  channels: {
    /** Every messaging-channel query (personal links and admin setup). */
    root: () => ['channels'] as const,
    /** The signed-in person's linked messaging channels. */
    mine: () => ['channels', 'mine'] as const,
    /** The org's Telegram bot status, for Integrations & Bots → Messaging bots. */
    adminTelegram: () => ['channels', 'admin', 'telegram'] as const,
    /** The org's Discord bot status, for Integrations & Bots → Messaging bots. */
    adminDiscord: () => ['channels', 'admin', 'discord'] as const,
    /** The org's Slack bot status, for Integrations & Bots → Messaging bots. */
    adminSlack: () => ['channels', 'admin', 'slack'] as const,
    /** The org's custom HTTP channel bridges, for Integrations & Bots → Messaging bots. */
    adminBridges: () => ['channels', 'admin', 'bridges'] as const,
  },
  apiKeys: {
    /** Every personal API key query. */
    root: () => ['api-keys'] as const,
    /** The signed-in person's active personal API keys. */
    mine: () => ['api-keys', 'mine'] as const,
  },
  devices: {
    /** Every paired companion device (meshstead-node) query. */
    root: () => ['devices'] as const,
    /** The signed-in person's paired companion devices and org toggle posture. */
    mine: () => ['devices', 'mine'] as const,
  },
  lanBridges: {
    /** Every org-scoped LAN bridge admin query. */
    root: () => ['admin', 'lan-bridges'] as const,
    /** Org LAN bridges list and AllowLanBridges setting. */
    list: () => ['admin', 'lan-bridges', 'list'] as const,
  },
  workspaceHosts: {
    /** Headless org-scoped workspace hosts list and AllowWorkspaceHosts setting. */
    all: () => ['workspace-hosts'] as const,
  },
  sshTargets: {
    /** Every SSH workspace target query. */
    root: () => ['ssh-targets'] as const,
    /** Org-shared SSH workspace targets and kill switches. */
    admin: () => ['ssh-targets', 'admin'] as const,
    /** The signed-in person's SSH workspace targets and kill switches. */
    personal: () => ['ssh-targets', 'personal'] as const,
  },
  agents: {
    /** Every agent query. Invalidate this when an agent is created, changed or removed. */
    root: () => ['agents'] as const,
    /** Every agent in the org: the agents page, and the pick list when building a room. */
    all: () => ['agents', 'all'] as const,
    /** What every agent is told, for one agent: the platform-prompt panel on the agent form. */
    platformPrompt: (id: string) => ['agents', 'platform-prompt', id] as const,
  },
  soulTemplates: {
    /** Every soul-template query. */
    root: () => ['soul-templates'] as const,
    /** The starter soul templates, for the agent form's persona field. */
    all: () => ['soul-templates', 'all'] as const,
  },
  providers: {
    /** Every provider query. Invalidate this when a provider is saved or removed. */
    root: () => ['providers'] as const,
    /** The providers' settings, for the model-keys page. */
    all: () => ['providers', 'all'] as const,
    /** The providers' names, for the agent form's provider choice. */
    names: () => ['providers', 'names'] as const,
    /** Auto-discovered local Ollama / LM Studio runtimes. */
    localDiscovery: () => ['providers', 'local-discovery'] as const,
    /** The models a provider offers, shared by agent and skill-review pickers. */
    models: (provider: string) => ['providers', 'models', provider] as const,
    /** Installed Ollama models and reference metadata for one provider. */
    ollamaModels: (provider: string) => ['providers', 'ollama-models', provider] as const,
    /** Active and recent Ollama model pulls for one provider. */
    ollamaPulls: (provider: string) => ['providers', 'ollama-pulls', provider] as const,
  },
  search: {
    /** The org's web search setting, for the Providers page's card. */
    setting: () => ['search', 'setting'] as const,
    /** Every search query. */
    root: () => ['search'] as const,
  },
  gifs: {
    /** The org's KLIPY GIF setting, for the Capabilities page's card. */
    setting: () => ['gifs', 'setting'] as const,
    /** Member GIF capability flag. */
    status: () => ['gifs', 'status'] as const,
    /** Every GIF admin query. */
    root: () => ['gifs'] as const,
  },
  imageGen: {
    /** The org's image generation setting, for the Providers page's card. */
    setting: () => ['image-gen', 'setting'] as const,
    /** Every image generation query. */
    root: () => ['image-gen'] as const,
  },
  decisionClassifier: {
    /** The org's opt-in System-One decision classifier setting. */
    setting: () => ['decision-classifier', 'setting'] as const,
    /** Recent decision classifier calls and outcomes. */
    recent: () => ['decision-classifier', 'recent'] as const,
    /** Every decision classifier query. */
    root: () => ['decision-classifier'] as const,
  },
  externalMemory: {
    /** The org's external memory provider setting. */
    setting: () => ['external-memory', 'setting'] as const,
    /** Computed bank IDs and mappings for the org's external memory provider. */
    banks: () => ['external-memory', 'banks'] as const,
    /** Nightly memory reconciliation status and last run summary. */
    reconciliation: () => ['external-memory', 'reconciliation'] as const,
    /** Every external memory query. */
    root: () => ['external-memory'] as const,
  },
  voice: {
    /** Admin voice (STT & TTS) configuration. */
    admin: () => ['voice', 'admin'] as const,
    /** Member voice capability flags. */
    status: () => ['voice', 'status'] as const,
  },
  tools: {
    /** Every tool query. */
    root: () => ['tools'] as const,
    /** The tools an agent may be given. */
    all: () => ['tools', 'all'] as const,
  },
  extensionPacks: {
    /** Every Portable Extension Pack query. */
    root: () => ['extension-packs'] as const,
    /** Installed extension packs for the org. */
    all: () => ['extension-packs', 'all'] as const,
    /** Curated starter extension packs catalog. */
    catalog: () => ['extension-packs', 'catalog'] as const,
  },
  rooms: {
    /** Every admin room query. Invalidate this when a shared room or its people change. */
    root: () => ['rooms'] as const,
    /** The shared rooms, for the admin list of them. */
    all: () => ['rooms', 'all'] as const,
    /** Private 1:1 room workspace target binding (Managed Sandbox, WSL worktree, or direct folder). */
    workspaceBinding: (roomId: string) => ['rooms', roomId, 'workspace-binding'] as const,
  },
  usage: {
    /** Every usage query. */
    root: () => ['usage'] as const,
    /** The token counts for the last 30 days. */
    all: () => ['usage', 'all'] as const,
    /** Signed-in member's own token usage, estimated spend, and personal cap status. */
    mine: (days = 30) => ['usage', 'mine', days] as const,
    /** Estimated USD cost breakdown and active spend cap alerts. */
    costSummary: (days = 30) => ['usage', 'cost-summary', days] as const,
    /** Configured spend caps, alert threshold, and custom model rate overrides. */
    costGovernance: () => ['usage', 'cost-governance'] as const,
  },
  sandbox: {
    /** Every sandbox query. */
    root: () => ['sandbox'] as const,
    /** The sandbox's status. */
    status: () => ['sandbox', 'status'] as const,
    /** Active temporary and workspace-scoped outbound host grants. */
    grants: () => ['sandbox', 'grants'] as const,
  },
  network: {
    /** Every Infrastructure & Safety → Network rules query. Invalidate this when an address is removed. */
    root: () => ['network'] as const,
    /** The org's internal destinations, for the admin's list of them. */
    all: () => ['network', 'all'] as const,
  },
  standingApprovals: {
    /** Every standing-approval query, a person's and an admin's alike. Invalidate this when a rule changes. */
    root: () => ['standing-approvals'] as const,
    /** The signed-in person's own rules: the ones in force, and the ones an admin took back. */
    mine: () => ['standing-approvals', 'mine'] as const,
    /** Everyone's rules, for admins. */
    all: () => ['standing-approvals', 'all'] as const,
  },
  jobs: {
    /** Every job query. Invalidate this when a job is paused, resumed, run, deleted, or the org's switch is turned. */
    root: () => ['jobs'] as const,
    /** The signed-in person's own jobs, with the org's switch and the day's token budget. */
    mine: () => ['jobs', 'mine'] as const,
    /** Completed scheduled runs inbox for the signed-in person. */
    inbox: () => ['jobs', 'inbox'] as const,
    /** Unread count for the signed-in person's Jobs Inbox badge. */
    unread: () => ['jobs', 'unread'] as const,
    /** Full detail for one owned job (instruction, schedule, recent runs). */
    detail: (jobId: string) => ['jobs', 'detail', jobId] as const,
    /** Every job in the org, for an admin's table. Under `root`, so the org's switch and a pause refresh it. */
    admin: () => ['jobs', 'admin'] as const,
  },
  connections: {
    /** Every connection query. Invalidate this when a connection is connected, replaced or removed. */
    root: () => ['connections'] as const,
    /** The signed-in person's own Git provider cards, for the Settings - Connections page. */
    mine: () => ['connections', 'mine'] as const,
    /** The signed-in person's own non-Git service connection cards (e.g. Home Assistant). */
    services: () => ['connections', 'services'] as const,
    /** The signed-in person's per-person OAuth 2.1 connections for org HTTP MCP servers. */
    mcpOAuth: () => ['connections', 'mcp-oauth'] as const,
  },
  mailCal: {
    /** Every mail and calendar account query. Invalidate when accounts are added, updated, or removed. */
    root: () => ['mail-cal'] as const,
    /** The signed-in person's connected mail and calendar accounts. */
    mine: () => ['mail-cal', 'mine'] as const,
    /** Org-wide and agent-owned mail and calendar accounts visible to org members. */
    shared: () => ['mail-cal', 'shared'] as const,
    /** Org-wide and agent-owned mail and calendar accounts managed by org admins. */
    admin: () => ['mail-cal', 'admin'] as const,
  },
  memories: {
    /** Every memory query. Invalidate this when one is edited or forgotten. */
    root: () => ['memories'] as const,
    /** One filtered list of what agents know (notes and learned facts), page by page. */
    known: (filter: { q?: string; agent?: string; from?: string }) => ['memories', 'known', filter] as const,
    /** Learned facts grouped by person (People Cards), optionally filtered by agent. */
    peopleCards: (agent?: string) => ['memories', 'people-cards', agent ?? null] as const,
    /** What was remembered in one chat, for its lines there. Under `root`, so a flip in Settings refreshes them. */
    remembered: (threadId: string) => ['memories', 'remembered', threadId] as const,
  },
  skills: {
    /** Every skill query. Invalidate this when one is undone, shared or deleted. */
    root: () => ['skills'] as const,
    /** One agent's skills, as the signed-in person may see them. */
    of: (agent: string) => ['skills', 'of', agent] as const,
    /** One agent's recent skill changes. */
    changes: (agent: string) => ['skills', 'changes', agent] as const,
    /** How much of each agent's skill changes the signed-in person has not read. */
    unread: () => ['skills', 'unread'] as const,
    /** One skill's page. */
    one: (id: string) => ['skills', 'one', id] as const,
    /** One version of a skill in full. */
    version: (id: string, number: number) => ['skills', 'version', id, number] as const,
  },
  networkActivity: {
    /** Every network-activity query. Nothing on the page changes it, so nothing invalidates it. */
    root: () => ['network-activity'] as const,
    /** The signed-in person's own agents' network activity, for the Settings → Network activity page. */
    mine: () => ['network-activity', 'mine'] as const,
  },
  lifecycle: {
    /** Every lifecycle query. Invalidate this when a chat or room is deleted, archived, or otherwise changed. */
    root: () => ['lifecycle'] as const,
    /** What deleting one chat would lose, for one viewer and one workspace choice. */
    threadLoss: (id: string, workspace: boolean) => ['lifecycle', 'thread-loss', id, workspace] as const,
    /**
     * What deleting one chat would lose, as the admin page reads it. Its own key, never `threadLoss`'s: the admin page maps a 404
     * (the server declining to count for an admin who is not in the room) to `null`, and that `null` must not be served to the
     * chat menu, which would wait on "Reading what this deletes" for ever.
     */
    adminThreadLoss: (id: string) => ['lifecycle', 'admin-thread-loss', id] as const,
    /** What deleting a room would lose, for one viewer. */
    roomLoss: (id: string) => ['lifecycle', 'room-loss', id] as const,
    /** The chats in one room that the viewer has hidden for themselves. */
    hiddenThreads: (roomId: string) => ['lifecycle', 'hidden-threads', roomId] as const,
    /** One room's open chats as an admin lists them (when, who, how many; no title), whether or not the admin is in the room. */
    adminThreads: (roomId: string) => ['lifecycle', 'admin-threads', roomId] as const,
    /** A room's notices, newest first. */
    notices: (roomId: string) => ['lifecycle', 'notices', roomId] as const,
  },
  secrets: {
    /** Every saved-secret query. */
    root: () => ['secrets'] as const,
    /** The signed-in person's saved secrets, for Settings → Secrets and Settings → Jobs. */
    mine: () => ['secrets', 'mine'] as const,
  },
  browserProfiles: {
    /** Every browser-profile and thread browser-session query. */
    root: () => ['browser-profiles'] as const,
    /** The signed-in person's saved browser profiles (personal & private job scopes). */
    all: () => ['browser-profiles', 'all'] as const,
    /** Browser session & recording status for one private thread + agent. */
    threadSession: (threadId: string, agent: string) => ['browser-profiles', 'thread', threadId, agent] as const,
  },
  plugins: {
    /** Every org-level bundled plugin query. */
    root: () => ['admin', 'plugins'] as const,
    /** All bundled plugins and whether each is enabled for the org. */
    all: () => ['admin', 'plugins', 'all'] as const,
  },
  mcp: {
    /** Every org-level MCP server query. */
    root: () => ['admin', 'mcp'] as const,
    /** Configured Streamable HTTP / stdio MCP servers and their discovered tools. */
    all: () => ['admin', 'mcp', 'all'] as const,
    /** Curated + official MCP Registry search results by query string. */
    registry: (q: string) => ['admin', 'mcp', 'registry', q] as const,
  },
  boards: {
    /** Every Kanban board and card query. */
    root: () => ['boards'] as const,
    /** Visible boards with column counts, available assignees, and shared rooms. */
    list: () => ['boards', 'list'] as const,
    /** Full board detail including all cards, comments, and audit trails. */
    detail: (boardId: string) => ['boards', 'detail', boardId] as const,
  },
  knowledge: {
    /** Every knowledge collection and document query. */
    root: () => ['knowledge'] as const,
    /** Server capabilities (directory sync, embeddings status). */
    capabilities: () => ['knowledge', 'capabilities'] as const,
    /** Readable collections for the signed-in person. */
    collections: () => ['knowledge', 'collections'] as const,
    /** Documents inside a collection, optionally filtered. */
    documents: (collectionId: string, prefix = '', tag = '') =>
      ['knowledge', 'documents', collectionId, prefix, tag] as const,
    /** Full content of one document by path. */
    documentContent: (collectionId: string, path: string) =>
      ['knowledge', 'document', collectionId, path] as const,
    /** Chunk and embedding status breakdown for one document by path. */
    documentChunks: (collectionId: string, path: string) =>
      ['knowledge', 'document-chunks', collectionId, path] as const,
  },
  embeddings: {
    /** Org-wide embedding model configuration. */
    root: () => ['admin', 'embeddings'] as const,
    setting: () => ['admin', 'embeddings', 'setting'] as const,
  },
  chat: {
    /** Every chat-wide config/status query. */
    root: () => ['chat'] as const,
    /** Workspace preview capability flags. */
    previewConfig: () => ['chat', 'preview-config'] as const,
    /** Currently running workspace preview servers. */
    activePreviews: () => ['chat', 'active-previews'] as const,
    /** Cross-thread message & thread search results. */
    search: (q: string, roomId?: string | null) => ['chat', 'search', q, roomId ?? null] as const,
  },
  shareExcerpt: {
    /** Every share-excerpt query. */
    root: () => ['share-excerpt'] as const,
    /** Preview of an excerpt for a thread and optional selected messages. */
    preview: (threadId: string, messageIds: string[] = []) => ['share-excerpt', 'preview', threadId, ...messageIds] as const,
    /** Candidate threads in a target shared room when sharing an excerpt. */
    targetThreads: (roomId: string) => ['share-excerpt', 'target-threads', roomId] as const,
  },
  lists: {
    /** Every shared list query. */
    root: () => ['lists'] as const,
    /** All lists visible to the signed-in person. */
    all: (roomId?: string | null) => ['lists', 'all', roomId ?? null] as const,
    /** Full detail and items for one list. */
    detail: (listId: string) => ['lists', 'detail', listId] as const,
  },
  apps: {
    /** Every Meshstead Apps query. */
    root: () => ['apps'] as const,
    /** All apps visible to the signed-in person. */
    all: () => ['apps'] as const,
    /** Configured server storage limits for apps. */
    limits: () => ['apps', 'limits'] as const,
    /** Detail and version metadata for one app. */
    one: (id: string) => ['apps', id] as const,
    /** Immutable HTML bundle for one app version. */
    bundle: (id: string, version: number) => ['apps', id, 'bundle', version] as const,
  },
  oauthClients: {
    /** Every OAuth app configuration & availability query. */
    root: () => ['oauth-clients'] as const,
    /** Admin OAuth app configuration for Google & GitHub. */
    admin: () => ['oauth-clients', 'admin'] as const,
    /** Member availability flags for one-click Google/GitHub OAuth connect buttons. */
    availability: () => ['oauth-clients', 'availability'] as const,
  },
  webhooks: {
    /** Every inbound webhook query. */
    root: () => ['webhooks'] as const,
    /** Admin org-scoped inbound webhook list & delivery stats. */
    admin: () => ['webhooks', 'admin'] as const,
    /** Enabled org webhooks available to members when configuring Arrival Jobs. */
    available: () => ['webhooks', 'available'] as const,
  },
  adminAudit: {
    /** Every unified admin audit log query. */
    root: () => ['admin', 'audit'] as const,
    /** Unified organization, room, agent, and network audit events. */
    list: (category = 'all', limit = 200) => ['admin', 'audit', 'list', category, limit] as const,
  },
}
