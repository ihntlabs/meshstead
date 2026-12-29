# Audit Findings & Hardening Tracker

Last updated: `2026-12-29`

This file tracks every finding from the pre-launch deep project audit across security, Wolverine 6.64 / Marten 9.59 practices, storage growth, deletion management, release operations, and product gaps against industry peers. Completed items list the PR that merged them into `dev`. Open items stay here until closed or explicitly deferred.

## Progress Summary

| Area | Done | Open | Total |
|---|---|---|---|
| Release & CI Ops | 1 | 2 | 3 |
| Security (`S1`-`S28`) | 20 | 8 | 28 |
| Wolverine 6.64 (`W1`-`W14`) | 14 | 0 | 14 |
| Marten 9.59 Storage (`M-S1`-`M-S12`) | 9 | 3 | 12 |
| Deletion Management (`D1`-`D12`) | 11 | 2 | 13 |
| Product & Industry Gaps (`G1`-`G12`) | 0 | 12 | 12 |

Completed audit PRs on `ihntlabs/meshstead`:
- **PR #454 / #455:** Org migration to `ihntlabs/meshstead`, `ubuntu-latest` CI runners.
- **PR #456:** Pre-public security hardening (`S1`, `S2`, `S3`, `S4`, `S13`, `S27`, `S28`) and full 15,287-blob git history secret scan.
- **PR #457:** In-depth harness design and research docs (`site/reference/harness-design.md`, `docs/research-grounding.md`).
- **PR #459:** Archived agent guard and saga hardening (`W1`, `W2`, `W3`, `W4`, `W8`, `W12`).
- **PR #460:** Deletion management hygiene and unified MCP delete (`D1 Step 1`, `D3`, `D6`, `D7`, `D9`, `W7`).
- **PR #461:** Marten storage and retention hygiene (`M-S3`, `M-S6`, `M-S8`).
- **PR #462:** Permanent audit tracker plus Security P2/P3 hardening (`S5`, `S6`, `S17`, `S18`, `S19`, `S25` partial, `S26`).
- **PR #463:** Durable file cleanup, knowledge outbox, and D11 deletion hygiene (`D5`, `D11`, `W5`, `W10`), plus `SecretHttpBrokerEphemeralTests` thread-safety fix.
- **PR #464:** Wolverine purity (`W11`, `W13`, `W14`), Security P3 (`S15`, `S20`, `S23`), and native multi-arch Docker publish (`OPS-1`).
- **PR #466:** OIDC group membership removal (`S14`), OIDC step-up `auth_time` requirement (`S16`), and SHA-256 hashed invite codes (`S21`).
- **PR #467:** Mandatory `IMartenOutbox` helper `MartenOutboxCommit` across all 17 manual-session sites (`W6`) and broadened `IdiomGuardTests` rules 1, 2, 4, 7 plus W6 regression guard (`W9`).
- **PR #468:** Extracted `SubagentStepRecord` from `SubagentRun.Steps` to eliminate `O(N^2)` step write amplification, with idempotent `SubagentStepsUpgradeInitialData` migration and `ThreadActivityReader`/`ThreadEraser` coverage (`M-S2`).
- **PR #469:** Added `IExternalMemoryProvider.ForgetAsync`, deterministic `document_id` tracking, durable `ForgetExternalMemory` cascades from local memory, tool, thread, and room delete paths, optional MCP forget configuration, and admin/user unsupported-deletion disclosures (`D4`).
- **PR #470:** Added Marten event data masking rules for `MessagePosted` and `MessageEdited`, durable `RedactMessage` cascades on message edit and delete, `Delivery` cleanup/preview scrubbing, and `(ThreadId, MessageId)` `Delivery` index (`D2`).
- **PR #471:** Offloaded large tool outputs (`> 4,096` chars) to `Artifact` keyed by turn and call, keeping a surrogate-safe preview + length + content ID on `ToolExecuted`, `ToolRun`, `ToolCallCompleted`, `TurnStepRecord`, and `SubagentStepRecord`, with configurable per-org retention (`Organization.ToolOutputRetentionDays`, default 30 days) enforced by `SweepExpiredRecordsHandler` (`M-S1`).
- **PR #472:** Moved external ACP and A2A turn lease heartbeats from permanent `TurnLeaseExtended` stream events to an in-place `TurnLeaseRecord` document (`M-S5`), and moved org snapshot loads, batched `AuthorNames` lookups, and known-secret scrubbing ahead of `FetchForExclusiveWriting<ConversationThread>` across `ThreadPosting`, `MessageReactionsEndpoints`, `MemoryToolset`, and `MemoryStore` (`M-S11`).
- **PR #473:** Added durable `ErasePerson` and `EraseIdentityUser` account-erasure workflows (`POST /api/admin/people/{personId}/erase`), `PersonErasure` progress tracking, reusable `PersonDataCatalog` manifest (shared with `D12`), private-bank `HttpExternalMemoryProvider.ForgetAsync` support, `ErasedAt` refusal guards across auth/admin/recovery/channels, Admin People two-step permanent erasure UI, and the instance-destroy operator runbook (`D1 Step 2`).
- **PR #474:** Added daily managed-sandbox orphaned workspace reconciler (`ReconcileOrphanedWorkspaces`, `03:50 UTC`) backed by sandbox protocol 12 (`GET /v1/workspaces`), `OrphanedWorkspaceRecord` 48h grace period with 25h requeue cooldown, `WorkspaceKey.TryParseMcp`, and `WorkspaceBinding` defense-in-depth (`D10`).
- **This PR:** Carried `OrgId` and `PersonId` on `TurnStepDecided` and `ThreadCompacted` to eliminate per-event `ConversationThread`/`TurnRecord` loads in `ProviderCallRecordProjection` (`M-S9`), added 90-day daily provider-call rollups (`ProviderCallDailyRollup`, `RollupProviderCalls` at `03:42 UTC`) merged transparently across Admin Usage and Cost Governance (`M-S7`), and added configurable per-org admin audit log retention (`Organization.AuditRetentionDays`, default `0` = keep indefinitely, `PUT /api/admin/org/audit-retention`, enforced by `SweepExpiredRecordsHandler` with `AuditRetentionCard.vue`) (`M-S7`).

---

## 1. Release & CI Operations

- [x] **OPS-1 (PR #464):** Split `.github/workflows/docker-publish.yml` into native `amd64` (`ubuntu-latest`) and `arm64` (`ubuntu-24.04-arm`) builds pushed by digest and merged via `docker buildx imagetools create`, eliminating slow QEMU multi-arch emulation that caused `v0.1.0` `core` to time out at `45m5s`.
- [ ] **OPS-2 (P2):** Flip `ghcr.io/ihntlabs/meshstead` and `ghcr.io/ihntlabs/meshstead-sandbox` to **Public** in `https://github.com/orgs/ihntlabs/packages` once pushed (current `gh` token lacks `write:packages`).
- [ ] **OPS-3 (P3):** Wire `meshstead.app` custom domain (`site/public/CNAME`, OG tags, sitemap URLs) once DNS points to GitHub Pages.

---

## 2. Security (`S1`-`S28`)

### P1 High

- [x] **S1 (PR #456):** Random quickstart sandbox and egress tokens generated atomically (`O_CREAT | O_EXCL`, mode `0600`) via `QuickstartTokenFile` into shared volumes; `README.md` and `SECURITY.md` tightened for the container tier. *Open product decision:* per-workspace UID or `bubblewrap` isolation inside the container tier (requires extra container privileges or user namespaces).
- [x] **S2 (PR #456):** `OriginValidationMiddleware` blocks cross-origin browser requests on `/hubs/*` and unsafe `/api/*` while keeping headerless API/node clients working.
- [x] **S3 (PR #456):** `GitKnowledgeSyncer`, `KnowledgeGitUrlValidator`, `KnowledgeWritebackService`, and `KnowledgeSyncEndpoints` now pin DNS via `http.curloptResolve`, disable redirects (`http.followRedirects=false`), pass `--` before URLs, and validate branch names against leading `-`.
- [x] **S4 (PR #456):** Replaced `ghcr.io/meshstead/meshstead-node:latest` in `CreateLanBridgePairCode.cs` with local build Compose snippet matching `deploy/bridge/compose.yaml`, and fixed `deploy/ha-addon/config.yaml` repo URL to `ihntlabs/meshstead`.

### P2 Medium

- [x] **S5 (PR #462):** `RequestRecoveryEmailEndpoint` now requires `EmailVerifiedAt is not null` before sending recovery links. Host-level `recovery-invite` remains the break-glass fallback.
- [x] **S6 (PR #462):** `OidcJwtValidator` parses string `"true"`/`"false"` for `email_verified`, and `OidcCallbackEndpoint` requires `claims.EmailVerified == true` when `AllowedEmailDomains` is configured.
- [ ] **S7 (P2):** Main app sends no `Content-Security-Policy` (`src/Meshstead.Web/Auth/SecurityHeadersMiddleware.cs`). **Next step:** roll out `Content-Security-Policy-Report-Only`, then enforce `script-src 'self'`, `object-src 'none'`, `base-uri 'none'`, and `frame-src` scoped to self + preview origin (test against `srcdoc` frames).
- [ ] **S8 (P2):** Shared apps act with the viewer's access (`AppAccess.cs:27-28`, `ExecAppDbEndpoint.cs:41`, `appBridgeHandlers.ts:352-373`). **Next step:** add once-per-app consent for `lists.*`, add a "viewers can edit data" app toggle, and restrict schema changes to managers.
- [ ] **S9 (P2):** Vault HTTP broker substitutes real secrets into URL paths and request bodies and relays responses without scrubbing (`SecretHttpBroker.cs:219,237,446`). **Next step:** default to header-only substitution with per-secret opt-in for body/URL, and scrub literal secrets from responses.
- [ ] **S10 (P2):** Companion approval prompt truncates commands past 800 characters (`src/Meshstead.Node/NodeExecRunner.cs:399`). **Next step:** display the full command in a scrollable view, or refuse commands above the UI limit.
- [ ] **S11 (P2):** Workspaces default to `WorkspaceNetworkMode.Full` (`Organization.cs:36-39`). **Product decision:** offer allowlist presets during onboarding without breaking existing installs.
- [ ] **S12 (P2):** Single-host preview mode shares one browser origin across workspaces (`WorkspacePreviewPanel.vue`, `AgentScreenPanel.vue`). **Next step:** emit `Clear-Site-Data: "storage"` when switching workspaces, block service worker scripts in single-host mode, and add iframe `sandbox` omitting top navigation.
- [x] **S13 (PR #456):** Pinned all 23 GitHub Action `uses:` refs to 40-char SHAs, added top-level `permissions: contents: read`, scoped Pages write permissions to the deploy job, removed `workflow_dispatch` from `:latest`, and added `web-auth-guards` running `EndpointAuthorizationTests` and `WireSurfaceTests` in CI. *Remaining optional hardening:* full `Meshstead.Web.Tests` in CI, `actions/attest-build-provenance`, Windows signing, and macOS notarization.
- [x] **S14 (PR #466):** `OrgGroup.ExternalMembers` now tracks OIDC-synced memberships; `OidcHelpers.SyncGroupsAsync` removes stale OIDC-managed memberships (and `OpenToGroup` room memberships for non-owners) when the IdP sends an updated or empty `groups` claim, while preserving manual memberships and omitted `groups` claims.

### P3 Nice to Have

- [x] **S15 (PR #464):** `NodePairClient.ExchangeAsync` now refuses plain `http://` for non-loopback hosts unless `--insecure-http` (or `MESHSTEAD_NODE_INSECURE_HTTP=1`) is explicitly set.
- [x] **S16 (PR #466):** `OidcCallbackEndpoint` now requires `auth_time` during step-up re-authentication and redirects with `reauth_required` when omitted.
- [x] **S17 (PR #462):** `ReceiveInboundWebhookEndpoint` now charges the per-webhook rate-limit slot only after HMAC signature verification succeeds.
- [x] **S18 (PR #462):** `ChannelBridgeSignature.TryVerify` exposes `verifiedTimestamp`, and `BridgeInboundGuard.TryRecordReplay` keys on `verifiedTimestamp + rawBody` with a `2 * MaxSkewSeconds` (600s) TTL.
- [x] **S19 (PR #462):** `KnowledgeWebhookEndpoint` now enforces `PasswordRateLimit.WebhookPolicy`, a 256 KiB bounded body cap (`413` on overflow), and queues `SyncKnowledgeCollection` (`202 Accepted`) instead of syncing inline.
- [x] **S20 (PR #464):** Moved `app.UseRateLimiter()` after `app.UseAuthentication()` in `src/Meshstead.Web/Program.cs` so `ApiV1Policy` partitions per authenticated person instead of sharing one IP bucket behind NAT/proxies.
- [x] **S21 (PR #466):** `Invite.Issue` now hashes the 32-byte base64url invite code with SHA-256 (`Invite.HashCode`) for `Invite.Id`, returning `(Invite, RawCode)` so raw invite codes are no longer persisted at rest.
- [ ] **S22 (P3):** Search, image, and decision HTTP clients validate URLs via `AdminUrlGuard` without `ConnectCallback` DNS pinning (`SearchTransport.cs:27`, `ImageGenContracts.cs:50`, `DecisionContracts.cs:138`). **Next step:** reuse `GuardedConnectionTransport`, preserving loopback exception for local models.
- [x] **S23 (PR #464):** Updated `DangerousCommands` XML documentation to state clearly that the regex rules are a best-effort safety prompt rather than a security boundary.
- [ ] **S24 (P3):** MCP servers default to `McpTrustLevel.Trusted` (`McpServer.cs:87`). **Next step:** require explicit trust selection when adding a server and display downgraded destructive tools.
- [x] **S25 (partial, PR #462):** Added `cap_drop: [ALL]` and `security_opt: [no-new-privileges:true]` to `core` in `deploy/compose.yaml`. *Remaining:* pin base image digests and `@playwright/mcp` version in `deploy/sandbox.Dockerfile` and `deploy/compose.yaml`.
- [x] **S26 (PR #462):** Updated misleading `Sandbox__Backend` comments in `deploy/compose.yaml` to match `BackendSelection.cs` (`auto` falls back to the container tier when `/dev/kvm` is absent).
- [x] **S27 (PR #456):** Scoped `docs.yml` Pages permissions strictly to the deploy job and passed `inputs.version` via `env:` in `release-node.yml`.
- [x] **S28 (PR #456):** Scrubbed private LAN IPs, internal hostnames, and personal names across tracked files and verified zero committed secrets across all 15,287 unique blobs in git history.

---

## 3. Wolverine 6.64 Best Practices (`W1`-`W14`)

- [x] **W1 (PR #459):** Added `AgentRules.CanRun([NotNullWhen(true)] agent, orgId)` checking `ArchivedAt is null` across turns, jobs, background completions, subagents, and `CardWorkflowSaga`, plus active filtering in `GetBoard`.
- [x] **W2 (PR #459):** `CardWorkflowSaga` validates active same-org member `Person` before adding to a shared room.
- [x] **W3 (PR #459):** Added `CardSubagentWaitTimeout`, published `SubagentRunCompleted` on `Cancelled`, and sent `CardSubagentCompleted` on early-return paths.
- [x] **W4 (PR #459):** `CardWorkflowSaga` tracks `Parked` state, ignores the 30-minute stall timeout while parked on human approval, and reschedules on `CardTurnResumed`.
- [x] **W5 (PR #463):** `KnowledgeSyncModels` now dispatches `EmbedKnowledgeDocument` through `IMartenOutbox` before the final `SaveChangesAsync`, so embedding jobs commit atomically with the sync.
- [x] **W6 (PR #467):** Added `MartenOutboxCommit` (`Enroll`, `CommitWithMessagesAsync`, `CommitWithMessageAsync`) requiring `IMartenOutbox` unconditionally, fixed the `CheckpointStore.NoteCallEndedAsync` scope-lifetime bug across `SaveChangesAsync`, and replaced all 17 optional `GetService<IMartenOutbox>()` fallbacks across `Meshstead.Agent` and `Meshstead.Tools`.
- [x] **W7 (PR #460):** `AdminDeleteMcpEndpoint` now commits DB deletions and cascades durable `RemoveWorkspace` instead of deleting the sandbox workspace before commit.
- [x] **W8 (PR #459):** Fixed `IdiomGuardTests` Rule 3 to assert `Saga` subclasses inherit `Version` and forbid `.UseOptimisticConcurrency(true)` on sagas.
- [x] **W9 (PR #467):** Broadened `IdiomGuardTests` Rule 1 (transitive helper `SaveChangesAsync`/`SaveChanges` + allowlist staleness), Rule 2 (interface/abstract resolution + `[Entity]`/`[Aggregate]` `[NonTransactional]` check), Rule 4 (any `Events.Append`/`AppendOptimistic` in source and compiled IL), and Rule 7 (transitive `IMessageBus`/`IMessageContext` across constructors and methods + allowlist staleness), fixed rule numbering, and added Rule 10 banning optional `GetService<IMartenOutbox>`.
- [x] **W10 (PR #463):** Added `// Idiom deviation:` comment on `DeleteProvider.cs`; switched `DeleteAttachmentEndpoint` to cascade durable `DeleteAttachmentBlob` and removed its manual save allowlist entry.
- [x] **W11 (PR #464):** Extracted pure `BoardStore.AllocateNewCard` shared by `BoardStore.CreateCardAsync` and `CreateCardEndpoint.Post`; `CreateCardEndpoint.LoadAsync` no longer mutates board state.
- [x] **W12 (PR #459):** `CardTurnParked` with a missing card calls `MarkCompleted()`, and `TurnSkipped` now notifies `CardWorkflowSaga` via `CardTurnEnded`.
- [x] **W13 (PR #464):** Split `JobChanges` into pure `WhyNot*` guards and `Apply*` transitions; removed all 4 `// Idiom deviation:` comments from `PauseJob`, `ResumeJob`, `RunJobNow`, and `AdminPauseJob`.
- [x] **W14 (PR #464):** Refined `AGENTS.md` Section 1 rules (when to use `[Entity]` vs store vs `LoadAsync`, manual save exception, existing vs new thread streams, and deletion registration rules).

---

## 4. Marten 9.59 Storage Growth (`M-S1`-`M-S12`)

- [x] **M-S1 (PR #471):** Offloaded tool outputs exceeding `ToolSettings.InlineResultChars` (`4,096`) to `Artifact` (`mt_doc_artifact`) keyed by `ToolRun.IdFor(turnId, callId)`, storing a surrogate-safe `1,024`-char preview + `ContentId` + `ContentLength` (+ `CutAtChars`) across `ToolExecuted`, `ToolRun.Reply`, `ToolCallCompleted`, `TurnStepRecord`, and `SubagentStepRecord` / `SubagentRun.PendingStep`, batch-hydrating steps and filtering live `ThreadSummaryRecord.ArchivedOutputs` via `ArtifactStore.ReadBatchForAsync` + `ToolOutputHydrator` without re-archiving on pruning/compaction, and enforcing configurable per-org retention (`Organization.ToolOutputRetentionDays`, default `30` days, `0` = keep until chat deletion, managed via `PUT /api/admin/org/tool-output-retention`) in `SweepExpiredRecordsHandler` backed by a composite `(OrgId, CreatedAt)` index on `Artifact`. *Remaining / out of scope:* (a) `artifact_read` pages exceeding `4,096` chars offload as their own `Artifact` row (themselves swept by the same retention window); (b) if `ArtifactStore.SaveAsync` fails, the resilience fallback keeps up to `64,000` chars inline on the event, step, and `ToolRun`; (c) pre-upgrade events/documents retain their historical inline copies (no backfill); (d) the first daily sweep after upgrade deletes existing `Artifact` rows older than the zero-config 30-day default unless an admin configures `0` (keep until chat deletion) or a longer window first; (e) historical truncated events written before `ContentId` existed still carry their inline `saved as artifact X` notice text.
- [x] **M-S2 (PR #468):** Extracted standalone `SubagentStepRecord` (keyed by `{runId:N}:{step}`, indexed by `(RunId, Step)` and `ParentThreadId`) from `SubagentRun.Steps` so step and pending-call commits are `O(1)`. Added idempotent `SubagentStepsUpgradeInitialData` migration, `ReadPathTests` guard for `ThreadActivityReader`, and `ThreadEraser`/`SweepDeletedThreadHandler` cleanup.
- [x] **M-S3 (PR #461):** `TurnWriter.WriteUnderLockAsync` patches `Reasoning`, `ReasoningItems`, and `ReasoningSource` off `TurnStepRecord` once a turn settles (same-turn replay stays intact).
- [ ] **M-S4 (P2):** Chat event streams grow without bound; `ThreadCompacted` shortens prompts only. **Next step:** evaluate linked continuation threads + `UseArchivedStreamPartitioning` after `M-S1` and `M-S2` land.
- [x] **M-S5 (PR #472):** Replaced periodic `TurnLeaseExtended` stream heartbeats in `RunExternalAgentTurnHandler` and `RunA2aAgentTurnHandler` with an in-place `TurnLeaseRecord` document (indexed by `ThreadId` and `UpdatedAt`, version-checked via `.UseOptimisticConcurrency(true)` with a 2-attempt pipelined `TurnLease.HeartbeatAsync` retry), read without N+1 across `CheckTurnHandler`, `ThreadClaim`, and `ListRunningTurnsEndpoint`, and deleted on turn settlement (`TurnWriter`), thread erasure (`ThreadEraser` / `SweepDeletedThreadHandler`), and daily retention sweeps (`SweepExpiredRecordsHandler`, 1-day `TurnLeaseRetention`). Retained `TurnLeaseExtended` for historical stream projection replay and kept discrete per-call `ToolCallLeaseExtended` interactive elicitation extensions on `McpTurnLeaseExtender`.
- [x] **M-S6 (PR #461):** Added daily `SweepExpiredRecords` (`03:40 UTC`) pruning `Delivery` (30d), expired `ChannelApprovalAction`, decided `EgressApprovalRequest` (90d), temporary `WorkspaceEgressGrant` (1d past expiry), finished `BackgroundProcessWatch` (7d), and used/expired `Invite`, `ChannelLinkCode`, and `EmailVerificationToken` (30d).
- [x] **M-S7 (this PR):** Added `ProviderCallDailyRollup` (registered with `.UseOptimisticConcurrency(true)`, indexed by `OrgId` and `DayStartUtc`, and listed in `PersonDataCatalog` under `KeepAuditOrUsage`) and daily `RollupProviderCalls` (`meshstead.lifecycle.rollup-provider-calls.v1`, `03:42 UTC`) rolling up `ProviderCallRecord` and `BackgroundProviderCallRecord` rows strictly older than 90 UTC days in bounded `2,000`-row transactions (re-queuing until drained) and merging rollups seamlessly into `GET /api/admin/usage` and `GET /api/admin/cost-summary`; added configurable per-org audit retention (`Organization.AuditRetentionDays`, default `0` = keep indefinitely, max `3,650`, managed via `PUT /api/admin/org/audit-retention` with `OrgAuditKind.AuditRetentionUpdated` and `AuditRetentionCard.vue`), enforced across `OrgAudit`, `RoomAudit`, `AgentAudit`, and `DestinationAudit` (indexed on `At`) in `SweepExpiredRecordsHandler`.
- [x] **M-S8 (PR #461):** Added indexed `Guid? ThreadId` to `ToolRun` and `Artifact` (populated at every thread/subagent write site) and updated `ThreadEraser` / `SweepDeletedThreadHandler` to issue single-statement `ThreadId` deletes with a legacy `ThreadId == null` fallback.
- [x] **M-S9 (this PR):** Added trailing optional `OrgId` and `PersonId` fields to `TurnStepDecided` and `PersonId` to `ThreadCompacted` across `DecideNextHandler`, `CompactThreadHandler`, `RunA2aAgentTurnHandler`, and `RunExternalAgentTurnHandler`, updating `ProviderCallRecordProjection` to project directly from event payloads with zero `ConversationThread`/`TurnRecord` loads while preserving fallback resolution for historical pre-M-S9 events.
- [ ] **M-S10 (P3):** No admin visibility into Postgres table sizes or documented autovacuum guidance. **Next step:** display table sizes on admin status and document tested autovacuum settings for churn-heavy tables.
- [x] **M-S11 (PR #472):** Batched `Person` and `AgentDefinition` queries in `AuthorNames.LoadAsync` and moved `IOrgSnapshotSource.GetAsync`, `AuthorNames.LoadAsync`, `AccessibleRoomAgentsAsync`, `ExternalMemoryConfig`, and `MemoryQueryScrubber.ScrubAsync` (`IKnownSecrets`) ahead of `FetchForExclusiveWriting<ConversationThread>` across `ThreadPosting`, `MessageReactionsEndpoints`, `MemoryToolset`, and `MemoryStore`, while preserving under-lock draft `ChatAttachment` claim and `MessageRecord`/room-membership/off-record checks and adding fail-closed under-lock live checks (`Person` `DisabledAt`/`Role`/`OrgId` and cross-room `Scope.Room` membership in `MessageReactionsEndpoints`, live `Person`/`OrgGroup`/`Room` checks in `MemoryStore`, and `IsAudienceStillEligibleForLearnedAsync` replacing the second `snapshots.GetAsync` in `MemoryForgetTool`).
- [ ] **M-S12 (P3):** `WorkCard` embeds up to 200 comments and 500 audit entries (`WorkCard.cs:85-87,117-118`). **Next step:** move comments to a separate document when boards next change.

---

## 5. Deletion Management (`D1`-`D12`)

- [x] **D1 Step 1 (PR #460):** `DeactivatePersonEndpoint` now removes `PushDevice`, personal `Connection`, `McpOAuthToken`, personal `MailCalAccount`, and `UserSecret` records while keeping `ChannelAccount` so deactivated users are still refused on external channels.
- [x] **D1 Step 2 (P1, this PR):** Added durable `ErasePerson` (`meshstead.person.erase.v1`) and `EraseIdentityUser` (`meshstead.person.erase-identity.v1`) workflows behind `POST /api/admin/people/{personId}/erase` (`202 Accepted`), tracking progress and `ErasedRoomIds` in `PersonErasure` and classifying every person-keyed Marten document in `PersonDataCatalog` (enforced by `IdiomGuardTests.person_eraser_covers_every_person_keyed_document`, reusable by `D12`), retiring private and all-erased direct room threads under `FetchForExclusiveWriting<ConversationThread>`, cascading durable external memory (deferring `BankMappings` cleanup to the delayed sweep pass), personal workspace, app bundle, knowledge clone, board saga, personal device, and ASP.NET Identity user/passkey deletions while preserving org-wide `LanBridge`/`WorkspaceHost` devices and shared-room `WorkspaceBinding` rows and scrubbing shared board/card and tombstone display names to `"Deleted user"`, enforcing `ErasedAt` refusal guards across auth, recovery, admin, and channels, adding two-step permanent erasure to `PeoplePage.vue`, and documenting the instance-destroy procedure for full organization erasure. *Remaining / out of scope:* (a) point-in-time `pg_dump`, key-ring, artifact, and workspace backup archives (`deploy/backup.sh`, `deploy/backup-workspaces.sh`) retain pre-erasure snapshots until backup retention expires; (b) shared-room message text and shared attachments stay verbatim (speaker resolves dynamically to `"Deleted user"`), and surviving direct rooms with remaining active members are kept archived; (c) `person:<id>` scoped `MessageRecord`, `TurnStepRecord`, and `ChatAttachment` rows inside surviving shared threads are not cross-stream redacted (`person:<id>` `ChatArtifact` blobs and projections are deleted); (d) opaque `Guid` references remain in `OrgAudit`, `RoomAudit`, `AgentAudit`, `DestinationAudit`, `PersonErasure`, and `ProviderCallRecord`; (e) already-sent push, channel, and email deliveries and external channel platform history remain outside Meshstead; (f) upstream identity-provider accounts and unrevoked upstream OAuth grants (`D8`) and host/container logs are not modified.
- [x] **D2 (PR #470):** Added Marten 9.59 event data masking rules for `MessagePosted` (preserving `Attachments` and structural metadata) and `MessageEdited`, partitioned durable `RedactMessage` (`meshstead.chat.redact-message.v1`) cascaded on both `DeleteMessage` and `EditMessage` to mask deleted or superseded edited message text in `mt_events`, synchronous + durable `Delivery` row deletion on message delete, `Delivery.Body` preview scrubbing on message edit, and a composite `(ThreadId, MessageId)` index on `Delivery`. *Remaining / out of scope:* on deleted messages, masked `MessagePosted` retains non-`Text` metadata (`Attachments`, `Fallback`, `RoutingNote`, `ProcessPost` command summary, `SubagentPost` task summary) so the global per-type mask rule keeps edit rebuilds intact; downstream copies (`ThreadSummaryRecord.Text`, `ProviderCallRecord`/turn-step payloads under `M-S7`, external memory, and already-sent push/channel/email deliveries) are not redacted by `RedactMessage`.
- [x] **D3 (PR #460):** Completed `ThreadEraser` and `SweepDeletedThreadHandler` for all 7 missing thread-scoped documents plus `ChannelTopicLink.ActiveThreadId` patch, guarded by `IdiomGuardTests.thread_eraser_covers_every_thread_keyed_document`.
- [x] **D4 (PR #469):** Added `IExternalMemoryProvider.ForgetAsync`, deterministic `ExternalMemoryDocumentId` (`document_id`) on Hindsight retain calls, durable `ForgetExternalMemory` (`meshstead.memory.forget-external.v1`) with retry schedule, cascades from `DeleteMyMemory`, `ForgetLearned`, `memory_forget`, `DeleteThreadHandler`, and `DeleteRoomHandler` (whole-bank delete restricted to unmapped room banks), optional MCP `McpForgetTool`/`McpForgetIdArg`, and admin/user disclosures when deletion is unsupported.
- [x] **D5 (PR #463):** Switched `BroadcastMessageDeletedHandler`, `DeleteAttachmentEndpoint`, and `DeleteAppFileEndpoint` to cascade durable blob deletion messages (`DeleteAttachmentBlob`, `DeleteAppFileBlob`), and added shared `IOException`/`UnauthorizedAccessException` retry schedules to `DeleteAppBundlesHandler`, `DeleteAppFileBlobHandler`, and `DeleteAttachmentBlobHandler`.
- [x] **D6 (PR #460):** Added durable `DeleteKnowledgeClone` with I/O retry and read-only git object cleanup, and scrubbed deleted collection IDs from `AgentDefinition.KnowledgeCollectionIds`.
- [x] **D7 (PR #460):** Extracted `McpServerDeletion.StageAsync` so both HTTP and admin-tool MCP deletes strip `mcp_{slug}_*` tools and cascade durable `RemoveWorkspace`.
- [ ] **D8 (P2):** Disconnecting service connections, MCP OAuth tokens, and Google mail accounts does not revoke upstream grants (`ConnectionStore.cs`, `McpOAuthTokenStore.cs`, `MailCalAccountStore.cs`). **Next step:** cascade durable upstream revocation where supported, or link to the provider's connected-apps page.
- [x] **D9 (PR #460):** `DeleteRoomHandler` cleans `RoomNotificationPref`, `WorkspaceBinding`, `ChannelTopicLink`, `WorkspaceEgressGrant`, `MeshsteadApp.SourceRoomId`, and room/workflow `WorkBoard` references; `DeleteGroupEndpoint` scrubs `MeshsteadApp.GroupIds`, `KnowledgeCollection.GroupIds`, and `WorkBoard.GroupId`.
- [x] **D10 (PR #474):** Added sandbox protocol 12 (`GET /v1/workspaces` scanning `MachineBackend.Workspaces.KeysAsync` and both `w/` and `c/` in `ContainerSandboxRunner`, returning 503 when `BackendKind.None`, and treating 404 from older sandboxes as unsupported/no-op), `WorkspaceKey.TryParseMcp`, optimistic-concurrency `OrphanedWorkspaceRecord` (no FK columns; self-prunes when gone), and daily `ReconcileOrphanedWorkspaces` (`meshstead.lifecycle.reconcile-orphaned-workspaces.v1`, `03:50 UTC`) comparing managed-sandbox keys against live rooms (`DeletingAt == null`), live people (`ErasedAt == null`, preserving deactivated and archived-agent people), stdio `McpServer` rows, and `WorkspaceBinding` rows (defense-in-depth against routing `RemoveWorkspace` to personal nodes or SSH hosts), queueing `RemoveWorkspace` only after a persistent 48h grace period with a 25h requeue cooldown.
- [x] **D11 (PR #463):** Closed all four smaller deletion gaps: `DeleteCardEndpoint` cascades `CardDeleted` to complete `CardWorkflowSaga`; `DeleteAgent` clears `A2a.SecretBlobId` before storing; `DeactivatePerson` checks and logs `UpdateSecurityStampAsync` failures; `AppSqliteService.ExecAsync` re-checks app existence inside the per-app gate.
- [ ] **D12 (P2):** Add a single "Download my data" personal export reusing existing zip streaming, driven from the same list of person-owned documents as `ErasePerson`.

---

## 6. Product & Industry Gaps (`G1`-`G12`)

- [ ] **G1:** Regenerate, resend-from-edit, and conversation branching.
- [ ] **G2:** Optional hard spend caps (current caps alert only).
- [ ] **G3:** Supported backup script path for the default quickstart install.
- [ ] **G4:** Chat import from other products (e.g. ChatGPT export).
- [ ] **G5:** Optional TOTP second factor for password accounts.
- [ ] **G6:** Per-person pinning, folders, or tags for rooms and threads.
- [ ] **G7:** Expiring, revocable read-only share links (off by default, admin-controlled).
- [ ] **G8:** Side-by-side model comparison view (run one prompt across two agents).
- [ ] **G9:** Optional per-room chat retention policy ("delete after N days").
- [ ] **G10:** Member self-service usage view (monthly spend vs personal cap).
- [ ] **G11:** Local model management UI (pull/remove Ollama models with progress).
- [ ] **G12:** SCIM or LDAP provisioning (after `S14`).
