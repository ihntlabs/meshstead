using System.Text.RegularExpressions;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Who may call each route, read from the endpoint metadata the app builds. The fallback policy fails closed, but only to "any
/// person in the org": a route is admin-only because its author added <c>Policies.Admin</c>, and anonymous
/// because its author added <c>AllowAnonymous</c>. Neither shows in a diff of the route list. Every route is in
/// <see cref="Audiences"/> exactly once, so a new route, or a route whose audience changes, fails here until that table says so.
/// The metadata facts say what each route declares; <see cref="the_middleware_refuses_as_the_table_says"/> sends requests to prove
/// the declaration is what the middleware does (that the fallback is still there, and that nothing replaced it).
/// <para>
/// <see cref="Api.WireSurfaceTests"/> owns which <c>/api</c> routes exist; this test owns who may call them. A new route therefore
/// needs a row in both. Outside this table: static files (middleware, served before authentication, holding no data) and the
/// sandbox service (a separate host with its own token).
/// </para>
/// </summary>
[Collection("meshstead")]
public class EndpointAuthorizationTests(MeshsteadFixture f)
{
    public enum Audience
    {
        /// <summary>No sign-in: <c>[AllowAnonymous]</c> or <c>.AllowAnonymous()</c>.</summary>
        Anonymous,
        /// <summary><c>[Authorize(Policy = Policies.Admin)]</c>: an admin of the org, refused to everyone else before the endpoint runs.</summary>
        AdminPolicy,
        /// <summary><c>[Authorize(Policy = Policies.ApiChat)]</c>: an active org person, including personal API keys with <c>chat</c> scope.</summary>
        ApiChatPolicy,
        /// <summary><c>[Authorize(AuthenticationSchemes = "NodeDevice", Policy = Policies.NodeDevice)]</c>: standalone companion node bearer token only.</summary>
        NodeDevicePolicy,
        /// <summary>The fallback policy: any person in the org. The endpoint answers only for what the caller is in.</summary>
        Member,
        /// <summary>
        /// The fallback policy as far as metadata goes, but the endpoint's gate, in its loader or its body, decides by the caller's
        /// role or ownership: a shared room's owner or any admin, a request's asker or an admin, or a job's owner. Not proved
        /// here: its own tests do. The row says it has a gate, so a change that drops it is read against this.
        /// </summary>
        InlineGate,
    }

    /// <summary>The pattern <c>Program</c> maps the client-side routes with (<c>MapFallbackToFile</c>).</summary>
    private const string SpaFallback = "{*path:regex(^(?!(api|hubs|v1)(/|$)).*$):nonfile}";

    /// <summary>Every route the app maps, as "VERB pattern" ("*" for an endpoint that answers every verb), and who may call it.</summary>
    private static readonly Dictionary<string, Audience> Audiences = new(StringComparer.Ordinal)
    {
        ["GET /health"] = Audience.Anonymous,
        ["GET /api/setup/status"] = Audience.Anonymous,
        ["POST /api/setup"] = Audience.Anonymous,
        ["POST /api/auth/passkey/register/options"] = Audience.Anonymous,
        ["POST /api/auth/passkey/register"] = Audience.Anonymous,
        ["POST /api/auth/passkey/signin/options"] = Audience.Anonymous,
        ["POST /api/auth/passkey/signin"] = Audience.Anonymous,
        ["POST /api/auth/password/signin"] = Audience.Anonymous,
        ["POST /api/auth/totp/verify"] = Audience.Anonymous,
        ["POST /api/auth/password/register"] = Audience.Anonymous,
        ["POST /api/auth/invite"] = Audience.Anonymous,
        ["POST /api/auth/signout"] = Audience.Anonymous,
        ["GET /api/auth/oidc/status"] = Audience.Anonymous,
        ["GET /api/auth/oidc/start"] = Audience.Anonymous,
        ["GET /api/auth/oidc/callback"] = Audience.Anonymous,
        // The built web app's client-side routes (index.html); never /api or /hubs.
        [$"GET {SpaFallback}"] = Audience.Anonymous,
        [$"HEAD {SpaFallback}"] = Audience.Anonymous,

        ["DELETE /api/admin/network/{destinationId}"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/telegram"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/telegram/agents/{agentId}"] = Audience.AdminPolicy,
        ["GET /api/admin/channels/telegram"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/telegram"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/telegram/agents/{agentId}"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/discord"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/discord/agents/{agentId}"] = Audience.AdminPolicy,
        ["GET /api/admin/channels/discord"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/discord"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/discord/agents/{agentId}"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/slack"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/slack/agents/{agentId}"] = Audience.AdminPolicy,
        ["GET /api/admin/channels/slack"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/slack"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/slack/agents/{agentId}"] = Audience.AdminPolicy,
        ["GET /api/admin/channels/bridges"] = Audience.AdminPolicy,
        ["POST /api/admin/channels/bridges"] = Audience.AdminPolicy,
        ["PUT /api/admin/channels/bridges/{slug}"] = Audience.AdminPolicy,
        ["DELETE /api/admin/channels/bridges/{slug}"] = Audience.AdminPolicy,
        ["POST /api/admin/channels/bridges/{slug}/rotate-secret"] = Audience.AdminPolicy,
        ["POST /api/admin/channels/bridges/{slug}/test"] = Audience.AdminPolicy,
        ["DELETE /api/admin/providers/{name}"] = Audience.AdminPolicy,
        ["DELETE /api/admin/providers/{name}/chatgpt-sign-in/{signInId}"] = Audience.AdminPolicy,
        ["POST /api/admin/providers/{name}/chatgpt-sign-in"] = Audience.AdminPolicy,
        ["POST /api/admin/providers/{name}/chatgpt-sign-in/{signInId}/check"] = Audience.AdminPolicy,
        ["DELETE /api/admin/standing-approvals/{handle}"] = Audience.AdminPolicy,
        ["GET /api/admin/jobs"] = Audience.AdminPolicy,
        ["GET /api/admin/mcp"] = Audience.AdminPolicy,
        ["GET /api/admin/mcp/registry"] = Audience.AdminPolicy,
        ["PUT /api/admin/mcp/{slug}"] = Audience.AdminPolicy,
        ["POST /api/admin/mcp/{slug}/sync"] = Audience.AdminPolicy,
        ["PUT /api/admin/mcp/{slug}/enabled"] = Audience.AdminPolicy,
        ["DELETE /api/admin/mcp/{slug}"] = Audience.AdminPolicy,
        ["POST /api/admin/mcp/{slug}/reconnect"] = Audience.AdminPolicy,
        ["PUT /api/admin/mcp/{slug}/tools/enabled"] = Audience.AdminPolicy,
        ["POST /api/admin/mcp/vet"] = Audience.AdminPolicy,
        ["GET /api/admin/network"] = Audience.AdminPolicy,
        ["POST /api/admin/network"] = Audience.AdminPolicy,
        ["PUT /api/admin/network/{destinationId}"] = Audience.AdminPolicy,
        ["GET /api/admin/plugins"] = Audience.AdminPolicy,
        ["PUT /api/admin/plugins/{id}"] = Audience.AdminPolicy,
        ["GET /api/admin/extension-packs"] = Audience.AdminPolicy,
        ["GET /api/admin/extension-packs/catalog"] = Audience.AdminPolicy,
        ["POST /api/admin/extension-packs/preview"] = Audience.AdminPolicy,
        ["POST /api/admin/extension-packs/vet"] = Audience.AdminPolicy,
        ["POST /api/admin/extension-packs/install"] = Audience.AdminPolicy,
        ["PUT /api/admin/extension-packs/{slug}/enabled"] = Audience.AdminPolicy,
        ["DELETE /api/admin/extension-packs/{slug}"] = Audience.AdminPolicy,
        ["GET /api/admin/org-audit"] = Audience.AdminPolicy,
        ["GET /api/admin/oidc"] = Audience.AdminPolicy,
        ["PUT /api/admin/oidc"] = Audience.AdminPolicy,
        ["DELETE /api/admin/oidc"] = Audience.AdminPolicy,
        ["POST /api/admin/oidc/test"] = Audience.AdminPolicy,
        ["GET /api/admin/people/sign-in"] = Audience.AdminPolicy,
        ["GET /api/admin/provider-settings"] = Audience.AdminPolicy,
        ["GET /api/admin/providers"] = Audience.AdminPolicy,
        ["GET /api/admin/providers/{name}/models"] = Audience.AdminPolicy,
        ["GET /api/admin/providers/{name}/ollama/models"] = Audience.AdminPolicy,
        ["DELETE /api/admin/providers/{name}/ollama/models"] = Audience.AdminPolicy,
        ["GET /api/admin/providers/{name}/ollama/pulls"] = Audience.AdminPolicy,
        ["POST /api/admin/providers/{name}/ollama/pulls"] = Audience.AdminPolicy,
        ["DELETE /api/admin/providers/{name}/ollama/pulls/{pullId:guid}"] = Audience.AdminPolicy,
        ["GET /api/admin/room-audit"] = Audience.AdminPolicy,
        ["GET /api/admin/rooms"] = Audience.AdminPolicy,
        ["GET /api/admin/rooms/{roomId}/threads"] = Audience.AdminPolicy,
        ["GET /api/admin/sandbox"] = Audience.AdminPolicy,
        ["GET /api/admin/storage"] = Audience.AdminPolicy,
        ["GET /api/admin/memory-provider"] = Audience.AdminPolicy,
        ["GET /api/admin/memory-provider/banks"] = Audience.AdminPolicy,
        ["PUT /api/admin/memory-provider"] = Audience.AdminPolicy,
        ["DELETE /api/admin/memory-provider"] = Audience.AdminPolicy,
        ["POST /api/admin/memory-provider/test"] = Audience.AdminPolicy,
        ["GET /api/admin/embeddings"] = Audience.AdminPolicy,
        ["PUT /api/admin/embeddings"] = Audience.AdminPolicy,
        ["POST /api/admin/embeddings/test"] = Audience.AdminPolicy,
        ["POST /api/admin/embeddings/reembed"] = Audience.AdminPolicy,
        ["GET /api/admin/memory/reconciliation"] = Audience.AdminPolicy,
        ["POST /api/admin/memory/reconciliation/run"] = Audience.AdminPolicy,
        ["GET /api/admin/search"] = Audience.AdminPolicy,
        ["GET /api/admin/gifs"] = Audience.AdminPolicy,
        ["GET /api/admin/image-gen"] = Audience.AdminPolicy,
        ["GET /api/admin/decision-classifier"] = Audience.AdminPolicy,
        ["GET /api/admin/decision-classifier/recent"] = Audience.AdminPolicy,
        ["GET /api/admin/soul-templates"] = Audience.AdminPolicy,
        ["GET /api/admin/standing-approvals"] = Audience.AdminPolicy,
        ["GET /api/admin/thread-deletions"] = Audience.AdminPolicy,
        ["GET /api/admin/tools"] = Audience.AdminPolicy,
        ["GET /api/admin/usage"] = Audience.AdminPolicy,
        ["GET /api/admin/voice"] = Audience.AdminPolicy,
        ["PUT /api/admin/providers/{name}"] = Audience.AdminPolicy,
        ["PUT /api/admin/search"] = Audience.AdminPolicy,
        ["PUT /api/admin/gifs"] = Audience.AdminPolicy,
        ["PUT /api/admin/image-gen"] = Audience.AdminPolicy,
        ["POST /api/admin/image-gen/test"] = Audience.AdminPolicy,
        ["PUT /api/admin/decision-classifier"] = Audience.AdminPolicy,
        ["POST /api/admin/decision-classifier/test"] = Audience.AdminPolicy,
        ["PUT /api/admin/voice"] = Audience.AdminPolicy,
        ["POST /api/admin/voice/test"] = Audience.AdminPolicy,
        ["PUT /api/admin/jobs-paused"] = Audience.AdminPolicy,
        ["PUT /api/admin/workspace-network"] = Audience.AdminPolicy,
        ["GET /api/admin/workspace-network/grants"] = Audience.AdminPolicy,
        ["DELETE /api/admin/workspace-network/grants/{grantId}"] = Audience.AdminPolicy,
        ["POST /api/admin/jobs/{jobId}/pause"] = Audience.AdminPolicy,
        ["GET /api/agents/{id}/platform-prompt"] = Audience.AdminPolicy,
        ["POST /api/agents"] = Audience.AdminPolicy,
        ["PUT /api/agents/{id}"] = Audience.AdminPolicy,
        ["DELETE /api/agents/{id}"] = Audience.AdminPolicy,
        ["POST /api/people"] = Audience.AdminPolicy,
        ["POST /api/people/{id}/invite"] = Audience.AdminPolicy,
        ["POST /api/admin/groups"] = Audience.AdminPolicy,
        ["DELETE /api/groups/{groupId}"] = Audience.AdminPolicy,
        ["PUT /api/admin/people/{personId}/role"] = Audience.AdminPolicy,
        ["POST /api/admin/people/{personId}/deactivate"] = Audience.AdminPolicy,
        ["POST /api/admin/people/{personId}/reactivate"] = Audience.AdminPolicy,
        ["POST /api/admin/people/{personId}/erase"] = Audience.AdminPolicy,
        ["POST /api/admin/people/{personId}/reset-totp"] = Audience.AdminPolicy,
        // Slice 3: Admin Cost Governance & unified Audit Log
        ["GET /api/admin/cost-summary"] = Audience.AdminPolicy,
        ["GET /api/admin/cost-governance"] = Audience.AdminPolicy,
        ["PUT /api/admin/cost-governance"] = Audience.AdminPolicy,
        ["GET /api/admin/audit-log"] = Audience.AdminPolicy,
        // Slice 1: Local Ollama / LM Studio runtime discovery.
        ["POST /api/admin/providers/discover-local"] = Audience.AdminPolicy,
        // Chat-first inline encrypted admin configuration cards (target active admin in private 1:1 chat only).
        ["POST /api/admin/config-requests/{id}/submit"] = Audience.AdminPolicy,
        ["POST /api/admin/config-requests/{id}/cancel"] = Audience.AdminPolicy,

        // The managed-room gate (RoomAccess.ManagedAsync / ManagedRoomAsync): the room's owner or any admin of its org.
        ["PUT /api/rooms/{roomId}/name"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId}/agents"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId}/owner"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId}/people"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId}/open-to-org"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId}/allow-member-yolo"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId}/retention"] = Audience.InlineGate,
        ["POST /api/rooms/{roomId}/archive"] = Audience.InlineGate,
        ["POST /api/rooms/{roomId}/machine/reset"] = Audience.InlineGate,
        ["POST /api/rooms/{roomId}/restore"] = Audience.InlineGate,
        ["DELETE /api/rooms/{roomId}"] = Audience.InlineGate,
        // Org Admin or a Manager of the group.
        ["PUT /api/groups/{groupId}"] = Audience.InlineGate,
        // ThreadDeleteAuthority: the chat's starter, the room's owner, or any admin (who need not be in a shared room).
        ["DELETE /api/threads/{threadId}"] = Audience.InlineGate,
        // ApprovalAuthority.For (Meshstead.Core), from ApprovalDecisions: the card's asker, or an admin to deny or for a room or the org.
        ["POST /api/threads/{threadId}/approvals/{turnId}/{callId}/grant"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/approvals/{turnId}/{callId}/deny"] = Audience.InlineGate,
        // Inline egress approval requests: any room member can read for their thread; only org admins in the room can decide.
        ["GET /api/threads/{threadId}/egress-approvals"] = Audience.Member,
        ["POST /api/egress-approvals/{id}/decide"] = Audience.InlineGate,
        // Inline vault requests: ApprovalAuthority.ForVaultRequest (Meshstead.Core) allows only the target person to submit, and the target person or an admin in the room to cancel.
        ["POST /api/vault-requests/{id}/submit"] = Audience.InlineGate,
        ["POST /api/vault-requests/{id}/cancel"] = Audience.InlineGate,
        // CheckpointAuthority.CanUndo / CanRedo (Meshstead.Tools), from CheckpointView: the turn's asker or an admin; never someone not in the org.
        ["POST /api/threads/{threadId}/checkpoints/{turnId}/undo"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/checkpoints/{turnId}/redo"] = Audience.InlineGate,
        // RevokeStandingApprovalEndpoint: only the rule's owner (any other caller is told 404).
        ["DELETE /api/me/standing-approvals/{ruleId}"] = Audience.InlineGate,

        // The caller's Git connections (credential-brokered Git, Task 2): the fallback policy, and the remove's loader answers
        // only the caller's own connection of a registered Git provider (another member's, a missing id and a kind that is not a
        // Git provider are the same 404); the list and the connect act only on the caller's own records.
        ["DELETE /api/me/git/connections/{id}"] = Audience.InlineGate,
        ["GET /api/me/git/connections"] = Audience.Member,
        // The caller's non-Git service connections: GET is member-scoped; PUT has an inline admin gate for unapproved local-network
        // addresses; DELETE owns only the caller's own non-Git record.
        ["DELETE /api/me/connections/{id}"] = Audience.InlineGate,
        ["GET /api/me/connections"] = Audience.Member,
        ["PUT /api/me/connections/{kind}"] = Audience.InlineGate,
        // Settings → Sign-in (MySignIn): the caller's own login only, from the principal.
        ["GET /api/me/sign-in"] = Audience.Member,
        ["POST /api/me/password"] = Audience.Member,
        ["DELETE /api/me/password"] = Audience.Member,
        ["POST /api/me/sign-in-name"] = Audience.Member,
        ["POST /api/me/password/new"] = Audience.Member,
        ["POST /api/me/totp/setup"] = Audience.Member,
        ["POST /api/me/totp/confirm"] = Audience.Member,
        ["POST /api/me/totp/recovery-codes/regenerate"] = Audience.Member,
        ["POST /api/me/totp/disable"] = Audience.Member,
        ["GET /api/me/passkeys"] = Audience.Member,
        ["POST /api/me/passkeys/options"] = Audience.Member,
        ["POST /api/me/passkeys"] = Audience.Member,
        ["PUT /api/me/passkeys/{credentialId}"] = Audience.InlineGate,
        ["DELETE /api/me/passkeys/{credentialId}"] = Audience.InlineGate,
        ["GET /api/me/sessions"] = Audience.Member,
        ["DELETE /api/me/sessions/{sessionId:guid}"] = Audience.InlineGate,
        ["POST /api/me/sessions/sign-out-others"] = Audience.Member,
        ["POST /api/me/reverify/passkey/options"] = Audience.Member,
        ["POST /api/me/reverify/passkey"] = Audience.Member,
        ["POST /api/me/reverify/password"] = Audience.Member,
        ["POST /api/me/reverify/oidc"] = Audience.Member,
        ["GET /api/me/oidc"] = Audience.Member,
        ["POST /api/me/oidc/link"] = Audience.Member,
        ["DELETE /api/me/oidc/link"] = Audience.Member,
        // Settings → Notifications (Web Push devices, caller-owned).
        ["GET /api/me/push"] = Audience.Member,
        ["POST /api/me/push/devices"] = Audience.Member,
        ["POST /api/me/push/devices/sync"] = Audience.Member,
        ["DELETE /api/me/push/devices/{deviceId}"] = Audience.InlineGate,
        ["POST /api/me/push/devices/unsubscribe"] = Audience.Member,
        ["POST /api/me/push/test"] = Audience.Member,
        // Settings → Channels (Messaging channels, caller-owned).
        ["GET /api/me/channels"] = Audience.Member,
        ["POST /api/me/channels/{channelId}/link-code"] = Audience.Member,
        ["PUT /api/me/channels/{channelId}/default-agent"] = Audience.Member,
        ["PUT /api/me/channels/{channelId}/delivery"] = Audience.Member,
        ["POST /api/me/channels/{channelId}/test"] = Audience.Member,
        ["DELETE /api/me/channels/{channelId}"] = Audience.Member,
        ["GET /api/me/learned"] = Audience.Member,
        ["GET /api/me/known"] = Audience.Member,
        ["DELETE /api/me/learned/{id}"] = Audience.InlineGate,
        ["GET /api/me/memories"] = Audience.Member,
        ["GET /api/me/memories/export"] = Audience.Member,
        ["POST /api/me/memories/import/preview"] = Audience.Member,
        ["POST /api/me/memories/import"] = Audience.Member,
        ["PUT /api/me/memories/{id}"] = Audience.InlineGate,
        ["DELETE /api/me/memories/{id}"] = Audience.InlineGate,
        ["PUT /api/me/git/connections/{kind}"] = Audience.Member,
        // The caller's Mail & Calendar accounts: owner-scoped via MailCalAccountStore; PUT enforces admin gate for unapproved LAN endpoints.
        ["GET /api/me/mail-calendar"] = Audience.Member,
        ["GET /api/mail-calendar/shared"] = Audience.Member,
        ["PUT /api/me/mail-calendar/{label}"] = Audience.InlineGate,
        ["PUT /api/me/mail-calendar/{id}/shared-rooms"] = Audience.InlineGate,
        ["PUT /api/me/mail-calendar/{id}/access-mode"] = Audience.InlineGate,
        ["DELETE /api/me/mail-calendar/{id}"] = Audience.InlineGate,
        ["POST /api/me/mail-calendar/{id}/check"] = Audience.InlineGate,
        ["POST /api/me/mail-calendar/{id}/notify"] = Audience.InlineGate,
        ["GET /api/admin/mail-calendar"] = Audience.AdminPolicy,
        ["PUT /api/admin/mail-calendar/{label}"] = Audience.AdminPolicy,
        ["PUT /api/admin/mail-calendar/{id}/access-mode"] = Audience.AdminPolicy,
        ["DELETE /api/admin/mail-calendar/{id}"] = Audience.AdminPolicy,
        ["POST /api/admin/mail-calendar/{id}/check"] = Audience.AdminPolicy,
        ["POST /api/admin/mail-calendar/{id}/notify"] = Audience.AdminPolicy,

        ["GET /api/admin/oauth-clients"] = Audience.AdminPolicy,
        ["PUT /api/admin/oauth-clients/{provider}"] = Audience.AdminPolicy,
        ["DELETE /api/admin/oauth-clients/{provider}"] = Audience.AdminPolicy,
        ["GET /api/me/oauth-clients"] = Audience.Member,
        ["POST /api/me/mail-calendar/oauth/google/start"] = Audience.Member,
        ["POST /api/admin/mail-calendar/oauth/google/start"] = Audience.AdminPolicy,
        ["GET /api/oauth/google/callback"] = Audience.Anonymous,
        ["POST /api/oauth/connections/{kind}/start"] = Audience.Member,
        ["GET /api/oauth/connections/{kind}/callback"] = Audience.Anonymous,
        ["GET /api/me/mcp/oauth"] = Audience.Member,
        ["DELETE /api/me/mcp/oauth/{slug}"] = Audience.Member,
        ["POST /api/oauth/mcp/{slug}/start"] = Audience.Member,
        ["GET /api/oauth/mcp/callback"] = Audience.Anonymous,
        ["GET /api/threads/{threadId}/mcp-elicitations"] = Audience.InlineGate,
        ["POST /api/mcp-elicitations/{id}/respond"] = Audience.InlineGate,

        // A person's own jobs (JobGate, behind JobStore.OwnedAsync): only the owner's job: another person's, the admin's view of a
        // member's, another org's and a missing one are the same 404.
        ["POST /api/jobs"] = Audience.Member,
        ["POST /api/jobs/preview-schedule"] = Audience.Member,
        ["GET /api/jobs/{jobId:guid}"] = Audience.InlineGate,
        ["PUT /api/jobs/{jobId:guid}"] = Audience.InlineGate,
        ["POST /api/jobs/arrival"] = Audience.Member,
        ["PUT /api/jobs/{jobId}/arrival"] = Audience.InlineGate,
        ["POST /api/jobs/{jobId}/pause"] = Audience.InlineGate,
        ["POST /api/jobs/{jobId}/resume"] = Audience.InlineGate,
        ["POST /api/jobs/{jobId}/run"] = Audience.InlineGate,
        ["PUT /api/jobs/{jobId}/notify"] = Audience.InlineGate,
        ["PUT /api/jobs/{jobId}/yolo"] = Audience.InlineGate,
        ["PUT /api/jobs/{jobId}/code-ship"] = Audience.InlineGate,
        // Slice 1: Jobs Inbox & reply-to-continue.
        ["GET /api/jobs/inbox"] = Audience.Member,
        ["GET /api/jobs/inbox/unread"] = Audience.Member,
        ["POST /api/jobs/inbox/read"] = Audience.Member,
        ["POST /api/jobs/{jobId:guid}/runs/{runId:guid}/continue"] = Audience.InlineGate,

        // Org-scoped inbound webhooks
        ["POST /api/webhooks/{slug}"] = Audience.Anonymous,
        ["POST /api/channels/bridges/{slug}/inbound"] = Audience.Anonymous,
        ["GET /api/webhooks"] = Audience.Member,
        ["GET /api/admin/webhooks"] = Audience.AdminPolicy,
        ["POST /api/admin/webhooks"] = Audience.AdminPolicy,
        ["PUT /api/admin/webhooks/{id:guid}"] = Audience.AdminPolicy,
        ["POST /api/admin/webhooks/{id:guid}/rotate-secret"] = Audience.AdminPolicy,
        ["POST /api/admin/webhooks/{id:guid}/revoke-previous-secret"] = Audience.AdminPolicy,
        ["DELETE /api/admin/webhooks/{id:guid}"] = Audience.AdminPolicy,

        // Knowledge collections & documents: gated via KnowledgeStore (Org, Group, Personal scopes).
        ["GET /api/knowledge/capabilities"] = Audience.Member,
        ["GET /api/knowledge/collections"] = Audience.Member,
        ["POST /api/knowledge/collections"] = Audience.InlineGate,
        ["PUT /api/knowledge/collections/{id}"] = Audience.InlineGate,
        ["DELETE /api/knowledge/collections/{id}"] = Audience.InlineGate,
        ["GET /api/knowledge/collections/{id}/documents"] = Audience.InlineGate,
        ["GET /api/knowledge/collections/{id}/documents/content"] = Audience.InlineGate,
        ["PUT /api/knowledge/collections/{id}/documents"] = Audience.InlineGate,
        ["DELETE /api/knowledge/collections/{id}/documents"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/upload"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/sync/plan"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/sync/apply"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/search"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/reembed"] = Audience.InlineGate,
        ["PUT /api/knowledge/collections/{id}/source"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/sync"] = Audience.InlineGate,
        ["POST /api/knowledge/webhooks/{collectionId}"] = Audience.Anonymous,
        ["PUT /api/jobs/{jobId}/deny-and-carry-on"] = Audience.InlineGate,
        ["PUT /api/jobs/{jobId}/secrets"] = Audience.InlineGate,
        ["DELETE /api/jobs/{jobId}"] = Audience.InlineGate,

        // The skill acts: the fallback policy, and the loader's gate answers (SkillAuthority, behind SkillStore.ActTargetAsync /
        // ChangeTargetAsync): a skill the caller may not see is a 404, one they may see and not act on a 403.
        ["POST /api/skill-changes/{changeId}/undo"] = Audience.Member,
        ["POST /api/skills/{skillId}/share"] = Audience.Member,
        ["DELETE /api/skills/{skillId}"] = Audience.Member,
        ["PUT /api/skills/{skillId}"] = Audience.Member,
        ["PUT /api/skills/{skillId}/sharing"] = Audience.Member,
        // What people read of skills: the fallback policy, and the loader answers only what the caller may see (SkillReach.Visible,
        // behind SkillStore's reads; an agent of another org, a hidden skill and a chat the caller is not in are a 404).
        ["GET /api/agents/{agentId}/skills"] = Audience.Member,
        ["GET /api/agents/{agentId}/skills/changes"] = Audience.Member,
        ["GET /api/skills/unread"] = Audience.Member,
        // The caller's own mark, for an agent of their org.
        ["POST /api/agents/{agentId}/skills/seen"] = Audience.Member,
        ["GET /api/skills/{skillId}"] = Audience.Member,
        ["GET /api/skills/{skillId}/export"] = Audience.Member,
        ["GET /api/skills/{skillId}/versions/{number}"] = Audience.Member,
        ["POST /api/agents/{agentId}/skills/import"] = Audience.Member,
        ["GET /api/skills/shared"] = Audience.Member,
        ["POST /api/skills/shared/import"] = Audience.Member,
        ["GET /api/threads/{threadId}/skill-changes"] = Audience.Member,

        // CreateSharedRoomEndpoint: any person of the org; the people and agents named must be the caller's org's.
        ["POST /api/rooms"] = Audience.Member,
        // ListJobsEndpoint: the caller's own jobs (JobStore.MineAsync).
        ["GET /api/jobs"] = Audience.Member,

        ["GET /api/me"] = Audience.Member,
        ["GET /api/me/chat-folders"] = Audience.Member,
        ["POST /api/me/chat-folders"] = Audience.Member,
        ["PUT /api/me/chat-folders/{folderId}"] = Audience.InlineGate,
        ["DELETE /api/me/chat-folders/{folderId}"] = Audience.InlineGate,
        ["GET /api/me/usage"] = Audience.Member,
        ["GET /api/me/data-export"] = Audience.Member,
        ["GET /api/me/profile"] = Audience.Member,
        ["PUT /api/me/profile"] = Audience.Member,
        ["GET /api/me/secrets"] = Audience.Member,
        ["PUT /api/me/secrets/{name}"] = Audience.Member,
        ["POST /api/me/secrets/{name}/generate-ssh-key"] = Audience.Member,
        ["DELETE /api/me/secrets/{name}"] = Audience.Member,
        ["GET /api/me/browser-profiles"] = Audience.Member,
        ["DELETE /api/me/browser-profiles/{profileId:guid}"] = Audience.InlineGate,
        // Personal API keys (owner-scoped).
        ["GET /api/me/api-keys"] = Audience.Member,
        ["POST /api/me/api-keys"] = Audience.Member,
        ["DELETE /api/me/api-keys/{id}"] = Audience.InlineGate,
        // OpenAI-compatible v1 API (Policies.ApiChat: interactive sessions or personal API keys with chat scope).
        ["GET /v1/models"] = Audience.ApiChatPolicy,
        ["POST /v1/chat/completions"] = Audience.ApiChatPolicy,
        ["POST /v1/responses"] = Audience.ApiChatPolicy,
        ["POST /v1/audio/transcriptions"] = Audience.ApiChatPolicy,
        ["POST /v1/audio/speech"] = Audience.ApiChatPolicy,
        // Voice (STT & TTS) member endpoints.
        ["GET /api/voice/status"] = Audience.Member,
        ["POST /api/voice/transcribe"] = Audience.Member,
        ["POST /api/voice/speak"] = Audience.Member,
        ["GET /api/me/standing-approvals"] = Audience.Member,
        // ListNetworkActivityEndpoint: the fallback policy, and NetworkUseStore.ListAsync answers only the caller's own workspaces and the rooms the
        // caller is in; there is no admin arm, so an admin reads what a member would.
        ["GET /api/network-activity"] = Audience.Member,
        ["GET /api/people"] = Audience.Member,
        ["GET /api/groups"] = Audience.Member,
        ["GET /api/agents"] = Audience.Member,
        ["POST /api/agents/{agentId}/private-room"] = Audience.Member,
        ["POST /api/people/{personId}/direct-room"] = Audience.Member,
        ["POST /api/rooms/{roomId}/main-thread"] = Audience.Member,
        ["GET /api/rooms"] = Audience.Member,
        ["PUT /api/rooms/{roomId}/pin"] = Audience.Member,
        ["DELETE /api/rooms/{roomId}/pin"] = Audience.Member,
        ["PUT /api/rooms/{roomId}/folder"] = Audience.Member,
        ["DELETE /api/rooms/{roomId}/folder"] = Audience.Member,
        ["PUT /api/rooms/{roomId}/mute"] = Audience.Member,
        ["GET /api/rooms/{roomId}/download"] = Audience.Member,
        ["GET /api/rooms/{roomId}/loss"] = Audience.Member,
        ["GET /api/rooms/{roomId}/notices"] = Audience.Member,
        ["GET /api/rooms/{roomId}/threads"] = Audience.Member,
        ["GET /api/rooms/{roomId:guid}/workspace-binding"] = Audience.InlineGate,
        ["PUT /api/rooms/{roomId:guid}/workspace-binding"] = Audience.InlineGate,
        ["POST /api/rooms/{roomId}/leave"] = Audience.Member,
        ["POST /api/rooms/{roomId}/threads"] = Audience.Member,
        ["GET /api/threads/{threadId}/approvals"] = Audience.Member,
        ["GET /api/threads/{threadId}/vault-requests"] = Audience.Member,
        // Inline admin config requests: private 1:1 thread member + ApprovalAuthority.CanSeeConfigRequest (active OrgRole.Admin target only).
        ["GET /api/threads/{threadId}/config-requests"] = Audience.InlineGate,
        // Inline personal mail/calendar setup requests: private 1:1 thread member + ApprovalAuthority.CanSeeMailCalConfigRequest (target person only).
        ["GET /api/threads/{threadId}/mail-cal-config-requests"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/mail-cal-config-requests/{requestId}/submit"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/mail-cal-config-requests/{requestId}/cancel"] = Audience.InlineGate,
        ["GET /api/threads/{threadId}/artifacts/{id}"] = Audience.Member,
        ["POST /api/threads/{threadId}/attachments"] = Audience.Member,
        ["GET /api/threads/{threadId}/attachments/{attachmentId}"] = Audience.InlineGate,
        ["DELETE /api/threads/{threadId}/attachments/{attachmentId}"] = Audience.InlineGate,
        ["GET /api/threads/{threadId}/checkpoints"] = Audience.Member,
        ["GET /api/threads/{threadId}/download"] = Audience.Member,
        ["GET /api/threads/{threadId}/files"] = Audience.Member,
        ["GET /api/threads/{threadId}/previews"] = Audience.Member,
        ["GET /api/threads/{threadId}/citations"] = Audience.Member,
        ["GET /api/threads/{threadId}/ui-parts"] = Audience.Member,
        ["GET /api/threads/{threadId}/mcp-apps/{partId}/resource"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/mcp-apps/{partId}/call"] = Audience.InlineGate,
        ["GET /api/threads/{threadId}/loss"] = Audience.Member,
        ["GET /api/threads/{threadId}/messages"] = Audience.Member,
        ["GET /api/chat/search"] = Audience.Member,
        ["POST /api/threads/{threadId}/turns/{turnId}/retry"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/turns/{turnId}/escalate"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/turns/{turnId}/regenerate"] = Audience.InlineGate,
        ["POST /api/threads/{threadId}/subagents/{runId}/resume"] = Audience.InlineGate,
        ["GET /api/threads/{threadId}/activity"] = Audience.Member,
        ["GET /api/threads/{threadId}/turns/running"] = Audience.Member,
        // A chat's "remembered" lines: the member gate, then each store's admission for the caller.
        ["GET /api/threads/{threadId}/remembered"] = Audience.Member,
        // The workspace panel (Meshstead.Web/Chat): the fallback policy, and each loader's member gate answers only for a
        // caller in the thread's room; the reference and the taint re-checks refuse as 404 inside the loader.
        ["GET /api/preview/config"] = Audience.Member,
        ["GET /api/threads/{threadId}/workspaces"] = Audience.Member,
        ["GET /api/threads/{threadId}/workspaces/{reference}/file"] = Audience.Member,
        ["GET /api/threads/{threadId}/workspaces/{reference}/files"] = Audience.Member,
        ["GET /api/threads/{threadId}/workspaces/{reference}/ports"] = Audience.Member,
        ["POST /api/threads/{threadId}/preview"] = Audience.Member,
        ["GET /api/previews/active"] = Audience.Member,
        ["POST /api/previews/stop"] = Audience.Member,
        ["POST /api/threads/{threadId}/processes/{processId}/stop"] = Audience.Member,
        ["POST /api/threads/{threadId}/screen"] = Audience.Member,
        ["DELETE /api/threads/{threadId}/screen"] = Audience.Member,
        ["GET /api/threads/{threadId:guid}/browser-session"] = Audience.Member,
        ["POST /api/threads/{threadId:guid}/browser-session/save"] = Audience.Member,
        ["POST /api/threads/{threadId:guid}/screen/recording/start"] = Audience.Member,
        ["POST /api/threads/{threadId:guid}/screen/recording/stop"] = Audience.Member,
        ["POST /api/threads/{threadId}/messages"] = Audience.Member,
        ["PUT /api/threads/{threadId}/messages/{messageId}"] = Audience.Member,
        ["POST /api/threads/{threadId}/messages/{messageId}/resend"] = Audience.InlineGate,
        ["DELETE /api/threads/{threadId}/messages/{messageId}"] = Audience.Member,
        ["PUT /api/threads/{threadId}/messages/{messageId}/reactions"] = Audience.Member,
        ["DELETE /api/threads/{threadId}/messages/{messageId}/reactions"] = Audience.Member,
        ["POST /api/threads/{threadId}/share/preview"] = Audience.Member,
        ["POST /api/threads/{threadId}/share"] = Audience.Member,
        ["POST /api/threads/{threadId}/record"] = Audience.Member,
        ["POST /api/threads/{threadId}/continue"] = Audience.Member,
        ["POST /api/threads/{threadId}/branch"] = Audience.Member,
        ["PUT /api/threads/{threadId}/title"] = Audience.Member,
        ["PUT /api/threads/{threadId}/yolo"] = Audience.Member,
        ["POST /api/threads/{threadId}/agents/{agentId}/send-away"] = Audience.Member,
        ["POST /api/threads/{threadId}/turns/{turnId}/stop"] = Audience.Member,
        ["POST /api/threads/{threadId}/turns/{turnId}/steer"] = Audience.Member,
        ["PUT /api/threads/{threadId}/hidden"] = Audience.Member,
        ["DELETE /api/threads/{threadId}/hidden"] = Audience.Member,
        ["PUT /api/threads/{threadId}/pin"] = Audience.Member,
        ["DELETE /api/threads/{threadId}/pin"] = Audience.Member,
        ["PUT /api/threads/{threadId}/read"] = Audience.Member,
        ["PUT /api/threads/{threadId}/mute"] = Audience.Member,
        // KLIPY GIFs: org-gated for members.
        ["GET /api/gifs/status"] = Audience.Member,
        ["GET /api/gifs/trending"] = Audience.Member,
        ["GET /api/gifs/search"] = Audience.Member,
        // Kanban boards & cards: the fallback policy + BoardAccess visibility checks in LoadAsync.
        ["GET /api/boards"] = Audience.Member,
        ["POST /api/boards"] = Audience.Member,
        ["GET /api/boards/{boardId:guid}"] = Audience.Member,
        ["DELETE /api/boards/{boardId:guid}"] = Audience.Member,
        ["PUT /api/boards/{boardId:guid}/settings"] = Audience.Member,
        ["POST /api/boards/{boardId:guid}/cards"] = Audience.Member,
        ["PUT /api/boards/{boardId:guid}/cards/{cardId:guid}"] = Audience.Member,
        ["DELETE /api/boards/{boardId:guid}/cards/{cardId:guid}"] = Audience.Member,
        ["POST /api/boards/{boardId:guid}/cards/{cardId:guid}/move"] = Audience.Member,
        ["PUT /api/boards/{boardId:guid}/cards/{cardId:guid}/assignee"] = Audience.Member,
        ["POST /api/boards/{boardId:guid}/cards/{cardId:guid}/dispatch"] = Audience.Member,
        ["POST /api/boards/{boardId:guid}/cards/{cardId:guid}/comments"] = Audience.Member,

        ["GET /api/lists"] = Audience.Member,
        ["POST /api/lists"] = Audience.Member,
        ["GET /api/lists/{listId:guid}"] = Audience.Member,
        ["PATCH /api/lists/{listId:guid}"] = Audience.Member,
        ["DELETE /api/lists/{listId:guid}"] = Audience.Member,
        ["POST /api/lists/{listId:guid}/items"] = Audience.Member,
        ["PATCH /api/lists/{listId:guid}/items/{itemId:guid}"] = Audience.Member,
        ["DELETE /api/lists/{listId:guid}/items/{itemId:guid}"] = Audience.Member,
        ["POST /api/lists/{listId:guid}/clear-completed"] = Audience.Member,
        // ChatHub's [Authorize] is the default policy, which is the fallback's; JoinThread checks the room.
        ["* /hubs/chat"] = Audience.Member,
        ["* /hubs/chat/negotiate"] = Audience.Member,
        // NodeHub uses standalone NodeDevice auth scheme + policy; cookies, members, admins, and msk_ keys are all refused.
        ["* /hubs/node"] = Audience.NodeDevicePolicy,
        ["* /hubs/node/negotiate"] = Audience.NodeDevicePolicy,

        // Phase 1 & 2 meshstead-node pairing, device management, pause/cancel, and admin kill-switch.
        ["POST /api/me/devices/pair-codes"] = Audience.Member,
        ["POST /api/node/pair/exchange"] = Audience.Anonymous,
        ["GET /api/me/devices"] = Audience.Member,
        ["GET /api/me/devices/pending-approvals"] = Audience.Member,
        ["PATCH /api/me/devices/{deviceId:guid}"] = Audience.InlineGate,
        ["PUT /api/me/devices/{deviceId:guid}/paused"] = Audience.InlineGate,
        ["POST /api/me/devices/{deviceId:guid}/calls/cancel"] = Audience.InlineGate,
        ["DELETE /api/me/devices/{deviceId:guid}"] = Audience.InlineGate,
        ["PUT /api/admin/personal-devices"] = Audience.AdminPolicy,
        ["PUT /api/admin/direct-node-workspaces"] = Audience.AdminPolicy,
        ["PUT /api/admin/external-node-agents"] = Audience.AdminPolicy,
        ["GET /api/admin/bridges"] = Audience.AdminPolicy,
        ["POST /api/admin/bridges/pair-codes"] = Audience.AdminPolicy,
        ["PUT /api/admin/bridges/{deviceId:guid}/scope"] = Audience.AdminPolicy,
        ["PATCH /api/admin/bridges/{deviceId:guid}"] = Audience.AdminPolicy,
        ["PUT /api/admin/bridges/{deviceId:guid}/paused"] = Audience.AdminPolicy,
        ["DELETE /api/admin/bridges/{deviceId:guid}"] = Audience.AdminPolicy,
        ["PUT /api/admin/lan-bridges"] = Audience.AdminPolicy,
        ["GET /api/admin/workspace-hosts"] = Audience.AdminPolicy,
        ["PUT /api/admin/workspace-hosts"] = Audience.AdminPolicy,
        ["POST /api/admin/workspace-hosts/pair-codes"] = Audience.AdminPolicy,
        ["PUT /api/admin/workspace-hosts/{deviceId:guid}/scope"] = Audience.AdminPolicy,
        ["PATCH /api/admin/workspace-hosts/{deviceId:guid}"] = Audience.AdminPolicy,
        ["PUT /api/admin/workspace-hosts/{deviceId:guid}/paused"] = Audience.AdminPolicy,
        ["DELETE /api/admin/workspace-hosts/{deviceId:guid}"] = Audience.AdminPolicy,
        ["GET /api/admin/ssh-targets"] = Audience.AdminPolicy,
        ["POST /api/admin/ssh-targets/probe"] = Audience.AdminPolicy,
        ["POST /api/admin/ssh-targets"] = Audience.AdminPolicy,
        ["PUT /api/admin/ssh-targets/{targetId:guid}/scope"] = Audience.AdminPolicy,
        ["POST /api/admin/ssh-targets/{targetId:guid}/test"] = Audience.AdminPolicy,
        ["DELETE /api/admin/ssh-targets/{targetId:guid}"] = Audience.AdminPolicy,
        ["PUT /api/admin/ssh-workspaces"] = Audience.AdminPolicy,
        ["PUT /api/admin/personal-ssh-workspaces"] = Audience.AdminPolicy,
        ["GET /api/me/ssh-targets"] = Audience.Member,
        ["POST /api/me/ssh-targets/probe"] = Audience.Member,
        ["POST /api/me/ssh-targets"] = Audience.Member,
        ["POST /api/me/ssh-targets/{targetId:guid}/test"] = Audience.InlineGate,
        ["DELETE /api/me/ssh-targets/{targetId:guid}"] = Audience.InlineGate,
        ["POST /api/admin/a2a-agents/discover"] = Audience.AdminPolicy,
        ["POST /api/admin/a2a-agents"] = Audience.AdminPolicy,
        ["PUT /api/admin/a2a-agents/{id}"] = Audience.AdminPolicy,

        ["GET /api/admin/onboarding"] = Audience.AdminPolicy,
        ["POST /api/admin/onboarding/dismiss"] = Audience.AdminPolicy,
        ["POST /api/admin/onboarding/quickstart"] = Audience.AdminPolicy,
        ["GET /api/admin/org"] = Audience.AdminPolicy,
        ["PUT /api/admin/org"] = Audience.AdminPolicy,
        ["PUT /api/admin/org/tool-output-retention"] = Audience.AdminPolicy,
        ["PUT /api/admin/org/audit-retention"] = Audience.AdminPolicy,
        ["PUT /api/admin/skill-review-model"] = Audience.AdminPolicy,
        ["GET /api/admin/system-email"] = Audience.AdminPolicy,
        ["PUT /api/admin/system-email"] = Audience.AdminPolicy,
        ["POST /api/admin/system-email/test"] = Audience.AdminPolicy,
        ["PUT /api/admin/people/{id}/email"] = Audience.AdminPolicy,
        ["POST /api/admin/providers/test"] = Audience.AdminPolicy,
        ["GET /api/me/email"] = Audience.Member,
        ["PUT /api/me/email"] = Audience.Member,
        ["POST /api/me/email/resend-verification"] = Audience.Member,
        ["DELETE /api/me/email/pending"] = Audience.Member,
        ["GET /api/me/email-digest"] = Audience.Member,
        ["PUT /api/me/email-digest"] = Audience.Member,
        ["POST /api/auth/email/verify"] = Audience.Anonymous,
        ["POST /api/auth/recovery/request"] = Audience.Anonymous,

        // Slice 2: Memory People Cards, Skill creation, Knowledge chunks/reembed & URL clipper.
        ["GET /api/me/people-cards"] = Audience.Member,
        ["POST /api/agents/{agentId}/skills"] = Audience.InlineGate,
        ["POST /api/agents/{agentId}/skills/vet"] = Audience.InlineGate,
        ["POST /api/skills/shared"] = Audience.InlineGate,
        ["POST /api/skills/shared/vet"] = Audience.InlineGate,
        ["GET /api/knowledge/collections/{id}/documents/chunks"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/documents/reembed"] = Audience.InlineGate,
        ["POST /api/knowledge/collections/{id}/clip-url"] = Audience.InlineGate,

        // Meshstead Apps (fail-closed Wall-1 scope checks in loader/body).
        ["GET /api/apps"] = Audience.Member,
        ["GET /api/apps/limits"] = Audience.Member,
        ["GET /api/apps/{appId:guid}"] = Audience.InlineGate,
        ["GET /api/apps/{appId:guid}/bundle"] = Audience.InlineGate,
        ["PUT /api/apps/{appId:guid}"] = Audience.InlineGate,
        ["POST /api/apps/{appId:guid}/rollback"] = Audience.InlineGate,
        ["DELETE /api/apps/{appId:guid}"] = Audience.InlineGate,
        ["GET /api/apps/{appId:guid}/state"] = Audience.InlineGate,
        ["PUT /api/apps/{appId:guid}/state/{key}"] = Audience.InlineGate,
        ["DELETE /api/apps/{appId:guid}/state/{key}"] = Audience.InlineGate,
        ["POST /api/apps/{appId:guid}/db/query"] = Audience.InlineGate,
        ["POST /api/apps/{appId:guid}/db/exec"] = Audience.InlineGate,
        ["GET /api/apps/{appId:guid}/files"] = Audience.InlineGate,
        ["POST /api/apps/{appId:guid}/files"] = Audience.InlineGate,
        ["GET /api/apps/{appId:guid}/files/{fileId:guid}"] = Audience.InlineGate,
        ["DELETE /api/apps/{appId:guid}/files/{fileId:guid}"] = Audience.InlineGate,
    };

    /// <summary>One route as the app maps it, and the audience its metadata gives it (null for an authorization this test does not know).</summary>
    private sealed record Mapped(string Route, Audience? Audience);

    private List<Mapped> MappedRoutes() => f.Host.Services.GetServices<EndpointDataSource>()
        .SelectMany(s => s.Endpoints)
        .OfType<RouteEndpoint>()
        .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])
            .Select(m => new Mapped($"{m} {e.RoutePattern.RawText}", AudienceOf(e))))
        .ToList();

    /// <summary>
    /// What the authorization middleware does with the endpoint: <see cref="IAllowAnonymous"/> anywhere skips it, the admin policy
    /// requires an admin, and an endpoint with neither gets the fallback (or the default, which is the same policy). A policy
    /// object in the metadata replaces the fallback, and requirement data adds to it: either is an authorization this test does not
    /// know, to be classified deliberately.
    /// </summary>
    private static Audience? AudienceOf(Endpoint e)
    {
        if (e.Metadata.GetMetadata<IAllowAnonymous>() is not null) return Audience.Anonymous;
        if (e.Metadata.GetMetadata<AuthorizationPolicy>() is not null || e.Metadata.GetMetadata<IAuthorizationRequirementData>() is not null) return null;
        var authorize = e.Metadata.GetOrderedMetadata<IAuthorizeData>();
        if (authorize.Any(a => a.Policy == Policies.Admin)) return Audience.AdminPolicy;
        if (authorize.Any(a => a.Policy == Policies.ApiChat)) return Audience.ApiChatPolicy;
        if (authorize.Any(a => a.Policy == Policies.NodeDevice && a.AuthenticationSchemes == NodeTokenAuthenticationHandler.SchemeName)) return Audience.NodeDevicePolicy;
        if (authorize.Any(a => a.Policy is not null || a.Roles is not null || a.AuthenticationSchemes is not null)) return null;
        return Audience.Member;
    }

    /// <summary>"/api/admin" and everything under it, in any case: routing matches paths case-insensitively.</summary>
    private static bool IsAdminPath(string route)
    {
        var path = route.Split(' ')[1];
        return path.Equals("/api/admin", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What the metadata can tell apart: an inline gate is, to the middleware, a member route.</summary>
    private static Audience AsMetadata(Audience audience) => audience == Audience.InlineGate ? Audience.Member : audience;

    [Fact]
    public void the_anonymous_routes_are_exactly_these()
    {
        var actual = MappedRoutes().Where(r => r.Audience == Audience.Anonymous).Select(r => r.Route).ToHashSet();
        var pinned = Audiences.Where(a => a.Value == Audience.Anonymous).Select(a => a.Key).ToHashSet();

        actual.ShouldContain("GET /api/setup/status", "control: a route known to be anonymous is read as anonymous");
        actual.Except(pinned).Order(StringComparer.Ordinal)
            .ShouldBeEmpty("these routes are reachable without signing in and are not pinned as anonymous");
        pinned.Except(actual).Order(StringComparer.Ordinal)
            .ShouldBeEmpty("these routes are pinned as anonymous and no longer are");
    }

    [Fact]
    public void every_admin_route_carries_the_admin_policy()
    {
        var mapped = MappedRoutes();
        var admin = mapped.Where(r => IsAdminPath(r.Route)).ToList();

        admin.Count.ShouldBeGreaterThan(0, "control: the /api/admin routes are found");
        admin.Where(r => r.Audience != Audience.AdminPolicy).Select(r => $"{r.Route} reads as {r.Audience?.ToString() ?? "unknown"}")
            .ShouldBeEmpty("every /api/admin route must carry [Authorize(Policy = Policies.Admin)]");
        // The table may not file an /api/admin route anywhere else either.
        Audiences.Where(a => IsAdminPath(a.Key) && a.Value != Audience.AdminPolicy)
            .Select(a => a.Key).ShouldBeEmpty("an /api/admin route is classified as other than AdminPolicy");
        // And every route the table files as admin is mapped, and admin in the metadata wherever it is mapped.
        Audiences.Where(a => a.Value == Audience.AdminPolicy)
            .Where(a => mapped.Where(r => r.Route == a.Key).Select(r => r.Audience).DefaultIfEmpty(null).Any(x => x != Audience.AdminPolicy))
            .Select(a => a.Key).ShouldBeEmpty("these routes are pinned as admin-only and do not carry the admin policy");
    }

    [Fact]
    public void every_route_is_classified_once_and_its_metadata_agrees()
    {
        var mapped = MappedRoutes();

        mapped.Select(r => r.Route).Where(r => !Audiences.ContainsKey(r)).Order(StringComparer.Ordinal)
            .Select(r => $"classify me: {r}")
            .ShouldBeEmpty("every route needs a row in Audiences: Anonymous, AdminPolicy, Member or InlineGate");
        mapped.GroupBy(r => r.Route).Where(g => g.Count() > 1).Select(g => g.Key)
            .ShouldBeEmpty("a route is mapped by more than one endpoint");
        mapped.Where(r => Audiences.TryGetValue(r.Route, out var pinned) && AsMetadata(pinned) != r.Audience)
            .Select(r => $"{r.Route} is pinned {Audiences[r.Route]} and reads as {r.Audience?.ToString() ?? "an authorization this test does not know"}")
            .ShouldBeEmpty("fix the endpoint's attribute; change the row only if the new audience is intended and reviewed");
        // A row for a route that is gone would pin nothing; WireSurfaceTests says which routes exist, this keeps the table honest.
        Audiences.Keys.Except(mapped.Select(r => r.Route)).Order(StringComparer.Ordinal)
            .ShouldBeEmpty("these rows name no route the app maps");
    }

    /// <summary>
    /// Requests, not metadata: the middleware answers before a route value is bound or a body read, so any id fills the route and no
    /// room needs seeding. Every route but the anonymous ones refuses an anonymous caller (401) and a signed-in caller who is no person
    /// of the org (403: the fallback's <c>OrgPersonRequirement</c>, not only an authenticated user). Every admin route also refuses a
    /// plain member (403). A route that answers anything else reached its endpoint, and is named.
    /// </summary>
    [Fact]
    public async Task the_middleware_refuses_as_the_table_says()
    {
        await f.ResetAsync();
        var admin = (await f.SetupOrgAsync("Admin display name", "Org display name")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member display name")).PersonId;
        var stranger = Guid.NewGuid();

        var wrong = new List<string>();
        var sent = 0;
        foreach (var (route, audience) in Audiences.Where(a => a.Value != Audience.Anonymous))
        {
            var verb = route.Split(' ')[0];
            var url = Regex.Replace(route.Split(' ')[1], @"\{[^}]+\}", Guid.NewGuid().ToString());

            async Task Expect(string who, Guid? person, int expected)
            {
                sent++;
                // Each request from its own address: the password routes' limiter lives as long as the host, and a request with no
                // address would spend the shared "no-address" budget other tests count on.
                var context = await f.Host.Server.SendAsync(c =>
                {
                    c.Request.Method = verb == "*" ? "GET" : verb;
                    c.Request.Path = url;
                    c.Connection.RemoteIpAddress = TestAddresses.Next();
                    if (person is { } id) c.Request.Headers[TestAuthHandler.HeaderName] = id.ToString();
                });
                var status = context.Response.StatusCode;
                if (status != expected) wrong.Add($"{route}: {who} got {status}, not {expected}");
            }

            await Expect("anonymous", null, 401);
            if (audience == Audience.NodeDevicePolicy)
            {
                // Standalone NodeDevice scheme ignores browser/TestAuth/cookie identities and msk_ keys -> 401.
                await Expect("a stranger", stranger, 401);
                await Expect("a member", member, 401);
                await Expect("an admin", admin, 401);
            }
            else
            {
                await Expect("a stranger", stranger, 403);
                if (audience == Audience.AdminPolicy) await Expect("a member", member, 403);
            }
        }

        sent.ShouldBeGreaterThan(100, "control: the probe sent its requests");
        wrong.ShouldBeEmpty("these routes reached their endpoint for a caller the table says the middleware refuses");
    }
}
