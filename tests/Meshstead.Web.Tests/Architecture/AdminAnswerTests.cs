using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// The floor under every admin answer (spec 2026-11-18, section 3.1 invariant 8, and decision 5): an admin route returns no title, text
/// or file name, none of a job's content (its name, instruction, check, script, output, or the sentence a run failed or paused with),
/// and no count per chat, per room or per person's private room. A job's schedule in words, next run and last outcome are operating
/// facts, so <c>Schedule</c> is allowed; <c>Reason</c> is not (the owner's row carries a stored sentence under that name). After this
/// test a field like the ones the earlier admin slices removed cannot come back without an allowlist entry that says why.
/// <para>
/// <b>What is read.</b> Every method of Meshstead.Web that carries a <c>[Wolverine*]</c> HTTP attribute and whose method or class carries <c>[Authorize(Policy = Policies.Admin)]</c>, found
/// by reflection and not from endpoint metadata. The endpoint's answer type is walked through <c>Task</c>, the first element of a
/// tuple, lists (by their <c>IEnumerable&lt;T&gt;</c>, so a Meshstead class that derives from <c>List&lt;T&gt;</c> is read too), arrays,
/// nullable values, <c>[JsonDerivedType]</c> subtypes, the members of an interface and its base interfaces, and every nested type of a
/// Meshstead assembly. A name is split into words (<c>PauseReason</c>, <c>pause_reason</c> and <c>ThreadID</c> are read as words), on its
/// C# spelling and its wire name. A content word (title, text, name, error, reason, output, result, stdout, file, summary, and the rest of
/// <see cref="ContentWords"/>) bans a member that can hold text (a string, a <c>Uri</c>, or a list of them) wherever it stands in the
/// name, so <c>JobName</c>, <c>LastError</c>, <c>TitleHtml</c> and <c>PauseReason</c> are found; a number, an id, a flag, a date or an enum
/// cannot hold text, so <c>OutputTokens</c> and <c>ErrorCount</c> pass. A job-content word (<see cref="JobContentWords"/>) bans a member of
/// any type wherever it stands (<c>InstructionLength</c>). Digits and acronyms split off (<c>Title2</c>, <c>HTMLTitle</c>); <c>-ies</c> folds to <c>-y</c>. A
/// chat, thread, message, turn or conversation in a name bans a number, an id, a key or a list under it (<c>MessagesCount</c>,
/// <c>ChatsTotal</c>, <c>ThreadKey</c>, <c>thread_id</c>), whatever the neutral part of the name.
/// A leaf must be a scalar (numbers, strings, <c>Guid</c>, dates and times, enums) or a Meshstead type: anything else (<c>JsonArray</c>,
/// <c>IEnumerable</c>, a tuple, <c>ProblemDetails</c>, <c>object</c>) is read as <c>(opaque T)</c>, since it can hold anything.
/// Every dictionary is flagged, because a map keyed by room or person is a value per room or per person. Each finding names the route
/// and the field path that reaches it. An endpoint marked <c>[EmptyResponse]</c> answers nothing, and the side effects a tuple carries
/// after its first element (<c>IStorageAction</c>, <c>IMartenOp</c>, <c>OutgoingMessages</c>, cascaded messages) are not answers.
/// An <see cref="IResult"/> cannot be walked: those methods are listed by name with the test that pins their body, and, where the body
/// is a view type, the view type that is walked in its place.
/// </para>
/// <para>
/// <b>What it cannot do.</b> It judges names and types, not meaning: a field called <c>Status</c> that holds a job's name passes, so does
/// free text in a neutral name (<c>Warnings</c> is listed, <c>Items</c> would not be), and so does a count per room under a name with
/// no chat, thread, message or turn in it (<c>(Guid RoomId, int Activity)</c>). It does not read refusal text, hub sends or logs. It
/// does not read a bare answer that is a scalar or a list of scalars (<c>Task&lt;string&gt;</c> answering a name), nor a method that
/// returns void or <c>Task</c> and writes its own body to an <c>HttpResponse</c>; no admin endpoint does either today, and one that did
/// would need its own exact-body test. It
/// covers the admin-policy routes only. A route that is not admin-policy but can be called by an admin and returns history must be
/// added to the review by hand: today those are the <c>Audience.InlineGate</c> routes of <see cref="EndpointAuthorizationTests"/> (a
/// room's owner or any admin: <c>DELETE /api/rooms/{roomId}</c>, <c>DELETE /api/threads/{threadId}</c>, the rename and the approval
/// routes), which answer nothing, a status or a refusal. The room and thread downloads are <c>Audience.Member</c> routes and refuse an
/// admin who is not in the room (<c>DownloadRoom.cs</c>, <c>DownloadThread.cs</c>), so an admin does not reach them as an admin. A new
/// admin route needs no entry here: it is read as soon as it carries the policy. A new route that is gated inline is not read at all,
/// so its answer needs its own exact-keys test.
/// </para>
/// </summary>
public class AdminAnswerTests
{
    // ---- the rule ----

    /// <summary>
    /// Words that make a member content when any word of its name (or its wire name) is one of them, singular or plural, and the member
    /// can hold text (<see cref="CanHoldText"/>): a title, text, a name, a file, a note, a stored sentence, what a job produced, or the
    /// sentence a run failed or paused with. A number or an id cannot hold text, so <c>OutputTokens</c> and <c>ErrorCount</c> pass
    /// by type, and <c>JobOutput</c>, <c>LastResult</c>, <c>Stdout</c> and <c>TitleHtml</c> are found by word. (<c>subject</c> is left out:
    /// it names a person's id on the audit rows.)
    /// </summary>
    private static readonly HashSet<string> ContentWords = new(StringComparer.Ordinal)
    {
        // A title, text or file name (invariant 8).
        "title", "heading", "caption", "text", "body", "content", "note", "comment", "name", "label", "path", "file", "filename",
        "message", "msg", "summary", "description", "desc", "detail", "info", "preview", "excerpt", "snippet", "html", "topic",
        "prompt", "soul", "persona",
        // What a job produced, or the sentence it failed or paused with (decision 5).
        "output", "result", "response", "answer", "reply", "log", "stdout", "stderr", "transcript",
        "reason", "why", "refusal", "error", "err", "exception", "failure", "fault", "problem", "warning",
        // A job's content by another name.
        "instruction", "script", "cron", "once", "check", "command", "goal", "query",
    };

    /// <summary>Words that are a job's content in a member of any type, wherever they stand in a name: a count of an instruction's words is still about the instruction.</summary>
    private static readonly HashSet<string> JobContentWords = new(StringComparer.Ordinal) { "instruction", "script", "cron" };

    /// <summary>A word that makes a number (a count) a count of history: a number of chats, messages or turns can be kept per chat.</summary>
    private static readonly HashSet<string> HistoryCountWords = new(StringComparer.Ordinal) { "chat", "thread", "message", "turn", "conversation", "msg" };

    /// <summary>A word that makes an id, a key or a list a handle on a chat's history, or on a run: an admin who holds it could ask for the content elsewhere.</summary>
    private static readonly HashSet<string> HistoryIdWords = new(StringComparer.Ordinal) { "chat", "thread", "message", "turn", "conversation", "msg", "run" };

    /// <summary>
    /// The one allowed use of each banned name: the type that carries it, the property, the routes that reach it, and the reason. Exact both
    /// ways. An entry whose type and property are found on a route it does not list fails (a new route that reuses the type is a new
    /// decision), an entry that matches nothing on a route it lists fails (so the list only shrinks when a field or a route goes), a
    /// name found that is not listed fails, and an entry with no reason fails. A reviewer reads this list as the list of what an admin can see.
    /// </summary>
    private static readonly Allowance[] Allowed =
    [
        new("TableStorageRow", "TableName", ["GET /api/admin/storage"],
            "PostgreSQL catalog relation identifier from pg_stat_user_tables.relname, operational storage metadata only."),
        new("AdminJobRow", "OwnerName", ["GET /api/admin/jobs"],
            "The display name of the person whose job it is: decision 5 lets an admin see whose a job is, and the row carries no name of the job itself."),
        new("AdminStandingApprovalView", "OwnerName", ["GET /api/admin/standing-approvals"],
            "The display name of the person whose rule it is: decision 5 lets an admin see whose a rule is, so any rule can be taken back."),
        new("NetworkEntryView", "AllowedByName", ["GET /api/admin/network", "POST /api/admin/network", "PUT /api/admin/network/{destinationId}"],
            "The display name of the person of the org who allowed an address on its network (\"Someone\" when they are gone): decision 5 lets an admin see whose a thing is, as OwnerName does."),
        new("NetworkEntryView", "Notes", ["GET /api/admin/network", "POST /api/admin/network", "PUT /api/admin/network/{destinationId}"],
            "Admin-entered operational notes on an org-level network destination allowlist entry, configuration metadata only."),
        new("PersonSignIn", "Name", ["GET /api/admin/people/sign-in"],
            "The sign-in name the person chose (null while they have none), so an admin can tell someone which name to type: it names a login, not anything the person wrote in a chat or a job, and it is read by admins only (GET /api/people carries none)."),
        new("AdminStandingApprovalView", "Label", ["GET /api/admin/standing-approvals"],
            "Fixed words from the tool around a host or a list's name, and null unless the admin may see the rule's target themselves (VisibilityPolicy.CanSee); StandingApprovalTests (Authority) pin both cases."),
        new("SoulTemplate", "Title", ["GET /api/admin/soul-templates"],
            "A starting soul shipped with the product (templates/souls/*.md next to the app, read once), not anything a person wrote."),
        new("SoulTemplate", "Summary", ["GET /api/admin/soul-templates"],
            "The one-line summary of a starting soul shipped with the product (templates/souls/*.md next to the app, read once), not anything a person wrote."),
        new("SoulTemplate", "Soul", ["GET /api/admin/soul-templates"],
            "The text of a starting soul shipped with the product (templates/souls/*.md next to the app, read once), not anything a person wrote."),
        new("AdminRoomView", "Name", ["GET /api/admin/rooms"],
            "A shared room's name, which an admin must read to manage the room's people. This route lists shared rooms only and never a private room; a route that lists other rooms is a new decision."),
        new("AdminRoomView", "ChatRetentionDays", ["GET /api/admin/rooms"],
            "Configured per-room chat retention window in days (0 = keep indefinitely) on a shared room; policy configuration metadata only, never a count of chats, messages, or turns."),
        new("ProviderView", "Name", ["GET /api/admin/provider-settings"],
            "The name an admin gave a model provider's connection (for example \"anthropic\"): configuration, not a person's content."),
        new("ChannelBridgeView", "DisplayName", ["GET /api/admin/channels/bridges", "POST /api/admin/channels/bridges", "PUT /api/admin/channels/bridges/{slug}", "POST /api/admin/channels/bridges/{slug}/rotate-secret"],
            "Admin-configured label for an org-level custom channel bridge; configuration metadata only, never user chat or job content."),
        new("ChannelBridgeView", "InboundWebhookPath", ["GET /api/admin/channels/bridges", "POST /api/admin/channels/bridges", "PUT /api/admin/channels/bridges/{slug}", "POST /api/admin/channels/bridges/{slug}/rotate-secret"],
            "Fixed API route path (/api/channels/bridges/{slug}/inbound) for the org-level custom channel bridge, derived from its slug."),
        new("ChannelBridgeTestResult", "Error", ["POST /api/admin/channels/bridges/{slug}/test"],
            "Diagnostic failure message from pinging the admin-configured outbound bridge URL; never contains secrets or user chat/job content."),
        new("ProviderModels", "Error", ["GET /api/admin/providers/{name}/models"],
            "Why a model provider could not be asked: the provider's own error words or a fixed sentence (an unreadable key, a timeout), scrubbed of the key. The request is the provider's model list, so it carries nothing of a chat or a job."),
        new("OllamaCatalogView", "Error", ["GET /api/admin/providers/{name}/ollama/models"],
            "Why an Ollama server could not be queried for installed models: scrubbed of the provider API key, carrying no chat or job content."),
        new("OllamaModelPullView", "Error", ["GET /api/admin/providers/{name}/ollama/pulls"],
            "Why an Ollama model pull failed: sanitized upstream or internal pull error scrubbed of the provider API key, carrying no chat or job content."),
        new("ToolListing", "Name", ["GET /api/admin/tools"],
            "The name of a tool the product registered, so an admin can tick which tools an agent may call: a constant of the build."),
        new("ToolListing", "Description", ["GET /api/admin/tools"],
            "The description of a tool the product registered (IToolCatalog), written in the build, so an admin can tell what the tool does: a constant of the build."),
        new("ToolListing", "Note", ["GET /api/admin/tools"],
            "A fixed hint written by the build (AdminToolsEndpoint.SearchNotSetUp / AdminToolsEndpoint.ImageGenNotSetUp) that says how to turn a tool on while the org has not chosen a service: never a person's text."),
        new("SandboxView", "Problem", ["GET /api/admin/sandbox"],
            "Why the sandbox could not be reached: the sandbox host's own error words or a fixed sentence, from the status call. An operating fact about the sandbox, which carries nothing of a chat or a job."),
        new("SandboxView", "IsolationReason", ["GET /api/admin/sandbox"],
            "The one sentence the sandbox gives for what its machines are (the doctor's fixed sentence, such as \"microVMs are not set up on this computer\", or that every check passed): an operating fact about the sandbox, which carries nothing of a chat or a job."),
        new("WorkspaceNetworkView", "ByName", ["GET /api/admin/sandbox"],
            "The display name of the admin who last turned the org's workspace network on or off (\"Someone\" when they are gone): decision 5 lets an admin see whose a thing is, as OwnerName does."),
        new("WorkspaceEgressGrantView", "GrantedByName", ["GET /api/admin/workspace-network/grants"],
            "The display name of the admin who granted temporary or workspace outbound host access (\"Someone\" when they are gone): decision 5 lets an admin see whose a grant is, as OwnerName does."),
        new("NetworkPresetView", "Name", ["GET /api/admin/sandbox"],
            "The display label of a built-in workspace egress preset: a constant of the build."),
        new("NetworkPresetView", "Description", ["GET /api/admin/sandbox"],
            "The summary of a built-in workspace egress preset: a constant of the build."),
        new("SandboxView", "Warnings", ["GET /api/admin/sandbox"],
            "The warnings the sandbox reports about its own setup, plus a fixed sentence when it needs an update: operating facts about the sandbox, not a person's content."),
        new("OriginStatusView", "PreviewOrigin", ["GET /api/admin/sandbox"],
            "Configured isolated preview origin pattern (Meshstead:Preview:PublicUrl) when enabled; host configuration metadata only, never user content."),
        new("ThreadDeletionTotal", "Chats", ["GET /api/admin/thread-deletions"],
            "One total for the whole org over a window (Task 3), never per chat, room or person; the exact body is pinned in AdminRoomListsTests, and a per-chat count would need a new field and fail here."),
        new("PlatformPromptView", "NameLine", ["GET /api/agents/{id}/platform-prompt"],
            "The line that tells the agent who it is, built from the agent's own display name and its org's name (PromptBuilder.NameLine): admin configuration of the agent and the org, not a person's content."),
        new("PromptBlock", "Title", ["GET /api/agents/{id}/platform-prompt"],
            "The heading of one of the product's own prompt blocks (PlatformPrompt.For), a sentence of the build with placeholders, not a person's content."),
        new("PromptBlock", "Text", ["GET /api/agents/{id}/platform-prompt"],
            "The text of one of the product's own prompt blocks (PlatformPrompt.For), sentences of the build with placeholders, not a person's content."),
        new("PromptBlockBudget", "Title", ["GET /api/agents/{id}/platform-prompt"],
            "The heading of one of the product's own prompt blocks in the token budget breakdown (HarnessBudget.Compute), a constant of the build, not a person's content."),
        new("GroupView", "Name", ["POST /api/admin/groups"],
            "The display name of an organization group created by an admin: team configuration, not chat or job content."),
        new("GroupView", "Description", ["POST /api/admin/groups"],
            "The description of an organization group created by an admin: team configuration, not chat or job content."),
        new("PluginListing", "Name", ["GET /api/admin/plugins", "PUT /api/admin/plugins/{id}"],
            "The display name of a bundled plugin shipped with the build, not anything a person wrote."),
        new("PluginListing", "Description", ["GET /api/admin/plugins", "PUT /api/admin/plugins/{id}"],
            "The fixed summary of a bundled plugin shipped with the build, not anything a person wrote."),
        new("PluginListing", "ToolNames", ["GET /api/admin/plugins", "PUT /api/admin/plugins/{id}"],
            "Tool identifiers registered in the build by a bundled plugin, so an admin knows which agent tools the toggle hides or restores."),
        new("McpServerView", "Name", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The display name an admin configured for an org-level MCP server connection, not a person's chat or job content."),
        new("AdminLanBridgeView", "Name", ["GET /api/admin/bridges"],
            "The admin-chosen display name of a paired organization LAN bridge device, configuration metadata only."),
        new("AdminLanBridgeServiceView", "Name", ["GET /api/admin/bridges"],
            "The Home Assistant home or LAN service display name advertised by the bridge, configuration metadata only."),
        new("AdminLanBridgeServiceView", "Error", ["GET /api/admin/bridges"],
            "Health check error message for a LAN bridge service (e.g. Home Assistant unreachable), scrubbed of secrets."),
        new("AdminLanBridgeMcpServerView", "Name", ["GET /api/admin/bridges"],
            "The display name of a LAN MCP server advertised by the bridge, configuration metadata only."),
        new("AdminLanBridgeMcpServerView", "Error", ["GET /api/admin/bridges"],
            "Health check error message for a LAN MCP server advertised by the bridge, scrubbed of secrets."),
        new("LanBridgePairCodeCreatedView", "CliCommand", ["POST /api/admin/bridges/pair-codes"],
            "Generated meshstead-node CLI pairing command containing the one-time pairing code and public server URL, no chat or job content."),
        new("LanBridgePairCodeCreatedView", "HaAddonConfigSnippet", ["POST /api/admin/bridges/pair-codes"],
            "Generated Home Assistant Add-on YAML configuration snippet for pairing a LAN bridge, no chat or job content."),
        new("RenamedDeviceView", "Name", ["PATCH /api/admin/bridges/{deviceId:guid}", "PATCH /api/admin/workspace-hosts/{deviceId:guid}"],
            "The admin-chosen display name of a renamed organization LAN bridge or workspace host device, configuration metadata only."),
        new("AdminWorkspaceHostView", "Name", ["GET /api/admin/workspace-hosts"],
            "The admin-chosen display name of a paired organization workspace host device, configuration metadata only."),
        new("AdminWorkspaceHostRootView", "Path", ["GET /api/admin/workspace-hosts"],
            "The sanitized display leaf folder name advertised by a workspace host (never a raw host filesystem path), configuration metadata only."),
        new("AdminWorkspaceHostAcpAgentView", "DisplayName", ["GET /api/admin/workspace-hosts"],
            "The display name of an org-shared ACP agent advertised by a workspace host, configuration metadata only."),
        new("AdminWorkspaceHostAcpAgentView", "Error", ["GET /api/admin/workspace-hosts"],
            "Health check error message for an org-shared ACP agent advertised by a workspace host, scrubbed of secrets."),
        new("WorkspaceHostPairCodeCreatedView", "CliCommand", ["POST /api/admin/workspace-hosts/pair-codes"],
            "Generated meshstead-node CLI pairing command containing the one-time pairing code and public server URL, no chat or job content."),
        new("AdminSshTargetView", "Name", ["GET /api/admin/ssh-targets", "POST /api/admin/ssh-targets"],
            "The admin-chosen display name of an organization SSH workspace target, configuration metadata only."),
        new("AdminSshTargetView", "RootPath", ["GET /api/admin/ssh-targets", "POST /api/admin/ssh-targets"],
            "The admin-configured remote root directory path for an organization SSH workspace target, configuration metadata only."),
        new("SshTargetTestView", "Message", ["POST /api/admin/ssh-targets/{targetId:guid}/test"],
            "Connection test status message for an organization SSH workspace target (e.g. authentication or root directory check), scrubbed of secrets."),
        new("A2aDiscoveredCardView", "Name", ["POST /api/admin/a2a-agents/discover"],
            "The agent name advertised in an external A2A peer's Agent Card metadata during admin discovery, configuration metadata only."),
        new("A2aDiscoveredCardView", "Description", ["POST /api/admin/a2a-agents/discover"],
            "The agent description advertised in an external A2A peer's Agent Card metadata during admin discovery, configuration metadata only."),
        new("A2aSkillView", "Name", ["POST /api/admin/a2a-agents/discover"],
            "A skill display name advertised in an external A2A peer's Agent Card metadata during admin discovery, configuration metadata only."),
        new("A2aSkillView", "Description", ["POST /api/admin/a2a-agents/discover"],
            "A skill description advertised in an external A2A peer's Agent Card metadata during admin discovery, configuration metadata only."),
        new("McpServerView", "Command", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The executable configured by an admin for a sandboxed stdio MCP server (for example npx or uvx), configuration metadata only."),
        new("McpServerView", "AuthHeaderName", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The HTTP header name (for example X-API-Key) configured for an org-level MCP server connection; never carries the secret value."),
        new("McpServerView", "LastSyncError", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The operational connection or protocol error returned while syncing tools from an org-level MCP server, never a person's chat or job content."),
        new("McpServerHealthView", "LastError", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The operational connection, transport, or circuit-breaker error recorded for an org-level MCP server, scrubbed of secrets and invisible Unicode, never carrying user chat or job content."),
        new("McpToolView", "RemoteName", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The remote tool identifier advertised by the MCP server's tools/list schema, configuration metadata only."),
        new("McpToolView", "ToolName", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The normalized Meshstead tool identifier (mcp_<slug>_<tool>) derived for agent tool assignment."),
        new("McpToolView", "Description", ["GET /api/admin/mcp", "PUT /api/admin/mcp/{slug}", "POST /api/admin/mcp/{slug}/sync", "PUT /api/admin/mcp/{slug}/enabled", "PUT /api/admin/mcp/{slug}/tools/enabled", "POST /api/admin/mcp/{slug}/reconnect"],
            "The schema description advertised by the MCP server's tools/list response so an admin knows what the discovered tool does."),
        new("McpRegistryEntry", "Name", ["GET /api/admin/mcp/registry"],
            "The public catalog display name of an MCP server entry from the built-in presets or MCP Registry, never user chat or job content."),
        new("McpRegistryEntry", "Description", ["GET /api/admin/mcp/registry"],
            "The public catalog description of an MCP server entry from the built-in presets or MCP Registry, never user chat or job content."),
        new("McpRegistryEntry", "AuthHeaderName", ["GET /api/admin/mcp/registry"],
            "The public catalog HTTP header name (for example X-API-Key) advertised by a registry entry, configuration metadata only."),
        new("McpRegistryEntry", "Command", ["GET /api/admin/mcp/registry"],
            "The package runner command (for example npx or uvx) advertised by a stdio registry entry, configuration metadata only."),
        new("McpRegistryEnvVar", "Description", ["GET /api/admin/mcp/registry"],
            "The public catalog description of an environment variable advertised by an MCP Registry package, configuration metadata only."),
        new("McpRegistrySearchResult", "Warning", ["GET /api/admin/mcp/registry"],
            "A fixed operational notice when the live public MCP Registry could not be reached and curated entries are shown instead."),
        new("ExtensionPackView", "Name", ["GET /api/admin/extension-packs", "POST /api/admin/extension-packs/install", "PUT /api/admin/extension-packs/{slug}/enabled"],
            "Display name of an installed Portable Extension Pack manifest, configuration metadata only."),
        new("ExtensionPackView", "Description", ["GET /api/admin/extension-packs", "POST /api/admin/extension-packs/install", "PUT /api/admin/extension-packs/{slug}/enabled"],
            "Description of an installed Portable Extension Pack manifest, configuration metadata only."),
        new("ExtensionPackView", "SkillNames", ["GET /api/admin/extension-packs", "POST /api/admin/extension-packs/install", "PUT /api/admin/extension-packs/{slug}/enabled"],
            "Library skill slugs owned by an installed extension pack, configuration metadata only."),
        new("ExtensionPackCatalogItemView", "Name", ["GET /api/admin/extension-packs/catalog"],
            "Curated starter extension pack display name, configuration metadata only."),
        new("ExtensionPackCatalogItemView", "Description", ["GET /api/admin/extension-packs/catalog"],
            "Curated starter extension pack description, configuration metadata only."),
        new("ExtensionPackCatalogItemView", "Warnings", ["GET /api/admin/extension-packs/catalog"],
            "Capability disclosure warnings for a starter extension pack, configuration metadata only."),
        new("ExtensionPackPreviewView", "Name", ["POST /api/admin/extension-packs/preview"],
            "Display name parsed from an extension pack archive or manifest during pre-install preview, configuration metadata only."),
        new("ExtensionPackPreviewView", "Description", ["POST /api/admin/extension-packs/preview"],
            "Description parsed from an extension pack archive or manifest during pre-install preview, configuration metadata only."),
        new("ExtensionPackPreviewView", "Warnings", ["POST /api/admin/extension-packs/preview"],
            "Capability disclosure warnings computed during pre-install preview, configuration metadata only."),
        new("ExtensionPackServerSummary", "Name", ["GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview"],
            "Display name of an MCP server declared in an extension pack, configuration metadata only."),
        new("ExtensionPackServerSummary", "Command", ["GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview"],
            "Executable command of a sandboxed stdio MCP server declared in an extension pack, configuration metadata only."),
        new("ExtensionPackServerSummary", "AuthHeaderName", ["GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview"],
            "HTTP header name for an HTTP MCP server declared in an extension pack; never carries the secret value."),
        new("ExtensionPackSkillSummary", "Name", ["GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview"],
            "Skill slug declared in an extension pack, configuration metadata only."),
        new("ExtensionPackSkillSummary", "Description", ["GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview"],
            "Skill description declared in an extension pack, configuration metadata only."),
        new("ExtensionPackSkillSummary", "ScriptPaths", ["GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview"],
            "Relative script file paths (e.g. scripts/check.sh) disclosed for admin security review before installing an extension pack, never job scripts or user content."),
        new("ExtensionCapabilitiesView", "ScriptPaths", ["GET /api/admin/extension-packs", "GET /api/admin/extension-packs/catalog", "POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/install", "PUT /api/admin/extension-packs/{slug}/enabled"],
            "Relative script file paths disclosed for admin security review of an extension pack, never job scripts or user content."),
        new("MailCalAccountView", "Label", ["GET /api/admin/mail-calendar", "PUT /api/admin/mail-calendar/{label}", "PUT /api/admin/mail-calendar/{id}/access-mode"],
            "The admin-configured slug label for an organization or agent mailbox (never a person's personal account)."),
        new("OAuthClientAdminView", "DisplayName", ["GET /api/admin/oauth-clients", "PUT /api/admin/oauth-clients/{provider}", "DELETE /api/admin/oauth-clients/{provider}"],
            "The fixed display name of a registered OAuth app descriptor shipped in the build (IOAuthAppCatalog), never user chat or job content."),
        new("MailCalCheckView", "Error", ["POST /api/admin/mail-calendar/{id}/check"],
            "The operational connection or authentication error returned when an admin tests an organization or agent mailbox, never a person's chat or job content."),
        new("VoiceTestView", "Error", ["POST /api/admin/voice/test"],
            "The operational connection or upstream status error returned when an admin tests a voice provider configuration, scrubbed of API keys and never carrying user chat or job content."),
        new("ImageGenTestView", "Error", ["POST /api/admin/image-gen/test"],
            "The operational connection or upstream status error returned when an admin tests an image generation provider configuration, scrubbed of API keys and never carrying user chat or job content."),
        new("DecisionClassifierTestView", "Error", ["POST /api/admin/decision-classifier/test"],
            "The operational connection or upstream status error returned when an admin tests a decision classifier configuration, scrubbed of API keys and never carrying user chat or job content."),
        new("EmbeddingsTestView", "Error", ["POST /api/admin/embeddings/test"],
            "The operational connection or upstream status error returned when an admin tests an embeddings provider configuration, scrubbed of API keys and never carrying user chat or job content."),
        new("ExternalMemoryProviderView", "McpRecallQueryArg", ["GET /api/admin/memory-provider"],
            "The MCP tool parameter name configured by an admin for external memory recall queries, schema configuration metadata only."),
        new("ExternalMemoryProviderView", "McpRetainTextArg", ["GET /api/admin/memory-provider"],
            "The MCP tool parameter name configured by an admin for external memory retain text, schema configuration metadata only."),
        new("ComputedExternalBankView", "TargetName", ["GET /api/admin/memory-provider/banks"],
            "The display name of an active person (for private banks) or shared room (for shared banks; private rooms are excluded) used to preview org external memory bank mappings."),
        new("ComputedExternalBankView", "AgentName", ["GET /api/admin/memory-provider/banks"],
            "The display name of an active org agent used to preview per-agent external memory bank mappings."),
        new("AdminWebhookView", "Name", ["GET /api/admin/webhooks", "POST /api/admin/webhooks", "PUT /api/admin/webhooks/{id:guid}", "POST /api/admin/webhooks/{id:guid}/rotate-secret", "POST /api/admin/webhooks/{id:guid}/revoke-previous-secret"],
            "The admin-configured display label for an org-scoped inbound webhook, configuration metadata only."),
        new("AdminWebhookView", "Description", ["GET /api/admin/webhooks", "POST /api/admin/webhooks", "PUT /api/admin/webhooks/{id:guid}", "POST /api/admin/webhooks/{id:guid}/rotate-secret", "POST /api/admin/webhooks/{id:guid}/revoke-previous-secret"],
            "The admin-configured description for an org-scoped inbound webhook, configuration metadata only."),
        new("MemoryReconciliationStatusView", "ScheduleName", ["GET /api/admin/memory/reconciliation"],
            "The fixed identifier (ReconcileMemories.ScheduleName) of the built-in org memory reconciliation schedule, never a user-created job."),
        new("MemoryReconciliationStatusView", "Cron", ["GET /api/admin/memory/reconciliation"],
            "The fixed cron expression (MemoryReconciliationEndpoints.CronSchedule) of the built-in org memory reconciliation schedule, never a user-created job."),
        new("MemoryReconciliationStatusView", "LastRun", ["GET /api/admin/memory/reconciliation"],
            "Org-level aggregate summary of the most recent memory reconciliation pass (counts and status only; no run ID or chat/memory content)."),
        new("MemoryReconciliationRunView", "Error", ["GET /api/admin/memory/reconciliation"],
            "The operational exception message (truncated) when an org-level memory reconciliation pass failed, never carrying user chat or job content."),
        new("OrgSettingsView", "Name", ["GET /api/admin/org", "PUT /api/admin/org"],
            "The organization's own display name configured by an admin on the Org Settings page, never user chat or job content."),
        new("SystemEmailView", "FromName", ["GET /api/admin/system-email", "PUT /api/admin/system-email"],
            "The sender display name configured by an admin for system SMTP emails, configuration metadata only."),
        new("ProviderTestResult", "Error", ["POST /api/admin/providers/test"],
            "The operational connection or authentication error returned when an admin tests an LLM provider, scrubbed of API keys and never carrying user chat or job content."),
        new("TestSystemEmailResult", "Error", ["POST /api/admin/system-email/test"],
            "The operational SMTP connection or delivery error returned when an admin sends a test email, scrubbed of passwords and never carrying user chat or job content."),
        new("PersonCostRow", "OwnerName", ["GET /api/admin/cost-summary"],
            "The display name of the org person (or \"System / background\" when unattributed) for per-member cost attribution under decision 5; carries no chat, room, or job content."),
        new("SpendCapAlertRow", "OwnerName", ["GET /api/admin/cost-summary"],
            "The display name of the org person whose monthly spend cap alert triggered (null for org-wide caps) under decision 5; carries no chat, room, or job content."),
        new("CapabilityDisclosureView", "ExecutablePaths", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Relative executable script paths disclosed during pre-install security vetting of a third-party extension pack or MCP server, never job scripts or user content."),
        new("CapabilityDisclosureView", "Warnings", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Static capability disclosure warning notices generated for admin review of a third-party extension pack or MCP server, sanitized of invisible Unicode and secrets."),
        new("VettingMcpServerView", "Name", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Display name of an MCP server being vetted prior to installation, configuration metadata only."),
        new("VettingMcpServerView", "Command", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Executable command declared for a sandboxed stdio MCP server being vetted (e.g. npx, uvx, python3), configuration metadata only."),
        new("VettingMcpServerView", "AuthHeaderName", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "HTTP auth header name declared for an HTTP MCP server being vetted; never carries any secret value."),
        new("VettingMcpToolView", "RemoteName", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Remote tool identifier discovered offline from an MCP server's tools/list schema during vetting."),
        new("VettingMcpToolView", "ToolName", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Normalized Meshstead tool identifier derived during pre-install MCP server vetting."),
        new("VettingFindingView", "Detail", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Actionable security finding explanation from static disclosure or sandboxed dry-run vetting, sanitized of invisible Unicode and secrets."),
        new("VettingSkillDisclosureView", "Name", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Skill slug declared in a third-party extension pack during pre-install vetting, configuration metadata only."),
        new("VettingSkillDisclosureView", "Description", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Skill description declared in a third-party extension pack during pre-install vetting, configuration metadata only."),
        new("VettingExecutableScanView", "Path", ["POST /api/admin/extension-packs/preview", "POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Relative path of a bundled executable script inspected by static capability scanning during pre-install vetting."),
        new("VettingExecutableProbeView", "Path", ["POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Relative path of a bundled executable script probed inside a disposable networkless scratch sandbox during vetting."),
        new("VettingMcpProbeView", "Command", ["POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Command invoked inside a disposable networkless scratch sandbox during stdio MCP dry-run vetting."),
        new("VettingReportView", "Summary", ["POST /api/admin/extension-packs/vet", "POST /api/admin/mcp/vet"],
            "Concise sanitized outcome summary of a pre-install static disclosure and optional sandboxed dry-run vetting pass."),
    ];

    private sealed record Allowance(string Type, string Property, string[] Routes, string Reason);

    /// <summary>
    /// The admin endpoints whose answer is an <see cref="IResult"/>, which reflection cannot walk, with the test that pins what each
    /// answers. The test is looked up in this assembly (the one that reflects), as a <c>[Fact]</c> of that class, so a rename fails here.
    /// <c>Body</c> is the view the endpoint answers with when it answers one: that type is walked as if the endpoint returned it, and the
    /// pinning test asserts the real body has exactly that type's keys. Null when it answers no body.
    /// </summary>
    private static readonly (Type Endpoint, string Method, Type? Body, Type PinnedIn, string PinnedBy, string Why)[] ResultAnswers = [];

    // ---- finding the endpoints ----

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private sealed record AdminEndpoint(Type Type, MethodInfo Method, string Route)
    {
        public string Name => $"{Type.Name}.{Method.Name}";
    }

    private static bool IsAdminPolicy(MemberInfo m) => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false).Any(a => a.Policy == Policies.Admin);

    /// <summary>Every <c>[Wolverine*]</c> HTTP method of <paramref name="types"/> whose method or class carries the admin policy, with its "VERB pattern".</summary>
    private static List<AdminEndpoint> AdminEndpoints(IEnumerable<Type> types) => types
        .Where(t => t.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
        .SelectMany(t => t.GetMethods(Declared)
            .Where(m => IsAdminPolicy(m) || IsAdminPolicy(t))
            .SelectMany(m => m.GetCustomAttributes<WolverineHttpMethodAttribute>().Select(a => new AdminEndpoint(t, m, $"{a.HttpMethod} {a.Template}"))))
        .ToList();

    private static readonly IReadOnlyList<Type> WebTypes = typeof(Program).Assembly.GetTypes().ToList();

    // ---- walking an answer ----

    /// <summary>One thing found: the route that answers it, the field path from the answer down to it, and the type and property (or "Owner.Member" and "(opaque T)") an allowlist entry names.</summary>
    private sealed record Finding(string Route, string Path, string Type, string Property, string Why)
    {
        public string Describe() => $"{Route}: {Path}: {Why}";
    }

    private sealed class Walk
    {
        public List<Finding> Found { get; } = [];
        /// <summary>Every Meshstead type reached by any endpoint (for the controls).</summary>
        public HashSet<Type> Seen { get; } = [];
    }

    private static bool IsOurs(Type t) => t.Assembly.GetName().Name!.StartsWith("Meshstead", StringComparison.Ordinal);

    private static Type Bare(Type t) => Nullable.GetUnderlyingType(t) ?? t;

    private static bool IsNumber(Type type) =>
        Bare(type) is var u && (u == typeof(int) || u == typeof(long) || u == typeof(short) || u == typeof(uint) || u == typeof(ulong)
            || u == typeof(ushort) || u == typeof(byte) || u == typeof(sbyte) || u == typeof(decimal) || u == typeof(double) || u == typeof(float));

    private static bool IsDateOrTime(Type type) =>
        Bare(type) is var u && (u == typeof(DateTime) || u == typeof(DateTimeOffset) || u == typeof(DateOnly) || u == typeof(TimeOnly) || u == typeof(TimeSpan));

    /// <summary>A value that is a plain scalar on the wire: nothing in it can hold a name, a sentence or a list.</summary>
    private static bool IsScalar(Type type) =>
        Bare(type) is var u && (u.IsPrimitive || u.IsEnum || u == typeof(string) || u == typeof(decimal) || u == typeof(Guid) || u == typeof(Uri) || IsDateOrTime(u));

    /// <summary>The element types of a type that enumerates (by <c>IEnumerable&lt;T&gt;</c>), or empty when it does not. A string does not.</summary>
    private static Type[] Elements(Type t) => t == typeof(string)
        ? []
        : new[] { t }.Concat(t.GetInterfaces()).Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(i => i.GetGenericArguments()[0]).Distinct().ToArray();

    /// <summary>The key and value types of a dictionary type, or null when it is not one.</summary>
    private static Type[]? DictionaryTypes(Type t) => new[] { t }.Concat(t.GetInterfaces())
        .Where(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
        .Select(i => i.GetGenericArguments()).FirstOrDefault();

    /// <summary>The words of a name, lower-case, plurals folded to singular: <c>PauseReason</c>, <c>pause_reason</c>, <c>HTMLTitle</c> and <c>Title2</c> split at case, acronym, digit, underscore, hyphen and space.</summary>
    private static List<string> Words(string name) =>
        Regex.Split(name, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])|[_\\-\\s]+")
            .Where(w => w.Length > 0).Select(w => w.ToLowerInvariant())
            .Select(w => w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal) ? w[..^3] + "y"
                : w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1] : w).ToList();

    private static string Pretty(Type t) => t.IsGenericType
        ? $"{t.Name[..t.Name.IndexOf('`')]}<{string.Join(", ", t.GetGenericArguments().Select(Pretty))}>"
        : t.IsArray ? $"{Pretty(t.GetElementType()!)}[]" : t.Name;

    /// <summary>A member that can write words into the answer: a string, a <c>Uri</c>, or a list or array of them.</summary>
    private static bool CanHoldText(Type type) => Bare(type) is var t && (t == typeof(string) || t == typeof(Uri) || Elements(t).Any(CanHoldText));

    /// <summary>Why a property of this name and type may not be in an admin answer, or null. Both the CLR name and the wire name are read, as words.</summary>
    private static string? BannedBecause(string clrName, string? wireName, Type type)
    {
        foreach (var name in new[] { clrName, wireName }.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct())
        {
            var words = Words(name);
            if (words.Count == 0) continue;
            // Dates, times, flags and enums say when or whether, or one of a fixed few, not what: LastMessageAt, HasMessages, PauseReason
            // as an enum and MessageKind are neither text nor a handle on a chat.
            if (IsDateOrTime(type) || Bare(type) == typeof(bool) || Bare(type).IsEnum) continue;
            if (words.FirstOrDefault(JobContentWords.Contains) is { } jc) return $"\"{name}\" is about a job's {jc}";
            if (CanHoldText(type) && words.FirstOrDefault(ContentWords.Contains) is { } cw)
                return $"\"{name}\" holds text and has the content word \"{cw}\" in it: a title, a name, a job's content or output, or the sentence a failure or pause left";

            if (IsNumber(type))
            {
                if (words.Any(HistoryCountWords.Contains)) return $"\"{name}\" is a count of chats, messages or turns";
            }
            else if (words.Any(HistoryIdWords.Contains))
            {
                return $"\"{name}\" is the id, the key or a list of a chat, message, turn or run";
            }
        }
        return null;
    }

    private static bool Reads(MemberInfo m) => m.GetCustomAttribute<JsonIncludeAttribute>() is not null;

    /// <summary>
    /// Walks <paramref name="type"/>, the type of <paramref name="member"/> on <paramref name="owner"/> (the endpoint, for the answer itself),
    /// reached at field <paramref name="path"/>. <paramref name="seen"/> is this one endpoint's set, so a type reused by two routes is read
    /// for each of them.
    /// </summary>
    private static void Visit(Type type, string owner, string? member, string path, string route, HashSet<Type> seen, Walk w)
    {
        var t = Bare(type);
        var where = member is null ? owner : $"{owner}.{member}";
        void Flag(string property, string why) => w.Found.Add(new Finding(route, path, where, property, why));

        if (IsScalar(t)) return;
        // byte[] is an array of scalars that is a file's bytes; Type is nothing an answer should carry.
        if (t == typeof(byte[]) || t == typeof(Type))
        {
            Flag($"(opaque {Pretty(t)})", $"a {Pretty(t)} cannot be read for what it holds");
            return;
        }
        if (t.IsArray) { Visit(t.GetElementType()!, owner, member, path + "[]", route, seen, w); return; }

        if (DictionaryTypes(t) is [var key, var value])
        {
            // A map is a value per key: per chat, per room, per person.
            Flag($"(map of {Pretty(key)} to {Pretty(value)})", "a map answers a value per key: per chat, room or person");
            Visit(key, owner, member, path + "[key]", route, seen, w);
            Visit(value, owner, member, path + "[value]", route, seen, w);
            return;
        }
        if (Elements(t) is { Length: > 0 } elements)
        {
            foreach (var e in elements) Visit(e, owner, member, path + "[]", route, seen, w);
            return;
        }
        if (!IsOurs(t))
        {
            // object, JsonElement, JsonNode, IResult, ProblemDetails, KeyValuePair, a tuple (it loses its element names), Lazy, IAsyncEnumerable,
            // a non-generic IEnumerable, Hashtable: each can hold anything.
            Flag($"(opaque {Pretty(t)})", $"a {Pretty(t)} is neither a scalar nor a Meshstead type, so it cannot be read for what it holds");
            return;
        }
        if (!seen.Add(t)) return;
        w.Seen.Add(t);

        // Every subtype an answer declared as its base may be written as (System.Text.Json writes the subtype).
        foreach (var d in t.GetCustomAttributes<JsonDerivedTypeAttribute>()) Visit(d.DerivedType, owner, member, path, route, seen, w);

        // An interface's members include those of its base interfaces; a class's include the non-public ones marked [JsonInclude].
        var holders = t.IsInterface ? new[] { t }.Concat(t.GetInterfaces()).ToArray() : [t];
        foreach (var h in holders)
        {
            foreach (var p in h.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                         .Where(p => p.GetIndexParameters().Length == 0 && (p.GetMethod?.IsPublic == true || Reads(p))))
            {
                var why = BannedBecause(p.Name, p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name, p.PropertyType);
                if (why is not null) w.Found.Add(new Finding(route, $"{path}.{p.Name}", t.Name, p.Name, why));
                Visit(p.PropertyType, t.Name, p.Name, $"{path}.{p.Name}", route, seen, w);
            }
            foreach (var f in h.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => f.IsPublic || Reads(f)))
            {
                var why = BannedBecause(f.Name, f.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name, f.FieldType);
                if (why is not null) w.Found.Add(new Finding(route, $"{path}.{f.Name}", t.Name, f.Name, why));
                Visit(f.FieldType, t.Name, f.Name, $"{path}.{f.Name}", route, seen, w);
            }
        }
    }

    private static Type Unwrapped(Type t) =>
        t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) || t.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? t.GetGenericArguments()[0]
            : t;

    private static bool IsSideEffect(Type t) =>
        typeof(OutgoingMessages).IsAssignableFrom(t) || typeof(IMartenOp).IsAssignableFrom(t)
        || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IStorageAction<>))
        || t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStorageAction<>));

    /// <summary>
    /// What the endpoint answers with: the method's return type through <c>Task</c>, and for a tuple its first element (Wolverine's
    /// response; the rest are cascaded), unless that is a side effect. Null when it answers nothing: void, <c>[EmptyResponse]</c>, or a
    /// side effect only.
    /// </summary>
    private static Type? AnswerType(MethodInfo m)
    {
        if (m.GetCustomAttribute<EmptyResponseAttribute>() is not null) return null;
        var t = Unwrapped(m.ReturnType);
        if (t == typeof(void) || t == typeof(Task) || t == typeof(ValueTask)) return null;
        if (t.IsValueType && typeof(ITuple).IsAssignableFrom(t)) t = t.GetGenericArguments()[0];
        return IsSideEffect(t) ? null : t;
    }

    /// <summary>The view an IResult endpoint listed in <see cref="ResultAnswers"/> answers with, or null.</summary>
    private static Type? BodyOf(AdminEndpoint e) => ResultAnswers.FirstOrDefault(r => r.Endpoint == e.Type && r.Method == e.Method.Name).Body;

    /// <summary>The names found in the answers of <paramref name="endpoints"/>. An IResult is walked as the view type it is listed with, and not at all when it is listed with none.</summary>
    private static Walk Walked(IEnumerable<AdminEndpoint> endpoints)
    {
        var w = new Walk();
        foreach (var e in endpoints)
        {
            if (AnswerType(e.Method) is not { } answer) continue;
            if (typeof(IResult).IsAssignableFrom(answer))
            {
                if (BodyOf(e) is { } body) Visit(body, e.Name, null, Pretty(body), e.Route, [], w);
                continue;
            }
            Visit(answer, e.Name, null, Pretty(answer), e.Route, [], w);
        }
        return w;
    }

    /// <summary>
    /// The findings that no entry of <paramref name="allowed"/> covers on the route they came from, and the (entry, route) pairs that
    /// match no finding: both lists as one line each, naming the route and the field path.
    /// </summary>
    private static (List<string> Unlisted, List<string> Stale) Judge(IReadOnlyCollection<Finding> found, IEnumerable<Allowance> allowed)
    {
        var allowances = allowed.ToList();
        var unlisted = found
            .Where(f => !allowances.Any(a => a.Type == f.Type && a.Property == f.Property && a.Routes.Contains(f.Route)))
            .Select(f => f.Describe()).Distinct().Order(StringComparer.Ordinal).ToList();
        var stale = allowances
            .SelectMany(a => a.Routes.Select(r => (a, r)))
            .Where(x => !found.Any(f => f.Type == x.a.Type && f.Property == x.a.Property && f.Route == x.r))
            .Select(x => $"{x.r}: {x.a.Type}.{x.a.Property}").Order(StringComparer.Ordinal).ToList();
        return (unlisted, stale);
    }

    [Fact]
    public void no_admin_answer_carries_a_title_text_a_jobs_content_or_a_per_chat_count()
    {
        var walk = Walked(AdminEndpoints(WebTypes));

        var (unlisted, stale) = Judge(walk.Found, Allowed);
        unlisted.ShouldBeEmpty("an admin answer carries a field invariant 8 or decision 5 bars (route: field path: why). Remove it from the answer; list it in Allowed, on that route only, with a reason a reviewer accepts:\n");
        stale.ShouldBeEmpty("these allowlist entries match nothing on the route they list any more (route: type.property); take them off the list:\n");
    }
}
