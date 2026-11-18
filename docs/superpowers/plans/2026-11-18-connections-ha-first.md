# Connections, Home Assistant First: Implementation Plan ("connect my Home Assistant; say something funny on the speaker")

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use
> checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer
> brief for a task that touches Wolverine, Marten or Wolverine.HTTP code (T2, T4, T5, T7, D1, R12, N1, H2), and Block 2 into every
> review prompt for those tasks. Every brief also carries Jeff's rule and the guardrail test (below) and: "If this brief disagrees
> with the code, or a test it asks for could not fail on its bug, stop and report; don't work around it."

**Revision 3**, on `origin/dev` **74b9eab** (merged into this branch). Docs only: nothing was built or run for this plan.
- Revision 1 (2d1d174): the plan.
- Revision 2: Jeff's facts: HA on his LAN; plugin **and** starter skill; Hermes's names and floors.
- **Revision 3: Fable plan review 1** (`.superpowers/sdd/ha-plan/review-1.md`, "Sound with changes": 12 MUST-FIX, 13 SHOULD-FIX)
  **and the coordinator's rulings on it** (Jeff delegated: "ask and done", "guardrails fine, handicapping not", "avoid
  over-engineering"). The table "Review 1: what changed" at the end maps every finding to its edit.

**Why (Jeff, 2026-11-17):** "I asked Hermes (Jules) if she could 'Connect to my google home speak and say something funny.' She has
HomeAssistant access so... in about a minute, she did. That's the beauty of the product." Meshstead must do that.

**Goal (Milestone H):** In his private chat, an admin says "Connect my Home Assistant", gets the existing secret card with an Address
field and a masked token field, pastes a long-lived access token, taps Connect, and then "say something funny on the kitchen
speaker" makes the speaker talk, with no card. The token never reaches the model, the transcript, the logs, the traces, the workspace
or the backups. The core reaches exactly the recorded `host:port` on the LAN and nothing else private. Right after the first speak:
the entity allow/deny list (H2), the starter skill (K1) and Admin → Network (N1). Fastmail follows on the same core.

**Architecture:**
- **The connections core of release 1, reordered.** `SecretBlob` + key file (Task 1), `Connection` + store (2a), the plugin seam
  (2b), the speaker's own connection through the guard (3), the secret card (4), scrubbing and the paste check (6), My connections
  and the card on the web (5): as planned in `2026-11-16-connections-release-1.md`, with the deltas in each task below. Those task
  bodies are the brief; this plan's deltas win where they differ.
- **A connection is bound to recorded origins** (scheme, host, port), not hosts. A kind either has catalog hosts (Fastmail) or asks
  for an address (Home Assistant: `AddressLabel`, `AddressHelp`). The credential goes only to a recorded origin. `https` is
  required, except for an origin that is an internal destination.
- **Internal destinations: one org list of exact `host:port` entries** for which the private-address refusal is lifted, each with
  the addresses it resolved to when it was allowed. In Milestone H an entry is written only by the connect card, in the same commit
  as the connection, when the person connecting is an admin (Jeff's install: one tap), with one audit row. The connector floor
  (merged in PR #101) still refuses loopback, link-local, metadata, the compose subnets and **the machine Meshstead runs on, on every
  port**, for listed entries too. Making that machine listable at a non-Meshstead port is Milestone D's (D3), needed only if a Home Assistant ever runs on
  the Meshstead host (Jeff's runs on a separate LAN machine, Taken 14).
- **One transport.** The singleton connection handler's `ConnectCallback` reads the request's approved destination (set by the
  signing handler, only for an origin `ConnectionAccess` found listed) and lets exactly that `host:port` through the private-address
  check, never through the floor. HTTP/1.1 only, connections not reused, so every request's connect is checked. `web_fetch` keeps
  its own transport, which never reads the list.
- **The Home Assistant plugin** (`Meshstead.Plugins.HomeAssistant`, references only `Meshstead.Abstractions`; the first in-box
  plugin, in the shape release-1 gives mail; no loader or settings page yet, but loader-ready: everything it brings is in its
  `IMeshsteadPlugin`): connection kind `home_assistant` (base URL + long-lived access token) and four tools named as Hermes names
  them, `ha_list_entities`, `ha_get_state`, `ha_list_services`, `ha_call_service`, over HA's REST API. It holds what only code can:
  the token handling (through the core) and deterministic guards:
  - **Blocked domains** (code execution on the HA host, or requests it makes for the call) are refused outright (H1).
  - **Sensitive calls are a hybrid** (Taken 13) on the existing card. **Every time** (the card offers only "Approve once" and
    "Don't allow"; no standing or turn path): `lock`, `alarm_control_panel`, `camera`, and garage, door and gate covers (or a cover whose class can't be read).
    **Once** (the card also offers "Always allow", which quiets that domain): `valve`, every other cover,
    `homeassistant.stop`, `mqtt`, `conversation`, `script`, `automation`, and the generic `homeassistant` services on a target the
    plugin can't enumerate (H1).
  - **A per-connection entity allow/deny list**, a plain setting the owner edits on My connections (H2, right after the first
    speak).
  - Everything else runs with no card.
- **The starter skill `home-assistant`** (know-how in markdown, no code, never a secret): how to find a speaker and make it talk, how
  to discover what the house has, and a section the agent fills in with the house's own names. It ships as a bundled skill (skills
  plan Task 12's loader, built here as K1); the agent's refinements fork it into the conversation's room. Off the critical path.
- **Job runs may use connections**: a turn initiated by the owner's own job (in the owner's private room, owner as its whole
  audience) passes the connection rule, as a person's turn does.

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59, Wolverine.HTTP, `System.Security.Cryptography.AesGcm`, `HttpClient` +
`System.Text.Json`, xunit.v3 + Shouldly + Alba + Testcontainers (Bobcat specs per `docs/testing.md` once it lands), Vue 3 + Vitest.
**No new NuGet or npm package** (Bobcat's packages arrive with the Bobcat adoption, not here).

**Sources (binding first):**
- `docs/superpowers/specs/2026-11-15-connections-simplification.md` (binding: the permission model is the existing approval card; the
  six floors).
- `docs/superpowers/plans/2026-11-16-connections-release-1.md` ("release-1"), merged as a document and unbuilt.
- `.superpowers/sdd/reach-audit/audit.md` ("audit"), §10, §11 and "Home Assistant path".
- `.superpowers/sdd/ha-plan/review-1.md` ("review 1").
- **Hermes's Home Assistant plugin** (`https://hermes-agent.nousresearch.com/docs/plugins/homeassistant`, read 2026-11-17, re-read by
  review 1): tools `ha_list_entities` (`domain`, `area`, `name`, `entity_ids`, `max`), `ha_get_state`, `ha_list_services`,
  `ha_call_service` (domain, service, `entity_id`, `data`; names `^[a-z][a-z0-9_]*$`); `HASS_TOKEN`, `HASS_URL`; a blocklist of
  `shell_command`, `command_line`, `python_script`, `pyscript`, `hassio`, `rest_command` ("Home Assistant has no service-level access
  control, so this blocklist is the only guard"); `HASS_ENTITY_ALLOWLIST` / `HASS_ENTITY_DENYLIST` (deny wins; area, device, floor and
  label targets and `entity_id: all` refused when a list is set; a call naming no entity refused except `notify.*` and
  `persistent_notification.*`). **No lock default** (`lock.*` only as an example deny value). Jeff's Hermes config is not verified
  (his VM was unreachable).
- **Home Assistant pages** (read 2026-11-17): `mcp_server` (`/api/mcp`, OAuth 2.0 with PKCE; "Device control" reaches only entities
  exposed to Assist), `rest_command` (URL and payload are templates), `downloader`; by review 1: the REST API page
  (`contributors.home-assistant.io/core/internals/rest-api/`: `?return_response` answers `{changed_states, service_response}`, a
  service that raises answers 500), `cover` (device classes), `tts`, `debugpy` ("Anyone who can reach the debugger port can run
  arbitrary code on your Home Assistant instance"), `mqtt`.
- `docs/superpowers/specs/2026-11-16-sandbox-egress-design.md` ("egress") and `docs/superpowers/plans/2026-11-18-egress-e1.md`
  ("E1"), for the connector floor only.
- **The connector floor: merged** (E1 Task 1, PR #101, `origin/dev` 74b9eab): `GuardFloor.cs` (`Refuses(address)`: special ranges,
  metadata, the core's subnets, and `HostAddresses` on every port) and `GuardedConnector(resolver, allowHosts, dial, GuardFloor
  floor, bool ipv4Only)` (`GuardedConnector.cs:57`). Also merged since 2d1d174: web search Task 3 (#96) and the download fix (#100).
- Project memory: `feedback-web-access-not-paranoid` (the guardrail test and the BOUNDARY paragraph), `feedback-avoid-overengineering`,
  `feedback-human-is-accountable`, `project-agents-need-real-reach`, `project-memory-adapter-shape`, `feedback-idiomatic-before-iterating`.

**Jeff's working rule: "Guardrails are fine. Handicapping is not."** (2026-11-17.) **The guardrail test that applies it (every
brief and every review):** (1) can the owner recover from the worst case (undo, backups, audit trail)? If yes, do not gate it; log at
most. (2) Does the harm land on another person or a secret? If yes, a deterministic, invisible floor is justified. A gate failing
both is a handicap: drop it or make it a default-open dial. An outside-content mark that leads to a card in the owner's private chat
is friction to avoid. Reviewers also flag gates that do nothing. Privacy scoping and tags between people stay, whatever this test
says about friction (BOUNDARY).

## Decided (taken before this plan; not re-litigated; cited as "Taken n")

1. **Home Assistant first, Fastmail second**, on the same core. The Fastmail kind, its token shape and the mail tools (release-1 2b's
   Fastmail half, 7, 8) move to Milestone F.
2. **Internal destinations** (audit §11): one org list of exact `host:port`, authorized by the existing approval card ("ask and
   done"): the connect card in this plan, `ask_to_reach` later; an admin's tap; one audit row; **no passkey step-up, no
   acknowledgement**. Never listable: loopback, link-local, metadata addresses, the compose subnets, and Meshstead's own ports on its
   host (`Meshstead:Egress:OwnPorts`, written by the installer, plus 22). It replaces the file-only `web_fetch` `AllowHosts`
   (Milestone D). The admin-only rule for an Org-target card (`ApprovalAuthority.cs:63-66` today lets the asker approve) is built
   with the first tool that raises one (D2); in Milestone H the connect card's listing has its own admin check in the secret route.
3. **A connection's client is bound to recorded origins.** `http` is allowed only for an internal destination; credentials go only
   to the recorded origin; the connect card adds the destination when the origin is internal.
4. **The Home Assistant plugin:** kind with base URL + long-lived access token (masked field on the `ask_for_secret` card); the four
   Hermes-named tools (Taken 9); no card for ordinary services; sensitive calls by the hybrid rule (Taken 13: a card every time for the
   physical-security domains, once for the rest, quieted by "Always allow"); an owner's own job runs may use it.
5. **The platform-prompt line** "Plugins and scheduled tasks don't exist yet…" (`PlatformPrompt.cs:130`) is fixed by a separate
   small change already under way. This plan depends on it landing before the milestone deploy; it does not edit it.
6. **Floors that stay:** secrets never in queries, URLs, logs or transcripts; tokens never in the workspace environment or the
   model's context; held secrets scrubbed from arguments, results and model inputs; privacy and tag scoping between people.
7. **Jeff's Home Assistant is on his LAN** (a private address such as `10.0.0.x:8123`). Internal destinations (D1) are on the
   first milestone's critical path. **Answered (Jeff, 2026-11-18): it runs on a separate LAN machine, not on APPSVR2** (Taken 14).
8. **Plugin and skill, both** (Jeff): the plugin is the connection kind, the typed tools, the host-side token handling and the
   deterministic guards; the skill is know-how the agent writes and refines. A bundled starter skill ships with the plugin.
9. **Hermes alignment:** the tool names `ha_list_entities`, `ha_get_state`, `ha_list_services`, `ha_call_service`, and Hermes's two
   floors (blocked domains in H1; the entity allow/deny list in H2) beside our first-use card.
10. **HA's MCP server is later**, and this plan must not box it out (see "Later tasks").
11. **Answers recorded** (coordinator, under Jeff's delegated rules, 2026-11-18): ~~**locks ask once**~~ (superseded by Taken 13: locks ask every time), **with no default deny** (a pre-set
    `lock.*` deny is a handicap the owner would have to find and remove); **one connection per person** (floor 3; an org connection
    is a new concept, not here); **keep the address pin for Milestone H** (Decided 2).
12. **Up to four concurrent implementation streams** (coordinator, 2026-11-18): every .NET test runs on APPSVR2 through
    `remote-test.sh` and every web test through `remote-web.sh`; nothing heavy runs on the laptop.
13. **Sensitive calls are a hybrid** (Jeff, 2026-11-18: "I'm good with hybrid"). Physical-security domains ask every time, with no
    "Always allow" (a standing key only to bind the card to its origin); the rest ask once and "Always allow" quiets them; code-running services are blocked. It supersedes "Ask once" for
    every sensitive domain and the earlier "all covers" simplification (the `device_class` rule returns, only to choose between every
    time and once for covers). The detail is Decided 1. Jules's prompt asks every time for lock/open/arm/camera; Meshstead matches
    that for the physical-security domains in code (`memory/reference-jules-ha-policy.md`).
14. **Home Assistant runs on a separate LAN machine, not on APPSVR2** (Jeff, 2026-11-18). The open question is answered. D3 (the
    port-aware floor, `OwnPorts` + 22) stays deferred: it is needed only if a Home Assistant ever runs on the Meshstead host.
    `MESHSTEAD_OWN_PORTS` is not needed for the first milestone.
15. **Job yolo takes no passkey** (Jeff, 2026-11-18: "Yolo no passkey"). It replaces the 2026-11-16 decision that jobs keep the
    step-up; amendments A-1 to A-4 record it as decided.

## Decided in this plan (defaults; the owner can override)

1. **Sensitive calls are a hybrid** (Jeff's ruling, 2026-11-18: "I'm good with hybrid"; Taken 13; it replaces "Ask once" for every
   sensitive domain). A call is classified by what it names. Where one call matches both rules, the stricter wins.
   **Asks every time.** The card offers only "Approve once" and "Don't allow": no "Always allow" and no "Allow for this reply". The
   need still **carries a `StandingKey`** (the connection id, its recorded origin and the domain), so R12's `CardStandingKey` binds
   the card to it and a reconnect to another origin between the card and the grant is refused ("Ask again"). What makes it every-time is a
   need flag (`AlwaysNotOffered`) that the card builder and the standing-rule and turn-allowance covers both honour: the card does not
   offer "Always allow", and no standing rule or turn key can be created for the call or match it. So a prompt-injected call can never ride
   a remembered approval. (This replaces the earlier sentence that every-time calls carry no `StandingKey`, `StandingLabel` or
   `TurnKey`: they carry a `StandingKey` for binding but offer no standing or turn path.) In a job run it is refused at once, as every
   call that needs a card is. A call is every-time when:
   - its service domain is `lock`, `alarm_control_panel` or `camera` (every `camera` service: images, streams, snapshots, recording,
     configuration), or any entity it names is in one of those domains (so `homeassistant.turn_off` on `lock.front` asks every time);
   - its service domain is `cover`, or it names a `cover.*` entity, and any named cover's `device_class` (one state read before the
     card) is `garage`, `door` or `gate`, or can't be read, or the call names no cover.
   **Asks once.** The card offers "Approve once", "Don't allow" and "Always allow" (its line names the domain); "Always allow" is a standing approval keyed to the
   connection and domain, and quiets that domain (no `TurnKey`). A call is once when:
   - it is a `cover` call and every named cover has a readable `device_class` other than `garage`, `door` and `gate` (blinds,
     curtains, shutters): keyed `cover`. The `device_class` rule only chooses between every time and once;
   - its service domain is `valve` (a water main is physical): keyed `valve`;
   - it is `homeassistant.stop` (HA stays down until someone starts it): keyed `homeassistant`. `homeassistant.restart` does not ask
     (HA comes back by itself: recoverable);
   - its service domain is `mqtt` (`mqtt.publish` writes any topic, so it can drive a Zigbee2MQTT lock around the entity list and the
     lock card): keyed `mqtt`;
   - its service domain is `conversation`, `script` or `automation` (each can do anything the owner's HA can): keyed by that domain.
     Not blocked: blocking them would be a handicap; asking once and "Always allow" is the guardrail;
   - **a broad target on a generic service:** a `homeassistant.turn_on`, `turn_off` or `toggle` call with an `area_id`, `device_id`,
     `floor_id` or `label_id` target, `entity_id: all`, or no named entity: keyed `homeassistant`. *Why this rule:* it is the simplest
     correct one. Resolving what an area or label holds needs HA's websocket or template API (the REST API doesn't say), and refusing
     broad targets would be a handicap. A domain-specific service on a broad target (`light.turn_on` on an area) can only touch its own
     domain, and the every-time and once rules above already ask by domain.
   **Blocked outright (code execution only, never a card):** `shell_command`, `command_line`, `python_script`, `pyscript`, `hassio`,
   `rest_command`, `downloader`, `debugpy` (H1).

   Everything else (lights, media players, `tts`, notify, climate, scenes) runs with no card. *Why:* physical security (a lock, an
   alarm, a camera, a garage door) is not recoverable by undo and the harm lands in the house, so each call asks and nothing remembered
   can answer for it; the once domains can do a lot but the owner can recover, so one "Always allow" is the guardrail; the rest the
   owner can recover from (guardrail test 1). *Accepted gap:* `scene.turn_on` can set a lock's stored state; the entity deny list (H2)
   can deny `scene.*`. The card is a seatbelt against accidents, not an adversary boundary.
2. **An entry pins the addresses its host resolved to when it was allowed** (egress §2). A literal IP pins itself. A name whose answer
   changes is refused with its own sentence until reconnected (MUST 3). Kept for Milestone H (Taken 11); revisit with D2 (re-pin on an
   admin's tap, without a new token). The card's help says to use the IP address.
3. **No address prefill.** The person types the address on the card; `ask_for_secret` takes no address argument, so injected text
   can't pre-fill where a token goes.
4. **The audit row is its own small record, `DestinationAudit`**, because `OrgAudit`'s rule (`OrgAudit.cs:13-16`) says a kind that
   needs other ids (here, which host and port) gets its own record.
5. **Two admins connecting one new address at once:** the unique index on (org, host, port) makes one lose; the route answers 409
   and the card stays, as release-1's `ConnectionRaceException` does.
6. **The machine Meshstead runs on is not listable in Milestone H.** The merged floor refuses its addresses on every port, listed or
   not, and D1 adds no exception. In Milestone H an entry is written only after an admin typed the address and the service there
   answered as Home Assistant with that token, so Meshstead's own ports are not listable by this path anyway. The port-aware rule
   (`OwnPorts` + 22) is task **D3** in Milestone D; it stays deferred: Jeff's HA is a separate LAN machine (Taken 14), so it is needed only if a Home Assistant ever runs on the
   Meshstead host. When built: `OwnPorts` unset → the host machine is not listable; no other fallback (APPSVR2's published web port is **8780**, its
   container port 8080; the installer writes the set).
7. **Outside content:** `ha_list_entities` is **not** marked: its lines are id, state and friendly name, each flattened to one line and
   cut at 120 characters, so nothing in it can carry a paragraph of instructions, and a list read leaves no skill card or `job_manage`
   refusal on the goal path. `ha_get_state` is marked (`BringsOutsideContent: true`: attributes carry media titles and calendar text).
   `ha_call_service` sets `ToolResult.FromOutside` when `return_response` is used (calendar, weather and to-do responses hold other
   people's text). `ha_list_services` is not marked.
8. **The connection transport neither pools nor multiplexes:** `PooledConnectionLifetime = TimeSpan.Zero` (connections are not stored,
   so not reused) and HTTP/1.1 only (`HttpVersionPolicy.RequestVersionExact`), so one connection never carries two requests.
9. **Blocked domains: refused outright, no card, every time: code execution only.** `shell_command` (shell commands on the HA host),
   `command_line` (commands behind sensors and switches), `python_script` (Python on the HA host), `pyscript` (the custom scripting
   integration), `hassio` (add-on control, add-on stdin, host shutdown and reboot), `rest_command` (HTTP requests from the HA server
   whose URL and payload the call can fill: an SSRF path into the LAN), `downloader` (`download_file` fetches a URL onto the HA host)
   and `debugpy` (`debugpy.start` opens a remote debugger: arbitrary code). The first six are Hermes's. *Cost:* the agent can't
   restart add-ons or download files through HA. The refusal is one fixed sentence; the list is a constant in the plugin, pinned by a
   test, and left out of `ha_list_services`.
10. **The entity allow/deny list is a per-connection setting (task H2)**, plain lists the owner edits on My connections (no card, no
    audit: it only narrows). Empty means unrestricted. A pattern is an exact entity id or a glob with `*` (`lock.*`, `*garage*`),
    at most 255 characters, matched without backtracking. **Deny wins**; with an allow list, nothing outside it is listed, read or
    called. When either list is set (Hermes's rule): every entity a call names is checked (H1's `HaTargets.Named`); an `area_id`,
    `device_id`, `floor_id` or `label_id` target, and `entity_id: all`, are refused (HA resolves them server-side); a call that names
    no entity is refused, except `notify.*` and `persistent_notification.*`; `script.<name>` is checked as the entity
    `script.<name>`. `ha_list_entities` hides denied entities; `ha_get_state` refuses them. The kind declares the setting; the core
    stores it on the `Connection` and hands it to the plugin, so the core still knows nothing of Home Assistant.
11. **The starter skill ships through skills plan Task 12's bundled loader (the stopgap), not the skills catalog** (K1). Task 12 is not
    on `origin/dev` (only `IBundledSkills` and `NoBundledSkills`, `Program.cs:111`). *Cost:* one Sonnet task of about half a day plus
    an Opus review, off the critical path; it flips `the_shipped_folder_is_empty` and restores the write path's bundled branch
    (skills plan Ruling 31). The catalog (skills design's first follow-on) is larger: a source, an index, install and update. When a
    plugin loader exists, the folder moves into the plugin and the plugin declares it.
12. **Every Home Assistant string that reaches the model is flattened** (controls, newlines, bidi and zero-width removed) by one helper,
    `HaText.Flat`: `state`, `friendly_name`, `location_name`, service descriptions and field names, error messages. So a
    `friendly_name` with a newline can't forge a line.
13. **The connect result says whether the agent can use it** (MUST 2): when the calling agent has none of the kind's plugin's tools,
    the result tells the person an admin can add them. Offering a plugin's tools automatically is left to Jeff (question 2).

## Global Constraints

- **Branches.** Each task: a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged, branch
  `feat/ha-<task>` (for example `feat/ha-t4`), PR to `dev`. Merge-base must be `origin/dev`: never stack branches. Never push `dev`
  or `main`, never merge, never deploy. Deploys are Jeff's, after the milestone's reviews, with the backup and rollback routine.
- **Tests first, with named mutation proofs.** Write the spec, watch it fail for the stated reason, implement, watch it pass; then
  apply each named mutation, see its spec go red while its control stays green, restore, and list each in the PR. Rows marked
  **(S)** guard a floor (secrets, other people, the network floor) and get a full proof; others are sampled
  (`feedback-risk-based-mutation-proofs`). **A test that cannot fail on the bug it is named for is a finding, not a nit.**
- **Test convention: Bobcat Given/When/Then specs where sensible.** The Bobcat adoption (`chore/bobcat-adoption`, under review) lands
  `docs/testing.md`. When a task's branch is cut:
  - **If `docs/testing.md` is on `origin/dev`:** behaviour tests are Bobcat specs in its convention: a `[BobcatFeature]` class on the
    project's spec base (`WolverineHttpSpec`/`WolverineSpec` over the existing fixture), Given (seeded org, room, connection,
    destination) / When (the real endpoint through Alba, or a turn through the real handlers with `FakeChatClient`) / Then (status,
    stored documents, what the fake HA server received). Theories become `[BobcatTheory]` rows.
  - **If it is not:** xUnit v3 + Alba tests on the existing fixture, each body in Given/When/Then order with those three comments; they
    are ported when `docs/testing.md` lands (not a blocker).
  - Pure functions (`Origin.TryParse`, `Reach.Classify`, `HaGuards`, `HaTargets`, `SecretBox`, the card text) stay plain xUnit theories.
  - The mutation-proof rule applies to both forms unchanged.
- **Where tests run (foreground only; check `ps` before starting a run).** `.NET`: `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`;
  `$R <wt> tests/Meshstead.Web.Tests --filter-class "*Name*"`, likewise `Meshstead.Core.Tests`. Web: `.superpowers/remote-web.sh`
  (T7, N1, H2). `bash tests/deploy/keys_test.sh` (T1). The full suite of each touched project before every commit. Nothing heavy
  runs on the laptop.
- **Codegen after any task that adds or changes an endpoint or handler** (T5, T7, N1, R12, H2): on a scratch copy, as E1's Global
  Constraints give it (`dotnet run -- codegen write && dotnet run -- codegen test`, both exit 0); read the generated file of each
  touched chain.
- **Wolverine idiom (the gate supersedes release-1's "returning `IResult` first").** One endpoint per file; `[NotBody] Person caller`;
  refusals as `ProblemDetails` from `LoadAsync`/`Validate`; `[Entity]` for load-by-id; `[EmptyResponse]` with side effects returned
  (`IStorageAction<T>`, `IMartenOp`); **no `IResult`**. The secret route reads its body raw from `HttpRequest` (release-1 Task 4) and
  says so with `// Idiom deviation:`. Skills to read first: `wolverine-http-fundamentals`, `wolverine-handlers-declarative-persistence`,
  `wolverine-http-return-types`, `wolverine-handlers-railway-programming`, `marten-advanced-indexes-and-query-optimization` (unique
  index), `wolverine-testing-integration-marten`, `critterstack-sdd-bobcat-authoring`.
- **Module rules** (release-1's, extended): `Meshstead.Plugins.HomeAssistant` references only `Meshstead.Abstractions`, has no
  `PackageReference`, constructs no `HttpClient`, `HttpClientHandler`, `SocketsHttpHandler` or `HttpMessageInvoker`, and uses no type
  in `System.Net.Sockets`, `System.Net.WebSockets` or `System.Net.Quic` (T3 review 1, F4). Only `Meshstead.Web`
  (composition root) references it. No `src/**/*.cs` outside `src/Meshstead.Plugins.HomeAssistant/` matches
  `(?i:home.?assistant|\bhass(io)?\b)|\bHa[A-Z]|\bha_[a-z]` (the last two case-sensitive: the plugin's type and tool prefixes, since
  the first part alone can't see a type named `HaStates`; T3 review 1), **except `src/Meshstead.Web/Program.cs`, where exactly one
  line matches** (its `AddMeshsteadPlugin(new Meshstead.Plugins.HomeAssistant.HomeAssistantPlugin())` line). The pattern is a
  heuristic (a name split across string literals passes it); trusted code and review remain the boundary. Only `ConnectionStore` reads `SecretBlob` or `Connection`; only
  `InternalDestinations` and the two admin network endpoints read `InternalDestination` (`ReadPathTests`, `ToolsModuleTests.OwnDocuments`).
- **Logs, spans, ProblemDetails and messages hold ids, kinds and counts**, never a secret. An origin (scheme, host, port) is
  configuration, not a secret: it may appear on `Connection`, `InternalDestination`, `DestinationAudit`, the card, My connections,
  Admin → Network and tool results; never in a log line with a token. No `[Audit]` member on anything new.
- **Wire compatibility.** `ExecuteTool` gains only the trailing `string? CardStandingKey = null` (R12; same `[MessageIdentity]`). No new
  message type. New stored enum `DestinationAuditKind { Allowed, Removed }`, members only appended. `MessageNameTests` unchanged.
- **Pinned counts, relative to what `origin/dev` pins when each branch is cut** (88 routes in `WireSurfaceTests.cs:135` and 55 in
  `NotBodyTests.EndpointCount`, `NotBodyTests.cs:109`, unchanged at 74b9eab; `NotBodyTests` counts `Load*`/`Before*` methods only):
  - **Milestone H:** routes T5 **+1** (`POST …/approvals/{turnId}/{callId}/secret`), T7 **+2** (`GET /api/me/connections`,
    `DELETE /api/me/connections/{connectionId}`): **+3**, so 91; loader endpoints T5 **+1** (`SubmitSecret`), T7 **+1**
    (`RemoveConnection`, which may only read `Connection` through `ConnectionStore`): **+2**, so 57.
  - **Right after:** N1 **+2** routes (`GET /api/admin/network`, `DELETE /api/admin/network/{destinationId}`), **+0** loaders (`[Entity]`
    and a query); H2 **+1** route (`PUT /api/me/connections/{connectionId}/settings`), **+1** loader (`PutConnectionSettings`). With
    both: routes **+6** (94), loaders **+3** (58). K1 adds no route.
  - Other PRs that land first move the base (review 1 counts `feat/web-search-5` at +1 loader and remove-guests PR 2 at −2 routes,
    −1 loader); each task restates its numbers from the base it was cut from.
  - Every new route gets its rows in `WireSurfaceTests`, `EndpointAuthorizationTests` and `CallerMiddlewareTests`.
- **Copy** is verbatim from the Copy table; a task may not invent a sentence without adding it there. Neutral words (org, room,
  person, admin, owner), never "household", no personal names in code, tests or copy. The core's web app names no plugin.
- **Hindsight** was not searched for this plan (its tools were not available in the session). Each implementer calls
  `hindsight_search_knowledge_pages` before writing tests, per the standing rule.

## Implementer routing and reviews

| Task | Implements | Review |
|---|---|---|
| T1 Key and box | Opus | **Opus deep** (crypto, secrets at rest) |
| T2 Contract, documents, store | Sonnet, thinking high | **Opus deep** (the store of secrets) |
| T3 Plugin seam and HA kind | Sonnet, thinking high | Opus |
| D1 Internal destinations | Opus | **Opus deep** (egress floor) |
| R12 An approval binds its card's key | Opus | **Opus deep** (approval path) |
| T4 Speaker's own connection through the guard | Opus | **Opus deep** (egress, credential binding) |
| T5 Secret card server, address, destination | Opus | **Opus deep** (secret route, destination grant, the admin check) |
| T6 Scrubbing and the paste check | Sonnet, thinking high | **Opus deep** (secrets) |
| T7 Web: secret card with address, My connections | Sonnet | **Opus deep, scoped to `SecretCard.vue`'s value handling**; Opus for the rest |
| H1 HA tools, blocked and sensitive guards | Sonnet, thinking high | Opus (re-runs the guard and binding mutations) |
| N1 Admin → Network | Sonnet (web half a Pi candidate) | Opus |
| K1 Bundled loader and the starter skill | Sonnet | Opus (the write path's bundled branch; the skill text read for secrets and for prompt it shouldn't carry) |
| H2 Entity allow/deny list | Sonnet, thinking high | Opus (the entity scan and the broad-target refusals) |

Every review re-runs the task's named mutations and has a "what can be deleted" pass. Deep reviews read the diff against the floors
and re-run every **(S)** row. Green CI is not review (there is no CI; tests run on APPSVR2).

## Lanes (up to four streams; the critical path first)

```
lane 1  (critical path)   T1 ──► T2 ──► T4 ──► T5 ──► T7 ──► [deploy + live check]
lane 2                    D1 ──────────► T3 (after T2) ──► H1 (after T4, R12)
lane 3                    R12 ─► T6 (after T2) ─► N1 (after D1)
lane 4  (off the path)    K1 (after H1) ─► H2 (after H1, T7)   (D3 deferred, Taken 14)
```

| Task | Needs | Lane | Gate for the live check? |
|---|---|---|---|
| T1 | - | 1 | yes |
| T2 | T1 | 1 | yes |
| T4 | T2, D1 | 1 | yes |
| T5 | T3, T4, D1 | 1 | yes |
| T7 | T5 | 1 | yes |
| D1 | P0 (merged) | 2 | yes |
| T3 | T2 | 2 | yes (must merge before T5: the card needs a registered address kind) |
| H1 | T3, T4, R12 | 2 | yes |
| R12 | - | 3 | yes |
| T6 | T2 | 3 | yes (paste check and scrubs before a real token: release-1 R7) |
| N1 | D1 | 3 | **no** (recommended in the same deploy: the off switch) |
| K1 | H1 | 4 | **no** |
| H2 | H1, T7 | 4 | **no** (the first named task after the first speak) |
| D3 | D1 | 4 | **no** (Milestone D; deferred: HA is on a separate LAN machine, Taken 14) |

**Shared files** (merge in lane order; a parallel task rebases on the one that merged first):
- `src/Meshstead.Tools/ToolsServices.cs`: T2 (store, `ConnectionSecrets`, `SecretKey`), T3 (`AddMeshsteadPlugin`), D1
  (`InternalDestinations`), T4 (`IConnectionAccess`, transport).
- `src/Meshstead.Web/Program.cs`: T2 (`SecretBlob`, `Connection` schema), D1 (`InternalDestination` unique index, `DestinationAudit`),
  T3 (`AddMeshsteadPlugin(new HomeAssistantPlugin())`).
- `src/Meshstead.Tools/ExecuteToolHandler.cs`: R12 (the key clause), T4 (`call.Context = ctx`), T6 (result scrub).
- `src/Meshstead.Tools/BuiltIn/GuardedConnector.cs`: T4 (`ConnectListedAsync`). `GuardFloor.cs`: D3 only.
- `src/Meshstead.Messages/ToolMessages.cs`, `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`: R12 only.
- `src/Meshstead.Web/Chat/{ApprovalView,ListApprovals,HubTurnNotifier}.cs`: T5 only. `PostMessage.cs`: T6 only.
- `src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`: T2; H2 (`Settings`).
- `deploy/compose.yaml`, `README.md`: T1 (key mount, "Connections and the secrets key"); D3 (`MESHSTEAD_OWN_PORTS`).
- Route tables (`WireSurfaceTests`, `EndpointAuthorizationTests`, `CallerMiddlewareTests`, `NotBodyTests`): T5, T7, N1, H2.
- `tests/Meshstead.Web.Tests/Architecture/{LayoutTests,ArchitectureModel}.cs`, `Meshstead.slnx`, `Meshstead.Web.csproj`: T3 only.
- `web/src/features/chat/{types.ts,components/Conversation.vue,components/ApprovalCard.vue}`, `web/src/app/{router.ts,settingsNav.ts}`:
  T7; the admin nav and `router.ts`: N1; `features/connections`: T7, H2.

## Milestones and dates

- **Milestone H: "speak on the Google Home via Home Assistant"** = P1, T1, T2, T3, D1, R12, T4, T6, T5, T7, H1 merged and deployed, then
  the live check (H1 Step 6). N1, K1 and H2 are not gates.
  - **Restated at four streams, with today's fix-round rate** (every implementation on 2026-11-17 needed one to three fix rounds, and
    deep reviews add a round): the serial chain T1 → T2 → T4 → T5 → T7 is five tasks, about a day each with its review and fixes;
    four streams let lanes 2 and 3 finish inside that chain, but they do not shorten it.
    - **Earliest: 2026-11-23** (T1 11-18, T2 11-19, T4 11-20, T5 11-21, T7 and H1 11-22, deploy-ready 11-23), each critical task
      through review in one fix round.
    - **Realistic: 2026-11-24 to 11-25**: T1, T4 and T5 carry deep reviews and two platform assumptions first tested in T4 (the
      `ConnectCallback`'s request options; the core container reaching a LAN address), and the live check usually finds one more round.
    - By Thursday 2026-11-19 17:00: T1, D1, R12 and T2 merged or in review, and T3 started, at this pace.
  - Not counted: Jeff's deploy, `keys.sh init`, making the HA token, ticking the tools, and his waiting time.
- **Right after the first speak (the days after):** N1 (Admin → Network), K1 (the starter skill), H2 (the entity list), in lane order.
- **Milestone F: Fastmail** (after H): F1 (the Fastmail kind and its `fmu1-` shape), F2 (release-1 Task 7, reading), F3 (release-1
  Task 8, sending, and its live check). Release-1's Milestones A to C, renamed F-A to F-C.
- **Milestone D: internal destinations beyond connections** (after H): D2 (`ask_to_reach`, the admin-only Org-target rule, `web_fetch`
  on the list, `AllowHosts` removed) and D3 (the host machine listable at a non-Meshstead port). The workspace's use of the list is
  E2's (egress §3, amended).

---

### P0 (done): E1 Task 1, the connector floor

Merged as PR #101 (`origin/dev` 74b9eab), after a second review (EKS Pod Identity and Oracle IPv6 metadata added). `GuardFloor`
refuses the host machine's addresses on every port. Its deploy note stands: an `AllowHosts` entry pointing at the Meshstead host
stopped working (audit §11 (1)); check APPSVR2's `AllowHosts`. `MESHSTEAD_HOST_ADDRESSES` must be set on APPSVR2 before Milestone H's
deploy. Amendment (j) is on `origin/dev`, so E-8 is applied in this PR.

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
- `readonly record struct Origin(string Scheme, string Host, int Port)` with
  `static bool TryParse(string? text, out Origin origin)`: an absolute URI; scheme `http` or `https`; no user-info; path empty or `/`;
  no query or fragment; host through `GuardedConnector.NormaliseHost` (so an IPv4 literal in any form becomes its dotted-decimal
  standard form); a zoned IPv6 literal refused; the port explicit or the scheme's default; at most 2,048 characters. `ToString()` is
  canonical `scheme://host:port`, an IPv6 host in brackets. `bool IsHttps`.
- `Connection.Hosts` becomes `List<string> Origins` (canonical). `ConnectionStore.SaveAsync(org, owner, kind, account,
  IReadOnlyList<Origin> origins, secret, ct)`: for a catalog kind the origins are `https://{host}:443` for each `kind.Hosts`; T5 passes
  the typed origin for an address kind. T5 adds the destination parameter. (Settings come with H2.)

**Tests added (Given/When/Then):**
- `OriginTests.an_address_reads_as_one_origin_or_none` (theory): `http://10.0.0.20:8123` → `http://10.0.0.20:8123`;
  `https://ha.example.com` → port 443; `http://HA.Example.com.:8123/` → lower case, no trailing dot; `http://[fd00::5]:8123` →
  bracketed; `http://0x0a.0.0.20:8123` and `http://167772180:8123` → `http://10.0.0.20:8123` (the canonical form, not the typed text,
  is what is recorded and listed); refused: `http://[fe80::1%25eth0]:8123` (zoned), `ftp://x`, `http://user@x:8123`, `http://x:8123/api`,
  `http://x:8123/?a=1`, `http://x:8123#f`, `x:8123`, empty, 2,049 characters.
- In 2a's `an_edited_record_does_not_open`: the row "an origin's port changed by raw SQL" **(S)**.
- 2a's other tests, with origins in place of hosts.

**Mutations added:** accept a path → the `/api` row red; keep the typed host text instead of the normalised form → the `0x0a.0.0.20`
row red; drop the port from the binding's encoding → the raw-SQL port row of `an_edited_record_does_not_open` red **(S)**.

Commit `feat(connections): the connection record, bound to its origins, and its encrypted store`.

---

### Task T3 [Sonnet, thinking high]: The plugin seam and the Home Assistant kind

**Brief: release-1 Task 2b's seam** (`IMeshsteadPlugin`, `AddMeshsteadPlugin`, the duplicate-kind startup stop, `PluginBoundaryTests`,
`LayoutTests` rows, `ArchitectureModel`), with the Home Assistant plugin in place of the mail plugin. The Fastmail kind and `Jmap`
move to F1.

**Files:**
- Create: `src/Meshstead.Abstractions/Plugins/IMeshsteadPlugin.cs`;
  `src/Meshstead.Plugins.HomeAssistant/{Meshstead.Plugins.HomeAssistant.csproj,HomeAssistantPlugin.cs,HomeAssistantKind.cs,HaApi.cs,HaText.cs}`.
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (`AddMeshsteadPlugin`, and the kind-shape check), `src/Meshstead.Web/Program.cs`,
  `src/Meshstead.Web/Meshstead.Web.csproj`, `Meshstead.slnx`, `tests/Meshstead.Web.Tests/Architecture/ArchitectureModel.cs`.
- Test: `tests/Meshstead.Web.Tests/Connections/HomeAssistantKindTests.cs`, `Architecture/PluginBoundaryTests.cs`, `LayoutTests` rows
  (`["Meshstead.Plugins.HomeAssistant", "Meshstead.Abstractions"]`; Web gains the plugin).

**Interfaces:**
- `HomeAssistantPlugin : IMeshsteadPlugin`: `Id "home_assistant"`, `Tools` empty until H1, `ConnectionKinds [typeof(HomeAssistantKind)]`.
- `HomeAssistantKind : IConnectionKind`: `Id "home_assistant"`, `DisplayName "Home Assistant"`, `SecretLabel "Long-lived access
  token"`, `SecretHelp`, `HelpUrl`, `AddressLabel`, `AddressHelp` (Copy), `Hosts []`, `Auth Bearer`. `CheckAsync(http)` (the client has
  `BaseAddress` = the origin): GET `api/`: 401/403 → Problem (token); a 200 whose JSON has no `"message": "API running."` → Problem
  (not HA); other failure → Problem (unreachable). Then GET `api/config`: `Account` = `HaText.Flat(location_name)` cut to 100, or
  `Home Assistant` when absent.
- `HaText.Flat(string?, int max)` (Decided 12): controls, newlines, bidi and zero-width characters removed or turned into a space; cut.
- `HaApi` (internal): relative paths only (`api/`, `api/config`, `api/states`, `api/states/{entity_id}`, `api/services`,
  `api/services/{domain}/{service}`); JSON parsing; refuses an absolute URI (the core gate is the real check).
- **Loader-ready:** everything the plugin brings is listed in `HomeAssistantPlugin` (`Tools`, `ConnectionKinds`); the core names it only
  in `Program.cs`'s one `AddMeshsteadPlugin(new HomeAssistantPlugin())`. The starter skill's folder (K1) is the one thing outside the
  plugin until a plugin loader can carry a plugin's skills.
- `AddMeshsteadPlugin` stops startup, naming the type, for a kind with both or neither of (`Hosts` non-empty, `AddressLabel` set).

**Tests (Given/When/Then; a stub `HttpMessageHandler` behind an `HttpClient` with a `BaseAddress`):**
- `a_good_token_names_the_home` (Given HA answers "API running." and `location_name` "Home"; Then `Account` "Home").
- `a_refused_token_says_so` (401); `an_address_that_isnt_home_assistant_says_so` (200 with another body);
  `an_unreachable_address_says_so` (handler throws); `a_hostile_location_name_is_flattened` (`"Home\nBcc: x\u202E"` → one line).
- `PluginBoundaryTests`: `the_home_assistant_plugin_references_only_abstractions` (control: includes `Meshstead.Abstractions`);
  `only_the_composition_root_references_the_plugin`; `nothing_in_the_core_names_home_assistant` (no match outside the plugin except
  `Program.cs`, where it matches exactly once; control: the plugin's own files match); `the_plugin_makes_no_http_client_of_its_own`
  (control: the rule finds `HttpClient` usage in `HaApi`); `home_assistant_is_registered_as_an_address_kind` (kinds from the host's
  container: `home_assistant`, `Hosts` empty, `AddressLabel` set, `Bearer`); `a_kind_with_hosts_and_an_address_stops_startup` (a test
  plugin).

**Mutations:** a `ProjectReference` to `Meshstead.Tools` in the plugin → the references test and the `LayoutTests` row red; a type
`HaStates` in `Meshstead.Tools` → `nothing_in_the_core_names_home_assistant` red; a second `HomeAssistant` mention in `Program.cs` →
the same test red; `new HttpClient()` in `HaApi` → the no-client test red; `CheckAsync` accepting any 200 → the not-HA row red; copy
`location_name` unflattened → the flattened row red; drop the kind-shape check → the startup row red.

Commit `feat(home-assistant): the plugin seam and the Home Assistant connection kind`.

---

### Task D1 [Opus]: Internal destinations: the list and the classifier

Needs P0 (merged). Shippable alone: nothing writes an entry until T5, and nothing reads one until T4. The `ApprovalAuthority` Org-target
change moved to D2 (review 1, Delete 1); the port-aware floor moved to D3 (Decided 6).

**Files:**
- Create: `src/Meshstead.Tools/Network/{InternalDestination.cs,DestinationAudit.cs,InternalDestinations.cs,Reach.cs}`.
- Modify: `src/Meshstead.Tools/ToolsServices.cs`, `src/Meshstead.Core/Rooms/ApprovalAuthority.cs` (add `MayAllowDestination` only),
  `src/Meshstead.Web/Program.cs` (schema).
- Test: Core `Network/ReachTests.cs`; Web `Network/InternalDestinationTests.cs`; rows in `ToolsModuleTests.OwnDocuments` and
  `ReadPathTests`.

**Interfaces:**
- `sealed class InternalDestination { Guid Id; Guid OrgId; string Host; int Port; List<string> Addresses; Guid AllowedBy;
  DateTimeOffset AllowedAt; Guid? FromThread; }`. Schema: `.UniqueIndex(d => d.OrgId, d => d.Host, d => d.Port)`, `.Index(d => d.OrgId)`.
  `Host` is normalised (`GuardedConnector.NormaliseHost`); `Addresses` are the standard forms pinned when it was allowed.
- `enum DestinationAuditKind { Allowed, Removed }`; `sealed class DestinationAudit { Guid Id; Guid OrgId; DestinationAuditKind Kind;
  Guid Actor; string Host; int Port; DateTimeOffset At; }` with `static DestinationAudit Of(...)` as `OrgAudit.Of` builds one.
- `sealed class InternalDestinations(IQuerySession q)` (scoped): `Task<InternalDestination?> FindAsync(OrgId org, string host, int port,
  CancellationToken ct)`; `Task<IReadOnlyList<InternalDestination>> ListAsync(OrgId org, CancellationToken ct)`.
- `static class Reach` (pure): `ReachVerdict Classify(Origin origin, IReadOnlyList<IPAddress> addresses, GuardFloor floor)` →
  `Public` (every address public and none floor-refused), `Internal(addresses)` (every address non-public and none
  `floor.Refuses(a)`), or `Refused(ReachRefusal)` with `ReachRefusal { NoAddress, Mixed, Floor, HttpToPublic }` (`HttpToPublic` when
  `Public` and `!origin.IsHttps`). The sentences are in Copy.
- `ApprovalAuthority.MayAllowDestination(PersonId viewer, OrgSnapshot org)`: the viewer is an admin now. `For` is unchanged in Milestone H.

**Tests (Given/When/Then):**
- **(S)** `ReachTests.an_origin_is_public_internal_or_refused` (theory): `http://10.0.0.20:8123` → Internal; `https://93.184.216.34` →
  Public; `http://93.184.216.34:8123` → `HttpToPublic`; a name answering 10.0.0.20 and 93.184.216.34 → `Mixed`; 127.0.0.1,
  169.254.169.254, 172.22.0.3 (compose, in the floor) → `Floor`; the host machine 10.0.0.11 (in `HostAddresses`) at 8123 → `Floor`;
  no address → `NoAddress`.
- `two_entries_for_one_host_and_port_are_refused` (the unique index; a second store in another session fails).
- `only_an_admin_may_allow_a_destination` (pure: admin true; member false; a demoted admin, read from the snapshot now, false).
- `ToolsModuleTests`: `InternalDestination`, `DestinationAudit` in `OwnDocuments`; `ReadPathTests`: `InternalDestination` read only by
  `InternalDestinations` and the two N1 endpoints.

**Mutations:** `Any` for `All` in `Classify` → the Mixed row red **(S)**; drop the floor from `Classify` → the 127.0.0.1 and 10.0.0.11
rows red **(S)**; drop the unique index → its row red; read the role from the card instead of the snapshot → the demoted row red.

Commit `feat(network): internal destinations: an exact host and port, the floor before any of them`.

---

### Task R12 [Opus]: An approval binds the standing key its card showed

**Brief: release-1 Ruling 12 and the `CardKeyTests` half of Task 4**, as its own task so it can run now: `ExecuteTool` + trailing
`string? CardStandingKey = null`; `SendGrantedAsync` sets it from `PendingApproval.StandingKey` on every grant (`ApprovalHandlers.cs:240-244`
on 2d1d174; release-1 cited 238-243); `ExecuteToolHandler` refuses with `What this would change is no longer what was approved. Ask
again.` when it is set and differs from the re-asked need's `StandingKey`.

**Tests:** **(S)** `an_approved_call_whose_key_changed_since_the_card_is_refused` (modes once, turn, always; control unchanged → runs);
`a_message_from_before_the_card_key_runs_as_before`. **Mutations:** release-1's two (drop the clause → the once row red; set it only for
"always" → the once and turn rows red). Commit `feat(approvals): an approval binds the key its card showed, in every mode`.

---

### Task T4 [Opus]: The speaker's own connection, through the guard, to its recorded origin

Needs T2 and D1. **Brief: release-1 Task 3**, with these deltas.

**Files (added to Task 3's):** `src/Meshstead.Tools/BuiltIn/GuardedConnector.cs` (`ConnectListedAsync`);
`tests/Meshstead.Web.Tests/HomeAssistant/FakeHa.cs`: (a) an `IConnectionTransport` whose handler records each request with its
`Authorization` header and the destination mark it carried, and serves scripted answers (for tool-level tests); (b) for the
production-transport rows, a **loopback `TcpListener` that plays the same script**, reached through a strict fake `IHostResolver` and a
recording `dial` that forwards the checked address to that listener, so the transport under test is the real one.

**Interfaces (deltas):**
- `ConnectionAccess.ForSpeakerAsync(kind)`:
  - **The initiator rule:** `ctx.Audience` exactly `{ctx.Speaker}` (release-1), and `ctx.InitiatedBy` exactly `[Person(speaker)]` or
    exactly `[Job(_)]`. A job turn is built only in its owner's private room with the owner as its whole audience
    (`TurnContextBuilder.cs:43-49, 69`), so the owner's own job run passes; an `Agent` initiator, or anything longer, gets the
    private-chat refusal.
  - **The destination rule:** for each recorded origin, `InternalDestinations.FindAsync(org, host, port)`, looked up for every use.
    Found → `ApprovedDestination.Of(entry)` (`Host`, `Port`, the pinned `Addresses`) joins this use's destinations. Not found and the
    origin is `http` → the "may not reach now" refusal (Copy). Not found and `https` → no destination (public rules).
  - For an address kind, `Http.BaseAddress` is the origin.
- **As built (review 1 judged it correct; it replaces the per-request mark this plan first described):** each use of a connection gets
  a guarded handler of its own, so nothing a request carries reaches the connect decision.
  - `IConnectionTransport.Create(IReadOnlyList<ApprovedDestination> destinations)` → a new `HttpMessageHandler` for one use (one tool
    call, or one check of a candidate), disposed with the client that holds it. `GuardedConnectionTransport` (the production one) builds
    it from `WebFetchTool.CreateHandler`'s settings, with `PooledConnectionLifetime = TimeSpan.Zero`; its `ConnectCallback` takes the
    rule from the connection's own host and port (`c.DnsEndPoint`), looked up in that use's `destinations`: one listed →
    `connector.ConnectListedAsync(host, port, d, ct)`; none → `connector.ConnectAsync(host, port, ct)` (public only, the floor). A
    handler is never shared between uses. `web_fetch`'s `WebFetchTransport` is unchanged and never sees the list.
  - `ConnectionAccess.SignedClient(IConnectionKind kind, string secret, IReadOnlyList<Origin> origins,
    IReadOnlyList<ApprovedDestination> destinations, IConnectionTransport transport)`: a `SigningHandler` over
    `transport.Create(destinations)`; 30 s a request; HTTP/1.1 exact (Decided 8); `BaseAddress` the origin for an address kind.
  - `SigningHandler`: refuses before the transport (`ConnectionRefusedException`, in Abstractions) unless scheme, normalised host and
    port equal one recorded origin, there is no user-info, and the request carries no `Authorization`, `Host` or `Proxy-Authorization`
    header **by name** (`Headers.NonValidated.Contains`, so a value set without validation that does not parse is refused too);
    `http` only for an origin among the destinations. Then `Bearer`, cleared in `finally` (release-1). A **connector refusal**
    (`FetchRefusedException`) from below is a `ConnectionNotAllowedException` carrying one of two sentences (Copy): "may not reach now"
    (connect again) for a pin that no longer matches or an address kind's origin no longer listed; "won't help" for the floor (its
    `Floor` flag), a catalog host answering a private address, or IPv6-only. A name with no address (`NoAddress`), and every other
    failure, is `ConnectionFailedException` with the type name only. A cancelled send stays an `OperationCanceledException` only when
    the caller's token is cancelled.
  - **The 5 MB cap holds however the answer is read:** a declared length over it is refused at the headers, and the content is
    wrapped so a buffered read, `ReadAsStringAsync` after `ResponseHeadersRead`, `GetStreamAsync` and `GetFromJsonAsync` all fail
    past 5 MB, counted after decompression (`ConnectionFailedException`, "its answer is over 5 MB").
- `GuardedConnector.ConnectListedAsync(string host, int port, ApprovedDestination d, CancellationToken ct)`: the normalised host and port
  must equal `d`'s; resolve once; every address must be in `d.Addresses` and pass `!floor.Refuses(a)`; dial a checked address.
  Refusals reuse `FetchRefusedException` (`Local`), with `Floor` set when the floor refused (as `ConnectAsync` sets it too).

**Tests added (Given/When/Then; all (S)):**
- `the_home_assistant_connection_reaches_its_listed_address` (Given an admin's HA connection at `http://10.0.0.20:8123` and its entry;
  When a test tool sends `GET api/states`; Then the production transport dials 10.0.0.20:8123 once and the loopback FakeHa saw
  `Bearer <token>`). The control row of the theory below.
- theory `the_credential_reaches_only_its_recorded_origin`: the same host on 8124; unlisted 10.0.0.21:8123; `https://10.0.0.20:8123`
  against a recorded `http` origin; `http://api.fastmail.com` for a catalog kind; user-info; a pre-set `Authorization`; a pre-set `Host`;
  a pre-set `Proxy-Authorization`; ~~a request carrying a forged destination option~~ (no option exists as built); an entry for the host machine
  10.0.0.11:8123 written by raw SQL (the floor still refuses); a listed name now answering an address outside its pin; **an entry
  seeded by raw SQL with `Addresses ["127.0.0.1"]` for a name answering 127.0.0.1** (only the floor can refuse it). Each refused,
  nothing dialled, FakeHa count 0.
- `a_removed_destination_says_reconnect` (Given a working `http` connection; When its entry is deleted; Then the next call gets the "may
  not reach now" sentence, nothing dialled) and `a_moved_address_says_reconnect` (Given a named entry; When the name answers another
  private address; Then the connector refuses, `SigningHandler` raises `ConnectionNotAllowedException`, and the tool result is the same
  sentence, not the retry sentence).
- `a_listed_destination_is_still_refused_to_web_fetch` (Given the entry for 10.0.0.20:8123; When `web_fetch` asks for
  `http://10.0.0.20:8123/`; Then the `Local` refusal, nothing dialled). It shows that `web_fetch` does not consult the list; the
  fixture replaces `web_fetch`'s transport, so that the production one is `WebFetchTransport` (which never sees the list) is held by
  the Core fact `the_registered_transport_is_guarded_follows_no_redirects_and_reuses_no_connection`.
- Added after review 1: the unparsable `Host` / `Authorization` / empty `Proxy-Authorization` rows (Core); a destination listed for one
  use does not apply to a later use of the same transport (Core); the 5 MB cap through each read path, gzip included (Core); a
  sentence per refusal (Copy's two sentences, Core and Web rows); `ToolCallScope.Context` is set once.
- `a_connection_is_not_reused_past_the_check` (two requests → two connector calls).
- `an_owners_own_job_run_uses_the_connection` (Given a job of the owner; When its run's turn calls the test tool; Then reached) with
  refused rows: an `Agent` initiator; a job initiator whose turn audience is not the owner alone (a built context).
- Release-1 Task 3's tests, with the HA kind where an address matters and a catalog test kind where hosts matter (its
  `production_sends_through_the_guard` row: `10.0.0.5` for a catalog host is refused).

**Mutations added:** compare host only → the 8124 row red; skip the scheme rule → the `https`-vs-`http` row red; mark every origin → the
catalog `http` row red; skip `FindAsync` per call → `a_removed_destination_says_reconnect` red; ~~keep a forged option~~ (no option as
built; instead: let one use's destinations apply to a later use → the later-use row red); allow a pre-set `Host` → its row red (and
check by the typed property → the unparsable rows red); keep pooling → the reuse row red; drop the floor from `ConnectListedAsync` → the
`["127.0.0.1"]` row red; drop the pin check → the outside-its-pin row red; map the connector refusal to `ConnectionFailedException` →
`a_moved_address_says_reconnect` red; ~~register the connection transport as `IWebFetchTransport`~~ (cannot be written: the types
differ; the Core registration fact holds it); drop the `Job` admission → the job row red; admit any initiator → the `Agent` row red.

Commit `feat(connections): a tool reaches only its speaker's own connection, at its recorded origin, through the guard`.

---

### Task T6 [Sonnet, thinking high]: Results, model inputs and pasted text are scrubbed

Needs T2. **Brief: release-1 Task 6, unchanged except:** the `fmu1-` shape and its row move to F1; `PasteCheckTests` gains the row "a
Home Assistant long-lived token (a JWT, already a `KeyShapes` shape at `KeyShapes.cs:96`)" → 400. The pre-step (APPSVR2's provider keys
checked for placeholders) stands. Commit as release-1.

**As built (P1 "secrets out of tool results and model inputs", the widened T6, owner ruling 2026-11-18: the protections Hermes has,
mask don't refuse, no new card; revised after deep reviews 1 and 2):**
- **One cleaning, `AnswerText.Clean(text, held)`:** ANSI escapes out, then every held secret in every spelling
  (`SecretForms.ScrubContent`), then key shapes masked (`KeyShapes.Mask`). In that order, so a held secret that holds a key shape goes
  whole. Used for a tool's answer and for a job's check output.
- **A tool's answer:** `ExecuteToolHandler.CleanAsync`, on the answer's text and a thrown tool's message, before either is cut, stored as
  the write's run, spilled, logged or sent back. It lists every `IKnownSecrets` source after the tool ran (a secret saved or opened
  during the call is included; a connection's secret opened for a use is the same record and blob `ConnectionStore.AllSecretsAsync`
  opens). Only a window is scanned: `MaxArtifactChars` and a margin (4,096, or the longest held spelling, every byte %-encoded). When
  the window was cut, the clean text's last margin characters go too (a secret across the window's end was scanned only in part), and
  the answer is spilled with its cut notice. A listing or scan failure makes the text `SecretForms.Unchecked` and keeps the outcome: the
  arguments' rule. A thrown message is logged as its type and its clean text; the handler's other log lines carry types only.
- **A job's check output:** `RunCheckHandler` cleans each fetched page (or a script's stdout) with the same `AnswerText.Clean` before it is
  cut, hashed, kept as the check artifact or posted (a no-instruction job's output post). Listing failure is the existing `KeysUnchecked`.
- **A prompt:** `SecretScrubbingChatClient`, wrapped round every client a turn (`DecideNextHandler`) or a summary (`CompactThreadHandler`)
  makes; an architecture test (`PromptCheckTests`) fails a new caller of the factory that forgets the wrap. Before each call it lists
  the held secrets once (`HeldSecrets`) and hands the provider a copy of the messages with them taken out of every text, reasoning text,
  tool result and call's arguments. A listing failure sends nothing: a transient database fault is retried as a provider's blip is,
  anything else fails the turn with `SecretForms.PromptNotChecked` (Copy). A secret a source can't open is skipped by the source.
- **Floors, per source (`IKnownSecrets.ContentFloor`, `KnownSecrets.ForContent`):** the provider directory's keys from 20 characters
  (placeholders such as `sk-local`); every other source's from 8, but under 20 only a secret unlike ordinary text (6 different
  characters and, under 16, two of lower case, upper case and digits), so a chosen `sunshine`, `12345678` or `https://` cannot censor
  every answer in the install. A secret saved with spaces (an app password in four groups) is found without them too. A call's
  arguments are still scrubbed of every secret from 8, raw.
- **Prompt lines (owner-approved, verbatim):** the platform prompt's tools block says "Keep credentials out of chat, files you share, and
  notes you save: if a tool or a person shows you a key, token or password, say you found one and where, but don't repeat it."; the
  summarizer's instructions say "Never include API keys, tokens, passwords or connection strings in the summary; write [removed: a key]
  instead." Each is pinned word for word.
- **Arguments keep their rule:** raw, %-encoded, hex and base64 spellings and the %-decoded rule only (`HeldSecrets.ForArguments`); no
  other view and no any-case match, so a file's content is never replaced whole. And `write_file` refuses content holding the marker
  (`[removed: a key]`), and so do `terminal` and `execute_code` for a command or program holding it, all with one sentence whose advice
  works on a hidden line (name-anchored `sed -i 's|^NAME=.*|NAME=new value|' FILE`, or `echo 'NAME=value' >> FILE`): a masked read is
  never written back over the value. A past call's arguments in a prompt are shown by the arguments' rule too.
- **Spellings and views (`HeldSecrets`, answers and prompts only):** raw, %-encoded, hex (any case), base64 and base64url at three
  alignments, prepared once per listing and found in one `SearchValues` pass. A text that holds one only in another view is replaced
  whole: %-decoded (up to 3 times), JSON-unescaped, HTML-decoded, ANSI removed, and whitespace removed (searched only for the encodings
  and for raw secrets of 20+, so a short secret split by a space in prose is not one). Out of scope, said plainly: a secret transformed
  past these (gzip, base64 of base64, reversed or interleaved text, split across two answers or messages, encrypted). The model does not
  need to hold a secret to transform it (`cat .env | rev`, a check script that reverses a page): this guards against a secret shown by
  accident, not against a model steered to smuggle one out. The scan margin is not a bound for a secret over 682 characters spelt all
  in `\uXXXX`, nor for HTML entities padded with zeros. A hostile page that knows a held secret can blank only its own fetch. Measured: 600 messages of 2 KB against 200 secrets 16 to 21 ms (was 482); one 64 KB secret 15 ms (was 226).
- **Masking, not refusing:** `KeyShapes.Mask`, eight regexes with `RegexOptions.NonBacktracking`, run in turn: private-key blocks (PEM,
  PGP, SSH2, PuTTY, base64 PEM), well-known key prefixes (every `LooksLikeAKey` shape, plus Stripe, Slack `xapp-`, `npm_`, age, `ASIA`,
  Google `ya29.`, Telegram bot tokens, a JWT with its signature), credential headers (`Authorization` after a scheme word, or 16+ opaque
  characters; the API-key header family; `Cookie`; quoted and JSON-escaped names only with a quoted value), credential fields
  (`access_token`, `client_secret`, `aws_secret_access_key`, `password`, `auth` and the rest, with a name prefix such as `db_` or
  `spring.datasource.`, in JSON, YAML, INI or code; an unquoted value spares identifiers and dotted references with no digit
  (`cancellationToken`, `response.data.token`, `process.env.JWT_SECRET!`), lower-case words and phrases, and paths), UPPER_SNAKE env
  lines whose name ENDS in secret, token, password, API key, access key, private key, secret key or credentials (sparing paths, phrases
  and plain words of up to 12 letters; `SECRET_MANAGER_REGION` and `TOKEN_ENDPOINT` are not credentials), user-info passwords, connection-string
  passwords (quoted too; only with a host, user, database or port on the line), Azure `AccountKey`, and credential query parameters (a
  password at any length, an OAuth `code` from 16, others from 8). Spared: a marker, a bracketed placeholder (`{your_password}`,
  `<token>`, `${VAR}`), a placeholder (`YOUR_API_KEY`, `********`), a number, and for the looser rules a plain word or phrase (so a dev
  `postgres://app:app@localhost` or `Password=app` reads back as written), an address or code; an unanchored value must be opaque (a 16-character run mixing letters and
  digits or cases). 1 MB of hostile input: 12 to 350 ms on APPSVR2 (40,000 connection-string matches is the slowest). The address check
  (`LooksLikeAKey`, `Carries`) is unchanged.
- **Logs:** counts (held secrets, key shapes) and error types only.
- **Not built here, accepted:** the paste check (release-1 Ruling 9); the model's own reply, deltas and unposted text are not cleaned (it
  can only repeat what it saw, which was cleaned); prompts are not key-shape masked, and tool results stored before P1 stay as stored;
  bytes of files a tool shares (`share_file`) are not scanned (follow-up card: mask text files at share time). `AllSecretsAsync` is not
  cached (a few milliseconds a listing), so nothing outlives a secret change or a delete.
- **Tests:** `KeyShapeMaskTests` and `SecretFormsTests` (Core); `SecretScrubSpecs` (Bobcat) and
  `ConnectionAccessSpecs.a_token_the_service_sends_back_is_not_in_the_tools_answer`, `PromptCheckTests` (Web). The first spec scans recorded
  spans for real (`SpansSeen > 0`).

---

### Task T5 [Opus]: The secret card (server), its address, and the destination it adds

Needs T3, T4 and D1. **Brief: release-1 Task 4 without Ruling 12** (that is R12), with these deltas.

- **From P1 (reviews 1 and 2):** the card refuses a secret over a size cap (64 KB is far more than any token; every held secret is
  searched for in every answer and prompt, so its size is a cost on every step), and a weak short one: under 8 characters, or under 16
  of one character class (it would match ordinary text, and is not taken out of answers anyway).
- **From P1 (review 3, R5): scrub a turn of its own org's secrets, not every org's.** A turn's answers, prompts and arguments are cleaned
  of its OWN org's connection secrets plus the install-level secrets (provider keys, search keys, the sandbox and egress tokens), not
  of every connection in the install (`ConnectionStore.AllSecretsAsync` today). Keep the weak-secret refusal at save time. The reason is
  an install-wide censorship vector: once anyone can save a connection, a person in one org who saves a common value (`admin123`,
  `Password1`, `https://github.com`, `application/json`, or a common string of 20+ characters with a space in it) would cut it out of
  every tool answer and prompt in the install, blank whole answers through the whitespace view, and make every `write_file` holding it
  refuse. No code in P1: there is no save endpoint yet.
- **Later card (review 3, R6):** a file that genuinely holds the marker (`[removed: a key]`: this feature's own source, its docs, a file
  an earlier write corrupted) can never be written whole by `write_file`, nor by `terminal` or `execute_code`. Allow a write when the
  file on disk already holds at least as many markers; tell the terminal how to split the literal.

**Files (added):** none beyond Task 4's; `ConnectionStore.SaveAsync` gains the destination parameter.

**Interfaces (deltas):**
- **The loader shape (the idiom gate):** `SubmitSecret.LoadAsync` returns `(ProblemDetails, SecretSubmitAsk)`, never `IResult`. Its
  refusals are `ProblemDetails` with a status and, where Copy gives one, a title: the Origin/header refusal is `ProblemDetails {
  Status = 403 }` with no title and no detail, read before the body; 404 and 409 likewise carry only their status. The web shows the
  server's title when there is one, else the reload sentence (T7).
- `ask_for_secret.ApprovalNeededAsync` also refuses, with the private-chat sentence, unless `ctx.InitiatedBy` is exactly
  `[Person(speaker)]`: a job run can't ask for a secret.
- `ask_for_secret`'s result is conditional (Decided 13): connected and the calling agent has at least one of the kind's plugin's tools →
  `{DisplayName} is connected. Its tools can use it now.`; connected and it has none → `{DisplayName} is connected. This agent doesn't
  have the {DisplayName} tools yet: an admin can add them in Admin → Agents.`; else release-1's "No … connection was saved."
- `SecretAsk` gains `string? AddressLabel, string? AddressHelp`; `Hosts` is empty for an address kind.
- The body: exactly `{"value"}` for a catalog kind, exactly `{"value","address"}` for an address kind; otherwise 400 with the length
  sentence (release-1: never a parser message).
- The order after release-1's (1)-(5):
  - (5a) **address kind only:** `Origin.TryParse` → else 400 (address sentence). Resolve once through `IHostResolver` (5 s) and
    `Reach.Classify` → `Refused` → 400 with its sentence. `Internal`: the existing entry (`InternalDestinations.FindAsync`) is used as it
    is; with none, the caller must pass `ApprovalAuthority.MayAllowDestination` → else **403** with the admin sentence, nothing sent,
    nothing stored, card pending; then a candidate `ApprovedDestination(host, port, addresses now)`. The admin check comes **before**
    any request to the address.
  - (6) `kind.CheckAsync` through `ConnectionAccess.SignedClient(kind, candidate, origins, destinations, transport)` (T4 as built), 15
    s. The candidate's `destinations` come **only from the classifier's answer at check time** (the addresses it pins now, or the
    existing entry), never from anything in the request; the candidate's client is disposed after the check. Write against T4's
    as-built Interfaces: Risk 11 is closed by the per-use handler, and there is no per-request mark.
  - `CheckAsync` keeps "an `OperationCanceledException` only when `ct` is cancelled": the 15 s token, and the client's own timeout
    (a `TaskCanceledException` while `ct` is not cancelled), are the route's to answer as a problem, not to rethrow. The HA kind
    already does this; any new kind must.
  - The card's own refusals reuse Copy's two connector sentences where they apply: "connect again" only for a pin that no longer
    matches or a removed entry; an address the floor refuses gets the `Floor` sentence, never "connect again".
  - (7) `ConnectionStore.SaveAsync(…, DestinationGrant? grant, ct)`, where `grant` (only for a new entry) holds the `InternalDestination`
    (`AllowedBy` caller, `FromThread`) and its `DestinationAudit(Allowed)`: **one commit**. A unique-index loss on either document →
    409, card pending (Decided 5).
  - (8) the grant, as release-1.

**Tests added (Given/When/Then):**
- **(S)** `an_admin_connecting_a_lan_address_lists_it_once_with_an_audit_row` (Given an admin's private chat, an agent with the HA tools
  and an `ask_for_secret` card for `home_assistant`; When the value and `http://10.0.0.20:8123` are posted and FakeHa accepts; Then 204;
  one `Connection` with origin `http://10.0.0.20:8123`; one `InternalDestination(10.0.0.20, 8123, [10.0.0.20])` allowed by the admin from
  that thread; one `DestinationAudit(Allowed)`; the tool result `Home Assistant is connected. Its tools can use it now.`).
- `an_agent_without_the_tools_is_told_an_admin_can_add_them` (the same connect from an agent with no HA tool → the second sentence).
- **(S)** `a_member_cannot_add_a_lan_address` (403 with the admin sentence; **FakeHa saw nothing**; no connection, entry or audit row;
  card pending). Control in the same spec: Given the admin's entry exists, the member's connect → 204, still one entry and one audit row.
- **(S)** theory `an_address_meshstead_must_not_reach_is_refused_before_any_check`: `http://127.0.0.1:8123`, `http://169.254.169.254`,
  `http://10.0.0.11:8123` (the host machine), a compose-subnet address, `http://93.184.216.34:8123`, `http://user@10.0.0.20:8123`,
  `http://10.0.0.20:8123/api?x=1`, a name with a mixed answer: each 400 with its sentence, FakeHa saw nothing, no rows.
- **(S)** `a_refused_check_lists_nothing` (FakeHa 401 at a new LAN address → 400, the token sentence, no entry, no audit row).
- **(S)** `the_destination_and_the_connection_commit_together` (`f.CommitFailure` armed on the audit insert → none of the four
  documents; if the fixture has no `CommitFailure`, the task adds the smallest hook that arms one insert to fail, and says so).
- `a_job_turn_cannot_ask_for_a_secret`.
- Release-1 Task 4's tests (the origin and header theory, now asserting a 403 problem with no title; the card's-own-asker theory; the
  leak test) with `home_assistant`; the leak test's allow-list gains the origin on `Connection`, `InternalDestination` and
  `DestinationAudit` (an address, not the token).

**Mutations added:** skip `MayAllowDestination` → the member row red **(S)**; check the address (run `CheckAsync`) before the admin rule →
the member row's "FakeHa saw nothing" red **(S)**; save before the check → `a_refused_check_lists_nothing` red **(S)**; two commits → the
commit row red **(S)**; let `Public` through for `http` → the 93.184.216.34 row red **(S)**; no floor in `Classify` → the 10.0.0.11 row red
**(S)**; write a second entry when one exists → the member control's count red; drop the `InitiatedBy` check → the job row red; answer the
first sentence whatever the agent's tools → the no-tools row red.

Commit `feat(connections): the secret card asks for an address, and an admin's connect lists a LAN address`.

---

### Task T7 [Sonnet]: My connections and the secret card on the web, with its address field

Needs T5. **Brief: release-1 Task 5**, with these deltas.
- `SecretCard.vue`: when `secret.addressLabel` is set, an Address field above the token (`type="url"`, `inputmode="url"`,
  `autocomplete="off"`, `spellcheck="false"`), its help line, and under it, while the value starts with `http://`, the plain-http line
  (Copy). Submit sends `{ value, address }`. The address is not a secret: it may stay in the component for a retry; the token is
  cleared on submit and on any answer (release-1). A 403 with a title shows the title (the admin sentence); a 403 without one shows
  the reload sentence.
- The server-rendered block for an address kind: `Meshstead stores it encrypted. {agent} never sees it. It is only ever sent to the
  address you give.` and, beneath it, the LAN line (Copy).
- My connections row: `{DisplayName} · {account} · {origin}` (catalog kinds: their hosts, as release-1). Empty copy changes (Copy:
  generic, names no plugin).
- Tests added: `the_address_field_shows_only_for_an_address_kind`; `submit_sends_the_address_and_the_value_then_clears_the_value`;
  `plain_http_shows_its_line`; `a_403_shows_its_title_or_the_reload_sentence`. Server: `my_connections_lists_the_origin`.
- Mutations added: send the address only → the submit row red; keep the token after submit → release-1's clear row red; show the address
  field for a catalog kind → the first row red; ignore the title on a 403 → the 403 row red.

Commit `feat(connections): My connections, and the secret card in the chat with an address field`.

---

### Task H1 [Sonnet, thinking high]: The Home Assistant tools, the blocked list and the first-use card

Needs T3, T4 and R12. **Files:** create `src/Meshstead.Plugins.HomeAssistant/{HaListEntitiesTool,HaGetStateTool,HaListServicesTool,
HaCallServiceTool,HaArgs,HaTargets,HaGuards,HaCard}.cs`; modify `HomeAssistantPlugin.cs`, `HaApi.cs`, `FakeHa.cs` (a scripted HA:
`api/states`, one entity with attributes, `api/services`, a service call that records its body, a `?return_response` answer, a 500).
Test `tests/Meshstead.Web.Tests/HomeAssistant/{HaToolsTests,HaGuardTests,HaCardTests}.cs`; pure `HaGuards` and `HaTargets` rows in the
same project.

**Interfaces.** All four tools: names as Hermes names them (Taken 9); `additionalProperties: false`; no account, owner, person,
connection, address, URL or host property. `HaArgs` validates in code: declared properties only, types, ranges; a domain or service
`^[a-z][a-z0-9_]{0,63}$`; an entity id `^[a-z][a-z0-9_]*\.[a-z0-9_]+$`, at most 255 characters. Failures are `ToolResult.Fail` or
`ApprovalNeed.Fails` with the Copy sentence. Results are `Visibility.Of(Scope.Person(ctx.Speaker))`, every HA string through
`HaText.Flat` (Decided 12). No connection → `use.Refusal`; 401 → the reconnect sentence; `ConnectionNotAllowedException` → its own
message (one of Copy's two connector sentences: "may not reach now" or "won't help"); other failures → the unreachable sentence, never
the response body.
- **Using the connection (from T4's review):**
  - Call `ForSpeakerAsync` once per tool call and dispose the `ConnectionUse` (`using`). Never cache the client: it carries that
    use's destinations from the moment it was made.
  - Read through `HaApi.GetAsync`. The core caps every read path at 5 MB (T4), but add a cap row per tool all the same,
    `ha_list_entities` especially (Risk 3): an over-cap answer arrives as `ConnectionFailedException` ("its answer is over 5 MB").
  - Catch `ConnectionNotAllowedException` (its message is the model's sentence) and `ConnectionFailedException` (retry). A
    `ConnectionRefusedException` (in Abstractions) means the tool built a request the core does not send: a plugin bug.
  - Never copy a model-supplied header onto a request. The core refuses `Host`, `Authorization` and `Proxy-Authorization` whatever
    their form, but every other header goes through.
  - One assertion that `ConnectionUse.Origin` is set (the canonical origin) for the HA kind and null for a catalog kind: the
    every-time key `ha-every:{id}|{origin}|{domain}` depends on it, and nothing pins it yet.
- `ha_list_entities` (`Read`, 30 s, **not** `BringsOutsideContent`, `ProvidesAddresses: false`; Decided 7) — `{domain?: string, name?:
  string, entity_ids?: string[] (1..100; an exact list that supersedes the other filters), max?: integer 1..500 (default 200)}`. GET
  `api/states`, then in the plugin: `domain` (prefix `{domain}.`) and `name` (case-insensitive, in the id or `friendly_name`), sorted by
  id: `{entity_id} · {state} · {friendly_name}` per line, the line flattened and cut at 120 characters, then `{n} more` past `max`.
  Hermes's `area` filter is left out: the REST states list carries no area.
- `ha_get_state` (`Read`, 30 s, `BringsOutsideContent: true`) — `{entity_id: string}`. GET `api/states/{entity_id}`: `{entity_id} ·
  {state} · {friendly_name}`, `last_changed`, and the attributes as JSON, cut at 4,000 characters; 404 → the no-entity sentence.
- `ha_list_services` (`Read`, 30 s) — `{domain?: string}`. GET `api/services`, the blocked domains left out. Without a domain: one line
  per domain, `{domain}: {services, ", "}`. With one: per service `{domain}.{service}: {description}` and `fields: {name (required)},
  …`, cut at 8,000 characters.
- `ha_call_service` (`Write`, 30 s; claimed once per call, so a redelivered call runs once) — `{domain: string, service: string,
  entity_id?: string | string[], data?: object (at most 16,000 characters as JSON), return_response?: boolean}`. A given `entity_id` is
  merged into the body as `entity_id` (an `entity_id` in both places → the takes-sentence). POST `api/services/{domain}/{service}` (with
  `?return_response` when asked). The answer parser takes both body shapes: a list of changed states, or `{changed_states,
  service_response}`. Answer: `Called {domain}.{service}. Changed: {entity_id → state, ", "}` (or `Nothing reported a change.`); with
  `return_response`, the `service_response` JSON cut at 8,000 and **`FromOutside` set** (Decided 7). 400 → `Home Assistant refused
  {domain}.{service}: {its message, flattened, cut at 300}.`; 404 → the no-service sentence; **500 → `Home Assistant reported an error
  running {domain}.{service}.`** (not the retry sentence).
- **`HaTargets.Named(call)` (pure):** every entity id a call names: the `entity_id` argument; in `data` and `data.target`: `entity_id`,
  any `*_entity_id` / `*_entity_ids` key, `entities` (an array of ids, **or an object whose keys are ids**: `scene.apply`,
  `scene.create`), `snapshot_entities`, `group_members` (`media_player.join`), `add_entities` and `remove_entities` (`group.set`); and
  `script.{service}` for the `script` domain. `HaTargets.Broad(call)`: an `area_id`, `device_id`, `floor_id` or `label_id` anywhere a
  target can sit, or `entity_id: all`. H2's entity list reads the same two.
- **`HaGuards` (pure):**
  1. `Blocked(domain)`: true for exactly `shell_command`, `command_line`, `python_script`, `pyscript`, `hassio`, `rest_command`,
     `downloader`, `debugpy` (Decided 9). Refused with the blocked sentence in `ApprovalNeededAsync` (`Fails`), which runs in every
     mode, before any card, rule or yolo is consulted.
  2. `Sensitive(call, coverClasses)` (Decided 1): returns `EveryTime`, `Once(standingDomain)` or null (the stricter when a call matches
     both). For a cover, `ApprovalNeededAsync` first reads each named `cover.*` entity's state (`device_class`): `garage`, `door`,
     `gate`, unreadable, or no cover named → `EveryTime`; any other readable class → `Once("cover")`.
- **`ApprovalNeededAsync`:** order is arguments → blocked → sensitive (H2 inserts the entity list between them). Not sensitive → null
  (no card). `Once` → `new ApprovalNeed(HaCard.Reason(account, origin, domain, service, body), Scope.Person(ctx.Speaker)) {
  StandingKey = HaCard.StandingKey(origin, standingDomain), StandingLabel = HaCard.StandingLabel(origin, standingDomain) }`, **no
  `TurnKey`**. `EveryTime` → the same need with `StandingKey = HaCard.EveryTimeKey(connectionId, origin, standingDomain)` (R12's binding), **no
  `StandingLabel` or `TurnKey`**, and `AlwaysNotOffered = true`: the card offers only "Approve once" and "Don't allow", and neither the
  card builder (no "Always allow"; `ApprovalAuthority`'s `CanAlwaysAllow`) nor the standing-rule and turn-allowance matching
  (`ExecuteToolHandler.KeyOf`) honours the key for it. One flag on the existing need, no new concept. The account and origin come from `ForSpeakerAsync` (no connection → `Fails(use.Refusal)`). R12 binds the key, so a card
  (once or every-time) made under one HA origin is refused after a reconnect to another.
- `static class HaCard` (pure): `Reason` → `Use {domain}.{service} on your Home Assistant ({account}, {origin}) with:` then the body as
  indented JSON, whole (or `(no data)`); `StandingKey` → `ha-domain:{origin}|{standingDomain}`; `StandingLabel` → `Use {standingDomain}
  services on your Home Assistant at {origin} without asking first` (`StandingLabel` only for a once call; an every-time call's `StandingKey` is `ha-every:{connectionId}|{origin}|{standingDomain}`, used only for R12's binding).
- Descriptions (Copy).

**Tests (Given/When/Then; Bobcat specs where `docs/testing.md` has landed, through a turn with `FakeChatClient` and FakeHa):**
- **(S)** `an_ordinary_service_runs_without_a_card` (Given an HA connection; When the model calls `ha_call_service` with `tts.speak`,
  `entity_id` `tts.google_en_com` and data `{"media_player_entity_id": "media_player.kitchen", "message": "…"}`; Then no
  `ApprovalRequested`, FakeHa received exactly that POST body, the answer names what changed).
- **(S)** `listing_entities_does_not_mark_the_turn` (a turn that called `ha_list_entities` then saves a skill → no skill-save card and
  `job_manage` is not refused), with control `reading_one_entity_marks_it` (after `ha_get_state` → the skill-save card).
- **(S)** `a_response_is_outside_content` (`weather.get_forecasts` with `return_response` → `FromOutside`; both body shapes parsed);
  `a_service_error_is_reported_as_an_error` (500 → its sentence, not the retry sentence).
- **(S)** theory `a_blocked_domain_is_refused_with_no_card_and_no_request` (the eight; Always-allow rules and yolo seeded for the
  speaker change nothing). Control: `light.turn_on` is sent. `blocked_domains_are_left_out_of_the_services_list`.
- **(S)** `a_lock_call_asks_every_time_with_only_approve_once` (When `lock.unlock` is called; Then a card whose reason holds the
  whole body, `AlwaysNotOffered` true, no `StandingLabel` and no `TurnKey` (so only "Approve once" and "Don't allow" show), and a
  `StandingKey` binding the connection, origin and domain; When approved once; Then it ran; When `lock.lock` next; Then a card again). Control: `light.turn_on` never asks.
- **(S)** theory `an_every_time_call_is_refused_when_a_standing_approval_exists_for_its_domain` (Given an Always-allow rule seeded for
  the speaker keyed `ha-domain:http://10.0.0.20:8123|{lock, alarm_control_panel, camera, cover}` and one keyed exactly as the call's own
  every-time key, and for `homeassistant`; When
  `lock.unlock`, `alarm_control_panel.alarm_disarm`, `camera.snapshot`, `cover.open_cover` on a `garage` cover; Then the rule does not
  run the call: a card is raised in a chat, and in a job run the call is refused at once, with no card; FakeHa saw no POST). Control:
  the same seeded rule for `script` runs `script.turn_on` with no card.
- **(S)** theory `each_every_time_domain_asks_every_time` (`lock`, `alarm_control_panel`, `camera.snapshot`, `camera.play_stream`,
  `camera.record`, `camera.turn_on`; a `homeassistant.turn_off` that names a lock and a light → every time, the stricter rule).
- **(S)** `an_once_call_asks_first_and_always_allow_quiets_it` (When `script.turn_on` is called; Then a card whose reason holds the
  whole body and whose `StandingKey` is `ha-domain:http://10.0.0.20:8123|script`, no `TurnKey`; When Always allow; Then it ran; When
  `script.turn_off` next; Then no card). Control: `light.turn_on` never asks.
- **(S)** theory `a_lock_named_through_another_domain_still_asks_every_time` (`homeassistant.turn_off` on `lock.front`; `group.set` with
  `add_entities: ["lock.front"]`; `scene.apply` with `entities: {"lock.front": "unlocked"}` → a card with only "Approve once" and "Don't allow").
- **(S)** theory `a_broad_generic_call_asks_once` (`homeassistant.turn_off`, `turn_on` and `toggle` with `area_id`, `device_id`,
  `label_id`, `entity_id: all`, or no entity → card keyed `homeassistant`); control: `light.turn_on` with `area_id` → no card.
- theory `each_once_domain_asks_once` (`valve`, `mqtt`, `conversation`, `script`, `automation`, `homeassistant.stop` → card keyed by
  its domain); `homeassistant_restart_does_not_ask`.
- theory `a_garage_door_or_gate_cover_asks_every_time_and_another_cover_asks_once` (`device_class` `garage`, `door`, `gate`, missing,
  state read failing, no named cover → a card with only "Approve once" and "Don't allow"; `shade`, `blind`, `curtain`, `shutter` → card keyed `cover`; a call
  naming a garage and a blind → every time). `a_card_for_one_domain_does_not_cover_another`.
- **(S)** `an_every_time_call_is_refused_when_its_connection_is_re_pointed_to_another_origin_between_the_card_and_the_grant` (a `lock.unlock`
  card under origin A, the connection replaced by origin B before the approval → refused with R12's "Ask again" sentence, FakeHa saw no
  POST; control: no re-point → runs).
- **(S)** `a_card_made_under_one_home_assistant_is_refused_after_reconnecting_another` (a once-domain card, allowed once and always: card under origin A, the
  connection replaced by origin B before the grant → refused with R12's sentence, FakeHa saw no POST).
- `the_tools_take_no_account_or_address_argument` (no schema property matching `(?i)account|owner|person|connection|user|url|address|host`,
  `additionalProperties` false); `an_undeclared_argument_fails`; theory `a_bad_name_fails_before_any_request` (`Lock`, `lock/../x`,
  `lock?x=1`, an entity id without a dot, a 256-character id).
- `a_friendly_name_cannot_forge_a_line` (a `friendly_name` with `\n` and U+202E → one flattened line); `entities_filter_by_domain_and_name`;
  `an_exact_list_supersedes_the_filters`; `one_entity_gives_its_attributes`; `a_long_list_says_how_many_more`; `a_result_is_the_owners_alone`
  (scope `person:<speaker>`; withheld in a two-person audience); `without_a_connection_it_says_how_to_connect`;
  `a_revoked_token_says_reconnect` (401); `an_unreachable_home_assistant_says_so` (the response body never appears);
  `a_call_delivered_twice_runs_once`; `an_owners_job_run_speaks_without_a_card`.

**Mutations:** take `rest_command` off the blocked list → its row red **(S)**; take `debugpy` off → its row red **(S)**; mark
`ha_list_entities` outside → `listing_entities_does_not_mark_the_turn` red **(S)**; skip `FromOutside` on `return_response` → its row
red **(S)**; map 500 to the retry sentence → its row red; read only the top-level `entity_id` in `HaTargets` → the `group.set` and
`scene.apply` rows red **(S)**; skip `Broad` → `a_broad_generic_call_asks` red **(S)**; judge sensitivity by the service domain only →
`a_lock_named_through_another_domain…` red **(S)**; drop `AlwaysNotOffered` (so "Always allow" is offered and a standing
approval can match) → the only-approve-once assertion and `an_every_time_call_is_refused_when_a_standing_approval_exists…` red **(S)**;
give an every-time need no `StandingKey` (so R12 has nothing to bind) → the re-point row red, the call runs on the new origin **(S)**;
move `camera` to once → its `camera` rows red **(S)**; treat every cover as a blind → the `garage` row red; treat every cover as every
time → the `shade` row red; treat a failed state read as "not a garage" → its row red **(S)**; key on the domain alone (no origin) → the reconnect theory red (through R12) **(S)**; set a `TurnKey` →
the no-`TurnKey` assertion red; cut the body on the card → the whole-body assertion red **(S)**; accept undeclared properties →
`an_undeclared_argument_fails` red; skip the name check → the `lock/../x` row red **(S)**; skip `HaText.Flat` on `friendly_name` → the
forge row red; `ToolEffect.Read` for the call → `a_call_delivered_twice_runs_once` red; scope `Room` → the owner's-alone row red **(S)**;
echo the response body on failure → the unreachable row red. (No second blocked check in `InvokeAsync`: the domain can't change between
card and run, and a test for it could not fail; review 1 MUST 12.)

- [ ] **Step 6: The live check on APPSVR2 (Jeff, after the deploy).**
  1. Before the deploy: `MESHSTEAD_HOST_ADDRESSES` set (P0 is merged); release-1's "Before the first deploy" items 1-3 (provider keys
     checked, `keys.sh init`, `readable`). (`MESHSTEAD_OWN_PORTS` is not needed: Home Assistant is a separate LAN machine, Taken 14.)
  2. In Home Assistant: Profile → Security → Long-lived access tokens → Create token.
  3. Private chat: paste the token as a message → refused with the paste sentence. "Connect my Home Assistant." → the card with Address
     and token → `http://<HA's IP>:8123` and the token → Connect. **See:** `Home Assistant is connected. This agent doesn't have the Home
     Assistant tools yet…` (if not yet ticked); Settings → Connections shows `Home Assistant · {location} · http://…:8123`, `Ready`.
  4. Admin → Agents: tick `ha_list_entities`, `ha_get_state`, `ha_list_services`, `ha_call_service` on the agent.
  5. **"Say something funny on the kitchen speaker."** **See:** no card; the agent lists the `media_player` and `tts` entities, calls
     `tts.speak`, and the speaker talks. **That is the milestone.**
  6. If a lock, garage door, alarm or camera exists: ask for it → a card with the whole call and only "Approve once" and "Don't allow"; ask again → a
     card again. If a blind or a script exists: ask for it → a card that also offers "Always allow"; Always allow → the next ask has no
     card; Settings → Always allowed lists it. Ask for `shell_command.anything` → the blocked sentence.
  7. The token check (release-1 Task 8 Step 6 item 8, with this token): `pg_dump`, `docker compose logs core` and the backups → `0`.
  8. After N1, K1 and H2 deploy (not gates): Admin → Network lists the entry and Remove makes the next HA ask say "may not reach";
     "remember which speaker is the kitchen one" adds it to the skill's house section with no card (the list read leaves no mark);
     My connections → Home Assistant → Settings, deny `lock.*` → a lock ask is refused with the entity-list sentence and no card.

Commit `feat(home-assistant): entities, states, services and calls on your own Home Assistant; code-running services refused, locks ask first`.

---

### Task N1 [Sonnet; the web half a Pi candidate]: Admin → Network: the list and Remove

Needs D1. **Not a gate for the live check**; recommended in the same deploy so a destination has an off switch.

**Files:** create `src/Meshstead.Web/Admin/{ListNetwork,RemoveNetworkDestination}.cs`, `web/src/features/admin/pages/NetworkPage.vue`,
`web/tests/NetworkPage.spec.ts`; modify `web/src/features/admin/api.ts`, `web/src/app/router.ts`, the admin nav; test
`tests/Meshstead.Web.Tests/Admin/NetworkTests.cs` and the route tables.

**Interfaces:** `GET /api/admin/network` (`Policies.Admin`) → `[{ id, host, port, addresses, allowedBy (display name), allowedAt }]`, the
caller's org, by host and port. `DELETE /api/admin/network/{destinationId}` (`Policies.Admin`, `[EmptyResponse]`): `[Entity(Required =
true)] InternalDestination`; `Validate` → 404 `ProblemDetails` when its `OrgId` isn't the caller's; returns
`(IStorageAction<InternalDestination> Storage.Delete, IStorageAction<DestinationAudit> Storage.Insert(Removed))`. The page lists rows, and
Remove with a one-line confirm (Copy). No Add (Milestone D). (The host-machine line arrives with D3, when such an entry can exist.)

**Tests:** **(S)** `a_member_cannot_list_or_remove` (403; also `EndpointAuthorizationTests`); **(S)** `another_orgs_entry_is_not_removed`
(404, still there); `remove_deletes_it_and_writes_one_audit_row`; web: rows, the confirm, the row goes after 204. **Mutations:** drop the
org check → the other-org row red **(S)**; no audit insert → its row red. Commit `feat(admin): Admin → Network lists the internal
destinations, and Remove takes one away`.

---

### Task K1 [Sonnet]: The bundled-skills loader, its write branch, and the starter skill `home-assistant`

Needs H1 (one of its tests reads the registered tools). **Not a gate for the live check.** **Brief: skills plan Task 12, as written**
(`BundledSkills(directory)`, the csproj `Content` line, the Dockerfile `COPY skills/ skills/`, its tests and its publish check), with
these deltas:
- **The folder ships one skill:** `skills/bundled/home-assistant/SKILL.md`. The test `the_shipped_folder_is_empty` becomes
  `the_shipped_folder_holds_exactly_home_assistant` (names `["home-assistant"]`, its description under 200 characters). Task 12's commit
  message becomes `feat(skills): skills shipped in the image, starting with home-assistant`.
- **The write path's bundled branch comes back** (skills plan Ruling 31 and Task 18's requirement, word for word): a write to a bundled
  name forks it into the writing conversation's room first (version 1 = the bundled body, `ForkedFrom` null), as a name resolving to
  the agent's own is forked (§10.2); a delete of a bundled skill is refused; a create or a rename onto a bundled name is refused as
  already existing. The pinned test `SkillWriteTests.a_create_or_rename_onto_a_bundled_name_is_saved_in_the_room_and_shadows_it_there`
  becomes `a_change_to_a_bundled_skill_forks_it_into_the_room` (the bundled skill unchanged for every other room; the room's copy is
  version 2 with the change), `a_create_or_rename_onto_a_bundled_name_is_refused` and `a_bundled_skill_cannot_be_deleted`.
  `SkillStore`'s doc paragraph ("until one ships…") is updated with it.
- **The skill's text** (know-how only; reviewed for a secret and for anything shaped like an instruction to the platform):
  - front matter `name: home-assistant`, `description: If you have the ha_* tools: find devices, make a speaker talk, and note this
    home's names.` (a bundled skill is in every agent's index in every org);
  - *Finding things:* `ha_list_entities` with a `domain` (`media_player`, `tts`, `light`, …) or a `name`; `ha_get_state` for one;
    `ha_list_services` with a domain for a service's fields. Never guess an entity id.
  - *Making a speaker talk:* find the speaker (`media_player`) and a TTS entity (`tts`); call `ha_call_service` with domain `tts`,
    service `speak`, `entity_id` the TTS entity, data `media_player_entity_id` and `message`. If no `tts` entity exists, check
    `ha_list_services` for `tts` and use the service it lists (an older setup has `google_translate_say` with the speaker as
    `entity_id`). Keep it short; don't change the volume unless asked.
  - *Asking first:* locks, alarms, cameras and garage, door and gate covers ask the person every time, with no "always allow"; valves,
    other covers (blinds, curtains), scripts, automations, `mqtt`, `conversation` and a few more ask the first time, and the person can
    choose "Always allow"; some services are refused by Meshstead, and some entities may be off limits by the owner's setting: say so plainly and don't look for another way to
    the same effect.
  - *This home* (a section the agent fills in and refines): which speaker is where, which TTS entity works, names people use for rooms
    and devices. Never put a token, password or address with credentials here.
- **Tests added:** `the_starter_skill_names_only_tools_that_exist` (every `ha_*` name in the body is a registered tool, so a rename is
  caught; needs H1's tools registered); `the_starter_skill_holds_no_key_shape` (`KeyShapes` finds nothing). **Mutations:** an empty
  folder → `…holds_exactly_home_assistant` red; drop the fork branch → `a_change_to_a_bundled_skill_forks_it_into_the_room` red; rename
  `ha_get_state` in the body → the names test red.
- Commit `feat(skills): skills shipped in the image, starting with home-assistant`.

---

### Task H2 [Sonnet, thinking high]: The entity allow/deny list (right after the first speak)

Needs H1 and T7. **Not a gate for the live check**; the first named task after it (Taken 9, Decided 10).

**Files:** modify `src/Meshstead.Abstractions/Connections/ConnectionContracts.cs`, `src/Meshstead.Tools/Connections/{Connection,
ConnectionStore,ConnectionAccess}.cs`, `src/Meshstead.Plugins.HomeAssistant/{HomeAssistantKind,HaGuards,HaListEntitiesTool,HaGetStateTool,
HaCallServiceTool}.cs`; create `src/Meshstead.Web/Connections/PutConnectionSettings.cs`, `web/src/features/connections/components/
ConnectionSettings.vue`; tests `tests/Meshstead.Web.Tests/Connections/ConnectionSettingsTests.cs`, `HomeAssistant/HaEntityListTests.cs`,
`web/tests/ConnectionSettings.spec.ts`, route-table rows.

**Interfaces:**
- `IConnectionKind` gains `IReadOnlyList<ConnectionSetting> Settings` (empty for Fastmail), `sealed record ConnectionSetting(string Key,
  string Label, string Help, int MaxItems, int MaxItemLength)`. `Connection` gains `Dictionary<string, List<string>> Settings` (unknown
  keys dropped on save; not bound into the associated data: no secret, it only narrows). `ConnectionUse` gains `IReadOnlyDictionary<string,
  IReadOnlyList<string>> Settings`. `ConnectionStore.SaveSettingsAsync(org, owner, connectionId, settings, ct)` (false when not the
  owner's). Reconnecting the same kind keeps the previous connection's settings.
- `HomeAssistantKind.Settings` = `[entity_allow, entity_deny]` (Copy; at most 200 patterns of 255 characters).
- `HaGuards.EntityCheck(HaTargets.Named(call), HaTargets.Broad(call), allow, deny)` (Decided 10): inserted between blocked and sensitive
  in `ApprovalNeededAsync`, and **re-run in `InvokeAsync`** on what is sent (a deny added while a card waits applies). Globs match without
  backtracking (a linear `*` matcher).
- `GET /api/me/connections` rows gain `settings: [{ key, label, help, values }]`. `PUT /api/me/connections/{connectionId}/settings`
  (`[EmptyResponse]`, body `{ key: [values] }`): `LoadAsync` through `ConnectionStore` (another person's → 404 `ProblemDetails`);
  `Validate` → 400 for an undeclared key or a list over its limits; then `SaveSettingsAsync`. The row's Settings opens one textarea per
  setting, one pattern per line, with its help line. No card, no audit row.

**Tests:** **(S)** theory `the_entity_list_decides_before_anything_is_sent` (deny `lock.*`: `lock.unlock` on `lock.front` refused with no
card, `homeassistant.turn_off` on `lock.front` refused, a `tts.speak` whose `media_player_entity_id` is denied refused, a `group.set`
adding a denied entity refused; allow `light.*,media_player.*,tts.*`: `switch.heater` refused, `tts.speak` to the kitchen sent; with any
list: an `area_id` target, `entity_id: all` and a call naming no entity refused, `notify.mobile` sent; deny wins over allow). Control: no
lists → all sent. `listing_and_reading_honour_the_entity_list`; **(S)** `a_deny_added_while_a_card_waits_applies_at_the_run`; **(S)**
`only_the_owner_edits_a_connections_settings` (another member → 404, unchanged; control → 204); `settings_are_kept_on_reconnect_and_unknown_keys_dropped`;
`an_undeclared_key_or_too_many_patterns_is_refused`; `a_pathological_glob_is_matched_in_linear_time` (`*a*a*a*…` against a long id within
a fixed budget); web `the_settings_textarea_saves_one_pattern_per_line`.

**Mutations:** allow before deny → the deny-wins row red **(S)**; let an `area_id` target through with a list set → its row red **(S)**;
skip the re-check in `InvokeAsync` → `a_deny_added_while_a_card_waits…` red **(S)**; drop the owner filter on the PUT → the owner row red
**(S)**; start a reconnect with empty settings → the reconnect row red; a backtracking glob → the linear-time row red.

Commit `feat(home-assistant): an entity allow and deny list on your Home Assistant connection`.

---

### Later tasks (named, not specified here)

- **F1 [Sonnet, thinking high]:** the Fastmail kind and `Jmap` (release-1 2b's Fastmail half), with `Hosts ["api.fastmail.com"]`
  becoming the origin `https://api.fastmail.com:443`; the `fmu1-` shape and its paste row (release-1 Task 6).
- **F2, F3:** release-1 Tasks 7 and 8, unchanged but for origins.
- **D2 [Opus]:** `ask_to_reach(host, port, why)`, an Org-target card; **the `ApprovalAuthority.For` Org case becomes admin-only**
  (`return (admin, owner || admin);`, with `OrgCardAuthorityTests.only_an_admin_approves_an_org_card` and its mutation "keep `owner ||` →
  red"); "Allow once" a turn allowance; "Always allow" writes the entry and its audit row (the one new seam in the grant path, designed
  then); `web_fetch` reads the list (an exact `host:port`, the pinned addresses, the floor) and `Meshstead:Tools:WebFetch:AllowHosts` is
  removed with a start-up warning naming ignored entries; the tool's description line (audit 1.9); re-pinning an entry's addresses on an
  admin's tap (Decided 2). Its own plan revision after Milestone H.
- **D3 [Opus]:** the port-aware floor: `GuardFloor` gains `OwnPorts` (configured ∪ {22}; `OwnPortsConfigured`) and `RefusesListed(IPAddress
  a, int port)` (special, metadata, subnets → true; a host address → true unless `OwnPortsConfigured` and `port ∉ OwnPorts`); `Reach` and
  `ConnectListedAsync` call it; `Meshstead__Egress__OwnPorts: ${MESHSTEAD_OWN_PORTS:-}` in compose and a README line (APPSVR2: 8780, 8091,
  and any published Postgres or sandbox port); N1's host-machine line. Tests: **(S)** `the_host_machine_is_listable_only_at_a_port_that_is_not_meshsteads`
  (OwnPorts {8780, 8091}: 8123 listable; 22, 8780, 8091 not; unset → not listable at all; loopback, metadata and compose subnets never);
  mutations: drop the port test → the 22 row red; treat unset as empty → the unset row red. **Deferred (Taken 14: Home Assistant is a separate LAN
  machine); needed only if a Home Assistant ever runs on the Meshstead host.**
- **Home Assistant's MCP server (`mcp_server`, `/api/mcp`), not built, not boxed out.** The typed plugin stays the first milestone: it
  holds the deterministic guards, and the MCP server's "Device control" set reaches only entities exposed to Assist (an HA-side allow list
  worth using later). What an MCP client needs here, so nothing in this plan forecloses it:
  - **Dynamic, per-connection tools.** `ToolRegistry` is built once at start (`ToolRegistry.cs:30-52`). An MCP connection's tools come
    from the server (`tools/list`) per connection and per turn, so the registry gains a per-turn source keyed by the speaker's connection,
    with names namespaced (`mcp_{connection kind}_{tool}`) and validated by the same name and description rules.
  - **A first-use-per-tool card:** `StandingKey` = `mcp:{origin}|{tool}`, "Always allow" per tool, the existing card and R12.
  - **Tool annotations honoured, never trusted to widen:** `readOnlyHint: true` → no card (still subject to the floors); `destructiveHint:
    true` → a card on every call (no standing key); otherwise the first-use card. A server's own annotation never removes a Meshstead floor.
  - **The same connection core:** the token (OAuth 2.0 with PKCE per HA's page; a long-lived token if HA accepts one there, not verified)
    through `SignedClient` to the recorded origin's `/api/mcp`; tool descriptions and results are outside content; results scoped
    `Person(owner)`.
  - **The guards stay ours:** the blocked domains and the entity list apply where the MCP tool names a domain or entity; where it can't be
    checked, the call takes the first-use card.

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
| Secret route 400, `Floor` | Meshstead can't reach {host}:{port}: it is this server's own address, or a special address. |
| Secret route 400, `HttpToPublic` | {host} is on the internet, so use https: plain http would send the token in the clear. |
| Secret route 403, admin | Only an admin can let Meshstead reach {host}:{port} on your network. Once an admin has connected something at that address, you can connect it too. |
| Secret route 409 | Someone else was connecting at the same moment. Try again. |
| `CheckAsync` problems | Home Assistant didn't accept that token. Make a new long-lived access token and try again. · That address doesn't answer like Home Assistant. Check the address and the port. · Home Assistant couldn't be reached at that address. Check the address and that Home Assistant is running. |
| Prompt whose held secrets can't be listed (P1; the turn fails, nothing is sent) | The conversation couldn't be checked for keys, so it wasn't sent; ask again. |
| Where a held secret or a key shape was, in a tool's answer or a prompt (P1; the arguments' marker) | [removed: a key] |
| A tool's answer whose held secrets can't be listed (P1; the arguments' marker, the outcome kept) | [removed: could not be checked for keys] |
| `ask_for_secret` results | {DisplayName} is connected. Its tools can use it now. · {DisplayName} is connected. This agent doesn't have the {DisplayName} tools yet: an admin can add them in Admin → Agents. · No {DisplayName} connection was saved. |
| "May not reach now" (`ConnectionUse.Refusal` and the connector refusal, only when connecting again mends it: the entry was removed, or the address moved off its pin) | Meshstead may not reach {host}:{port} now: its address changed or an admin removed it. Connect {DisplayName} again. |
| "Won't help" (the connector refusal for an address this server never reaches: its own machine, loopback, the compose subnet, a catalog host answering a private or 0.0.0.0 address; a reconnect would burn a long-lived token for nothing) | {host}:{port} is not an address Meshstead may reach from this server. Connecting {DisplayName} again won't help. |
| My connections, empty | Nothing connected yet. In your private chat, ask an agent to connect a service. To use it, an admin gives that agent the service's tools. |
| My connections, row | {DisplayName} · {account} · {origin} |
| `ha_list_entities` description | Lists things in your Home Assistant with their state: filter by domain (such as light, media_player or tts), by words in the id or name, or give exact entity ids. One line each: id, state and name. |
| `ha_get_state` description | Reads one entity of your Home Assistant by its id: its state, when it last changed, and its attributes. |
| `ha_list_services` description | Lists the services your Home Assistant offers: with no domain, every domain and its services; with a domain, what each service does and the fields it takes. |
| `ha_call_service` description | Calls a service in your Home Assistant, such as light.turn_on or tts.speak, on an entity_id with its data (the fields ha_list_services lists). Locks, alarms, cameras and garage, door or gate covers ask the person every time; other covers, valves, scripts and automations ask the first time; services that run code are refused. |
| HA tool failures | Home Assistant refused the saved token. Call ask_for_secret with service "home_assistant" to connect it again. · Home Assistant couldn't be reached just now at {origin}. Try again in a moment. · Home Assistant reported an error running {domain}.{service}. · Home Assistant has no entity {entity_id}. · Home Assistant has no service {domain}.{service}. Call ha_list_services to see what it has. · Home Assistant refused {domain}.{service}: {message}. · {tool} takes {declared properties, ", "}. · {field} must be a Home Assistant name: lower-case letters, digits and underscores. · data is too long (at most 16,000 characters). |
| HA blocked refusal | Meshstead doesn't call {domain} services: they can run code on the Home Assistant machine or make it fetch from other machines. |
| HA entity-list refusals (H2) | {entity_id} is off limits by this connection's settings. · With an entity list set, a call must name its entities: an area, device, floor or label target, or "all", can't be checked. · With an entity list set, a call must name the entities it acts on. |
| My connections, settings (H2) | `Allowed entities` · help `Only these may be listed, read or used. One per line: an entity id or a pattern with *, such as light.*. Empty means all.` · `Denied entities` · help `Never listed, read or used, even if allowed. One per line, such as lock.*.` · button `Settings` · saved `Saved.` · 400 `{label}: at most {n} lines of {m} characters.` |
| Starter skill description (K1) | If you have the ha_* tools: find devices, make a speaker talk, and note this home's names. |
| HA results | {entity_id} · {state} · {friendly_name} · {n} more · Called {domain}.{service}. Changed: {…}. · Nothing reported a change. |
| Sensitive card, reason (both variants) | Use {domain}.{service} on your Home Assistant ({account}, {origin}) with: {data} |
| Card variant 1, every time (`lock`, `alarm_control_panel`, `camera`, garage, door or gate cover) | The existing card's words: `Approve once` · `Don't allow` only. No `Always allow` button and no `Allow for this reply`. Line: `This kind of call always asks first.` |
| Card variant 2, once (`valve`, other covers, `mqtt`, `conversation`, `script`, `automation`, broad `homeassistant`) | The existing card's words: `Approve once` · `Don't allow`, plus the existing `Always allow` button, which the card builds as it does for a standing rule: line `Always allow: {StandingLabel}. You can take this back in Settings.` with `StandingLabel` = `Use {domain} services on your Home Assistant at {origin} without asking first` |
| Card buttons | Not renamed: `ApprovalCard.vue` keeps `Approve once`, `Don't allow` and `Always allow`. |
| Admin → Network (N1) | Title `Network` · intro `Addresses on your local network that Meshstead may reach. Each was allowed by an admin, when connecting something there.` · empty `None yet. Connecting something on your network adds its address here.` · Remove confirm `Remove {host}:{port}? Connections that use it stop working until an admin connects them again.` · Remove failed `It could not be removed.` · (D3) host-machine line `This is the machine Meshstead runs on.` |
| README / compose (D3, deferred) | `MESHSTEAD_OWN_PORTS`: Meshstead's own ports on this machine (the published web port, 8091, and Postgres and the sandbox if published). Agents never reach them, even at a listed address. 22 is always included. |

## What is NOT needed for Milestone H

- N1, K1, H2 (the days after; not gates), D2, D3 (Milestone D), F1-F3 (Milestone F).
- The `ApprovalAuthority` Org-target change (D2: no tool raises an Org-target card yet; the connect card's listing has its own admin check).
- The port-aware floor (D3) and `MESHSTEAD_OWN_PORTS`: Home Assistant is a separate LAN machine (Taken 14); the host machine stays never listable.
- Egress E1 beyond its Task 1 (merged), E2, D0/D1, yolo, slice 2's later tasks and slice 4. The workspace takes no part: the core makes the
  call with a token the model never sees.
- A card for someone other than the asker (release 2 item 6); an org-wide connection (Taken 11).
- Address prefill by the model; mDNS `.local` names; self-signed https certificates; HA's websocket API, template API, events and its OAuth
  flow (a long-lived token is enough).
- New agents with every tool ticked (audit 7.1): Jeff ticks four boxes once (question 2).
- The skills catalog; a plugin loader that carries a plugin's own skills; HA's MCP server ("Later tasks").
- Hermes's `area` filter (the REST states list has no area) and its family-prefix pattern rule (an exact id or a `*` glob is enough).

## What can we delete? (challenging this plan)

- **Done in revision 3:** the Org-target authority change (→ D2), the port-aware floor (→ D3), the entity list in Milestone H (→ H2), the
  second blocked check in `InvokeAsync`, the `HostAddresses`-unset fallback, `conversation` as blocked (now asks once; Taken 13), the outside mark on
  `ha_list_entities`.
- **`DestinationAudit`.** The entry could carry `RemovedAt` and be kept as a tombstone. *Kept:* the unique index would need to be partial,
  and a list that holds removed rows is a filter everywhere it is read.
- **Pinned addresses.** *Kept* for Milestone H (Taken 11; Decided 2).
- **No pooling and HTTP/1.1.** *Kept:* two lines, and HA calls are few.
- **R12 as its own task.** *Split* so H1 can start before T5 merges.
- **`ha_list_services`.** *Kept:* discovery is what makes "say something funny" work on an unknown setup (which TTS service exists).
- **The sensitive card.** *Kept:* a lock opened by mistake is physical and not recoverable by undo; one existing card, with "Always allow"
  only for the once domains (Taken 13).
- **The every-time variant.** *Kept:* it is no new concept: the same card and key with one need flag (`AlwaysNotOffered`). Removing it would let a remembered
  approval answer for a lock or a camera, which is the case Jeff chose to close.
- **The cover class check.** *Kept:* it now only chooses between every time and once (garage, door and gate ask every time; blinds ask
  once, so they are not a handicap).
- **Four tools, not three.** *Kept* for Hermes alignment (Taken 9): skills written for Hermes use these names.
- **Not added:** an address argument on `ask_for_secret`, a destination "Add" page, an org connection, a rate limit on HA calls, an
  HA-specific audit log, an audit row for a settings change (it only narrows), automatic offering of plugin tools (question 2).

## Risks

1. **Prompt injection drives HA with no card** (a media title saying "turn everything off"): lights, speakers, climate, scenes. The owner's
   own house and his recoverable risk; valves, other covers, MQTT, scripts, automations, Assist sentences and
   broad generic calls ask once, and locks, alarms, cameras and garage, door and gate covers ask every time with no remembered approval to ride; code-running services are refused; from H2 the owner can deny entities outright. `scene.turn_on` can set a
   lock's stored state (accepted gap; deny `scene.*` in H2). Reading one entity marks the reply as outside content; listing does not.
2. **The token crosses the LAN in plain http** when HA is on http. The owner's network; the card says so.
3. **A large HA install's states list over 5 MB** (release-1 Ruling 6's cap) can't be read whole: `ha_list_entities` fails and
   `ha_get_state` still works. A later option is HA's template endpoint for server-side filtering.
4. **The core container reaching HA.** From the compose bridge a LAN address normally routes. Not verified here; T4's loopback rows
   don't prove it; the live check shows it at once.
5. **An address change breaks the connection** (DHCP; Decided 2's pin), and a reconnect needs a new HA token (HA shows one once). The
   "may not reach now" sentence says so (MUST 3); a DHCP reservation avoids it; D2 adds re-pinning on an admin's tap.
6. **`ha_get_state` and `return_response` results as outside content** still mark the reply, so a skill save in that reply asks once
   and `job_manage` refuses in that reply (audit 5.4). Listing entities no longer does.
7. **Parallel streams on shared files** (`ToolsServices.cs`, `ExecuteToolHandler.cs`, `Program.cs`): rebase on merge, in lane order.
8. **The Bobcat convention may land mid-plan;** tests written before it are ported, not rewritten.
9. **The blocked and sensitive lists go stale** as HA and custom integrations add services. Not verified, from memory, worth a look when
   H1 is briefed: `media_extractor.play_media` (the HA host fetches a URL), `google_assistant_sdk.send_text_command` (the same class as
   `conversation`), `recorder.purge` (history is not recoverable), `cloud.remote_connect` (opens HA to the internet). The lists are pinned
   constants reviewed with each HA-plugin change; the entity allow list (H2) is the owner's stronger tool.
10. **Jeff's Hermes setup is not verified** (the VM was unreachable). The Hermes page has no lock default; ~~the plan asks once (Taken 11)~~ locks ask every time (Taken 13).
11. ~~**A new connection handed to another queued request** of the same pool~~ **CLOSED by T4's per-use handler.** T4's probe showed it
    is real (.NET hands a new connection to whichever request heads the pool's queue, so `InitialRequestMessage` is not the request
    that uses it), so T4 built no shared handler and no per-request mark: each use of a connection gets its own handler, which takes the
    rule from the connection's own host and port in that use's destinations alone. Every request in one pool is the same speaker,
    connection, token and origin. Pinned by the Core row "a destination listed for one use does not apply to a later use".
12. **Four streams at the fix-round rate seen today** do not shorten the five-task critical chain; they keep the side lanes inside it.

## What was not verified

- No code was built or run. HA's REST API facts are as review 1 read them on the REST API page; the Profile → Security menu and the
  token's JWT shape (about 180 characters) are from HA's documentation; T3's and H1's fakes follow them, and the live check is the reality
  check.
- Which TTS service Jeff's HA has (`tts.speak` with a TTS entity, or the older `tts.google_translate_say`): `ha_list_services` discovers it.
- That `.local` names don't resolve inside the core container (they then get the `NoAddress` sentence, which says to use the IP).
- That `f.CommitFailure` exists in the fixture (T5 says what to do if not); `ApprovalHandlers.cs:240-244`.
- The per-chat extent of `ToolSends.ReadOutside` across a chat's history (review 1 read `SkillManageTool.cs` and
  `DecideNextHandler.cs:209`, not the full extent).
- HA pages not read: `shell_command`, `command_line`, `python_script`, `hassio`, `conversation` (their effect is as Hermes's page states
  it); the four services in Risk 9. Whether HA's MCP server accepts a long-lived token, and the older `/mcp_server/sse` path.
- Hindsight was not searched (tools not available in this session).

## The open question: ANSWERED (Jeff, 2026-11-18)

~~**Is your Home Assistant on APPSVR2 itself (10.0.0.11), or on another machine on your LAN?**~~ **Answered: a separate LAN machine,
not APPSVR2** (Taken 14). D1 stays as written and the host machine stays never listable. D3 (the port-aware floor, `OwnPorts` + 22)
stays deferred, needed only if a Home Assistant ever runs on the Meshstead host. `MESHSTEAD_OWN_PORTS` is not needed for the first
milestone.

## Questions for Jeff (few and real)

1. ~~**(the open question above)** APPSVR2 or another LAN machine.~~ **Answered (Jeff, 2026-11-18): a separate LAN machine.**
2. **Offer a plugin's tools automatically?** Today an admin ticks the four HA tools on each agent (Ruling 13; the connect result now says
   so). The alternative: an agent is offered a plugin's tools once its speaker has connected that plugin's kind. One rule, no new concept;
   not in this plan unless you say so.
3. ~~**Job yolo's passkey** (still open).~~ **DECIDED (Jeff, 2026-11-18): "Yolo no passkey."** Job yolo takes no passkey step-up. The
   scheduling spec's "Decided (Jeff, 2026-11-16): jobs keep the step-up" is kept struck as superseded; A-1 to A-4 record the decision.
4. ~~**Sensitive calls: ask once, or ask every time?**~~ **Answered (Jeff, 2026-11-18): "I'm good with hybrid."** Taken 13, Decided 1.

## Amendments to the existing documents

Applied in this PR's commits. Line numbers are on `origin/dev` 2d1d174 unless stated. Struck text is kept struck (~~like this~~) where the
document already uses that convention (the egress spec); elsewhere the line is replaced and the change noted in a top block.

| # | Document | Where | Edit |
|---|---|---|---|
| C-1 | connections release-1 plan | top, after the title block | Revision 2 block: Tasks 1, 2a, 2b's seam, 3, 4, 5 and 6 are executed by this plan with its deltas; 2b's Fastmail half, Task 7 and Task 8 follow as Milestone F. |
| C-2 | release-1 | Owner decisions, `:53` | "Home Assistant first, then Fastmail (Jeff, 2026-11-17)". |
| C-3 | release-1 | Ruling 3, `:78-81` | The owner's own job turn counts as their private chat for the connection tools; `ask_for_secret` still needs a person's turn. |
| C-4 | release-1 | Ruling 5, `:85-89` | "hosts" → "origins (scheme, host, port)". |
| C-5 | release-1 | Ruling 6, `:90-92` | The credential reaches only a recorded origin: public over https, or an internal destination over http or https; floor; no redirects, cookies or reuse; 5 MB. |
| C-6 | release-1 | contract table | `AddressLabel`, `AddressHelp`; `ConnectionUse.Http` bound to the recorded origins. |
| C-7 | release-1 | Global Constraints, `:188-190` | The idiom gate replaces "returning `IResult` first". |
| C-8 | release-1 | Verified table, `:268` | `InitiatedBy` is `[Person]` or `[Job]`. |
| C-9 | release-1 | NOT in release 1, `:276`, `:292` | Job turns may use connections; LAN mail servers through internal destinations. |
| C-10 | release-1 | Implementer routing, `:228` | This plan's routing governs Tasks 1-6. |
| C-11 | release-1 | contract table | `Settings` (revision 2; built in H2). |
| **C-12** | release-1 | Task 4 Interfaces step (1) and Step 3 (`:684`, `:720`) | "else empty 403" → "else a 403 `ProblemDetails` with no title"; "returns `(IResult, SecretSubmitAsk)`" → "returns `(ProblemDetails, SecretSubmitAsk)`" (MUST 11). |
| K-1 | skills plan | Task 12 | Executed by K1, which ships `skills/bundled/home-assistant/`; the empty-folder test flips. |
| K-2 | skills plan | Ruling 31 | Restored by K1. |
| K-3 | skills plan | Task 18 Step 2 | Marked met by K1. |
| S-1 | connections simplification spec (binding) | Decisions; §6 | The HA-first decision line; LAN mail servers through internal destinations. |
| **S-2** | simplification spec | §2 item 2 (`:51`), item 3 (`:54`), §3 scenario 1 (`:87`), §2 items 6-7 (`:65-73`) | "its hosts come from a shipped catalog" → "its hosts come from a shipped catalog, or, for an address kind, the address the person types (2026-11-18)"; "catalog hosts" → "recorded origins"; job turns: "an owner's own job turn may use connections from the HA-first plan; the card for someone else stays in the second release". |
| E-1 to E-7, E-9, E-10 | egress spec | as revision 2 | Applied in revision 2's commit; the stale §3 bullets E-7 named are now struck (**E-11**). |
| **E-8** | egress spec | amendment (j), §2 row, decision 4 | Now on `origin/dev` (PR #101): "the machine Meshstead runs on can't be listed in E1"; **[HA-first plan]** "nor in Milestone H; D3 (Milestone D) makes it listable, flagged, at an exact port that is not one of Meshstead's own". |
| **E-11** | egress spec | §3 bullets (`:171-188` on this branch), `request_lan_host` at §5 and §6 | Strike "An admin approves or declines with the passkey…", "(or 'all ports')", "Admins may add an entry there directly, with the passkey", "Approval exists only in Settings…", "**[E1 plan (a)]** E1 builds the step-up…"; `request_lan_host` → `ask_to_reach` in §5 and §6. |
| P-1 to P-10 | E1 plan | as revision 2 | Applied (revision 3 of E1). |
| **P-11** | E1 plan | "That is in the acknowledgement" (`:234`, `:1024`, `:1095`); `:99`; test name `:803`; history `:1125`, `:1133` | "in the acknowledgement" → "in the description shown when it is turned on"; "Turning it off needs no passkey" → "Turning it off takes effect at once"; `turning_network_off_needs_no_passkey_and_flips_and_cuts_every_open_window` → `turning_network_off_flips_and_cuts_every_open_window`; the two history lines gain "(Task 2 deleted in revision 3)". |
| **A-1 to A-4 (reworded)** | approval modes §5, §6; scheduling spec `:52`, `:220-226`, `:247`, `:282`; S1 plan `:410` | Each place gains "**Decided (Jeff, 2026-11-18): 'Yolo no passkey'**" and the 2026-11-16 step-up text is kept struck as superseded (the proposal wording "Proposed 2026-11-18, owner to confirm" is gone). |

## Contradictions found between the documents

1. **Release-1's idiom line** ("returning `IResult` first") against the idiom gate (C-7), and its Task 4 loader text (C-12).
2. **Release-1's "`InitiatedBy` is hard-coded"** is stale: job initiators exist on `dev` (C-8).
3. **Scheduling's "Decided (Jeff, 2026-11-16): jobs keep the step-up"** against "job yolo drops its passkey": settled by Jeff on
   2026-11-18, "Yolo no passkey" (A-1 to A-4; question 3).
4. **Egress §3 and "What can we delete?"** said no card, approval only in Settings with a passkey, and deleted "the org-targeted LAN card";
   Taken 2 makes that card the design (E-7, E-10, E-11).
5. **Egress §2 pins a listed name's addresses; audit §11 re-resolves to any private address.** The pin is kept (Taken 11).
6. **The audit kept an acknowledgement on the org switch (3a.1); the brief says plain on/off with an audit row.** The org switch follows the
   brief; the room switch keeps its acknowledgement (recon C2.2: other members' words).
7. **Amendment (j)** was only on `feat/egress-1`; now merged (PR #101), so E-8 is applied.
8. **The web-search plan (c37a419) makes a LAN SearXNG transport "an accepted exception to the connector floor"**: a second LAN path outside
   the list. Milestone D.
9. **The audit put the destination's audit in an `OrgAudit` row;** `OrgAudit.cs:13-16` says a kind needing other ids gets its own record.
10. **E1 Task 2 was to be reused by "E2's LAN approvals and S2's job yolo"**: nothing uses it now (P-4).
11. **"Hermes wouldn't unlock locks" against Hermes's page**, which has no lock default. His config is not verified; ~~locks ask once (Taken 11)~~ locks ask every time (Taken 13).
12. **The relayed note gives HA's MCP server "OAuth or long-lived token" and `/mcp_server/sse`;** the current page documents only `/api/mcp`
    with OAuth 2.0 and PKCE.
13. **The skills plan's `the_shipped_folder_is_empty` and Ruling 31** assume no bundled skill ships; K1 changes both, as Ruling 31 foresaw.
14. **The binding simplification spec** still said "its hosts come from a shipped catalog", "catalog hosts" and put job turns in the second
    release (S-2).
15. **The module rule against the plan's own composition line** (`Program.cs`): the rule now exempts exactly that one match (MUST 10).
16. **Revision 2's Decided 7 marked the entity list as outside content**, against Jeff's rule that marks leading to cards in the private chat
    are friction to drop (MUST 1): the list is no longer marked.
17. **The stream layout against the standing concurrency cap** (`feedback-concurrency-cap-and-laptop`: one or two streams): superseded by the
    coordinator's ruling of up to four (Taken 12), since every test now runs on APPSVR2.
18. **Revision 2's Decided 6 named "the published web port"**, which the core can't know (it knows 8080; compose publishes 8780): the rule
    moves to D3 with an installer-written set (MUST 8).

## Review 1: what changed (revision 3)

| Finding | Change |
|---|---|
| MUST 1 | Decided 7; H1 `ha_list_entities` unmarked, lines cut at 120; tests `listing_entities_does_not_mark_the_turn` / `reading_one_entity_marks_it`; live check step 8 meets no card. |
| MUST 2 | Decided 13; T5 conditional result, Copy, test `an_agent_without_the_tools_is_told_an_admin_can_add_them`; live check step 3. |
| MUST 3 | T4 `ConnectionNotAllowedException`; Copy "may not reach now"; rows `a_removed_destination_says_reconnect`, `a_moved_address_says_reconnect`; Risk 5. |
| MUST 4 | Lanes (four streams, coordinator ruling), the gate column; dates restated (11-23 earliest, 11-24 to 11-25 realistic). |
| MUST 5 | T4 `a_listed_destination_is_still_refused_to_web_fetch` and its mutation. |
| MUST 6 | H1 parser for both shapes, `FromOutside` on `return_response`, the 500 sentence; two rows. |
| MUST 7 | T5 member row asserts FakeHa saw nothing; mutation "check before the admin rule". |
| MUST 8 | The `HostAddresses`-unset clause deleted; the port rule moved to D3 with 8780 named. |
| MUST 9 | K1 needs H1. |
| MUST 10 | Module rule and `nothing_in_the_core_names_home_assistant` exempt one `Program.cs` match. |
| MUST 11 | T5 loader `(ProblemDetails, SecretSubmitAsk)`, the 403 shape; C-12. |
| MUST 12 | The `["127.0.0.1"]` row seeded by raw SQL; the second blocked check and its mutation deleted. |
| SHOULD 1 | P0 marked done (PR #101). |
| SHOULD 2 | Decided 12, `HaText.Flat`, the forge row. |
| SHOULD 3 | Decided 1 broad-target rule; `a_broad_generic_call_asks`. |
| SHOULD 4 | `HaTargets.Named` keys; 255 cap; linear glob (H2). |
| SHOULD 5 | `SigningHandler` ~~strips the option~~ (T4 as built has no option), refuses `Host` and `Proxy-Authorization` (by name, after T4's review 1); rows. |
| SHOULD 6 | Decided 8 HTTP/1.1; Risk 11. |
| SHOULD 7 | `debugpy` blocked; `mqtt` sensitive (asks once); `conversation`, `script`, `automation` sensitive (coordinator: not blocked); `homeassistant.restart` dropped; Risk 9's four services. |
| SHOULD 8 | E-11, P-11, S-2 applied. |
| SHOULD 9 | A-1 to A-4 reworded as proposals; question 3 open (decided 2026-11-18: "Yolo no passkey"). |
| SHOULD 10 | Copy: generic empty state; the skill description starts "If you have the ha_* tools:". |
| SHOULD 11 | T4 loopback listener for production rows. |
| SHOULD 12 | T2 mutation names the row it turns red. |
| SHOULD 13 | T2 `Origin` rows: zoned IPv6, `0x0a.0.0.20`, `167772180`. |
| Delete 1-5 | Org-target change → D2; port floor → D3; entity list → H2; N1 and K1 not gates; second blocked check gone. |
| Rulings 1-6 | Taken 11 (~~locks ask once~~ superseded by Taken 13: every time; one connection per person, keep the pin); `http`, no pooling, redirects off, `.local` out agreed; `DestinationAudit` kept. |
