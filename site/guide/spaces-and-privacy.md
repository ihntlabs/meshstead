# Spaces & Privacy

Meshstead is built for **more than one person** sharing a single self-hosted server. Every room, memory, knowledge entry, approval card, and scheduled job carries explicit audience scoping enforced in `core`.

## Accounts & authentication

- **WebAuthn passkeys:** enroll, list, rename, and revoke multiple passkeys while signed in.
- **Passwords:** per-IP rate limiting and optional password removal once a passkey is enrolled.
- **OIDC / SSO:** connect Entra ID, Okta, Google, Authentik, or Pocket ID, with optional SSO-only mode.
- **Active sessions & break-glass recovery:** inspect and revoke other sessions from **Account & Security**, or generate a one-time `recovery-invite` via the CLI if locked out.
- **Deactivation enforcement:** deactivating a person immediately blocks access across external channels, notifications, scheduled jobs, and active SignalR sessions, while keeping their account recoverable if an admin reactivates them later.
- **Permanent member erasure vs. instance destruction:** once a member is deactivated, an admin can run **Erase data** from **Admin -> Members** to permanently delete their private 1-on-1 rooms, workspaces, memories, scheduled jobs, personal apps, personal knowledge collections, personal boards, paired personal devices, and sign-in credentials. In shared rooms, message text and shared files remain as written for room members with the author displayed as `Deleted user`, direct chats with remaining members are kept archived, historical cost totals remain attributed to `Deleted user`, and point-in-time `pg_dump` or workspace backup archives remain until backup retention expires. The erased account can never be reactivated. Erasing an entire organization is a host-level teardown documented in [Operations, Backups & Rollback](/deploy/operations#destroying-an-instance-organization-erasure).

## Private 1-on-1 rooms vs. shared rooms

| Capability | Private 1-on-1 (`RoomKind.Private`) | Shared Room |
| --- | :---: | :---: |
| Conversation & `session_search` | Only you | Room members |
| Learned memory (`MemoryLearner`) | Private to you | Room-scoped (never leaks private memories) |
| Personal Vault secrets | Available (behind Wall 3) | Never exposed to other members |
| Paired `meshstead-node` tools (`device_*`) | Allowed (subject to local `policy.json`) | **Hard-blocked** by Wall 1 |
| Persistent browser profiles | Allowed (opt-in, private jobs included) | **Hard-blocked** by Wall 1 |
| External `bridge-v1` / bot routing | Links to your personal room | Applies shared-room handling (`isDirectMessage: false`) |

## Approval authority & YOLO mode

Sensitive actions (shell commands, credentialed HTTP calls, destructive MCP tools, sensitive Home Assistant domains) pause behind an inline **approval card** with clear **Approve once** and **Deny** actions.

- **Per-person `ApprovalAuthority`** tracks who is authorized to approve actions in a given room or job.
- **Unattended guard floor:** blocks Git pushes to default/protected branches, PR merges, releases, and repo-write API calls inside scheduled jobs, Kanban dispatches, and inbound webhooks by default, even when a job enables YOLO mode, unless explicitly opted in.
- **Scoped YOLO mode** lets authorized members grant temporary turn-scoped coverage (`TurnKey`) with subagent cover and a live coverage popover, never bypassing hard floors like sensitive Home Assistant domains (`lock`, `alarm_control_panel`, `cover`, `valve`, `siren`, `shell_command`, etc.).

## Work boards & shared lists

- **Work boards** let people and specialist agents collaborate across Backlog, Ready, In Progress, and Review columns. Auto-dispatch drives cards through durable Wolverine `CardWorkflowSaga` workflows with approval checkpoints and touch-friendly Move sheets on mobile.
- **Shared lists** (`/lists`) sync live over SignalR for household groceries, checklists, and team tasks.

## Memory, People Cards & Knowledge

- **Background `MemoryLearner`** distills durable facts with strict audience scoping and surfaces **People Cards** inside **Memory & Skills**.
- **Knowledge collections** combine full-text search with `pgvector` embeddings and an SSRF-guarded URL clipper.
- **Portability** lets you inspect, export, and import learned memories and ZIP chat transcripts (including posted user attachments).
- **Off-record threads** bypass memory learning, skill review, and optional System-One classification.

## Cost governance & audit log

Admins can monitor model cost estimates, per-user attribution, spend caps/alerts, and the unified **Audit Log** under **Admin → Organization & Access** and **Infrastructure & Safety**.
