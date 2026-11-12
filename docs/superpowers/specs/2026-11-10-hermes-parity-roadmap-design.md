# Meshstead: Hermes parity roadmap (design note)

> **Renamed 2026-11-12:** circle → org; group rooms → shared rooms; "group" is reserved for a planned nestable
> subdivision with flat membership. The text below keeps the old words.

Date: 2026-11-10. Owner: Jeff Johnson. Reads with the main design
(`2026-11-09-porchlight-design.md`), the direction note (`2026-11-10-meshstead-direction-design.md`)
and the Hermes notes (`docs/research/2026-11-09-hermes-agent-loop-notes.md`).

**Jeff:** "duplicate most of Hermes functionality with the stupid single-user parts ripped apart and
in the trash." This note says what "most" is, what goes in the trash, and in what order it gets built.
Every decision Jeff didn't make is marked *Fable's call*; §6 lists them in one place.

Inventory facts come from the notes plus a read-only look at the live install on 2026-11-10: 7 profiles,
108 skills in 30 folders, 41 core tools, 8 plugins, 1 MCP server, and 17 cron jobs (12 enabled; 7 are
scripts with no model, 6 are gated by a monitor script, 11 deliver to one hard-coded Telegram chat).

## 1. Where the code is, and where it disagrees with the designs

Built (M1a, group addressing, cleanup): people, passkeys, circles, rooms, threads as event streams, the
visibility rule and its single read path, `TurnContext`, one-call turns claimed under the thread's
stream lock (`RunTurnHandler`, `TurnRecord`, `CommitRetry`), optional turns with `send_message`,
engagement, live updates filtered per connection, and the setup link.

Not built: tools, approvals, usage, stored keys, compaction, memory, skills, MCP, the sandbox,
scheduling, channels.

| The designs say | The code does | Choice |
|---|---|---|
| One event stream per room (main §5.3) | One per thread | **Keep per thread.** Main §3 already puts the lease, the prompt and compaction on the thread. *Fable's call* |
| Tool execution lives in `Agent` (main §5.2) | Nothing yet | **`Meshstead.Tools`**, per the direction note (Jeff) |
| Tokens recorded on `TurnCompleted`/`TurnFailed` (direction §3) | Nothing yet | **Per provider call**, on the step that made it; the turn's totals are a sum. *Fable's call* |
| Compaction when a thread passes 50 messages (group addressing §8) and at ~75% of the window (main §9) | A hard 50-message cut, nothing summarized | **Tokens decide** (main §9). The 50-message cut goes. *Fable's call* |
| A new message from the speaker interrupts (main §9) | It queues | **Still queues after M1b.** Stop, interrupt and steer land in M1d. *Fable's call* |
| "You are talking with X" sits in the system prompt | Same | Left alone in M1b. It changes whenever the speaker changes, so a shared room re-pays the prompt cache; it moves to the per-turn tail with the caching work in M1d. *Fable's call* |

## 2. Inventory: keep, rebuild or drop

**Keep** = the design carries over. **Rebuild** = the capability stays, built around people and
audiences. **Drop** = not coming.

| Hermes capability | Verdict | Why (one line) | Lands in |
|---|---|---|---|
| Agent loop (decide, run tools, repeat; streaming; step budget) | Rebuild | A turn becomes messages (decide → tool → result → approval → resume) with its state in the thread stream; nothing waits on a worker | `Agent`, M1b |
| Byte-stable prompt and tool array | Keep | The biggest cost lesson; the tool array is exact and ordered | `Agent`, M1b; cache breakpoints with the Anthropic adapter, M1d |
| Compaction (prune, keep head and tail, summarize the middle) | Rebuild | One path, and one summary per audience built only from what that audience may see | `Agent`, M1b |
| Gateway "hygiene" layer, micro-compaction, lineage sessions, anti-thrash probes | Drop | Four of Hermes's five paths; the event stream is the lineage; one compaction attempt per decision replaces the breaker | — |
| Error decisions (retry / compress / rotate / fall back) | Keep | Small table, one-turn fallback | `Agent`: retry and compress M1b; credential pools and fallback chains M1d |
| ~30 error reasons, plugin overrides, wait-ladders, nudges | Drop | Earn each one back from a real failure | — |
| Tool registry and dispatch (schema checked at registration, bad or cut-off arguments refused, result caps, output marked untrusted) | Keep | Lesson 6, unchanged | `Tools`, M1b |
| Toolsets (`includes`, per-platform bundles, "enabled minus disabled", `check_fn`) | Rebuild | Each agent gets an exact list; every call carries `TurnContext`; no "as user" argument | `Tools`, M1b (per agent), later per room |
| Tool Search folding, fuzzy tool-name repair, AST discovery | Drop | Not needed at this size | — |
| `web_extract` | Keep | `web_fetch`, with a LAN guard | `Tools`, M1b |
| `web_search` | Keep | Needs a search backend choice (§7) | `Tools`, M1c |
| `terminal`, `process_manage`, `execute_code`, file tools | Rebuild | Run in a per-person sandbox with a scoped workspace | sandbox service + `Tools`, M1c |
| `todo_list` | Rebuild | Lists that belong to a person or a room | `Tools`, M1b |
| `memory`, `session_search` | Rebuild | Scopes on every call; search goes through the read path | `Memory`, M1d |
| `clarify` | Drop | The agent just asks; the reply is a new turn | — |
| `cronjob_manage` | Rebuild | Jobs belong to a person and an agent | `Scheduling`, M2 |
| `delegate_task`, background results | Rebuild | The speaker stays the person who started the chain; child work has an owner and a budget; results return exactly once through the outbox | `Agent`, M4 |
| `kanban_*` (12 tools), dispatcher, worker RPC | Rebuild | A work board with owners and evidence, not profiles and pids | M4 |
| `manage_connections`, per-profile `.env` | Rebuild | Connections belong to one person; secrets are minted per run | Core + sandbox, M1c (model), M3 (Google, Fastmail) |
| Browser, computer use, vision, image generation, TTS/STT, wake word | Later | Each needs the sandbox or a device channel | plugins, after M4 |
| Skills (SKILL.md, index in prompt, `skill_view`, linked files, curator archives) | Keep | Format and progressive disclosure unchanged | `Tools` + extensions, M1c |
| Skills written into one profile-wide folder | Rebuild | Circle-wide code plus person-scoped skills; a write-time check for personal content | M1c; the 108 live skills are sorted and ported in M3 |
| MCP client (stdio, HTTP, SSE; pinned tool array; park after rapid drops; replay only read-only) | Keep | Official C# SDK; agent-written servers run in the sandbox | `Tools`, M1c |
| Approvals (`mode: smart`, yolo, `approvers: ["*"]`, `cron_mode: approve`, session/always grants) | Rebuild | Authority follows what the action acts on (§3a); state in the stream; a waiting turn holds nothing | `Tools` + `Agent`, M1b |
| Interrupt, queue, steer | Rebuild | Only the speaker or an admin; everyone else queues | `Agent`, M1d |
| Two turn leases, agent cache, run generations | Drop | One claim under the thread's stream lock (built) | — |
| Cron (script-first jobs, wake and hash gates, `[SILENT]`) | Keep | The shape is good | `Scheduling`, M2 |
| 60-second ticker, lock files, `deliveries.db`, the hourly-gate trick | Drop | Wolverine's durable schedules and time-zone-aware schedules replace them | — |
| Delivery to `telegram:<chat id>` | Rebuild | Delivery goes to a person: preferred channel, quiet hours, tiers | `Scheduling`, M2 |
| Platform adapters (25, in-tree) | Rebuild | Separate packages behind one channel contract; a sender is a linked person or is declined. The contract also runs **out of process** (below), so a channel can be written in any language | `Channels.Telegram` M2; the out-of-process channel protocol with M2's contract; Discord, Teams, OpenAI-compatible endpoint later |
| Pairing codes that only add to an allow-list | Rebuild | A link code binds a platform account to a person | Core, M2 |
| Memory (per profile, "the user", Hindsight bank per profile) | Rebuild | One bank per scope; recall only from banks the whole audience may see | `Memory`, M1d |
| Profiles | Rebuild | An agent is a persona, never a person or a home directory (built) | Core |
| Profile multiplexing, contextvars, env-var context | Drop | One cell per circle; context is passed, never ambient | — |
| Dashboard, TUI, desktop app, CLI, ACP | Drop | The web app is the front door (built) | — |
| api_server (`user_id='api'`, one shared key) | Rebuild | An OpenAI-compatible endpoint where each device is linked to a person | channel plugin, after M4 |
| Plugin API (~50 hooks), 10 local core patches | Rebuild | Tier-2 .NET plugins with the hook list in main §6.3 | `Abstractions`, grows each phase; loading and the published SDK in 0.3 (below) |
| Model config (aliases, `auth.json`, per-profile keys) | Rebuild | A provider per agent; keys encrypted per circle, config wins | `Agent` + admin page, M1b |
| Usage | Rebuild | Tokens per provider call, summed per turn, agent and day | `Agent`, M1b |

## 3. Single-user assumptions thrown out

| Hermes assumes | Meshstead does instead | When |
|---|---|---|
| Whoever is talking is "the user"; access is yes or no | The speaker is a person, taken from sign-in or an identity link, in every `TurnContext` | built |
| A profile is persona, owner, secrets and memory at once | Agents are personas; people own connections; the circle owns model keys | built / M1b / M1c |
| Any admitted member may approve anyone's action; jobs approve themselves | Who may approve follows what the action acts on (§3a). Chat text and tool output never approve anything | M1b |
| A waiting approval blocks the session and a worker | The turn parks; the thread is free for everyone else; it resumes when the owner decides or expires after 24 h | M1b |
| One summary per session | One per audience; unusable the moment someone outside that audience is present | M1b |
| A tool is available if it is reachable; lists append | Each agent has an exact tool list; a result is a record with its own visibility and is withheld from a turn whose audience may not all see it | M1b |
| Keys live in the process environment | Model keys encrypted in the circle's database; never returned by the API | M1b |
| Tool output and files land on a shared path | An artifact store with scopes; a sandbox per person and per shared room | M1c |
| Skills and scripts are global | Circle-wide code plus person-scoped skills | M1c |
| Memory belongs to the persona | Memory carries the scope of what it came from | M1d |
| Anyone in a thread can interrupt or steer with "the same authority" | Only the speaker or an admin | M1d |
| Output goes to a chat id | Output goes to a person, through their channel, inside their quiet hours | M2 |
| A session is a chat on one platform | One thread per person and agent across web and Telegram | M2 |
| The dashboard and API are "the owner" | Every surface authenticates a person | built / later |
| Work is assigned to a profile | Work has an owner, a budget and evidence | M4 |

### 3a. Who may approve (Jeff, 2026-11-10)

| The action acts on | May approve | May deny |
|---|---|---|
| A person's own things (their connections, private lists, workspace) | only that person | that person, or an admin |
| A room's or the circle's things (shared lists, room settings, circle tools) | the person who asked, or any admin who is in that room | the same people |
| Someone a guardian is responsible for (a child, a guest) | deferred until a guardian relationship exists — see "Minors" in §4; *pending Jeff* | — |

Always:
- Nobody sees or acts on an approval card they may not see under the visibility rule. The card quotes
  its sources, so it is as visible as the turn's sources are. An admin who can't see it can't deny it.
- An admin acting for someone else is recorded as "by <admin> for <owner>", and the owner is told.
- Each tool declares what it acts on (a person, a room or the circle). The server derives that from
  the tool and the stored resource its arguments resolve to, never from an identity the model supplies.
- Later, not built: a circle setting that loosens this for teams ("admins approve all"). The table
  above is the default.

## 4. Phases

Main-design milestone 1 is split in four; the rest map one to one.

**M1b — the agent loop** (main M1; plan: `docs/superpowers/plans/2026-11-10-m1b-agent-loop.md`). The turn
becomes message-driven steps with its state in the thread stream. `Meshstead.Tools` arrives with a tool
registry, the execution round trip and six tools: `current_time`, `web_fetch`, `list_read`, `list_add`,
`list_done`, `list_clear`. Approvals follow what the action acts on (§3a) and park the turn. Tokens are recorded per
provider call. Model keys are entered in the admin page, encrypted, and never returned. Compaction is
one path with summaries per audience. **Done when:** Jeff and Amanda each ask Jules to fetch a page and
keep a shopping list; clearing it waits for an approval that only the right people can give (§3a); a long
thread is summarized without anything crossing an audience it was not meant for; the usage page shows the tokens; and
the leak, speaker and authority suites cover tools, approvals and summaries.

**M1c — the sandbox, skills and MCP** (main M1, never-cut list). `meshstead-sandbox` as its own service;
the artifact store; a workspace per person and per shared room; terminal, code and file tools;
SKILL.md skills with the index in the prompt; agent-written skills and scripts in a versioned
`extensions/`; the MCP client; `web_search`; per-person connections; spilled tool results. **Done
when:** the seal suite passes (the sandbox can neither write the core nor reach Postgres), Amanda
builds and runs a script in her own workspace, and one of Hermes's scripts runs unchanged.

**M1c design: self-extension (Jeff, 2026-11-10).** Hermes's defining feature is that the agent builds
its own skills and plugins for new tasks. Its flaw is that it also edits its own core: Jules's live install
runs a local branch ten commits ahead of upstream, and every such patch makes the next update harder.
Meshstead keeps the first and makes the second impossible.

- **The core is read-only to agents, structurally.** It ships as an immutable image. No tool exposes its
  source or configuration, and the sandbox has no write path to it (the seal suite already pins this).
  An agent extends itself only in its own extension space.
- **Three ways to extend, rich enough that the core is never needed:**
  - *Skills:* SKILL.md prose plus scripts, with progressive disclosure, as Hermes does.
  - *Plugins:* agent-written code that adds tools. A plugin runs in the sandbox and reaches the core
    through one narrow protocol (MCP), never inside the core process, so a broken plugin breaks only
    itself.
  - *MCP servers* that a person or the agent connects.
- **Every extension is a record.** It has an owner and a scope (person, room, circle) and obeys the
  visibility rule: a skill learned in Jeff's work room is not available in the family room. Extensions
  are versioned with history: who changed it, from which conversation, and why. Rollback is one tap.
- **Going live follows the tool approval rules (§3a).** *Claude's call, agreed by Jeff.*
  - **The agent switches it on, then tells the owner,** when every tool the extension adds only reads and
    the extension is scoped to its owner. The owner gets a notice with one-tap undo.
  - **It asks first** when any tool writes or deletes, or when it is scoped to a room or the circle. The
    people who may approve are those §3a names for the target: for a person's own extension, only that
    person; for a room's, the person who asked or an admin in that room.
  - **It always needs an admin** when it wants anything beyond the sandbox: network past the fetch guard,
    a secret or API key, or another extension's data. Those are capability grants, not features.
- **Declarations are enforced, not trusted.** The sandbox grants an extension only the capabilities its
  declaration claims, so declaring "read-only" can't hide a write. An update that widens its
  capabilities asks again. An update with the same capabilities goes live on its own, versioned.
- **Each extension carries a small check** that runs in the sandbox before a change is accepted, so a
  skill whose script or tools no longer match fails before anyone relies on it.
- **When the agent truly hits a limit of the core, it asks rather than patches.** It files a core change
  request to the circle's developer contact: what it tried, why no skill or plugin can do it, and the
  change it proposes. The fix lands upstream for every install.
- **The skills index sits in the stable part of the prompt** and changes only between turns, so editing a
  skill doesn't invalidate the provider's prompt cache mid-conversation. (In Hermes the docs say stable;
  the code puts it in the volatile part.)
- **Background review proposes, never edits.** Hermes's periodic review fork may suggest a skill update;
  in Meshstead that suggestion is a proposal that follows the same going-live rules.

**M1d — memory and conversation control** (main M1). `Meshstead.Memory` with the Hindsight provider, one
bank per scope; the always-in-context cards; "my memories"; stop, interrupt and steer; credential
pools and fallback chains; the Anthropic adapter and cache breakpoints; the speaker line moved out of
the cached head. **Done when:** Jules remembers across threads only what the audience may see (leak
suite), Jeff can stop a turn and Amanda cannot stop his, and main M1's result line holds.

**M2 — scheduling, delivery and Telegram** (main M2). `Meshstead.Scheduling`; jobs owned by a person and
an agent; script-first jobs with the wake and hash gates; tiers; quiet hours enforced by delivery;
reminders; identity links; Telegram as a channel package; shadow mode. **Done when:** a reminder reaches
the right person on Telegram, outside quiet hours only, exactly once; and one shadowed Hermes job has
matched for three days.

**M3 — daily life** (main M3). Jeff's Gmail, Fastmail and Google Calendar connections; mail triage and
the morning brief ported with their scripts; calendar writes behind approval; Jules's skills sorted and
ported; the persona rewritten for two people; ROLE-OPERATIONS turned into policy where it can be
(its rungs 4 and 5 map onto approvals: destructive tools always ask). **Done when:** the main design's
success line — daily use by Jeff and Amanda for email, reminders and calendar — and the matching
Hermes jobs are off.

**M4 — agent teams** (main M4). Agent-to-agent turns by `@mention` with a hop limit; delegation with
an owner and a budget; detached results exactly once; the work board; a Taiga plugin (an
issue-tracker watch that feeds the board); a coding-agent dispatch plugin (Claude Code first).
**Done when:** a card goes from one agent to a second and a third and back, with evidence.

**Out-of-process channels (Jeff, 2026-11-11).** Tier-1 extensions (MCP) can add only tools, and
tier-2 .NET plugins are the only way to add a hook. For a public tool the most common contribution is a
channel (Discord, Matrix, Slack, Signal), so channels get their own language-neutral protocol rather
than requiring .NET:
- A small, versioned HTTP + WebSocket contract carrying exactly the channel-adapter contract of the main
  design §6.3: inbound envelopes normalized to `{platform, platformUserId, platformSpaceId, text,
  attachments, replyTo}`; outbound send-to-room, send-to-person, approval buttons, typing and edits.
- An adapter runs as its own container or process and authenticates to the core with a per-adapter
  token that an admin issues. It never holds a person's identity: the core maps `platformUserId` to a
  linked person (or declines), as for in-process channels.
- Delivery classes, redaction and quiet hours stay in the core, so an out-of-process adapter cannot skip
  them.
- Turn middleware and memory providers stay tier-2 .NET: they run inside the turn and must be fast and
  trusted.
- M2 designs the channel contract so the in-process Telegram adapter and the protocol share it; the
  protocol ships in 0.3, with a reference adapter and a conformance test
  suite any adapter can run.

**The .NET plugin SDK in 0.3 (Jeff, 2026-11-11; release plan `docs/release-0.1.0.md`).** Speed and type safety are
an advantage Meshstead has over Python harnesses, and they matter most on the hot path: turn middleware
and redaction run on every step and message, channels and memory retrieval on every turn, and a hosted
service pays per tenant in memory and CPU. So tier-2 loading moves ahead of M4's "later" list:
- `Meshstead.Abstractions` published as a versioned NuGet package; plugins compile against it, never the
  core, so a core upgrade that keeps the contract doesn't break them and one that breaks it fails at
  load, not mid-conversation.
- Loading from `plugins/` in an `AssemblyLoadContext`, enabled only by an admin (main §6.2).
- A `dotnet new` plugin template and one real sample built on it (the Taiga plugin is the candidate).
- Tier 1 (MCP, sandboxed, any language) stays the path for agent-written tools, where capability and
  containment matter more than speed.

**After M4:** Discord, Teams, the OpenAI-compatible endpoint for the Jibos and glasses, voice, vision,
browser and Home Assistant as plugins; the built-in memory provider; branch and
rewind; the audit view; OIDC.

**Minors** (Jeff, 2026-11-10) arrive with the phase that brings the kids in — most likely the Jibo and
voice channel, after M4. M1b only leaves room for it (the deferred guardian row in §3a).
- A person can be marked a minor, with one or more guardians.
- Guardians approve a minor's actions. This fills the guardian row of §3a.
- **Jeff:** guardians can read their minor's conversations. It goes through the visibility rule —
  guardians are added to the audience of anything in the minor's scope — never a side channel.
- A minor's messages go only to providers marked allowed-for-minors (the local Halo model, for
  example). Otherwise the agent declines.
- Nothing a minor says is retained in memory by default.
- The hosted service launches adults-only. Child compliance (COPPA and the like) is a later,
  deliberate decision. Not legal advice.

## 5. Notes that shape later phases

- **Workers.** A provider call in flight still occupies one of a cell's 16 thread partitions. That is
  work, not waiting, and is fine for a family. Waiting (an approval, a busy thread, a retry delay) is
  always a scheduled or parked message.
- **Separated handlers** (direction §4) are not switched on in M1b: no message yet has handlers in two
  modules. The first one that does switches it on.
- **Approvals for jobs** (M2): an unattended turn can't be answered on the spot, so its approval is
  delivered to the job's owner as an interrupt-tier item. M1b's parked turn is already that shape.

## 6. Fable's calls

1. Threads keep their own streams; a parked turn releases its thread.
2. Approval authority itself is Jeff's (§3a). Around it: a destructive tool that names no target is
   treated as the asker's own; a card is visible to people who are in the room, were in the turn's
   audience and pass every tag the turn has read; approvals expire after 24 hours; an approval whose
   asker leaves the room is declined at once; optional (listening) turns are offered read-only tools
   and can never ask.
3. Earlier turns' tool calls and results are part of the history a later turn reads, through the one
   read path; each result has its own visibility.
4. First tools are time, web fetch and lists. A tool's default write scope is the person when the
   audience is one person, otherwise the room; writing from a private conversation into something
   others can see needs approval. Reminders wait for M2 so they are built on delivery, not around it.
5. An agent's tool list is exact and starts empty.
6. Compaction: the trigger is the provider's own input-token count from the last call (estimated only
   for what was added since) at 75% of the window; the window is the agent's setting, else what the provider's model
   listing reports (lowered if an overflow error states a smaller limit), else an assumed 32,000; an
   overflow error also compacts. A summary is
   usable only by an audience inside the one it was built for and allowed by every tag its sources
   carried. Prompt order: system head, summary, tail (20% of the window).
7. Limits: 12 steps per turn (a hard stop), 60 s per tool, 16,000 characters per result, 3 retries (ours
   only; the SDK's are off). A write or destructive call runs at most once per call id.
8. Stored keys: last four shown only for keys of 12 characters or more; a provider in use can't be
   deleted; provider error text is scrubbed of the key.
9. Phase order: the sandbox (M1c) before memory (M1d). The direction note pencilled memory in as M1c;
   M2's script-first jobs and every Hermes script need the sandbox, and nothing needs memory first.
10. `Meshstead.Tools` references `Meshstead.Core` for `VisibilityPolicy` and the circle snapshot only; a
    layout test keeps it away from Core's documents.

## 7. Open, for Jeff

Decided since the first draft: **who may approve** (§3a), **minors** (§4), and on 2026-11-10 **Jeff: the sandbox before
memory, lists as a first tool, and the window taken from the provider** (the 32,000 fallback was left to Claude).

Assumed until Jeff says otherwise — each is *pending Jeff*:
- **`web_search` (M1c). Jeff, 2026-11-10: pluggable by design, with a free default.** A search provider
  is a contract in `Meshstead.Abstractions`, chosen per circle by an admin. Built in: a keyless default
  using public free tiers (what Jules uses today: Parallel's free endpoint, with Hermes rotating across
  Exa, Parallel, Firecrawl and Keenable on rate limits), SearXNG for searches kept off third-party
  servers, and keyed paid providers for hosted circles. *Claude's call:* check the free tiers' terms
  before shipping them as the default; queries carry no user identity.
- **Guardians** approving for a child or guest: deferred to the Minors item. *Pending Jeff.*
- **"Admins approve all"** as a circle setting for teams: later, not built. *Pending Jeff.*

Still open:
- The 2026-11-10 audit isn't in the repo. "No step holds a worker while it waits" is read here as:
  approvals, busy threads and retry delays never occupy a handler. Say so if finding 1 meant more.
- A turn's own tool results are never summarized in M1b; a turn that outgrows the window fails with a
  clear reason. Say so if that needs pruning inside a turn before M1c.
