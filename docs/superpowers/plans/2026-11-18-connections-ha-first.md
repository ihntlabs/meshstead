# Connections, Home Assistant First: Implementation Plan ("connect my Home Assistant; say something funny on the speaker")

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use
> checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer
> brief for a task that touches Wolverine, Marten or Wolverine.HTTP code (T2, T4, T5, T7, D1, R12, N1), and Block 2 into every review
> prompt for those tasks. Every brief also carries the guardrail test (below) and: "If this brief disagrees with the code, or a test it
> asks for could not fail on its bug, stop and report; don't work around it."

**Revision 2**, read on `origin/dev` **2d1d174** (2026-11-17; `832da3b` since adds only the remove-guests plan). Docs only: nothing
was built or run for this plan. Revision 2 applies three sets of facts from Jeff (relayed by the coordinator): (1) his Home
Assistant is on his LAN, so internal destinations are part of the first milestone; (2) the plugin **and** a starter skill, each
for its own job; (3) Hermes's Home Assistant plugin: our tool names follow it, and its two floors (blocked code-running domains,
an entity allow/deny list) join ours.

**Why (Jeff, 2026-11-17):** "I asked Hermes (Jules) if she could 'Connect to my google home speak and say something funny.' She has
HomeAssistant access so... in about a minute, she did. That's the beauty of the product." Meshstead must do that.

**Goal:** In his private chat, an admin says "Connect my Home Assistant", gets the existing secret card with an Address field and a
masked token field, pastes a long-lived access token, taps Connect, and then "say something funny on the kitchen speaker" makes the
speaker talk, with no card. The token never reaches the model, the transcript, the logs, the traces, the workspace or the backups.
The core reaches exactly the recorded `host:port` on the LAN and nothing else private. Fastmail follows on the same core.

**Architecture:**
- **The connections core of release 1, reordered.** `SecretBlob` + key file (Task 1), `Connection` + store (2a), the plugin seam
  (2b), the speaker's own connection through the guard (3), the secret card (4), scrubbing and the paste check (6), My connections
  and the card on the web (5): as planned in `2026-11-16-connections-release-1.md`, with the deltas in each task below. Those task
  bodies are the brief; this plan's deltas win where they differ.
- **A connection is bound to recorded origins** (scheme, host, port), not hosts. A kind either has catalog hosts (Fastmail) or asks
  for an address (Home Assistant: `AddressLabel`, `AddressHelp`). The credential goes only to a recorded origin. `https` is
  required, except for an origin that is an internal destination.
- **Internal destinations: one org list of exact `host:port` entries** for which the private-address refusal is lifted, each with
  the addresses it resolved to when it was allowed. In this plan an entry is written only by the connect card, in the same commit as
  the connection, by an admin (Jeff's install: one tap), with one audit row. The fixed floor still refuses loopback, link-local,
  metadata, the compose subnets and Meshstead's own ports on its host, for listed entries too.
- **One transport.** The singleton connection handler's `ConnectCallback` reads the request's approved destination (set by the
  signing handler, only for an origin `ConnectionAccess` found listed) and lets exactly that `host:port` through the private-address
  check, never through the floor. Connections are not reused, so every request's connect is checked.
- **The Home Assistant plugin** (`Meshstead.Plugins.HomeAssistant`, references only `Meshstead.Abstractions`, the first in-box
  plugin, in the shape release-1 gives mail; no loader or settings page yet, but loader-ready: everything it brings is in its
  `IMeshsteadPlugin`): connection kind `home_assistant` (base URL + long-lived access token) and four tools named as Hermes
  names them, `ha_list_entities`, `ha_get_state`, `ha_list_services`, `ha_call_service`, over HA's REST API. It holds what only
  code can: the token handling (through the core), and three deterministic guards. (a) **Blocked domains** that run code on the
  HA host or make requests it chooses are refused outright. (b) A per-connection **entity allow/deny list**, a plain setting
  the owner edits on My connections (deny `lock.*` and locks are out of reach). (c) **Sensitive** calls (locks, alarms, garage
  and door covers) ask on the existing card the first time, and "Always allow" quiets them. Everything else runs with no card.
- **The starter skill `home-assistant`** (know-how in markdown, no code, never a secret): how to find a speaker and make it talk
  (`tts.speak` with a TTS entity and a `media_player`), how to discover what the house has, and a section the agent fills in
  with the house's own entity names as it learns them. It ships in the image as a bundled skill (skills plan Task 12's loader,
  built here as K1), and the agent's refinements fork it into the conversation's room, as any bundled skill.
- **Job runs may use connections**: a turn initiated by the owner's own job (in the owner's private room, owner as its whole
  audience) passes the connection rule, as a person's turn does.

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59, Wolverine.HTTP, `System.Security.Cryptography.AesGcm`, `HttpClient` +
`System.Text.Json`, xunit.v3 + Shouldly + Alba + Testcontainers (Bobcat specs per docs/testing.md once it lands), Vue 3 + Vitest.
**No new NuGet or npm package** (Bobcat's packages arrive with the Bobcat adoption, not here).

**Sources (binding first):**
- `docs/superpowers/specs/2026-11-15-connections-simplification.md` (binding: the permission model is the existing approval card; the
  six floors).
- `docs/superpowers/plans/2026-11-16-connections-release-1.md` ("release-1"), merged as a document and unbuilt.
- `.superpowers/sdd/reach-audit/audit.md` ("audit"), §10, §11 and "Home Assistant path".
- **Hermes's Home Assistant plugin** (`https://hermes-agent.nousresearch.com/docs/plugins/homeassistant`, read 2026-11-17): tools
  `ha_list_entities` (`domain`, `area`, `name`, `entity_ids`, `max`), `ha_get_state`, `ha_list_services`, `ha_call_service`
  (domain, service, `entity_id`, `data`; names `^[a-z][a-z0-9_]*$`); `HASS_TOKEN`, `HASS_URL`; a blocklist of `shell_command`,
  `command_line`, `python_script`, `pyscript`, `hassio`, `rest_command` ("Home Assistant has no service-level access control, so
  this blocklist is the only guard"); `HASS_ENTITY_ALLOWLIST` / `HASS_ENTITY_DENYLIST` (deny wins; area, device, floor and label
  targets and `entity_id: all` refused when a list is set; a call naming no entity refused except `notify.*` and
  `persistent_notification.*`). **The page has no lock-specific default** (`lock.*` appears only as an example denylist value);
  Jeff's Hermes VM was unreachable, so his actual Hermes config is not verified.
- **Home Assistant's MCP server** (`https://www.home-assistant.io/integrations/mcp_server/`, read 2026-11-17): main URL `/api/mcp`
  (and per-set URLs such as `/api/mcp/assist`); OAuth 2.0 with PKCE; the "Device control" set reaches only the entities exposed
  to voice assistants. The current page mentions neither a long-lived token nor the older `/mcp_server/sse` path (not verified).
- `docs/superpowers/specs/2026-11-16-sandbox-egress-design.md` ("egress") and `docs/superpowers/plans/2026-11-18-egress-e1.md`
  ("E1"), for the connector floor only.
- The connector floor itself: E1 Task 1, **on local branch `feat/egress-1` (6471c3f), reviewed once, not merged, no PR**:
  `GuardFloor.cs`, and `GuardedConnector(resolver, allowHosts, dial, GuardFloor floor, bool ipv4Only)`.
- Project memory: `feedback-web-access-not-paranoid` (the guardrail test and the BOUNDARY paragraph), `feedback-avoid-overengineering`,
  `feedback-human-is-accountable`, `project-agents-need-real-reach`, `project-memory-adapter-shape`, `feedback-idiomatic-before-iterating`.

**Jeff's working rule: "Guardrails are fine. Handicapping is not."** (2026-11-17.) **The guardrail test that applies it (every
brief and every review):** (1) can the owner recover from the worst case (undo, backups, audit trail)? If
yes, do not gate it; log at most. (2) Does the harm land on another person or a secret? If yes, a deterministic, invisible floor is
justified. A gate failing both is a handicap: drop it or make it a default-open dial. Reviewers also flag gates that do nothing.
Privacy scoping and tags between people stay, whatever this test says about friction (BOUNDARY).

## Decided (taken before this plan; not re-litigated; cited as "Taken n")

1. **Home Assistant first, Fastmail second**, on the same core. The Fastmail kind, its token shape and the mail tools (release-1 2b's
   Fastmail half, 7, 8) move to Milestone F.
2. **Internal destinations** (audit §11): one org list of exact `host:port`; authorized by the existing approval card ("ask and
   done"): the connect card in this plan, `ask_to_reach` later; an admin's tap; one audit row; **no passkey step-up, no
   acknowledgement**. An Org-target card is approved by an admin only (today `ApprovalAuthority.cs:63-66` lets the asker approve).
   Never listable: loopback, link-local, metadata addresses, the compose subnets, and Meshstead's own ports on its host
   (`Meshstead:Egress:OwnPorts`, written by the installer, plus 22). It replaces the file-only `web_fetch` `AllowHosts` (Milestone D).
3. **A connection's client is bound to recorded origins.** `http` is allowed only for an internal destination; credentials go only
   to the recorded origin; the connect card adds the destination when the origin is internal.
4. **The Home Assistant plugin:** kind with base URL + long-lived access token (masked field on the `ask_for_secret` card); tools
   ~~`ha_states`, `ha_services`, `ha_call_service`~~ (revision 2: the Hermes names, Taken 9); no card for ordinary services; a card on the first use of each sensitive domain,
   quieted by "Always allow"; an owner's own job runs may use it.
5. **The platform-prompt line** "Plugins and scheduled tasks don't exist yet…" (`PlatformPrompt.cs:130` on 2d1d174) is fixed by a
   separate small change already under way. This plan depends on it landing before the milestone deploy; it does not edit it.
6. **Floors that stay:** secrets never in queries, URLs, logs or transcripts; tokens never in the workspace environment or the
   model's context; held secrets scrubbed from arguments, results and model inputs; privacy and tag scoping between people.
7. **Jeff's Home Assistant is on his LAN** (a private address such as `10.0.0.x:8123`). Internal destinations (D1) are on the
   first milestone's critical path, not droppable.
8. **Plugin and skill, both** (Jeff): the plugin is the connection kind, the typed tools, the host-side token handling and the
   deterministic guards; the skill is know-how the agent writes and refines. A bundled starter skill ships with the plugin.
9. **Hermes alignment:** the tool names `ha_list_entities`, `ha_get_state`, `ha_list_services`, `ha_call_service`, and Hermes's two
   floors (blocked domains; entity allow/deny list) beside our first-use card.
10. **HA's MCP server is later**, and this plan must not box it out (see "Later tasks").

## Decided in this plan (defaults; the owner can override)

1. **Sensitive calls ask once** (a card on first use, "Always allow" per domain; revision 2). A call is sensitive when it would act
   on a lock, an alarm panel, or a garage, door or gate cover:
   - its service domain is `lock` or `alarm_control_panel`; or any entity it names is in one of those domains (so
     `homeassistant.turn_off` on `lock.front` asks too, keyed `lock`);
   - its service domain is `cover`, or it names a `cover.*` entity, and any named cover's `device_class` (read with one state
     read before the card) is `garage`, `door` or `gate`, or the class can't be read, or the call names no entity (an area
     target): keyed `cover`. Blinds and shades run with no card;
   - plan defaults Jeff can drop: `valve` (a water main is physical) and `homeassistant.stop` / `homeassistant.restart` (the HA
     server stays down until someone restarts it).

   Everything else (lights, media players, `tts`, notify, climate, scripts, scenes) runs with no card. *Why:* physical or hard
   to undo, so "ask once"; the rest the owner can recover from (guardrail test 1). *Accepted gap:* a script, scene or automation
   can reach a lock indirectly; the card is a seatbelt against accidents, not an adversary boundary. The entity deny list
   (Decided 10) is the owner's hard "never".
2. **An entry pins the addresses its host resolved to when it was allowed** (egress §2: "a listed name must resolve only to the
   addresses recorded at approval"). A literal IP pins itself. A name whose answer changes is refused until reconnected. The audit
   (§11) proposed re-resolving to any private address; the spec's pin is kept because it is already written and stricter for a
   secret's destination. The card's help says to use the IP address.
3. **No address prefill.** The person types the address on the card; `ask_for_secret` takes no address argument, so injected text
   can't pre-fill where a token goes.
4. **The audit row is its own small record, `DestinationAudit`**, because `OrgAudit`'s rule (`OrgAudit.cs:13-16`) says a kind that
   needs other ids (here, which host and port) gets its own record.
5. **Two admins connecting one new address at once:** the unique index on (org, host, port) makes one lose; the route answers 409
   and the card stays, as release-1's `ConnectionRaceException` does.
6. **`OwnPorts` unset fails closed:** the host machine is then not listable at any port, and when `HostAddresses` is also unset, a
   port in the default own-port set (the published web port, 8091, and 22) is refused on every private address.
7. **`ha_list_entities` and `ha_get_state` bring outside content** (`BringsOutsideContent: true`): media titles, calendar text and
   weather come from outside the org. `ha_list_services` and `ha_call_service` (whose answer is entity ids and states only) do not.
8. **The connection transport does not pool connections** (`PooledConnectionLifetime = TimeSpan.Zero`; T4 verifies it stops reuse, or
   sends `Connection: close`). HA calls are few, and a reused socket would skip the per-request destination check.
9. **Blocked domains: refused outright, no card, every time** (a deterministic floor that costs the owner nothing in chat; Hermes's
   list plus two of this plan's). Each runs code on the HA host, makes a request whose target the call can shape, or bypasses the
   entity list:
   - `shell_command` (shell commands on the HA host), `command_line` (commands behind sensors and switches), `python_script`
     (Python on the HA host), `pyscript` (the custom scripting integration), `hassio` (add-on control, add-on stdin, host
     shutdown and reboot), `rest_command` (HTTP requests from the HA server: its URL and payload are templates that call data
     can fill, an SSRF path into the LAN; HA's `rest_command` page, read 2026-11-17): Hermes's six;
   - `downloader` (`downloader.download_file` fetches a URL onto the HA host) and `conversation` (`conversation.process` hands a
     sentence to Assist, which acts on entities by name and so steps around the entity list and the first-use card): this plan's
     additions, from HA's integration pages. *Cost:* the agent can't restart add-ons, run Assist sentences or download files
     through HA; it has direct tools for what Assist does.
   - The refusal is a fixed sentence (Copy). The list is a constant in the plugin, pinned by a test.
10. **The entity allow/deny list is a per-connection setting**, plain lists the owner edits on My connections (no card, no audit:
    it only narrows). Empty means unrestricted. A pattern is an exact entity id or a glob with `*` (`lock.*`, `*garage*`). **Deny
    wins**; with an allow list, nothing outside it is listed, read or called. When either list is set (Hermes's rule): every
    entity a call names is checked (`entity_id`, `data.entity_id`, `data.target.entity_id`, any `*_entity_id` or `*_entity_ids`
    key, `entities`, `snapshot_entities`); an `area_id`, `device_id`, `floor_id` or `label_id` target, and `entity_id: all`, are
    refused (HA resolves them server-side, so they can't be checked); a call that names no entity is refused, except `notify.*`
    and `persistent_notification.*`; `script.<name>` is checked as the entity `script.<name>`. `ha_list_entities` hides denied
    entities; `ha_get_state` refuses them. The kind declares the setting; the core stores it on the `Connection` and hands it to
    the plugin, so the core still knows nothing of Home Assistant.
11. **The starter skill ships through skills plan Task 12's bundled loader (the stopgap), not the skills catalog.** Task 12 is not on
    `origin/dev` (only `IBundledSkills` and `NoBundledSkills`, registered at `Program.cs:111`, exist). K1 builds it as that task
    describes, adds `skills/bundled/home-assistant/SKILL.md`, flips `the_shipped_folder_is_empty` to "the shipped folder holds exactly
    `home-assistant`", and restores the write path's bundled branch (skills plan Ruling 31: "the plan that ships the first bundled
    skill restores the write's bundled branch"), so the agent's edits fork the skill into the room. *Cost:* one Sonnet task of about
    half a day plus an Opus review, beside the critical path. The catalog (skills design's first follow-on) is larger: a source,
    an index, install and update; it is not needed to ship one skill. When a plugin loader exists, the folder moves into the
    plugin and the plugin declares it.

## Global Constraints

- **Branches.** Each task: a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged, branch
  `feat/ha-<task>` (for example `feat/ha-t4`), PR to `dev`. Merge-base must be `origin/dev`: never stack branches. Never push `dev`
  or `main`, never merge, never deploy. Deploys are Jeff's, after the milestone's reviews, with the backup and rollback routine.
- **Tests first, with named mutation proofs.** Write the spec, watch it fail for the stated reason, implement, watch it pass; then
  apply each named mutation, see its spec go red while its control stays green, restore, and list each in the PR. Rows marked
  **(S)** guard a floor (secrets, other people, the network floor) and get a full proof; others are sampled
  (`feedback-risk-based-mutation-proofs`). **A test that cannot fail on the bug it is named for is a finding, not a nit.**
- **Test convention: Bobcat specs.** The Bobcat adoption (branch `chore/bobcat-adoption`, not yet on `origin/dev` at 2d1d174) will land
  `docs/testing.md`. When a task's branch is cut:
  - **If `docs/testing.md` is on `origin/dev`:** new behaviour tests are Bobcat specs in its convention: a `[BobcatFeature]` class on the
    project's spec base (`WolverineHttpSpec`/`WolverineSpec` over the existing fixture), steps Given (seeded org, room, connection,
    destination) / When (the real endpoint through Alba, or a turn through the real handlers with `FakeChatClient`) / Then (status,
    stored documents, what the fake HA server received). Theories become `[BobcatTheory]` rows.
  - **If it is not:** xUnit v3 + Alba tests on the existing fixture, each body in Given/When/Then order with those three comments,
    named as below; they are ported when `docs/testing.md` lands (not a blocker).
  - Pure functions (`Origin.TryParse`, `Reach.Classify`, `GuardFloor`, `SecretBox`, the card text) stay plain xUnit theories in
    `Meshstead.Core.Tests` or `Meshstead.Web.Tests` as release-1 places them.
  - The mutation-proof rule applies to both forms unchanged.
- **Where tests run (foreground only; check `ps` before starting a run).** `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`;
  `$R <wt> tests/Meshstead.Web.Tests --filter-class "*Name*"`, likewise `Meshstead.Core.Tests`; `cd <wt>/web && pnpm test && pnpm
  typecheck` (T7, N1); `bash tests/deploy/keys_test.sh` (T1). The full suite of each touched project before every commit.
- **Codegen after any task that adds or changes an endpoint or handler** (T5, T7, N1, R12): on a scratch copy, as E1's Global
  Constraints give it (`dotnet run -- codegen write && dotnet run -- codegen test`, both exit 0); read the generated file of each touched
  chain.
- **Wolverine idiom (the gate supersedes release-1's "returning `IResult` first").** One endpoint per file; `[NotBody] Person caller`;
  refusals as `ProblemDetails` from `LoadAsync`/`Validate`; `[Entity]` for load-by-id; `[EmptyResponse]` with side effects returned
  (`IStorageAction<T>`, `IMartenOp`); **no `IResult`**. The secret route reads its body raw from `HttpRequest` (release-1 Task 4) and
  says so with `// Idiom deviation:`. Skills to read first: `wolverine-http-fundamentals`, `wolverine-handlers-declarative-persistence`,
  `wolverine-http-return-types`, `wolverine-handlers-railway-programming`, `marten-advanced-indexes-and-query-optimization` (unique
  index), `wolverine-testing-integration-marten`, `critterstack-sdd-bobcat-authoring`.
- **Module rules** (release-1's, extended): `Meshstead.Plugins.HomeAssistant` references only `Meshstead.Abstractions`, has no
  `PackageReference`, and constructs no `HttpClient`, `HttpClientHandler`, `SocketsHttpHandler` or `Socket`. Only `Meshstead.Web`
  (composition root) references it. No `src/**/*.cs` outside `src/Meshstead.Plugins.HomeAssistant/` matches `(?i)home.?assistant|\bhass(io)?\b`.
  Only `ConnectionStore` reads `SecretBlob` or `Connection`; only `InternalDestinations` and the two admin network endpoints read
  `InternalDestination` (`ReadPathTests`, `ToolsModuleTests.OwnDocuments`).
- **Logs, spans, ProblemDetails and messages hold ids, kinds and counts**, never a secret. An origin (scheme, host, port) is
  configuration, not a secret: it may appear on `Connection`, `InternalDestination`, `DestinationAudit`, the card, My connections,
  Admin → Network and tool results; never in a log line with a token. No `[Audit]` member on anything new.
- **Wire compatibility.** `ExecuteTool` gains only the trailing `string? CardStandingKey = null` (R12; same `[MessageIdentity]`). No new
  message type. New stored enum `DestinationAuditKind { Allowed, Removed }`, members only appended. `MessageNameTests` unchanged.
- **Pinned counts, relative to what `origin/dev` pins when each branch is cut** (88 routes in `WireSurfaceTests.cs:135` and 55 in
  `NotBodyTests.EndpointCount`, `NotBodyTests.cs:109`, at 2d1d174):
  - routes: T5 **+1** (`POST …/approvals/{turnId}/{callId}/secret`), T7 **+3** (`GET /api/me/connections`,
    `DELETE /api/me/connections/{connectionId}`, `PUT /api/me/connections/{connectionId}/settings`), N1 **+2**
    (`GET /api/admin/network`, `DELETE /api/admin/network/{destinationId}`): **+6**, so 94 if nothing else lands first;
  - endpoints with a `LoadAsync`: T5 **+1** (`SubmitSecret`), T7 **+2** (`RemoveConnection` and `PutConnectionSettings`, which may
    only read `Connection` through `ConnectionStore`), N1 **+0** (`[Entity]` and a query): **+3**, so 58;
  - K1 adds no route.
  - every new route gets its rows in `WireSurfaceTests`, `EndpointAuthorizationTests` and `CallerMiddlewareTests`.
- **Copy** is verbatim from the Copy table; a task may not invent a sentence without adding it there. Neutral words (org, room,
  person, admin, owner), never "household", no personal names in code, tests or copy.
- **Hindsight** was not searched for this plan (its tools were not available in the session). Each implementer calls
  `hindsight_search_knowledge_pages` before writing tests, per the standing rule.

## Implementer routing and reviews

| Task | Implements | Review |
|---|---|---|
| T1 Key and box | Opus | **Opus deep** (crypto, secrets at rest) |
| T2 Contract, documents, store | Sonnet, thinking high | **Opus deep** (the store of secrets) |
| T3 Plugin seam and HA kind | Sonnet, thinking high | Opus |
| D1 Internal destinations | Opus | **Opus deep** (egress floor, approval authority) |
| R12 An approval binds its card's key | Opus | **Opus deep** (approval path) |
| T4 Speaker's own connection through the guard | Opus | **Opus deep** (egress, credential binding) |
| T5 Secret card server, address, destination | Opus | **Opus deep** (secret route, destination grant, authority) |
| T6 Scrubbing and the paste check | Sonnet, thinking high | **Opus deep** (secrets) |
| T7 Web: secret card with address, My connections | Sonnet | **Opus deep, scoped to `SecretCard.vue`'s value handling**; Opus for the rest |
| H1 HA tools | Sonnet, thinking high | Opus (re-runs the sensitive-card and binding mutations) |
| N1 Admin → Network | Sonnet (web half a Pi candidate) | Opus |
| K1 Bundled loader and the starter skill | Sonnet | Opus (the write path's bundled branch; the skill text read for secrets and for prompt it shouldn't carry) |

Every review re-runs the task's named mutations and has a "what can be deleted" pass. Deep reviews read the diff against the floors
and re-run every **(S)** row. Green CI is not review (there is no CI; tests run on APPSVR2).

## Dependencies and parallel streams

```
task   needs                     can start
T1     -                         now
R12    -                         now
P0     (E1 Task 1, reviewed)     merge now
D1     P0                        after P0
T2     T1                        after T1
T3     T2                        after T2
T6     T2                        after T2   (beside T3, T4, T5)
T4     T2, D1                    after T2 and D1
T5     T3, T4, D1                after T4
H1     T3, T4, R12               after T4   (beside T5, T7)
T7     T5                        after T5
N1     D1                        after D1   (beside everything after it)
K1     -                         now        (bundled loader, write branch, starter skill; beside everything)
Milestone H: T1-T7, D1, R12, H1, K1 (N1 recommended), P1 deployed  -> live check (H1 Step 6)
Critical path: T1 -> T2 -> T4 -> T5 -> T7, with P0 -> D1 finishing before T4.
```

- **Stream A (critical path):** T1 → T2 → T4 → T5 → T7. T3 needs T2 and must merge before T5 (the card needs a registered address kind).
- **Stream B (starts now, beside T1):** P0's merge, then D1; then N1. D1 must merge before T4 starts.
- **Stream C (starts now):** R12. Small; touches the approval path only.
- **Stream D (after T2):** T6, beside T4 and T5. It must merge before the milestone deploy (the paste check and result scrub exist
  before a real token is connected: release-1 R7).
- **Stream E (after T4 and R12):** H1, beside T5 and T7.
- **Stream F (starts now):** K1. Its skill names the four tools this plan fixes, so it needs no code from H1.
- **Shared files** (merge in the order above; a parallel task rebases on the one that merged first):
  - `src/Meshstead.Tools/ToolsServices.cs`: T2 (store, `ConnectionSecrets`, `SecretKey`), T3 (`AddMeshsteadPlugin`), D1
    (`InternalDestinations`, floor options), T4 (`IConnectionAccess`, transport).
  - `src/Meshstead.Web/Program.cs`: T2 (`SecretBlob`, `Connection` schema), D1 (`InternalDestination` unique index, `DestinationAudit`),
    T3 (`AddMeshsteadPlugin(new HomeAssistantPlugin())`).
  - `src/Meshstead.Tools/ExecuteToolHandler.cs`: R12 (the key clause), T4 (`call.Context = ctx`), T6 (result scrub).
  - `src/Meshstead.Tools/BuiltIn/GuardFloor.cs`, `GuardedConnector.cs`: D1 (`OwnPorts`, `RefusesListed`), T4 (`ConnectListedAsync`).
  - `src/Meshstead.Core/Rooms/ApprovalAuthority.cs`: D1 only.
  - `src/Meshstead.Messages/ToolMessages.cs`, `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`: R12 only.
  - `src/Meshstead.Web/Chat/{ApprovalView,ListApprovals,HubTurnNotifier}.cs`: T5 only. `PostMessage.cs`: T6 only.
  - `deploy/compose.yaml`, `README.md`: T1 (key mount, "Connections and the secrets key"), D1 (`MESHSTEAD_OWN_PORTS`, its README line).
  - Route tables (`WireSurfaceTests`, `EndpointAuthorizationTests`, `CallerMiddlewareTests`, `NotBodyTests`): T5, T7, N1.
  - `tests/Meshstead.Web.Tests/Architecture/{LayoutTests,ArchitectureModel}.cs`, `Meshstead.slnx`, `Meshstead.Web.csproj`: T3 only.
  - `web/src/features/chat/{types.ts,components/Conversation.vue,components/ApprovalCard.vue}`, `web/src/app/{router.ts,settingsNav.ts}`:
    T7; `web/src/app/router.ts` and the admin nav: N1.

## Milestones and the earliest date

- **Milestone H: "speak on the Google Home via Home Assistant"** = P0, P1, T1, T2, T3, D1, R12, T4, T6, T5, T7, H1, K1 (N1 recommended)
  merged and deployed, then the live check (H1 Step 6).
  - **Earliest: 2026-11-22**, counting build and review only: five serial days on stream A (T1 on 11-18; T2 and T3 on 11-19; T4 on
    11-20; T5 on 11-21; T7 on 11-22), with D1, R12, T6, H1, K1 and N1 finishing beside them (H1 is larger in revision 2, with its three guards, and still
    fits beside T5 and T7), each task passing its review after at most one
    fix round, and P0 merging on 11-18. This matches the pace on `dev` (PRs #51 to #96 merged over 2026-11-16 and 11-17).
  - **Realistic: 2026-11-24**: deep reviews on T1, T4 and T5 have needed a second round before.
  - Not counted: Jeff's deploy, `keys.sh init`, making the HA token, and his waiting time.
  - Jeff's Home Assistant is on his LAN (Taken 7), so D1 and the destination halves of T4 and T5 stay in.
- **Milestone F: Fastmail** (after H): F1 (the Fastmail kind and its `fmu1-` shape), F2 (release-1 Task 7, reading), F3 (release-1
  Task 8, sending, and its live check). Release-1's Milestones A to C, renamed F-A to F-C.
- **Milestone D: internal destinations for `web_fetch`** (after H): D2, `ask_to_reach` and `web_fetch` on the list, `AllowHosts` removed.
  The workspace's use of the list is E2's (egress §3, amended below).

---

### P0 (prerequisite, not this plan's task): E1 Task 1, the connector floor

`feat/egress-1` (595f6d0, 6471c3f) adds `GuardFloor` and passes it to every `GuardedConnector`. It is reviewed once and has no PR. It
**must merge before D1**. Its deploy note stands: an `AllowHosts` entry pointing at the Meshstead host stops working (audit §11 (1));
check APPSVR2's `AllowHosts` first. `MESHSTEAD_HOST_ADDRESSES` must be set on APPSVR2 before Milestone H's deploy.

### P1 (prerequisite, separate): the platform-prompt line

The fix to "Plugins and scheduled tasks don't exist yet…" (`PlatformPrompt.cs:130`) is under way separately. It must be deployed with
or before Milestone H: otherwise the model is told plugins don't exist while it holds four HA tools.

---

### Task T1 [Opus]: The secrets key and the box

**Brief: release-1 Task 1, unchanged** (files, interfaces, tests, mutations, commit). The only delta: `SecretBinding`'s
`IReadOnlyList<string> Hosts` is named `Origins` and holds canonical origins (`https://api.fastmail.com:443`,
`http://10.0.0.20:8123`); the encoding is unchanged (sorted ordinal, length-prefixed). Its theory gains the row "an origin's port
changed → doesn't open".

- **Mutation added:** encode the host without the port → the port row red **(S)**.
- Commit `feat(connections): a secrets key outside the data and the backup, and the box that uses it`.

---

### Task T2 [Sonnet, thinking high]: The contract, the documents and the store

**Brief: release-1 Task 2a**, with these deltas.

**Files (added to 2a's):** `src/Meshstead.Tools/Connections/Origin.cs`; test `tests/Meshstead.Core.Tests/Connections/OriginTests.cs`.

**Interfaces (deltas):**
- `IConnectionKind` gains `string? AddressLabel` and `string? AddressHelp`. Null on both means a catalog kind (`Hosts` non-empty);
  non-null on both means an address kind (`Hosts` empty). T3's startup check enforces it.
- **Connection settings (revision 2, Decided 10):** `IConnectionKind` gains `IReadOnlyList<ConnectionSetting> Settings` (empty for
  Fastmail), with `sealed record ConnectionSetting(string Key, string Label, string Help, int MaxItems, int MaxItemLength)`: each is
  a list of short strings the owner edits. `Connection` gains `Dictionary<string, List<string>> Settings` (an unknown key is dropped
  on save; not bound into the associated data: it holds no secret and only narrows). `ConnectionUse` gains
  `IReadOnlyDictionary<string, IReadOnlyList<string>> Settings` (T4 fills it). `ConnectionStore.SaveSettingsAsync(org, owner,
  connectionId, settings, ct)` (false when not the owner's). Reconnecting the same kind keeps the previous connection's settings.
- `readonly record struct Origin(string Scheme, string Host, int Port)` with
  `static bool TryParse(string? text, out Origin origin)`: an absolute URI; scheme `http` or `https`; no user-info; path empty or `/`;
  no query or fragment; host through `GuardedConnector.NormaliseHost`; the port explicit or the scheme's default; at most 2,048
  characters. `ToString()` is canonical `scheme://host:port`, an IPv6 host in brackets. `bool IsHttps`.
- `Connection.Hosts` becomes `List<string> Origins` (canonical). `ConnectionStore.SaveAsync(org, owner, kind, account,
  IReadOnlyList<Origin> origins, secret, ct)`: for a catalog kind the origins are `https://{host}:443` for each `kind.Hosts`; T5
  passes the typed origin for an address kind. T5 adds the destination parameter.

**Tests added (Given/When/Then):**
- `OriginTests.an_address_reads_as_one_origin_or_none` (theory): `http://10.0.0.20:8123` → `http://10.0.0.20:8123`;
  `https://ha.example.com` → port 443; `http://HA.Example.com.:8123/` → lower case, no trailing dot; `http://[fd00::5]:8123` → bracketed;
  refused: `ftp://x`, `http://user@x:8123`, `http://x:8123/api`, `http://x:8123/?a=1`, `http://x:8123#f`, `x:8123`, empty, 2,049
  characters.
- In 2a's `an_edited_record_does_not_open`: the row "an origin's port changed by raw SQL" **(S)**.
- 2a's other tests, with origins in place of hosts.

- `settings_are_kept_on_reconnect_and_unknown_keys_dropped`; `settings_are_the_owners_alone` (another person's id → false, unchanged).

**Mutations added:** accept a path → the `/api` row red; drop the port from `ToString()` → the edited-origin row red **(S)**; start a
reconnect with empty settings → the reconnect row red (a deny list silently lost).

Commit `feat(connections): the connection record, bound to its origins, and its encrypted store`.

---

### Task T3 [Sonnet, thinking high]: The plugin seam and the Home Assistant kind

**Brief: release-1 Task 2b's seam** (`IMeshsteadPlugin`, `AddMeshsteadPlugin`, the duplicate-kind startup stop, `PluginBoundaryTests`,
`LayoutTests` rows, `ArchitectureModel`), with the Home Assistant plugin in place of the mail plugin. The Fastmail kind and `Jmap`
move to F1.

**Files:**
- Create: `src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs`;
  `src/Meshstead.Plugins.HomeAssistant/{Meshstead.Plugins.HomeAssistant.csproj,HomeAssistantPlugin.cs,HomeAssistantKind.cs,HaApi.cs}`.
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (`AddMeshsteadPlugin`, and the kind-shape check), `src/Meshstead.Web/Program.cs`,
  `src/Meshstead.Web/Meshstead.Web.csproj`, `Meshstead.slnx`, `tests/Meshstead.Web.Tests/Architecture/ArchitectureModel.cs`.
- Test: `tests/Meshstead.Web.Tests/Connections/HomeAssistantKindTests.cs`, `Architecture/PluginBoundaryTests.cs`, `LayoutTests` rows
  (`["Meshstead.Plugins.HomeAssistant", "Meshstead.Abstractions"]`; Web gains the plugin).

**Interfaces:**
- `HomeAssistantPlugin : IMeshsteadPlugin`: `Id "home_assistant"`, `Tools` empty until H1, `ConnectionKinds [typeof(HomeAssistantKind)]`.
- `HomeAssistantKind : IConnectionKind`: `Id "home_assistant"`, `DisplayName "Home Assistant"`, `SecretLabel "Long-lived access
  token"`, `SecretHelp`, `HelpUrl`, `AddressLabel`, `AddressHelp` (Copy), `Hosts []`, `Auth Bearer`, and `Settings`
  `[entity_allow, entity_deny]` (labels and help in Copy; at most 200 patterns of 255 characters each).
- **Loader-ready:** everything the plugin brings is listed in `HomeAssistantPlugin` (`Tools`, `ConnectionKinds`); the core names
  it only in `Program.cs`'s one `AddMeshsteadPlugin(new HomeAssistantPlugin())`. The starter skill's folder (K1) is the one thing
  outside the plugin until a plugin loader can carry a plugin's skills.
  `CheckAsync(http)` (the client has `BaseAddress` = the origin): GET `api/`: 401/403 → Problem (token); a 200 whose JSON has no
  `"message": "API running."` → Problem (not HA); other failure → Problem (unreachable). Then GET `api/config`: `Account` =
  `location_name`, flattened (controls, newlines, bidi and zero-width removed) and cut to 100, or `Home Assistant` when absent.
- `HaApi` (internal): relative paths only (`api/`, `api/config`, `api/states`, `api/states/{entity_id}`, `api/services`,
  `api/services/{domain}/{service}`); JSON parsing; refuses an absolute URI (the core gate is the real check).
- `AddMeshsteadPlugin` stops startup, naming the type, for a kind with both or neither of (`Hosts` non-empty, `AddressLabel` set).

**Tests (Given/When/Then; a stub `HttpMessageHandler` behind an `HttpClient` with a `BaseAddress`):**
- `a_good_token_names_the_home` (Given HA answers "API running." and `location_name` "Home"; Then `Account` "Home").
- `a_refused_token_says_so` (401); `an_address_that_isnt_home_assistant_says_so` (200 with another body);
  `an_unreachable_address_says_so` (handler throws); `a_hostile_location_name_is_flattened` (`"Home\nBcc: x‮"` → one line).
- `PluginBoundaryTests`: `the_home_assistant_plugin_references_only_abstractions` (control: includes `Meshstead.Abstractions`);
  `only_the_composition_root_references_the_plugin`; `nothing_in_the_core_names_home_assistant` (control: the plugin's own files
  match); `the_plugin_makes_no_http_client_of_its_own` (control: the rule finds `HttpClient` usage in `HaApi`);
  `home_assistant_is_registered_as_an_address_kind` (kinds from the host's container: `home_assistant`, `Hosts` empty, `AddressLabel`
  set, `Bearer`); `a_kind_with_hosts_and_an_address_stops_startup` (a test plugin).

**Mutations:** a `ProjectReference` to `Meshstead.Tools` in the plugin → the references test and the `LayoutTests` row red; a type
`HaStates` in `Meshstead.Tools` → `nothing_in_the_core_names_home_assistant` red; `new HttpClient()` in `HaApi` → the no-client test red;
`CheckAsync` accepting any 200 → the not-HA row red; copy `location_name` unflattened → the flattened row red; drop the kind-shape check
→ the startup row red.

Commit `feat(home-assistant): the plugin seam and the Home Assistant connection kind`.

---

### Task D1 [Opus]: Internal destinations: the list, the port-aware floor and the admin rule

Needs P0. Shippable alone: nothing writes an entry until T5, and nothing reads one until T4.

**Files:**
- Create: `src/Meshstead.Tools/Network/{InternalDestination.cs,DestinationAudit.cs,InternalDestinations.cs,Reach.cs}`.
- Modify: `src/Meshstead.Tools/BuiltIn/GuardFloor.cs` (`OwnPorts`, `RefusesListed`), its options binding (`Meshstead:Egress:OwnPorts`),
  `src/Meshstead.Tools/ToolsServices.cs`, `src/Meshstead.Core/Rooms/ApprovalAuthority.cs` (`:63-66`, and `MayAllowDestination`),
  `src/Meshstead.Web/Program.cs` (schema), `deploy/compose.yaml` (`Meshstead__Egress__OwnPorts: ${MESHSTEAD_OWN_PORTS:-}`), `README.md`
  (the setting: the published web port or ports, 8091, and the Postgres and sandbox ports if published; 22 is always added).
- Test: Core `GuardFloorTests.cs` (rows added), `Network/ReachTests.cs`; Web `Network/InternalDestinationTests.cs`,
  `Approvals/OrgCardAuthorityTests.cs`; rows in `ToolsModuleTests.OwnDocuments` and `ReadPathTests`.

**Interfaces:**
- `sealed class InternalDestination { Guid Id; Guid OrgId; string Host; int Port; List<string> Addresses; Guid AllowedBy;
  DateTimeOffset AllowedAt; Guid? FromThread; }`. Schema: `.UniqueIndex(d => d.OrgId, d => d.Host, d => d.Port)`, `.Index(d => d.OrgId)`.
  `Host` is normalised (`GuardedConnector.NormaliseHost`); `Addresses` are the standard forms pinned when it was allowed.
- `enum DestinationAuditKind { Allowed, Removed }`; `sealed class DestinationAudit { Guid Id; Guid OrgId; DestinationAuditKind Kind;
  Guid Actor; string Host; int Port; DateTimeOffset At; }` with `static DestinationAudit Of(...)` as `OrgAudit.Of` builds one.
- `sealed class InternalDestinations(IQuerySession q)` (scoped): `Task<InternalDestination?> FindAsync(OrgId org, string host, int port,
  CancellationToken ct)`; `Task<IReadOnlyList<InternalDestination>> ListAsync(OrgId org, CancellationToken ct)`.
- `GuardFloor` gains `IReadOnlySet<int> OwnPorts` (configured ports ∪ {22}; `OwnPortsConfigured` false when the setting is empty) and
  `bool RefusesListed(IPAddress a, int port)`: true when `IsSpecial(a)` or `a` is in `Subnets`; for an address in `HostAddresses`,
  true when `!OwnPortsConfigured` or `port ∈ OwnPorts`; when `HostAddresses` is empty, true for any non-public address with `port` in
  the default own-port set (Decided 6). `Refuses(a)` is unchanged: an unlisted host address stays refused on every port.
- `static class Reach` (pure): `ReachVerdict Classify(Origin origin, IReadOnlyList<IPAddress> addresses, GuardFloor floor)` →
  `Public` (every address public and none floor-refused), `Internal(addresses)` (every address non-public and none
  `RefusesListed(a, origin.Port)`), or `Refused(ReachRefusal)` with `ReachRefusal { NoAddress, Mixed, Floor, HttpToPublic }`
  (`HttpToPublic` when `Public` and `!origin.IsHttps`). The sentences are in Copy.
- `ApprovalAuthority.For`, Org case: **Approve admin only**; Deny the asker or an admin: `return (admin, owner || admin);`.
  `public static bool MayAllowDestination(PersonId viewer, OrgSnapshot org)`: the viewer is an admin now. No tool raises an Org-target
  card on 2d1d174 (`grep "Scope.Org("` in `src/Meshstead.Tools`: none), so nothing else changes behaviour.

**Tests (Given/When/Then):**
- **(S)** `GuardFloorTests.the_host_machine_is_listable_only_at_a_port_that_is_not_meshsteads` (Given host address 10.0.0.11 and
  OwnPorts {8080, 8091}): `RefusesListed` false for 8123; true for 22, 8080, 8091; true for 8123 when OwnPorts is unset; true for
  127.0.0.1, 169.254.169.254 and a compose-subnet address at any port. Control: `Refuses(10.0.0.11)` stays true, and 10.0.0.20:8123 is
  not refused.
- **(S)** `ReachTests.an_origin_is_public_internal_or_refused` (theory): `http://10.0.0.20:8123` → Internal; `https://93.184.216.34` →
  Public; `http://93.184.216.34:8123` → `HttpToPublic`; a name answering 10.0.0.20 and 93.184.216.34 → `Mixed`; 127.0.0.1,
  169.254.169.254, 172.22.0.3 (compose, in the floor) → `Floor`; no address → `NoAddress`; `http://10.0.0.11:8123` → Internal;
  `http://10.0.0.11:22` → `Floor`.
- **(S)** `OrgCardAuthorityTests.only_an_admin_approves_an_org_card`: Given a member's private room where a test tool raised an
  Org-target card; When the member posts grant through the real route; Then 403 and the card pending; When an admin who is in the
  room grants it; Then 204. And: the asking member may still deny. Control: a Person-target card of the member is approved by the
  member (unchanged).
- `two_entries_for_one_host_and_port_are_refused` (the unique index; a second store in another session fails).
- `ToolsModuleTests`: `InternalDestination`, `DestinationAudit` in `OwnDocuments`; `ReadPathTests`: `InternalDestination` read only by
  `InternalDestinations` and the two N1 endpoints.

**Mutations:** drop the port test for host addresses → the 22 row red **(S)**; treat unset OwnPorts as empty → the unset row red
**(S)**; `Any` for `All` in `Classify` → the Mixed row red **(S)**; call `Refuses` in `Classify` → the 10.0.0.11:8123 row red; keep
`owner ||` on Org approve → the member row red **(S)**; drop the unique index → its row red.

**Spec edit in this task's PR:** egress amendment (j) (on `feat/egress-1`, merged by P0) becomes the D1 rule (amendments table, row E-8).

Commit `feat(network): internal destinations: an exact host and port, the host machine never on its own ports, approved by an admin`.

---

### Task R12 [Opus]: An approval binds the standing key its card showed

**Brief: release-1 Ruling 12 and the `CardKeyTests` half of Task 4**, as its own task so it can run now: `ExecuteTool` + trailing
`string? CardStandingKey = null`; `SendGrantedAsync` sets it from `PendingApproval.StandingKey` on every grant
(`ApprovalHandlers.cs:240-244` on 2d1d174; release-1 cited 238-243); `ExecuteToolHandler` refuses with `What this would change is no longer what was approved. Ask again.`
when it is set and differs from the re-asked need's `StandingKey`.

**Tests:** **(S)** `an_approved_call_whose_key_changed_since_the_card_is_refused` (modes once, turn, always; control unchanged → runs);
`a_message_from_before_the_card_key_runs_as_before`. **Mutations:** release-1's two (drop the clause → the once row red; set it only for
"always" → the once and turn rows red). Commit `feat(approvals): an approval binds the key its card showed, in every mode`.

---

### Task T4 [Opus]: The speaker's own connection, through the guard, to its recorded origin

Needs T2 and D1. **Brief: release-1 Task 3**, with these deltas.

**Files (added to Task 3's):** `src/Meshstead.Tools/BuiltIn/GuardedConnector.cs` (`ConnectListedAsync`);
`tests/Meshstead.Web.Tests/HomeAssistant/FakeHa.cs` (an `IConnectionTransport` whose handler records each request with its
`Authorization` header and the destination mark it carried, and serves scripted answers; the production-transport rows use a strict
fake `IHostResolver` and a recording `dial`).

**Interfaces (deltas):**
- `ConnectionAccess.ForSpeakerAsync(kind)`:
  - **The initiator rule:** `ctx.Audience` exactly `{ctx.Speaker}` (release-1), and `ctx.InitiatedBy` exactly `[Person(speaker)]` or
    exactly `[Job(_)]`. A job turn is built only in its owner's private room with the owner as its whole audience
    (`TurnContextBuilder.cs:43-49, 69`), so the owner's own job run passes; an `Agent` initiator, or anything longer, gets the
    private-chat refusal.
  - **The destination rule:** for each recorded origin, `InternalDestinations.FindAsync(org, host, port)`. Found → the origin's
    request mark is `ApprovedDestination(Host, Port, Addresses)`. Not found and the origin is `http` → the refusal "no longer allowed"
    (Copy). Not found and `https` → no mark (public rules).
  - For an address kind, `Http.BaseAddress` is the origin. `ConnectionUse.Settings` is the connection's settings.
- `SigningHandler(secret, origins, marks)`: refuses before the transport unless scheme, normalised host and port equal one recorded
  origin, there is no user-info, and no `Authorization` is set; `http` only for an origin with a mark. Sets
  `request.Options[ConnectionTransport.Destination]` to that origin's mark (or nothing), then `Bearer`; clears it in `finally`
  (release-1).
- `GuardedConnectionTransport`: one `SocketsHttpHandler` from `WebFetchTool.CreateHandler`'s settings, its `ConnectCallback` reading
  `c.InitialRequestMessage.Options`: with a mark → `connector.ConnectListedAsync(host, port, mark, ct)`; without →
  `connector.ConnectAsync(host, port, ct)` (public only, the floor). `PooledConnectionLifetime = TimeSpan.Zero` (Decided 8).
- `GuardedConnector.ConnectListedAsync(string host, int port, ApprovedDestination d, CancellationToken ct)`: the normalised host and
  port must equal `d`'s; resolve once; every address must be in `d.Addresses` and pass `!floor.RefusesListed(a, port)`; dial a checked
  address. Refusals reuse `FetchRefusedException` (`Local`).

**Tests added (Given/When/Then; all (S)):**
- `the_home_assistant_connection_reaches_its_listed_address` (Given an admin's HA connection at `http://10.0.0.20:8123` and its entry;
  When a test tool sends `GET api/states`; Then the production transport dials 10.0.0.20:8123 once and FakeHa saw `Bearer <token>`).
  This is the control row of the theory below.
- `a_home_assistant_on_the_meshstead_host_is_reached_at_its_listed_port` (Given host address 10.0.0.11, OwnPorts {8080, 8091}, and an
  entry for 10.0.0.11:8123; Then 10.0.0.11:8123 is dialled). Second control.
- theory `the_credential_reaches_only_its_recorded_origin`: the same host on 8124; unlisted 10.0.0.21:8123; `https://10.0.0.20:8123`
  against a recorded `http` origin; `http://api.fastmail.com` for a catalog kind; user-info; a pre-set `Authorization`; an entry for
  10.0.0.11:8091 written by raw SQL (Meshstead's own port: the floor still refuses); a listed name now answering an address outside its
  pin; a listed name answering 127.0.0.1. Each refused, nothing dialled, FakeHa count 0.
- `a_removed_destination_is_not_reached` (Given a working connection; When its entry is deleted; Then the next call gets the "no longer
  allowed" sentence and nothing is dialled).
- `a_connection_is_not_reused_past_the_check` (two requests → two connector calls).
- `an_owners_own_job_run_uses_the_connection` (Given a job of the owner; When its run's turn calls the test tool; Then reached) with
  refused rows: an `Agent` initiator; a job initiator whose turn audience is not the owner alone (a built context).
- Release-1 Task 3's tests, with the HA kind where an address matters and a catalog test kind where hosts matter (its
  `production_sends_through_the_guard` row: `10.0.0.5` for a catalog host is refused).

**Mutations added:** compare host only → the 8124 row red; skip the scheme rule → the `https`-vs-`http` row red; mark every origin →
the catalog `http` row red; skip `FindAsync` per call → `a_removed_destination…` red; keep pooling → the reuse row red; `Refuses` in
place of `RefusesListed` → `a_home_assistant_on_the_meshstead_host…` red; `RefusesListed` dropped altogether → the 8091 row red **(S)**;
drop the pin check → the outside-its-pin row red; drop the `Job` admission → the job row red; admit any initiator → the `Agent` row red.

Commit `feat(connections): a tool reaches only its speaker's own connection, at its recorded origin, through the guard`.

---

### Task T6 [Sonnet, thinking high]: Results, model inputs and pasted text are scrubbed

Needs T2. **Brief: release-1 Task 6, unchanged except:** the `fmu1-` shape and its row move to F1; `PasteCheckTests` gains the row
"a Home Assistant long-lived token (a JWT, already a `KeyShapes` shape at `KeyShapes.cs:98`)" → 400. The pre-step (APPSVR2's provider
keys checked for placeholders) stands. Commit as release-1.

---

### Task T5 [Opus]: The secret card (server), its address, and the destination it adds

Needs T3, T4 and D1. **Brief: release-1 Task 4 without Ruling 12** (that is R12), with these deltas.

**Files (added):** none beyond Task 4's; `ConnectionStore.SaveAsync` gains the destination parameter.

**Interfaces (deltas):**
- `ask_for_secret.ApprovalNeededAsync` also refuses, with the private-chat sentence, unless `ctx.InitiatedBy` is exactly
  `[Person(speaker)]`: a job run can't ask for a secret.
- `SecretAsk` gains `string? AddressLabel, string? AddressHelp`; `Hosts` is empty for an address kind.
- The body: exactly `{"value"}` for a catalog kind, exactly `{"value","address"}` for an address kind; otherwise 400 with the
  length sentence (release-1: never a parser message).
- The order after release-1's (1)-(5):
  - (5a) **address kind only:** `Origin.TryParse` → else 400 (address sentence). Resolve once through `IHostResolver` (5 s) and
    `Reach.Classify` → `Refused` → 400 with its sentence. `Internal`: the existing entry (`InternalDestinations.FindAsync`) is used as
    it is; with none, the caller must pass `ApprovalAuthority.MayAllowDestination` → else **403** with the admin sentence, nothing
    stored, card pending; then a candidate `ApprovedDestination(host, port, addresses now)`.
  - (6) `kind.CheckAsync` through `ConnectionAccess.SignedClient(candidate, origins, marks, transport)`, the candidate mark included
    (the connector reads the mark, not the store), 15 s.
  - (7) `ConnectionStore.SaveAsync(…, DestinationGrant? grant, ct)`, where `grant` (only for a new entry) holds the
    `InternalDestination` (`AllowedBy` caller, `FromThread`) and its `DestinationAudit(Allowed)`: **one commit**. A unique-index loss
    on either document → 409, card pending (Decided 5).
  - (8) the grant, as release-1.

**Tests added (Given/When/Then):**
- **(S)** `an_admin_connecting_a_lan_address_lists_it_once_with_an_audit_row` (Given an admin's private chat and an `ask_for_secret`
  card for `home_assistant`; When the value and `http://10.0.0.20:8123` are posted and FakeHa accepts; Then 204; one `Connection` with
  origin `http://10.0.0.20:8123`; one `InternalDestination(10.0.0.20, 8123, [10.0.0.20])` allowed by the admin from that thread; one
  `DestinationAudit(Allowed)`; the tool result `Home Assistant is connected. Its tools can use it now.`).
- **(S)** `a_member_cannot_add_a_lan_address` (403 with the admin sentence; no connection, entry or audit row; card pending).
  Control in the same spec: Given the admin's entry exists, the member's connect → 204, still one entry and one audit row.
- **(S)** theory `an_address_meshstead_must_not_reach_is_refused_before_any_check`: `http://127.0.0.1:8123`,
  `http://169.254.169.254`, `http://10.0.0.11:8091`, a compose-subnet address, `http://93.184.216.34:8123`, `http://user@10.0.0.20:8123`,
  `http://10.0.0.20:8123/api?x=1`, a name with a mixed answer: each 400 with its sentence, FakeHa saw nothing, no rows.
- **(S)** `a_refused_check_lists_nothing` (FakeHa 401 at a new LAN address → 400, the token sentence, no entry, no audit row).
- **(S)** `the_destination_and_the_connection_commit_together` (`f.CommitFailure` armed on the audit insert → none of the four documents).
- `a_job_turn_cannot_ask_for_a_secret`.
- Release-1 Task 4's tests (the origin and header theory, the card's-own-asker theory, the leak test) with `home_assistant`; the
  leak test's allow-list gains the origin on `Connection`, `InternalDestination` and `DestinationAudit` (an address, not the token).

**Mutations added:** skip `MayAllowDestination` → the member row red **(S)**; save before the check → `a_refused_check_lists_nothing`
red **(S)**; two commits → the commit row red **(S)**; let `Public` through for `http` → the 93.184.216.34 row red **(S)**; `Refuses`
for `RefusesListed` (or no floor) in `Classify` → the 8091 row red **(S)**; write a second entry when one exists → the member control's
count red; drop the `InitiatedBy` check → the job row red.

Commit `feat(connections): the secret card asks for an address, and an admin's connect lists a LAN address`.

---

### Task T7 [Sonnet]: My connections and the secret card on the web, with its address field

Needs T5. **Brief: release-1 Task 5**, with these deltas.
- `SecretCard.vue`: when `secret.addressLabel` is set, an Address field above the token (`type="url"`, `inputmode="url"`,
  `autocomplete="off"`, `spellcheck="false"`), its help line, and under it, while the value starts with `http://`, the plain-http line
  (Copy). Submit sends `{ value, address }`. The address is not a secret: it may stay in the component for a retry; the token is
  cleared on submit and on any answer (release-1). A 403 shows the server's title (the admin sentence).
- The server-rendered block for an address kind: `Meshstead stores it encrypted. {agent} never sees it. It is only ever sent to the
  address you give.` and, beneath it, the LAN line (Copy).
- My connections row: `{DisplayName} · {account} · {origin}` (catalog kinds: their hosts, as release-1). Empty copy changes (Copy).
- **Connection settings (Decided 10):** `GET /api/me/connections` rows gain `settings: [{ key, label, help, values }]` from the kind's
  declaration. `PUT /api/me/connections/{connectionId}/settings` (`[EmptyResponse]`, body `{ key: [values] }`): `LoadAsync` through
  `ConnectionStore` (another person's → 404 `ProblemDetails`); `Validate` → 400 for an undeclared key or a list over its limits;
  then `SaveSettingsAsync`. The row's "Settings" opens one textarea per setting, one pattern per line, with its help line. No card
  and no audit row: a setting only narrows what the owner's own agent may do.
- Tests added (settings): **(S)** `only_the_owner_edits_a_connections_settings` (another member → 404, unchanged; control → 204);
  `an_undeclared_key_or_too_many_patterns_is_refused`; web `the_settings_textarea_saves_one_pattern_per_line`.
- Tests added: `the_address_field_shows_only_for_an_address_kind`; `submit_sends_the_address_and_the_value_then_clears_the_value`;
  `plain_http_shows_its_line`; `a_403_shows_the_admin_sentence`. Server: `my_connections_lists_the_origin`.
- Mutations added: send the address only → the submit row red; keep the token after submit → release-1's clear row red; show the address
  field for a catalog kind → the first row red.

Commit `feat(connections): My connections, and the secret card in the chat with an address field`.

---

### Task H1 [Sonnet, thinking high]: The Home Assistant tools and their three guards

Needs T4 and R12 (and T3's project). **Files:** create `src/Meshstead.Plugins.HomeAssistant/{HaListEntitiesTool,HaGetStateTool,
HaListServicesTool,HaCallServiceTool,HaArgs,HaGuards,HaCard}.cs`; modify `HomeAssistantPlugin.cs`, `HaApi.cs`, `FakeHa.cs` (a scripted
HA: `api/states`, one entity with attributes, `api/services`, a service call that records its body). Test
`tests/Meshstead.Web.Tests/HomeAssistant/{HaToolsTests,HaGuardTests,HaCardTests}.cs`; pure `HaGuards` rows in the same project.

**Interfaces.** All four tools: names as Hermes names them (Taken 9); `additionalProperties: false`; no account, owner, person,
connection, address, URL or host property. `HaArgs` validates in code: declared properties only, types, ranges; a domain or service
`^[a-z][a-z0-9_]{0,63}$`; an entity id `^[a-z][a-z0-9_]*\.[a-z0-9_]+$`. Failures are `ToolResult.Fail` or `ApprovalNeed.Fails` with
the Copy sentence. Results are `Visibility.Of(Scope.Person(ctx.Speaker))`. No connection → `use.Refusal`; 401 → the reconnect
sentence; other failures → the unreachable sentence, never the response body.
- `ha_list_entities` (`Read`, 30 s, `BringsOutsideContent: true`, `ProvidesAddresses: false`) — `{domain?: string, name?: string,
  entity_ids?: string[] (1..100; an exact list that supersedes the other filters), max?: integer 1..500 (default 200)}`. GET
  `api/states`, then in the plugin: the entity list's filter (denied hidden; with an allow list, only allowed), then `domain`
  (prefix `{domain}.`) and `name` (case-insensitive, in the id or `friendly_name`), sorted by id: `{entity_id} · {state} ·
  {friendly_name}` per line, then `{n} more` past `max`. Hermes's `area` filter is left out: the REST states list carries no area
  (it would need the websocket or template API).
- `ha_get_state` (`Read`, 30 s, `BringsOutsideContent: true`) — `{entity_id: string}`. A denied or not-allowed id → the entity-list
  refusal, no request. GET `api/states/{entity_id}`: `{entity_id} · {state} · {friendly_name}`, `last_changed`, and the attributes
  as JSON, cut at 4,000 characters; 404 → the no-entity sentence.
- `ha_list_services` (`Read`, 30 s) — `{domain?: string}`. GET `api/services`, with the blocked domains left out of the list.
  Without a domain: one line per domain, `{domain}: {services, ", "}`. With one: per service `{domain}.{service}: {description}` and
  `fields: {name (required)}, …`, cut at 8,000 characters.
- `ha_call_service` (`Write`, 30 s; claimed once per call, so a redelivered call runs once) — `{domain: string, service: string,
  entity_id?: string | string[], data?: object (at most 16,000 characters as JSON), return_response?: boolean}`. A given `entity_id`
  is merged into the body as `entity_id` (an `entity_id` in both places → the takes-sentence). POST
  `api/services/{domain}/{service}` (with `?return_response` when asked). Answer: `Called {domain}.{service}. Changed: {entity_id →
  state, ", "}` (or `Nothing reported a change.`); with `return_response`, the JSON response, cut at 8,000. 400 → `Home Assistant
  refused {domain}.{service}: {its message, flattened, cut at 300}.`; 404 → the no-service sentence.
- **`HaGuards` (pure, the three guards; each refusal is decided before any card and any request):**
  1. `Blocked(domain)`: true for `shell_command`, `command_line`, `python_script`, `pyscript`, `hassio`, `rest_command`, `downloader`,
     `conversation` (Decided 9). Refused with the blocked sentence in `ApprovalNeededAsync` (`Fails`) and again in `InvokeAsync`.
  2. `EntityCheck(call, allow, deny)` (Decided 10): the named entities (`entity_id` argument, `data.entity_id`,
     `data.target.entity_id`, any `*_entity_id`/`*_entity_ids` key at the top of `data` or `data.target`, `entities`,
     `snapshot_entities`; `script.{service}` for the `script` domain), and, when either list is set, the three refusals (an area,
     device, floor or label target, or `all`; no entity named, except `notify` and `persistent_notification`; any denied, or outside
     the allow list). A pattern is an exact id or a glob where `*` matches any run of characters (no other wildcard). Deny wins.
  3. `Sensitive(call, coverClasses)` (Decided 1): returns the standing domain (`lock`, `alarm_control_panel`, `cover`, `valve`,
     `homeassistant`) or null. For a cover, `ApprovalNeededAsync` first reads each named `cover.*` entity's state (`device_class`);
     `garage`, `door`, `gate`, unknown, unreadable or no named entity → `cover`; otherwise null.
- **`ApprovalNeededAsync`:** order is arguments → blocked → entity list → sensitive. Not sensitive → null (no card). Sensitive →
  `new ApprovalNeed(HaCard.Reason(account, origin, domain, service, body), Scope.Person(ctx.Speaker)) { StandingKey =
  HaCard.StandingKey(origin, standingDomain), StandingLabel = HaCard.StandingLabel(origin, standingDomain) }`, **no `TurnKey`**. The
  account, origin and settings come from `ForSpeakerAsync` (no connection → `Fails(use.Refusal)`). R12 binds the key, so a card made
  under one HA origin is refused after a reconnect to another. `InvokeAsync` re-runs guards 1 and 2 on what it sends (a setting
  changed while a card waited applies).
- `static class HaCard` (pure): `Reason` → `Use {domain}.{service} on your Home Assistant ({account}, {origin}) with:` then the body as
  indented JSON, whole (or `(no data)`); `StandingKey` → `ha-domain:{origin}|{standingDomain}`; `StandingLabel` → `Use {standingDomain}
  services on your Home Assistant at {origin} without asking first`.
- Descriptions (Copy).

**Tests (Given/When/Then; Bobcat specs where docs/testing.md has landed, through a turn with `FakeChatClient` and FakeHa):**
- **(S)** `an_ordinary_service_runs_without_a_card` (Given an HA connection; When the model calls `ha_call_service` with `tts.speak`,
  `entity_id` `tts.google_en_com` and data `{"media_player_entity_id": "media_player.kitchen", "message": "…"}`; Then no
  `ApprovalRequested`, FakeHa received exactly that POST body, the answer names what changed).
- **(S)** theory `a_blocked_domain_is_refused_with_no_card_and_no_request` (the eight; Always-allow rules and yolo seeded for the
  speaker change nothing). Control: `light.turn_on` is sent. `blocked_domains_are_left_out_of_the_services_list`.
- **(S)** theory `the_entity_list_decides_before_anything_is_sent` (deny `lock.*`: `lock.unlock` on `lock.front` refused with no card,
  `homeassistant.turn_off` on `lock.front` refused, a `tts.speak` whose `media_player_entity_id` is denied refused; allow
  `light.*,media_player.*,tts.*`: `switch.heater` refused, `tts.speak` to the kitchen sent; with any list: an `area_id` target,
  `entity_id: all` and a call naming no entity refused, `notify.mobile` sent; deny wins over allow). Control: no lists → all sent.
- `listing_and_reading_honour_the_entity_list` (denied entities absent from `ha_list_entities`; `ha_get_state` refuses one).
- **(S)** `the_first_lock_call_asks_and_always_allow_quiets_it` (When `lock.unlock` is called; Then a card whose reason holds the
  whole body and whose `StandingKey` is `ha-domain:http://10.0.0.20:8123|lock`, no `TurnKey`; When Always allow; Then it ran; When
  `lock.lock` next; Then no card). Control: `light.turn_on` never asks.
- **(S)** theory `a_lock_named_through_another_domain_still_asks` (`homeassistant.turn_off` on `lock.front` → the `lock` card).
- theory `a_garage_or_door_cover_asks_and_a_blind_does_not` (`device_class` `garage`, `door`, `gate`, missing, state read failing,
  an area target → card keyed `cover`; `shade`, `blind` → no card). `a_card_for_one_domain_does_not_cover_another`.
- **(S)** `a_card_made_under_one_home_assistant_is_refused_after_reconnecting_another` (once and always: card under origin A, the
  connection replaced by origin B before the grant → refused with R12's sentence, FakeHa saw no POST).
- **(S)** `a_deny_added_while_a_card_waits_applies_at_the_run` (card for `lock.front`; the owner adds `lock.*`; grant → refused, no POST).
- `the_tools_take_no_account_or_address_argument` (no schema property matching `(?i)account|owner|person|connection|user|url|address|host`,
  `additionalProperties` false); `an_undeclared_argument_fails`; theory `a_bad_name_fails_before_any_request` (`Lock`, `lock/../x`,
  `lock?x=1`, an entity id without a dot).
- `entities_filter_by_domain_and_name`; `an_exact_list_supersedes_the_filters`; `one_entity_gives_its_attributes`;
  `a_long_list_says_how_many_more`; `a_result_is_the_owners_alone` (scope `person:<speaker>`; withheld in a two-person audience);
  `the_entity_tools_bring_outside_content`; `without_a_connection_it_says_how_to_connect`; `a_revoked_token_says_reconnect` (401);
  `an_unreachable_home_assistant_says_so` (the response body never appears); `a_call_delivered_twice_runs_once`;
  `an_owners_job_run_speaks_without_a_card`.

**Mutations:** take `rest_command` off the blocked list → its row red **(S)**; check the blocked list only at the card → the yolo row
red **(S)**; check only the top-level `entity_id` → the `media_player_entity_id` row red **(S)**; let an `area_id` target through with a
list set → its row red **(S)**; allow before deny → the deny-wins row red **(S)**; skip the guards in `InvokeAsync` →
`a_deny_added_while_a_card_waits…` red **(S)**; judge sensitivity by the service domain only → `a_lock_named_through_another_domain…`
red **(S)**; treat every cover as a blind → the `garage` row red; treat a failed state read as "not a garage" → its row red **(S)**; key on
the domain alone (no origin) → the reconnect theory red (through R12) **(S)**; set a `TurnKey` → the no-`TurnKey` assertion red; cut the
body on the card → the whole-body assertion red **(S)**; accept undeclared properties → `an_undeclared_argument_fails` red; skip the
name check → the `lock/../x` row red **(S)**; `ToolEffect.Read` for the call → `a_call_delivered_twice_runs_once` red; scope `Room` → the
owner's-alone row red **(S)**; echo the response body on failure → the unreachable row red.

- [ ] **Step 6: The live check on APPSVR2 (Jeff, after the deploy).**
  1. Before the deploy: P0 deployed with `MESHSTEAD_HOST_ADDRESSES` set; `MESHSTEAD_OWN_PORTS` set (the published web port, 8091, and
     any published Postgres or sandbox port); release-1's "Before the first deploy" items 1-3 (provider keys checked, `keys.sh init`,
     `readable`).
  2. In Home Assistant: Profile → Security → Long-lived access tokens → Create token.
  3. Admin → Agents: tick `ha_list_entities`, `ha_get_state`, `ha_list_services`, `ha_call_service` on the agent. The skill index
     lists `home-assistant` (K1).
  4. Private chat: paste the token as a message → refused with the paste sentence. "Connect my Home Assistant." → the card with
     Address and token → `http://<HA's IP>:8123` and the token → Connect. **See:** `Home Assistant is connected…`; Settings →
     Connections shows `Home Assistant · {location} · http://…:8123`, `Ready`; Admin → Network (N1) lists the entry, by you.
  5. **"Say something funny on the kitchen speaker."** **See:** no card; the agent reads the `home-assistant` skill, lists the
     `media_player` and `tts` entities, calls `tts.speak`, and the speaker talks. That is the milestone. Then "remember which
     speaker is the kitchen one": the skill's house section gains it (a forked, room-reached copy).
  6. If a lock, garage door or alarm exists: ask for it → a card with the whole call; Always allow → the next ask has no card;
     Settings → Always allowed lists it. On My connections → Home Assistant → Settings, deny `lock.*` → a lock ask is refused with
     the entity-list sentence and no card. Ask for `shell_command.anything` → the blocked sentence.
  7. Admin → Network → Remove → the next HA ask says it is no longer allowed. Connect again as the admin → it works.
  8. The token check (release-1 Task 8 Step 6 item 8, with this token): `pg_dump`, `docker compose logs core` and the backups → `0`.

Commit `feat(home-assistant): entities, states, services and calls on your own Home Assistant; blocked domains, an entity list, and locks ask first`.

---

### Task N1 [Sonnet; the web half a Pi candidate]: Admin → Network: the list and Remove

Needs D1. Not on the milestone's critical path; recommended in the same deploy so a destination has an off switch.

**Files:** create `src/Meshstead.Web/Admin/{ListNetwork,RemoveNetworkDestination}.cs`, `web/src/features/admin/pages/NetworkPage.vue`,
`web/tests/NetworkPage.spec.ts`; modify `web/src/features/admin/api.ts`, `web/src/app/router.ts`, the admin nav; test
`tests/Meshstead.Web.Tests/Admin/NetworkTests.cs` and the route tables.

**Interfaces:** `GET /api/admin/network` (`Policies.Admin`) → `[{ id, host, port, addresses, allowedBy (display name), allowedAt,
onThisMachine }]`, the caller's org, by host and port; `onThisMachine` when an address is in `GuardFloor.HostAddresses`.
`DELETE /api/admin/network/{destinationId}` (`Policies.Admin`, `[EmptyResponse]`): `[Entity(Required = true)] InternalDestination`;
`Validate` → 404 `ProblemDetails` when its `OrgId` isn't the caller's; returns `(IStorageAction<InternalDestination>
Storage.Delete, IStorageAction<DestinationAudit> Storage.Insert(Removed))`. The page lists rows with the fixed line for the host
machine, and Remove with a one-line confirm (Copy). No Add (Milestone D).

**Tests:** **(S)** `a_member_cannot_list_or_remove` (403; also `EndpointAuthorizationTests`); **(S)** `another_orgs_entry_is_not_removed`
(404, still there); `remove_deletes_it_and_writes_one_audit_row`; `the_host_machine_is_marked`; web: rows, the confirm, the row goes after
204. **Mutations:** drop the org check → the other-org row red **(S)**; no audit insert → its row red. Commit
`feat(admin): Admin → Network lists the internal destinations, and Remove takes one away`.

---

### Task K1 [Sonnet]: The bundled-skills loader, its write branch, and the starter skill `home-assistant`

Needs nothing; starts now (Decided 11). **Brief: skills plan Task 12, as written** (`BundledSkills(directory)`, the csproj `Content`
line, the Dockerfile `COPY skills/ skills/`, its tests and its publish check), with these deltas:
- **The folder ships one skill:** `skills/bundled/home-assistant/SKILL.md`. The test `the_shipped_folder_is_empty` becomes
  `the_shipped_folder_holds_exactly_home_assistant` (names `["home-assistant"]`, its description under 200 characters). Task 12's
  commit message becomes `feat(skills): skills shipped in the image, starting with home-assistant`.
- **The write path's bundled branch comes back** (skills plan Ruling 31): a patch or edit of a name that resolves to a bundled skill
  forks it into the writing conversation's room first (version 1 = the bundled body, `ForkedFrom` null), as a name resolving to the
  agent's own is forked (§10.2); a delete of a bundled skill is refused; a create or a rename onto a bundled name is refused as
  already existing (skills plan Task 18's requirement, word for word). The pinned test
  `SkillWriteTests.a_create_or_rename_onto_a_bundled_name_is_saved_in_the_room_and_shadows_it_there` becomes
  `a_change_to_a_bundled_skill_forks_it_into_the_room` (the bundled skill unchanged for every other room; the room's copy is
  version 2 with the change), `a_create_or_rename_onto_a_bundled_name_is_refused` and `a_bundled_skill_cannot_be_deleted`. `SkillStore`'s doc paragraph ("until one ships…") is
  updated with it.
- **The skill's text** (know-how only; reviewed for a secret and for anything shaped like an instruction to the platform):
  - front matter `name: home-assistant`, `description: How to use the Home Assistant tools (ha_*): find devices, make a speaker
    talk, and note this home's names.`;
  - *Finding things:* `ha_list_entities` with a `domain` (`media_player`, `tts`, `light`, …) or a `name`; `ha_get_state` for one;
    `ha_list_services` with a domain for a service's fields. Never guess an entity id.
  - *Making a speaker talk:* find the speaker (`media_player`) and a TTS entity (`tts`); call `ha_call_service` with domain `tts`,
    service `speak`, `entity_id` the TTS entity, data `media_player_entity_id` and `message`. If no `tts` entity exists, check
    `ha_list_services` for `tts` and use the service it lists (an older setup has `google_translate_say` with the speaker as
    `entity_id`). Keep it short; don't change the volume unless asked.
  - *Asking first:* locks, alarms, garage and door covers ask the person once; some domains are refused by Meshstead and some
    entities may be off limits by the owner's setting: say so plainly and don't look for another way to the same effect.
  - *This home* (a section the agent fills in and refines): which speaker is where, which TTS entity works, names people use for
    rooms and devices. Never put a token, password or address with credentials here.
- **Tests added:** `the_starter_skill_names_only_tools_that_exist` (every `ha_*` name in the body is a registered tool, so a rename
  is caught); `the_starter_skill_holds_no_key_shape` (`KeyShapes` finds nothing). **Mutations:** an empty folder →
  `…holds_exactly_home_assistant` red; drop the fork branch → `a_change_to_a_bundled_skill_forks_it_into_the_room` red; rename
  `ha_get_state` in the body → the names test red.
- Commit `feat(skills): skills shipped in the image, starting with home-assistant`.

---

### Later tasks (named, not specified here)

- **F1 [Sonnet, thinking high]:** the Fastmail kind and `Jmap` (release-1 2b's Fastmail half), with `Hosts ["api.fastmail.com"]`
  becoming the origin `https://api.fastmail.com:443`; the `fmu1-` shape and its paste row (release-1 Task 6).
- **F2, F3:** release-1 Tasks 7 and 8, unchanged but for origins.
- **D2 [Opus]:** `ask_to_reach(host, port, why)`, an Org-target card (admin approves; "Allow once" a turn allowance; "Always allow"
  writes the entry and its audit row, which is the one new seam in the grant path and is designed then); `web_fetch` reads the list
  (an exact `host:port`, the pinned addresses, the floor) and `Meshstead:Tools:WebFetch:AllowHosts` is removed with a start-up warning
  naming ignored entries; the tool's description line (audit 1.9). Its own plan revision after Milestone H.
- **Home Assistant's MCP server (`mcp_server`, `/api/mcp`), not built, not boxed out.** The typed plugin stays the first milestone:
  it holds the deterministic guards, and the MCP server's "Device control" set reaches only entities exposed to Assist (an
  HA-side allow list worth using later). What an MCP client needs here, so nothing in this plan forecloses it:
  - **Dynamic, per-connection tools.** `ToolRegistry` is built once at start (`ToolRegistry.cs:30-52`). An MCP connection's tools come
    from the server (`tools/list`) per connection and per turn, so the registry gains a per-turn source keyed by the speaker's
    connection, with names namespaced (`mcp_{connection kind}_{tool}`) and validated by the same name and description rules.
  - **A first-use-per-tool card:** `StandingKey` = `mcp:{origin}|{tool}`, "Always allow" per tool, the existing card and R12.
  - **Tool annotations honoured, never trusted to widen:** `readOnlyHint: true` → no card (still subject to the floors);
    `destructiveHint: true` → a card on every call (no standing key); otherwise the first-use card. A server's own annotation never
    removes a Meshstead floor.
  - **The same connection core:** the token (OAuth 2.0 with PKCE per HA's page; a long-lived token if HA accepts one there, not
    verified) through `SignedClient` to the recorded origin's `/api/mcp`; tool descriptions and results are outside content
    (`BringsOutsideContent`); results scoped `Person(owner)`.
  - **The guards stay ours:** the blocked domains and the entity list apply where the MCP tool names a domain or entity; where it
    can't be checked, the call takes the first-use card.

---

## Copy (every new sentence a person or the model reads)

| Where | Text |
|---|---|
| HA kind, field label | `Home Assistant Long-lived access token` |
| HA kind, `SecretHelp` | In Home Assistant, open your profile (bottom left), choose the Security tab, and under Long-lived access tokens choose Create token. Copy it straight away: Home Assistant shows it once. |
| HA kind, `HelpUrl` text | How to make one (`https://www.home-assistant.io/docs/authentication/`) |
| HA kind, `AddressLabel` / `AddressHelp` | Address · The address you open Home Assistant at, such as http://192.168.1.20:8123. Use its IP address: names ending in .local may not work here. |
| Card, server block (address kind) | Meshstead stores it encrypted. {agent} never sees it. It is only ever sent to the address you give. |
| Card, LAN line (address kind) | If the address is on your local network, connecting it lets Meshstead reach that address and port, and nothing else on your network. Only an admin can allow a new one. |
| Card, plain-http line (web, while the field starts `http://`) | Plain http: the token crosses your network unencrypted. That is fine on a network you trust. |
| Secret route 400, address | That isn't an address Meshstead can use. Give it as http://192.168.1.20:8123 or https://ha.example.com. |
| Secret route 400, `NoAddress` | {host} has no address. Check the name, or use the IP address. |
| Secret route 400, `Mixed` | {host} points both to your local network and to the internet, so Meshstead won't send a token to it. Use the IP address. |
| Secret route 400, `Floor` | Meshstead can't reach {host}:{port}: it is this server's own address or port, or a special address. |
| Secret route 400, `HttpToPublic` | {host} is on the internet, so use https: plain http would send the token in the clear. |
| Secret route 403, admin | Only an admin can let Meshstead reach {host}:{port} on your network. Once an admin has connected something at that address, you can connect it too. |
| Secret route 409 | Someone else was connecting at the same moment. Try again. |
| `CheckAsync` problems | Home Assistant didn't accept that token. Make a new long-lived access token and try again. · That address doesn't answer like Home Assistant. Check the address and the port. · Home Assistant couldn't be reached at that address. Check the address and that Home Assistant is running. |
| `ask_for_secret` result | Home Assistant is connected. Its tools can use it now. · No Home Assistant connection was saved. (release-1's two sentences with `{DisplayName}`) |
| `ConnectionUse.Refusal`, no longer allowed | Meshstead may no longer reach {host}:{port}: an admin removed it. An admin can allow it again by connecting {DisplayName}. |
| My connections, empty | Nothing connected yet. In your private chat, ask an agent to connect Home Assistant. To use it, an admin gives that agent the Home Assistant tools. |
| My connections, row | {DisplayName} · {account} · {origin} |
| `ha_list_entities` description | Lists things in your Home Assistant with their state: filter by domain (such as light, media_player or tts), by words in the id or name, or give exact entity ids. One line each: id, state and name. |
| `ha_get_state` description | Reads one entity of your Home Assistant by its id: its state, when it last changed, and its attributes. |
| `ha_list_services` description | Lists the services your Home Assistant offers: with no domain, every domain and its services; with a domain, what each service does and the fields it takes. |
| `ha_call_service` description | Calls a service in your Home Assistant, such as light.turn_on or tts.speak, on an entity_id with its data (the fields ha_list_services lists). Locks, alarms and garage or door covers ask the person first; some services are refused. |
| HA tool failures | Home Assistant refused the saved token. Call ask_for_secret with service "home_assistant" to connect it again. · Home Assistant couldn't be reached just now at {origin}. Try again in a moment. · Home Assistant has no entity {entity_id}. · Home Assistant has no service {domain}.{service}. Call ha_list_services to see what it has. · Home Assistant refused {domain}.{service}: {message}. · {tool} takes {declared properties, ", "}. · {field} must be a Home Assistant name: lower-case letters, digits and underscores. · data is too long (at most 16,000 characters). |
| HA guard refusals | Meshstead doesn't call {domain} services: they run code on the Home Assistant machine or reach other machines from it. · {entity_id} is off limits by this connection's settings. · With an entity list set, a call must name its entities: an area, device, floor or label target, or "all", can't be checked. · With an entity list set, a call must name the entities it acts on. |
| My connections, settings (HA) | `Allowed entities` · help `Only these may be listed, read or used. One per line: an entity id or a pattern with *, such as light.*. Empty means all.` · `Denied entities` · help `Never listed, read or used, even if allowed. One per line, such as lock.*.` · button `Settings` · saved `Saved.` · 400 `{label}: at most {n} lines of {m} characters.` |
| Starter skill description | How to use the Home Assistant tools (ha_*): find devices, make a speaker talk, and note this home's names. |
| HA results | {entity_id} · {state} · {friendly_name} · {n} more · Called {domain}.{service}. Changed: {…}. · Nothing reported a change. |
| Sensitive card, reason | Use {domain}.{service} on your Home Assistant ({account}, {origin}) with: {data} |
| Sensitive card, Always allow label | Use {domain} services on your Home Assistant at {origin} without asking first |
| Admin → Network | Title `Network` · intro `Addresses on your local network that Meshstead may reach. Each was allowed by an admin, when connecting something there.` · empty `None yet. Connecting something on your network, such as Home Assistant, adds its address here.` · host-machine line `This is the machine Meshstead runs on.` · Remove confirm `Remove {host}:{port}? Connections that use it stop working until an admin connects them again.` |
| README / compose | `MESHSTEAD_OWN_PORTS`: Meshstead's own ports on this machine (the web port, 8091, and Postgres and the sandbox if published). Agents never reach them, even at a listed address. 22 is always included. |

## What is NOT needed for Milestone H

- The Fastmail kind, its token shape and the mail tools (release-1 2b's Fastmail half, 7, 8): Milestone F.
- Egress E1 beyond its Task 1 (the gate, the sandbox sockets, the forwarder, the workspace profile, the switch), E2, D0/D1, yolo, slice
  2's later tasks and slice 4. The workspace takes no part: the core makes the call with a token the model never sees.
- `ask_to_reach`, `web_fetch` on the list, the removal of `AllowHosts`, and "Add" on Admin → Network: Milestone D.
- A card for someone other than the asker (release 2 item 6), so a member's card can reach an admin.
- An org-wide connection that every member's agent uses (question 2). Each person connects their own.
- Address prefill by the model; mDNS `.local` names; self-signed https certificates; HA's websocket API, template API, events and its
  OAuth flow (a long-lived token is enough).
- New agents with every tool ticked (audit 7.1): Jeff ticks four boxes once.
- The skills catalog (Decided 11); a plugin loader that carries a plugin's own skills; HA's MCP server ("Later tasks").
- Hermes's `area` filter (the REST states list has no area) and its family-prefix pattern rule (an exact id or a `*` glob is enough).
- N1 itself (the milestone works without it; it is the off switch, so it is recommended in the same deploy).
- D1's host-machine port rule, if Jeff's HA is on another LAN machine than APPSVR2 (question 1). It is cheap and kept. D1 itself is
  needed (Decided 7).

## What can we delete? (challenging this plan)

- **`DestinationAudit`.** The entry could carry `RemovedAt` and be kept as a tombstone, making it its own audit. *Kept:* the unique index
  would need to be partial, and a list that holds removed rows is a filter everywhere it is read.
- **Pinned addresses.** Re-resolving to any private address (audit §11) is one field less. *Kept* (Decided 2).
- **The port-aware floor.** Needed only when a service shares the Meshstead host. *Kept:* APPSVR2 is such a host for other services, and
  the alternative (the host machine never listable) is a handicap by the guardrail test.
- **No pooling.** A per-destination handler would keep pooling. *Kept:* one line, and HA calls are few.
- **R12 as its own task.** It could stay inside T5. *Split* so H1 can start before T5 merges.
- **`ha_list_services`.** The model could guess service names. *Kept:* discovery is what makes "say something funny" work on an unknown setup
  (which TTS service exists).
- **The sensitive-domain card.** By the guardrail test, a lock opened by mistake is physical and not recoverable by undo: *kept*, as one
  existing card with "Always allow".
- **The cover class check** (one state read before the card). Asking for every cover is simpler. *Kept:* blinds asking would be a
  handicap; garage doors are the point.
- **Four tools, not three.** `ha_get_state` could stay inside `ha_list_entities` (`entity_ids` with one id). *Kept* for Hermes
  alignment (Taken 9): skills written for Hermes use these names.
- **The entity list.** The card already guards locks. *Kept:* it is the owner's hard "never" (deny `lock.*`), costs nothing when empty,
  and is what Hermes users expect.
- **Not added:** an address argument on `ask_for_secret`, a destination "Add" page, an org connection, a rate limit on HA calls, an
  HA-specific audit log, an audit row for a settings change (it only narrows).

## Risks

1. **Prompt injection drives HA with no card** (a media title saying "turn everything off"): lights, speakers, climate. The owner's own
   house and his recoverable risk; locks, alarms and garage or door covers ask; code-running and request-making domains are refused;
   the owner can deny entities outright. Scripts, scenes and automations can reach a lock indirectly (Decided 1, accepted gap; deny
   `script.*` closes it for a cautious owner). The entity tools mark the reply as having read outside content.
2. **The token crosses the LAN in plain http** when HA is on http. The owner's network; the card says so.
3. **A large HA install's states list over 5 MB** (release-1 Ruling 6's cap) can't be read whole; `ha_list_entities` then fails; `ha_get_state`
   still works. A later option is HA's template endpoint for server-side filtering.
4. **The core container reaching HA.** From the compose bridge, a LAN address normally routes; HA on the Meshstead host itself means the
   host's LAN address from inside a container. Not verified here; the live check shows it at once.
5. **An address change breaks the connection** (DHCP; Decided 2's pin). The sentence says to reconnect; a DHCP reservation avoids it.
6. **The entity tools as outside content** makes `job_manage` refuse a job set up in the same reply as a states read (audit 5.4, a refusal on
   dev). The agent can set the job first; audit 5.4's loosening fixes it.
7. **P0 is unmerged.** The whole destination path depends on it; its deploy can break an `AllowHosts` entry on the host machine.
8. **Parallel streams on shared files** (`ToolsServices.cs`, `ExecuteToolHandler.cs`, `Program.cs`): rebase on merge, in the order above.
9. **The Bobcat convention may land mid-plan;** tests written before it are ported, not rewritten.
10. **The blocked list goes stale** as HA and custom integrations add services that run code (an AppDaemon- or SSH-style custom
    integration). The list is a pinned constant; a review of it rides with each HA-plugin change, and the entity allow list is the
    owner's stronger tool.
11. **Jeff's Hermes setup is not verified** (the VM was unreachable). The Hermes page has no lock default; his "it wouldn't unlock"
    may be a deny list or the model's own caution. Question 1 asks what he wants here.
12. **`PooledConnectionLifetime = TimeSpan.Zero`** is believed to stop reuse; T4 proves it with its reuse row, or sends `Connection: close`.

## What was not verified

- No code was built or run. Home Assistant's REST API (`/api/`, `/api/config`, `/api/states[/<id>]`, `/api/services`,
  `POST /api/services/<domain>/<service>`, `?return_response`), the token's JWT shape and the Profile → Security menu are from HA's
  documentation as remembered, not re-read; T3's and H1's fakes follow them, and the live check is the reality check.
- Which TTS service Jeff's HA has (`tts.speak` with a TTS entity, or the older `tts.google_translate_say`): `ha_list_services` discovers it.
- That `.local` names don't resolve inside the core container, and that a self-signed certificate is the common local https case.
- The `ConnectCallback`'s access to `InitialRequestMessage.Options` (`SocketsHttpConnectionContext`, .NET 5+): believed, as the audit
  says; T4 reads it in the generated handler path.
- Hindsight was not searched (tools not available in this session).
- Read on 2026-11-17 (web): Hermes's HA plugin page; HA's `mcp_server`, `rest_command` and `downloader` pages. Not re-read: the pages for
  `shell_command`, `command_line`, `python_script`, `hassio` (their effect is as Hermes's page states it), `conversation.process`, and
  cover device classes (`garage`, `door`, `gate`). Whether HA's MCP server accepts a long-lived token, and the older `/mcp_server/sse`
  path, are not on the current page.

## Questions for the owner (three)

1. **Locks: ask once, or never?** The plan's default is a card on the first lock call, quieted by "Always allow", with the entity deny
   list empty. Hermes's page has no lock default, so "Hermes wouldn't unlock locks" was your config or the model. Should a new Home
   Assistant connection start with `lock.*` (and `alarm_control_panel.*`) denied, so a lock is out of reach until you remove the
   line? (One default value; the card stays either way.) And is your HA on APPSVR2 itself (`10.0.0.11`) or another LAN machine? The
   first needs `MESHSTEAD_OWN_PORTS` set before the deploy.
2. **One Home Assistant connection per person.** Each person connects with their own HA user's token (floor 3: a connection is used
   only in its owner's turns; HA's own users apply). So another member's agent can't use yours; they make their own token, and the
   address you listed already works for them. Is that right for a shared house, or should an admin's connection serve every member
   (a new "org connection" concept, which this plan does not build)?
3. **Job yolo's passkey.** The scheduling spec records "Decided (Jeff, 2026-11-16): jobs keep the step-up". This plan's doc edits drop
   it, reading 2026-11-17's "ask and done" as withdrawing it. Confirm that.

## Amendments to the existing documents (edit proposals; made in this PR's second and third commits)

Line numbers are on `origin/dev` 2d1d174 unless a branch is named. Rows C-1 to A-4 are applied in the second commit, C-11 and K-1 to K-3 (revision 2) in the third; E-8 waits for P0. Struck text is kept struck (~~like this~~) where the document already
uses that convention (the egress spec); elsewhere the line is replaced and the change noted in a top block.

| # | Document | Where | Edit |
|---|---|---|---|
| C-1 | connections release-1 plan | top, after the title block | Add "**Revision 2 (2026-11-18): Home Assistant first.** Tasks 1, 2a, 2b's seam, 3, 4, 5 and 6 are executed by `2026-11-18-connections-ha-first.md` with its deltas, which win where they differ. 2b's Fastmail half, Task 7 and Task 8 follow as its Milestone F. Rulings 3, 5 and 6 and the contract are amended below." |
| C-2 | release-1 | Owner decisions, `:53` "Fastmail first" | "Home Assistant first, then Fastmail (Jeff, 2026-11-17), on the same provider-agnostic `Connection`." |
| C-3 | release-1 | Ruling 3, `:78-81` | Append: "A turn initiated by the speaker's own job (in their private room, with them as its whole audience) counts as their private chat for the connection tools; `ask_for_secret` still needs a person's turn." |
| C-4 | release-1 | Ruling 5, `:85-89` | "the hosts recorded at connect time" → "the origins (scheme, host, port) recorded at connect time". |
| C-5 | release-1 | Ruling 6, `:90-92` | Replace with: "The credential reaches only a recorded origin: a public host over https, or an internal destination (an admin-listed exact host and port) over http or https; through `GuardedConnector` and its floor; no redirects, no cookies, no connection reuse, default certificate validation, at most 5 MB per response." |
| C-6 | release-1 | contract table, `:142` and `:147` | `IConnectionKind` gains `string? AddressLabel` and `string? AddressHelp` (null on both: catalog `Hosts`); `ConnectionUse.Http` "bound to the recorded hosts" → "bound to the recorded origins (with `BaseAddress` for an address kind)". |
| C-7 | release-1 | Global Constraints, `:188-190` | "`LoadAsync` first, returning `IResult` first, never null" → "the idiom gate (`.superpowers/briefs/idiom-gate.md`): refusals as `ProblemDetails` from `LoadAsync`/`Validate`, no `IResult`". (Contradiction with the gate, which postdates this line's template.) |
| C-8 | release-1 | Verified table, `:268` | "`TurnContext.InitiatedBy` is hard-coded `[Person, speaker]`" → "`InitiatedBy` is `[Person]` or `[Job]` (`TurnContext.cs:3`, `TurnContextBuilder.cs:43-46`, 2d1d174)". |
| C-9 | release-1 | What is NOT in release 1, `:276` and `:292` | "Job turns … a real `InitiatedBy`" → "Job turns may use connections for tools that ask nothing or are covered (HA-first plan); `schedule_followup` stays later." "LAN mail servers" → "LAN mail servers (possible through internal destinations; no separate design)". |
| C-10 | release-1 | Implementer routing, `:228` | Add "(HA-first plan: its own routing table governs Tasks 1-6.)" |
| C-11 | release-1 | contract table | `IConnectionKind` gains `IReadOnlyList<ConnectionSetting> Settings` (plain lists the owner edits; empty for Fastmail); `ConnectionUse` gains `Settings` (revision 2, Decided 10). |
| K-1 | skills plan | Task 12 | Add "Executed by the HA-first plan's K1, which ships `skills/bundled/home-assistant/`: `the_shipped_folder_is_empty` becomes `the_shipped_folder_holds_exactly_home_assistant`, and the commit message changes with it." |
| K-2 | skills plan | Ruling 31 | Append "Restored by the HA-first plan's K1, which ships the first bundled skill: a change to a bundled name forks it into the room; a create of one is refused." |
| K-3 | skills plan | Task 18 Step 2 (the roadmap's Ruling 31 line) | Append "(met by the HA-first plan's Task K1)". |
| S-1 | connections simplification spec (binding) | Decisions, after `:13` | Add "- **Home Assistant first (Jeff, 2026-11-17)**, then Fastmail, on the same core: `2026-11-18-connections-ha-first.md`." and in §6's intent notes "LAN mail servers (needs `GuardedConnector` and an admin allowlist)" → "(through internal destinations)". |
| E-1 | egress spec | top block (a), `:15-17` | Strike "with a fresh passkey, a fixed acknowledgement and"; add "**[HA-first plan, Jeff 2026-11-17: 'ask and done']** an admin turns it on or off; each change writes an audit row. No passkey, no acknowledgement." |
| E-2 | egress spec | decision 2, `:68` | Strike "Turning a room on also takes a fresh passkey (E1 M2)." The room's fixed acknowledgement stays (other members' words: recon C2.2). |
| E-3 | egress spec | decision 3, `:71-72` | Strike "turned on with a fresh passkey and the acknowledgement"; add "turned on or off by an admin on Admin → Sandbox, with an audit row". |
| E-4 | egress spec | decision 4, `:73-75` | Strike "The model's request becomes a **pending entry** an admin answers in Settings → Network with their passkey; no card. 'All ports' is an explicit admin choice on an entry." Add "**Internal destinations:** exact host and port only, made by an approval card an admin approves (the connect card from the HA-first plan; `ask_to_reach` later), each with an audit row. The machine Meshstead runs on is listable at an exact port that is not one of Meshstead's own (`Meshstead:Egress:OwnPorts`, plus 22)." |
| E-5 | egress spec | decision 5, `:76-79` | Strike the whole passkey text; add "Widening is an approval card or an admin's switch, each with an audit row. Turning anything off is immediate. No step-up is built." |
| E-6 | egress spec | "What it gives people", `:46-48`; §2 table `:124` | "an admin approves that host and port in Settings → Network" → "the agent asks on an approval card and an admin taps Allow". LAN row → "Only an exact listed host and port (internal destinations); the machine Meshstead runs on, never at its own ports". |
| E-7 | egress spec | §3, `:152-172` | Strike the `request_lan_host` pending-entry flow, "with the passkey" (both), "Approval exists only in Settings, so no tool, yolo, turn allowance or standing rule can add a host…" and the E1 step-up bullet. Add: "`ask_to_reach(host, port, why)` raises an Org-target card that only an admin approves; Always allow writes the entry. Yolo can't cover it (an Org target with no turn key, approval modes §2). Admin → Network lists entries and removes them; Remove cuts that entry's relays." |
| E-8 | egress spec, on `feat/egress-1` (after P0) | amendment (j) and §2 row | "cannot be listed in E1" → "is listable only at an exact port that is not one of Meshstead's own (HA-first plan D1); E1 lists nothing." Made in D1's PR, since (j) is not on `origin/dev`. |
| E-9 | egress spec | §5 E2 bullet `:234-235` and E2 tests `:261-263` | E2 → "the workspace gate reads internal destinations; `ask_to_reach`". Strike `approving_without_a_fresh_passkey_fails`; `no_tool_call_adds_a_lan_host` → `yolo_and_a_standing_rule_cannot_add_an_internal_destination`. |
| E-10 | egress spec | §6 (c) `:282-284`; "What can we delete?" `:329-331` | "approves with his passkey" → "taps Allow on the card". Strike "the org-targeted LAN card and its non-admin branch" from the delete list (it is now the design). |
| P-1 | E1 plan | Goal `:9-11`; lanes `:21-22`; Evidence `:58`; Architecture `:91-95`; Tech Stack `:104` | Drop "with a fresh passkey" and "a fixed acknowledgement" (on and off by an admin, with an `OrgAudit` row); the dial lane is Tasks 8, 9 and 10; "No step-up exists, and no `auth_time`. E1 builds it (Task 2)." → "No step-up exists, and none is built (Jeff, 2026-11-17)"; drop "ASP.NET Core Identity 10 passkeys". |
| P-2 | E1 plan | Global Constraints `:147-157`, `:168`, `:199`, `:204-206` | Remove Task 2 from the web-app, codegen and idiom lists; drop the WebAuthn `IResult` exception; "New: one document, `StepUp`" → none; drop "Task 2 adds `StepUp`'s schema"; "Task 2 adds two routes" → none. |
| P-3 | E1 plan | Binding point "Task 2: the proof", `:248-251` | Delete. |
| P-4 | E1 plan | Task 2, `:766-833` | Delete the task, and with it "sign-in requires user verification" (`IdentitySetup.cs` stays as it is). |
| P-5 | E1 plan | Task 3 `Decide`, `:350-359` | `Decide(EgressAsk ask, EgressPolicy? window, IReadOnlySet<(string Host, int Port)> internalDestinations)`, empty in M1: "an exact listed host and port passes rules 4 and 5, never 1-3 or 6-7" so E2 adds a lookup, not a restructure. `Organization.WorkspaceNetwork`'s doc: "turned on only with a proof" → "turned on by an admin, with an audit row". |
| P-6 | E1 plan | Task 8, `:835-886` | Title "off by default, on and off by an admin, with an audit row". Needs Task 3 only. `NetworkSwitch(bool? On)`. `Validate`: `On` null → 400 only. `Put` returns `(Store<Organization>, IStorageAction<OrgAudit>, OutgoingMessages)`. Tests: delete `turning_network_on_needs_a_fresh_passkey_and_the_acknowledgement` and `…spends_no_proof`; add `turning_network_on_writes_one_audit_row` **(S)**; keep the off, member, two-admins (now on `Organization`'s concurrency, `Program.cs:193`), old-document and queue rows. Mutations: drop the proof and purpose rows; add "write no audit row → its row red". Commit text without the passkey. |
| P-7 | E1 plan | Task 9, `:888-909` | No checkbox and no passkey: the off card shows the description and "what turning it on means" as text, and Turn on calls the PUT. Delete `the_turn_on_button_waits_for_the_acknowledgement`, `turning_on_confirms_a_passkey_then_sends_the_proof`, `a_cancelled_passkey_sends_nothing_and_says_so`, `a_403_says_the_confirmation_is_too_old`; add `turning_on_sends_the_put`. Manual check: sign in and toggle (no virtual authenticator). |
| P-8 | E1 plan | Task 13, `:948-972` | Needs 11a and 8. The room's acknowledgement stays (other members' words); the passkey goes: `turning_a_room_on_needs_a_fresh_passkey_and_the_acknowledgement` → `turning_a_room_on_needs_the_rooms_acknowledgement`. |
| P-9 | E1 plan | Copy `:1020-1025` | The acknowledgement checkbox row becomes the text under the description (not a checkbox); delete the two passkey toasts and the 403 title, and the org's acknowledgement title (a room's acknowledgement title stays, for Task 13); Button (off) → "Turn on". |
| P-10 | E1 plan | Order `:1047-1048, :1052`; owner's go `:1066`; Decided 1 `:1072-1078`; not built `:1127`; risks `:1164-1165` | Delete the Task 2 row; Task 8 needs 3; Task 13 needs 11a, 8. Delete "Sign-in now requires user verification". Decided 1: "An admin turns it on or off, with an audit row (no passkey, no acknowledgement: Jeff, 2026-11-17, 'ask and done')." Not built: "The LAN list" → "Internal destinations for workspaces (the HA-first plan builds the list; E2 makes the gate read it)". Risks: drop the Identity assertion and user-verification items; "a four-element tuple" → "a three-element tuple". |
| A-1 | approval modes spec | §5, `:119-121` | "(`PUT /api/jobs/{id}/approval-mode`, passkey step-up and the acknowledgement; the challenge is bound to the person, the job and "yolo on", single use, short-lived; turning it off needs none)" → "(`PUT /api/jobs/{id}/approval-mode`, with the acknowledgement; turning it off needs nothing. No passkey: Jeff, 2026-11-17, 'ask and done')". |
| A-2 | approval modes spec | §6, `:133-134` | "the passkey step-up endpoint (new) and the Jobs-page switch" → "the Jobs-page switch". |
| A-3 | scheduling spec | `:52`, `:220-226`, `:247`, `:282` | "with a step-up" / "with a passkey step-up (new: …)" / "jobs keep the step-up" / "(step-up, §7)" / "with its passkey step-up" → without the step-up, noting "withdrawn 2026-11-17 ('ask and done'; question 3 of the HA-first plan)". |
| A-4 | scheduling S1 plan | Deferred, `:410` | "a job's yolo mode, with a passkey step-up" → "a job's yolo mode (no passkey)". |

## Contradictions found between the documents

1. **Release-1's idiom line** ("returning `IResult` first") against the idiom gate and E1's "No `IResult`" (C-7).
2. **Release-1's "`InitiatedBy` is hard-coded"** is stale: job initiators exist on `dev` (C-8).
3. **Scheduling's "Decided (Jeff, 2026-11-16): jobs keep the step-up"** against this brief's "job yolo drops its passkey" (A-3, question 3).
4. **Egress §3 and "What can we delete?"** say no card, approval only in Settings with a passkey, and delete "the org-targeted LAN card";
   Decided 2 makes that card the design (E-7, E-10).
5. **Egress §2 pins a listed name's addresses at approval; audit §11 re-resolves to any private address.** This plan keeps the pin
   (Decided 2).
6. **The audit kept a one-sentence acknowledgement on the org switch (3a.1); this brief says plain on/off with an audit row.** This plan
   follows the brief for the org switch and keeps the room switch's acknowledgement (recon C2.2: other members' words).
7. **Amendment (j) exists only on the unmerged `feat/egress-1`**, so its edit waits for P0 (E-8).
8. **The web-search plan (c37a419) makes a LAN SearXNG transport "an accepted exception to the connector floor"**: a second LAN path
   outside the list. Fold into internal destinations later (audit 2.7); not changed here.
9. **The audit put the destination's audit in an `OrgAudit` row;** `OrgAudit.cs:13-16` says a kind needing other ids gets its own record
   (Decided 4).
10. **E1 Task 2 says the step-up is reused by "E2's LAN approvals and S2's job yolo"**: both now drop it, so nothing uses it (P-4).
11. **"Hermes wouldn't unlock locks" against Hermes's page**, which has no lock default (`lock.*` only as an example deny value). His
    config is not verified (VM unreachable); question 1.
12. **The relayed note gives HA's MCP server "OAuth or long-lived token" and an older `/mcp_server/sse` path;** the current HA page
    documents only `/api/mcp` (and per-set URLs) with OAuth 2.0 and PKCE. The plan says "not verified" for both.
13. **The skills plan's `the_shipped_folder_is_empty` and Ruling 31** assume no bundled skill ships yet; K1 ships one and changes both
    (K-1, K-2), as Ruling 31 itself foresaw.
