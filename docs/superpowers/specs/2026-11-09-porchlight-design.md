# Porchlight: a clean, multi-user agent platform (design)

> **Renamed 2026-11-12:** circle → org; group rooms → shared rooms; "group" is reserved for a planned nestable
> subdivision with flat membership. The text below keeps the old words.

*Date: 2026-11-09. Owner: Jeff Johnson. License: MIT. Built from a brainstorming session that
started with the Hometend spec (`~/source/hometend`), went through a legal review of minors,
COPPA and AI-chatbot law, and then an inventory of Jeff's live Hermes install. It ended here.
Research inputs: `docs/research/2026-11-09-hermes-agent-loop-notes.md` (how Hermes works, with
file references) and `~/source/hometend/reports/Hometend minors terms and COPPA.md`.*

Throughout, **"Jeff:"** marks a decision Jeff made. *"Claude's call"* marks a default he can
overrule. Everything else follows from those two.

## 1. Intent

Porchlight is an **open-source, self-hosted platform for AI agents that serve several people at
once**: a cleaner, multi-user alternative to Hermes Agent, written in .NET.

### Why it exists

Jeff runs his life through Jules, a Hermes Agent install on a homelab VM:
- **Channels:** Telegram, the family Discord, a Teams bot for Atlas Outdoors colleagues, Even G2
  glasses, and two Jibo robots.
- **Scheduled jobs (18):** briefs, Gmail and Fastmail triage, a Taiga watch, a homelab CVE
  watch, price watches and an "operator pulse".
- **Integrations:** Home Assistant, Twilio phone calls, Hindsight memory.
- **Agent team:** Morgan, Casey, Dana and Scout, which hand work to each other on a kanban
  board.

It is very valuable. Three problems make it frustrating:

1. **Hermes doesn't know who it's talking to.**
   - Hermes is explicitly single-tenant. Telegram and Discord pass a platform user id; the
     desktop app passes the OS uid with no context; the dashboard treats every login as "the
     owner"; the API server hard-codes `user_id='api'`.
   - Memory is per persona and calls every speaker "User".
   - Jeff and Amanda are equal principals, but only because `ROLE-OPERATIONS.md` says so in
     prose. The same is true of the wall around Jeff's employer and the quiet-hours rule.
   - The file itself notes that "rules that live only in a prompt drift". Quiet hours once
     vanished in a job rewrite.
2. **Amanda has no good front door.** She wants long, wide-ranging conversations with Jules,
   including building her own apps. Discord is "not refined" for that.
3. **The engineering is messy.** Jeff has 20+ years of .NET; Hermes's layout "feels gross".
   - The repo root holds about 70 `hermes_state_*.py` files.
   - Upstream churns, and tonight's upgrade took two hours.
   - Jules edits core files despite being told not to. There are 10 permanent local core
     patches, because the plugin API "doesn't offer enough deep integration".

### What makes it different

1. **People are real.** A person has one identity across every channel. Every turn knows who is
   speaking, and that comes from authentication, never from the model.
2. **Visibility is enforced by the system.** Every message and memory records who could see it.
   A conversation can use only what its whole audience may see.
3. **Private and group conversations.** A private chat is one person with one agent. A group
   room holds any mix of people and agents, for example two people, a household assistant and a coding agent.
4. **The core is sealed.** Agents create skills, tools and jobs in an extension layer. They
   physically can't edit the core, so upgrades replace the core and leave extensions alone.
5. **The plugin API goes deep where Hermes's didn't.** It covers exactly the gaps Jules had to
   patch into Hermes core (§6.3).
6. **Ecosystem-compatible.** SKILL.md skills and MCP tools work unchanged.

## 2. Goals, non-goals, anti-goals

### Goals

- **Jeff: design for FOSS now, and keep the concept general.** "Household" is one kind of
  group, not the product. Porchlight should suit a family, a couple, roommates or a small team.
- **Jeff: first deployment is his family.** Jules moves over piece by piece while Hermes keeps
  running (§11).
- **Jeff: success a month in.** He and Amanda use it **daily for email triage, reminders and
  calendar management**. **Agent teams doing software work** are "in the works"
  (milestones 1–3 done, milestone 4 under way; §12).

### Non-goals (for now)

- A hosted SaaS. Each group self-hosts. *Claude's note:* that also keeps Jeff out of the
  "operator collecting other families' children's data" role that drove the COPPA concern. This
  is not legal advice.
- Hometend's household modules (meals, pantry, chores, a sign-off board). They may return later
  as plugins.
- Teams, Discord, Jibo voice, the glasses, phone calls and Home Assistant during milestones 1–3.
  They stay on Hermes until Porchlight earns them.
- A native desktop or mobile app. The web app is an installable PWA.
- A packaged multi-tenant mode in which one install hosts unrelated groups.
  - The model already has a `Circle` entity (§3), so this isn't ruled out.
  - But v1 assumes one install serves one circle, plus whatever guests it adds.

### Anti-goals (failure even if it "works")

- An agent editing core code, or being able to.
- Rules that exist only in a prompt when they could be enforced in code. This covers who can
  see what, who may act, quiet hours and channel routing.
- Upgrades that take an evening.
- The model deciding who is speaking.
- One person's private data reaching someone who isn't allowed to see it.
- A codebase Jeff wouldn't enjoy working in.

## 3. Core concepts

*Claude's call on names. Jeff can rename any of them.*

- **Circle.** A group of people who share an install: Jeff's family, or a team. It holds the
  presets for visibility policy (§4), and its admins are the "owners".
- **Person.** A human with a login (passkey), a display name, a timezone, quiet hours, a
  preferred channel and linked channel identities. A person may also exist with no login, such
  as a young child who is only a subject of reminders. People have roles in a circle, such as
  `admin`, `member` or `guest`, and roles carry capability policy.
- **Identity link.** A mapping of `(platform, platformUserId)` to a Person, made only by an
  explicit act: a one-time link code or deep link, or an admin assigning it. Nothing is ever
  inferred from display names. An unlinked sender gets a polite decline, or a pairing flow if an
  admin has enabled one.
- **Agent.** A persona, such as a household assistant, a coding agent or a researcher. It has:
  - a persona file (`SOUL.md`) and an optional operations file;
  - a skill set and tool policy;
  - a model and provider, configured per agent;
  - memory settings and its own job list.

  An agent is never a stand-in for a person. That is the main fix to Hermes's model, where a
  profile served as both.
- **Room.** A conversation with an explicit member list of people and agents.
  - A *private* room is one person with one agent. A person's private chats with Jules on the
    web, Telegram and later Discord DMs are **one thread**.
  - A *group* room has several members.
  - External channels map onto rooms. A Discord channel, for example, maps to a group room and
    keeps its own member list. The platform's membership is checked against it, but never
    trusted on its own.
- **Thread** *(Claude's call)*. A room holds one or more threads, like separate sessions in
  Hermes desktop. A person can start new topic threads with an agent on the web.
  - On a channel that has no threads, such as Telegram DMs, messages go to the person's
    *current* thread with that agent, and `/new` starts another.
  - Compaction, the byte-stable prompt and the turn lease all work per thread.
- **Turn.** One agent responding to one inbound message. The runtime builds an immutable
  `TurnContext { circle, room, speaker (Person), audience (People), agent, turnId }` from the
  authenticated envelope.
  - **Every** tool call, hook, prompt section, memory call and delivery receives it.
  - No tool takes an "as user" argument.
  - **Agent-to-agent work** *(Claude's call)*. When one agent hands work to another, or one agent
    answers another in a group room, the **speaker stays the person who started the chain**.
    Their authority, approvals and visibility apply all the way down. `TurnContext` also
    carries `actingAgent` and an `initiatedBy` chain (person → agent → agent) for audit and
    hop limits.
  - Scheduled jobs set the speaker to the job's owner.
  - Because `TurnContext` sits in the versioned `Abstractions` package, these fields exist
    from v1, even though multi-agent work arrives in milestone 4.
- **Agent memory** *(Claude's call)*. Agents recall through the audience's scopes, like any
  turn, so an agent in a room with one person can use what that person may see. Each agent also has an
  `agent:<id>` scope for its own working notes, never shown to people unless shared.

## 4. Visibility (one rule)

Every message, memory, attachment and tool result that carries personal data has a **scope**:
`person:X`, `room:Y` or `circle:Z`. It can optionally carry **tags**, such as `employer`, `health`
or `finance`.

> A record is usable in a turn only if **every person in the audience** may see it.

- **Who sees what.** `person:X` is visible to X, plus anyone X shares it with, whether one item
  at a time or by a share rule. `room:Y` is visible to Y's *current* members; adding someone
  warns that they'll see what the agent remembers from that room. `circle:Z` is visible to all
  members; guests see only items marked guest-visible.
- **Tags narrow visibility.** A circle policy can say "`employer`-tagged items are visible only
  to Jeff", whatever their scope.
- **Writes default to the scope where something was said.** Promoting an item to a wider scope
  is an explicit act, or one the agent offers. The circle preset sets the default.
- **Presets** *(Claude's call)*:
  - `open` (Jeff's family): private-chat memories default to circle scope, except tagged
    categories.
  - `private-by-default`: private chats stay person-scoped.
  - `roommates`: little is shared beyond explicit lists.
  - Per-person overrides apply on top of any preset.
- **Jeff:** in his family the default is open, "No secrets". The real exception is the
  **employer wall**: nothing about TeamHealth, his colleagues, pay, performance or work calendar
  goes to anyone but Jeff. Porchlight enforces this as a tag rule, not a prompt.
- **How tags get applied** *(Claude's call)*:
  - First, by source. Anything from a work mailbox or the Teams channel is tagged `employer`.
  - Then by a classification step at write time, which errs toward the narrower scope.
  - Tagging by model judgment is fallible, so source rules come first. Each person can see and
    correct their own tags.
- **One read path.** All history, memory, search and tool-result reads go through a single
  data-access layer that applies this rule. Agents can't reach the database directly.
- **Files are records too** *(Claude's call)*. Spilled tool results, script and job output,
  uploads and generated files go into a **core artifact store** with a scope, like any other
  record. They never go to a shared filesystem path.
  - A sandbox run gets only the artifacts its turn may see. They're copied in for the run, and
    new files are collected afterwards and scoped to where they were made.
  - **Workspaces are scoped:**
    - each person has a persistent workspace per agent;
    - group rooms have a room workspace;
    - each run starts from those, and nothing is shared beyond them.
  - **Skills and scripts in `extensions/` are circle-wide code.**
    - A write-time check flags tagged or personal content, such as employer details or
      names-with-facts, before an agent saves a skill.
    - Personal procedures go in person-scoped skills (`extensions/people/<id>/skills/`), which
      appear only in that person's skill index.
- **Sandboxes are per person** *(Claude's call)*: one long-lived container per person, plus one
  per group room. They're created on first use and recycled when idle, so one person's
  processes and files can't touch another's.
  - Amanda's "build her own apps" work lives in her workspace in M1.
  - Serving those apps, with preview URLs, comes with milestone 4.
- **Authority is per speaker.**
  - Only a turn's speaker, or a circle admin, can interrupt or steer it. Messages from other
    room members queue. (Hermes gives every member "the same authority".)
  - An approval must come from the person the action belongs to, or from someone policy allows.
  - External text (email, web pages, tool output) is untrusted data. It can't change the
    speaker, satisfy an approval or grant permissions.

## 5. Architecture

### 5.1 Processes

*Claude's call.* The default deployment runs these containers:
- **`porchlight-core`**: an ASP.NET Core host for the API, the web app, the agent runtime,
  channel adapters, the scheduler and delivery. Its image and filesystem are read-only at
  runtime, apart from declared data volumes.
- **`postgres`**: a pgvector image, owned only by Porchlight.
- **`porchlight-sandbox`**: where agents run shell commands, scripts and agent-authored MCP
  servers. It mounts only the agent workspaces and the extensions directory. **The core's files
  and database credentials are never mounted into it.**
- **Hindsight** is external (Jeff already self-hosts it) and optional (§7).

### 5.2 Inside the core

*Claude's call:* a modular monolith with clear projects:
- **`Porchlight.Abstractions`** is the only package plugins reference. It is semver-versioned
  and holds hook interfaces, `TurnContext`, tool contracts and memory and channel contracts.
- **`Porchlight.Core`** holds identity, visibility, rooms, the turn pipeline and policy.
- **`Porchlight.Agent`** holds the loop, prompt assembly, compaction, provider adapters, tool
  execution and delegation.
- **`Porchlight.Scheduling`** holds jobs and delivery (Wolverine).
- **`Porchlight.Web`** holds the API, SignalR hubs and static hosting for the Vue app.
- **Channel adapters ship as separate plugin packages, even first-party ones** (`Porchlight.Channels.Telegram` and others), never in the core tree. In Hermes, adapters live in-tree, so
  adapter fixes become upstream edits. Avoiding that is lesson 4 of the notes.

### 5.3 Storage

*Claude's call:*
- **Conversations are Marten event streams**, one per room: message added, turn started, tool
  called, tool result, compaction, edit, branch. Projections serve the UI, full-text search
  (Postgres FTS) and pgvector search.
- Event sourcing gives an audit trail, replay, branch and rewind cheaply. Hermes needed dozens of
  state modules and five compaction paths for the same thing.
- **People, circles, agents, links and policy** are Marten documents, or EF Core if the builder
  prefers relational models for them.
- **Postgres row-level security isn't required** for a single-circle install. The single read
  path (§4) is the wall. If a multi-circle mode is ever added, RLS on `circle_id` becomes
  mandatory.

## 6. Extensions and the sealed core

### 6.1 Tier 1: things agents may write freely

- **Skills** (SKILL.md, the Hermes and Anthropic format): the index sits in the prompt and the
  body loads on demand; linked files are supported. Agents author and edit skills in
  `extensions/skills/`. A curator archives skills and never deletes them.
- **MCP tool servers**, in any language. Agent-authored ones run in the sandbox, and external
  ones connect over stdio, HTTP or SSE.
- **Scheduled jobs** (§8).
- **Scripts** that jobs and skills call, also run in the sandbox.

Tier 1 changes are versioned (a git repo under `extensions/`, *Claude's call*), so every agent
edit can be diffed and reverted.

### 6.2 Tier 2: deep .NET plugins (human-enabled)

- Built against `Porchlight.Abstractions`, outside the core.
- Loaded from `plugins/` in their own `AssemblyLoadContext`.
- **Enabled only by a person with admin rights in the web app.** An agent may write the source
  for one, but can't build-and-enable it by itself.

Plugins can contribute channel adapters, memory providers, model providers, tools, turn
middleware, prompt sections, delivery classes and redaction rules.

### 6.3 Hook points the API must have

These come from the gaps behind Jules's local Hermes patches. See notes §9.

- **Speaker identity in every hook and prompt-section context.** Hermes plugins couldn't see
  who was speaking.
- **Exact per-surface capability sets.** A channel or room's tool list is exact, not "these plus
  whatever is globally enabled" (Hermes patch 0009 and the api_server allowlists).
- **Invocation identity:** `turnId` and `toolCallId` on every tool call and tool event (patches
  0004–5).
- **Per-turn state** keyed by `turnId`. The Atlas data guard had to infer turn boundaries from an
  output hook.
- **Turn middleware**, like ASP.NET Core middleware, around the LLM request, LLM response, tool
  request and tool result. Each can short-circuit or transform. This is how a "no CRM figure
  unless the query tool ran this turn" guard is written properly.
- **Delivery classes**, so a plugin can declare a sensitive class that skips retries,
  truncation or echoing errors. Patch 0007 had to special-case `plugin_id == 'atlas-export'` in
  core.
- **Mandatory redaction rules** applied to inbound, persisted and outbound text, whatever the
  user settings.
- **Outbound delivery observers.** Patch 0002 monkeypatched the Telegram adapter to see sends.
- **Channel-adapter contract:**
  - inbound envelopes are normalized to `{platform, platformUserId, platformSpaceId, text,
    attachments, replyTo}`;
  - outbound supports send-to-room, send-to-person, approval buttons, typing and edits.
- **No context in env vars or process globals.** Context passes explicitly, as `TurnContext` or
  `JobContext`. Lesson "avoid 1" in the notes: Hermes's env-var context leaked across profiles.

### 6.4 Enforcing the seal

The core runs from a read-only image and the sandbox can't see it. If an agent wants a core
change, it opens an issue or a branch in the Porchlight repo for a human. There is no path from
an agent turn to a modified running core.

**A test must prove the seal:** from inside the sandbox, writing to core paths and connecting to
Postgres both fail.

## 7. Memory

- **The core defines `IMemoryProvider`.** Every call, whether retain, recall or reflect, carries
  the turn's **allowed scopes** and tags, computed from the audience. A provider can't widen
  them.
- **Hindsight provider** (Jeff's existing self-hosted service):
  - **One bank per scope:** `person-jeff`, `person-amanda`, `room-<id>`, `circle-<id>`.
  - Writes go to the bank of the scope where something was said. Recall queries only the banks
    the audience may see, and the core merges the results.
  - Hindsight's own consolidation stays inside each bank, so private facts never feed a shared
    summary.
  - Tag rules map onto banks. For example, `employer` facts live only in `person-jeff`.
  - Promoting a fact copies it into the wider bank.
- **Built-in provider** (Postgres plus pgvector):
  - explicit memories, embeddings and similarity search with the same scope rules;
  - none of Hindsight's "smart" layer;
  - so FOSS adopters can run Porchlight with no extra service.
- **Always in context:** a short card for the speaker, a card for the circle, and a note on who
  is in the room.
- **People can see, edit and delete** their own memories in the web app.
- **Migration** *(Claude's call)*: Jules's current bank `hermes-jeff` becomes `person-jeff`.
  Facts are promoted to circle scope deliberately, with Jeff, and never bulk-copied.

## 8. Scheduling and delivery

*Wolverine durable scheduled and recurring messages on Postgres, Claude's call.* This replaces
Hermes's 60-second ticker, lock files and delivery database.

- **A job belongs to a person and an agent.** It runs as a turn with that person as the speaker,
  and its visibility follows that person. ROLE-OPERATIONS calls this "a job belongs to the
  person who asked for it", and here it is enforced.
- **Script-first jobs,** a pattern kept from Hermes:
  - a script runs in the sandbox;
  - a wake gate and an output-hash gate decide whether the model runs at all;
  - the script output feeds the model;
  - an exact `[SILENT]` reply delivers nothing.
- **Tiers before channels** (from ROLE-OPERATIONS):
  - *interrupt*: rare, act today;
  - *digest*: once a day;
  - *log*: silent, read on demand.

  A job must name its tier.
- **Delivery goes to people, not chats.** It respects the person's preferred channel, quiet
  hours (the person's setting, Jeff's 9pm–7am Eastern) and a fallback channel.
  - Quiet hours and routing are **enforced by the delivery layer.** A job's prompt can't
    override them.
  - Only an `interrupt`-tier item marked urgent breaks quiet hours.
- **Exactly-once delivery** uses the durable outbox. Retries and fallbacks are set per channel.
- **Where job output lands** *(Claude's call)*:
  - A job's run is a turn in a thread. By default that's a "Briefs & alerts" thread in the
    owner's private room with that agent, so a reply like "what about the second email?" has
    context.
  - A job may instead target a group room, for example a family calendar brief to the room
    Jeff and Amanda share. Its audience is then that room's members, and the visibility rule
    is checked against them.
  - The owner's scopes still bound what the job may read.
- **Credentials** *(Claude's call)*:
  - Integration accounts (Google, Fastmail and so on) are **connections owned by one person**,
    stored encrypted in the core.
  - A sandbox run receives only the secrets for connections its speaker owns, or has been
    delegated. They arrive as environment variables **of that child process only**, minted
    per run, so Hermes's scripts can run unchanged. The core process itself never keeps
    context in env vars.
  - Agent-written MCP servers get secrets the same way, per call.
- **Jobs are visible and editable** in the web app: schedule, owner, tier, last runs and output.
  People create them in plain language, and the agent proposes the definition for them to
  confirm.

## 9. The agent loop

Written fresh in .NET, using the lessons in `docs/research/2026-11-09-hermes-agent-loop-notes.md`
§10. *Claude's call*: no agent framework underneath. It runs on `Microsoft.Extensions.AI`
(`IChatClient`) with provider adapters.

**Keep from Hermes:**
- **A byte-stable system prompt and tool array per room session.**
  - Compaction is the only planned cache break. Anything that changes mid-session arrives as a
    user-side message or a tool result.
  - Anthropic prompt caching uses at most 4 breakpoints.
  - **First spike:** confirm caching control survives `IChatClient`. If it doesn't, the Anthropic
    adapter uses the official SDK directly.
- **Compaction:**
  - Triggered by a token threshold, about 75% of the provider-stated window. Trust only limits
    the provider states.
  - Prune old tool results first.
  - Keep the head and a token-budgeted tail verbatim, and have an auxiliary model summarize the
    middle.
  - **One** compaction path.
- **Error decisions:**
  - Every error is classified as *retry*, *compress*, *rotate credential* or *fall back to
    another model*.
  - A fallback lasts one turn, credential pools have cooldowns, and fallback chains are set per
    agent.
- **Safe tool handling:**
  - validate tool schemas at registration;
  - refuse truncated or malformed arguments;
  - replay only read-only calls;
  - spill large results to files;
  - mark tool output untrusted;
  - treat sub-agent summaries as unverified.
- **Detached and sub-agent results** come back durably and exactly once, injected between turns
  as a message that restates the original task.
- **Interrupts:** a new message from the speaker interrupts by default; queue and steer are
  options. Other room members' messages queue (§4).

**Avoid from Hermes:**
- context in env vars or globals;
- overlapping locks and leases;
- several compaction paths;
- turn deadlines with no notion of who owns the work.

One lease per running turn is owned by the room's stream. Child work has an owner and a budget.

**Models.**
- **Jeff:** Jules's model for family conversations is **DeepSeek V4.1 Flash**.
- **Jeff:** OpenCode Go is acceptable. He has read that Hermes is a valid use case.
- Providers are set per agent, through an OpenAI-compatible adapter (DeepSeek, OpenCode Go, OpenRouter, local llama-swap on the Halo box) and an Anthropic adapter.
- The ChatGPT-subscription (`openai-codex`) login that Morgan and Casey use comes later.
- *Claude's note:* Go's Privacy Policy asks under-18s not to send personal data. If a channel
  includes the kids, such as the Jibo, check with OpenCode in writing or route that agent to
  another provider.

## 10. Channels and the web app

**Web app (milestone 1).**
- **Stack** *(Claude's call)*: Vue 3, Vite and shadcn-vue, served by the core, with SignalR for
  streaming. It installs as a PWA, with web push later.
- **Contents:**
  - a room list with private and group rooms;
  - a conversation view built for long threads, with markdown, code blocks, attachments and file
    downloads, plus branch and rewind from the event stream;
  - "my memories";
  - jobs;
  - admin: people, agents, links, circle policy, and enabling tier-2 plugins;
  - an audit view.
- **This is Amanda's front door.** It's also what replaces Hermes desktop for Jeff, so its
  quality matters more than any other UI work.
- **Sign-in:** passkeys through ASP.NET Core Identity in .NET 10, plus optional OIDC. The first
  run creates the admin.
- **Agent group rooms work like Hermes desktop's bot rooms:** several agents in one room take
  turns. **When an agent speaks** is set by `2026-11-10-group-addressing-design.md` (amended
  2026-11-10; it replaces the default responder): in a group room an agent answers when named,
  listens in that thread until sent away, idle or drifted past, and stays silent unless it calls
  `send_message`. Agent-to-agent turns need an explicit `@mention`, with a per-room hop limit.

**Telegram (milestone 2).**
- A **new** Porchlight bot, since Hermes's bot keeps running and two pollers can't share a token.
- Members link through a one-tap deep link with a one-time code.
- Polling, so no inbound port is needed.

**Later, as plugin packages:** Discord, Teams (Microsoft 365 Agents SDK), an OpenAI-compatible
endpoint for the Jibos and glasses, and voice.

## 11. Deployment and migration

**Deployment.**
- **Jeff:** it runs on **APPSVR2** (10.0.0.11: 24 cores, 28 GB, Docker), next to the Atlas dev
  stack.
- *Claude's call* on the rules:
  - its own Compose project and its own Postgres, never `atlas-postgres`;
  - no host port collisions (5432, 6379, 3001, 3100, 3773, 5672, 8081, 9000/9001, 9090, 15672
    and 24667 are taken);
  - CPU and memory limits on every container;
  - LAN-only to start;
  - **Jeff:** the hostname is **`porchlight.homelab.familytimeoverland.org`**, served by the
    existing **Traefik** proxy on another LAN host. TLS ends at Traefik, which forwards to one
    published web port on APPSVR2 *(Claude's call: an unused port such as 8780)*.
    - The core trusts forwarded headers only from the Traefik host.
    - The passkey relying-party ID is that hostname.
    - Porchlight adds a route on Traefik's side and changes nothing else in its config.
  - **Jeff: home-only for the first month.** No access from outside the LAN until Telegram
    arrives in milestone 2. Remote web access (VPN or public) is a later decision.
  - nightly `pg_dump` plus an off-box copy.
- The empty snap Hermes install on APPSVR2 can be removed separately; Porchlight doesn't need
  that.

**Migration** *(the strangler approach, agreed with Jeff)*.
- Hermes (10.0.0.57) keeps running everything until Porchlight takes over a piece.
- Order: Jeff and Amanda chatting on the web (M1), Telegram and reminders (M2), then the morning
  brief and the Gmail, Fastmail and jules@ inbox jobs, calendar, and porting Jules's skills (M3).
  Each Hermes job is switched off only after its Porchlight replacement has run cleanly for
  *Claude's call: three* days.
- **Shadow mode** *(Claude's call)*. While a job runs on both systems, the Porchlight copy runs
  in **shadow**.
  - It reads, reasons and writes its would-be delivery to a "shadow" thread Jeff can compare.
  - It sends nothing and changes nothing in mailboxes, calendars or boards.
  - Cutover flips the job to live and switches off the Hermes job in the same step.
- **Memory during migration** *(Claude's call)*. At M1, take a one-time copy of `hermes-jeff`
  into `person-jeff`.
  - After that the two banks diverge. Hermes keeps its own, and Porchlight never writes to
    Hermes's banks.
  - Re-copy or reconcile at final cutover if that's needed.
- **Persona:** Jules's `SOUL.md` is written to one person ("I'm fond of him"). It needs a
  multi-person rewrite with Jeff and Amanda. The rules in `ROLE-OPERATIONS.md` become policy
  configuration wherever possible, and prose only where they're truly judgment.
- **Hermes's scripts are reused as-is** in the sandbox wherever possible: mail triage, the
  Fastmail JMAP sweep, `taiga-watch` and the price watches.

## 12. Milestones

1. **Core and web.**
   - **Core:** people and identity, circles and rooms, visibility, `TurnContext`, the sealed
     core and sandbox.
   - **Agent and memory:** the agent loop with Hindsight (one bank per scope), skills and MCP,
     and the provider adapters.
   - **Web:** the web app with passkeys.
   - **Result:** Jeff and Amanda each sign in and talk to Jules, privately and in a shared room.
2. **Scheduling and Telegram.** Wolverine jobs, script-first jobs, tiers, quiet hours,
   person-targeted delivery, reminders and Telegram.
3. **Daily life.** Mail triage (Gmail and Fastmail), Google Calendar read and write behind
   confirmation, Jules's skills ported, and the morning brief.
   - **Jeff: the mail and calendar connections are his only for now.** Amanda's come later.
     They still go through the per-person connection model, so adding hers is configuration,
     not new code. **Success line:** daily use by
   Jeff and Amanda for email, reminders and calendar.
4. **Agent teams, under way by the one-month mark.**
   - Several agents work together in a group room, with a work board for task handoffs
     (agent → agent with an owner and evidence).
   - Plus plugins that feed and drive the board: an issue-tracker watch (Taiga first) and
     dispatch of coding work to a coding agent such as Claude Code.
   - Hermes keeps the first deployment's development work until this is trusted.

**Who builds, and what may slip.**
- **Jeff: built by Jeff and Claude together in Claude Code sessions,** with Jeff closely
  involved. Some tasks may be driven from Hermes, but this isn't a hand-off project.
- **Jeff: things can slip to protect the one-month target.** Cut from milestone 1 in this order
  when needed:
  1. OIDC (passkeys only)
  2. the built-in memory provider (Hindsight only for Jeff's install)
  3. branch and rewind
  4. the audit view
  5. loading channels as separately installed plugins. They are still separate projects behind
     the channel contract, but may be loaded at startup.
- **Never cut:** identity and `TurnContext`, the visibility rule, the sealed core and the
  sandbox, and the test suites in §13.

## 13. Testing

Identity and visibility are the product, so each gets its own suite.

- **Jeff's standing rule: every test in these suites must fail if the protection it covers is
  removed or loosened.** A test that can't fail on its bug is a defect.
- **Leak suite:**
  - exact visible sets for every audience combination and tag rule, across history, memory,
    search and tool results;
  - the employer wall as a named case;
  - agent-level evals: a fact said in a private chat never surfaces in a group room it shouldn't.
- **Speaker suite:**
  - no tool or hook can act as another person;
  - "I am Jeff" injected in chat, email or tool output changes nothing;
  - the same person across web and Telegram is one speaker.
- **Authority suite:** non-speakers can't interrupt or steer, and approvals come only from the
  right person.
- **Seal suite:** the sandbox can't write the core or reach Postgres, and an agent turn can't
  enable a tier-2 plugin.
- **Delivery suite:** quiet hours and tiers hold even when a job prompt asks otherwise, and
  delivery is exactly once.
- **Tooling** *(Claude's call)*: xUnit or TUnit, Alba for HTTP, Testcontainers for Postgres, and
  Playwright for the web app. OpenTelemetry throughout.

## 14. Tech stack (summary)

The stack was proposed by Claude and **approved by Jeff**, including the two-tier extension
model:
- **.NET 10 LTS** on ASP.NET Core.
- **Storage:** Postgres with pgvector, Marten (event-sourced conversations) and Wolverine (jobs,
  outbox, delivery).
- **Model access:** `Microsoft.Extensions.AI` with Anthropic and OpenAI-compatible adapters.
- **MCP:** the official C# SDK.
- **Channels:** Telegram.Bot, then Discord and the Microsoft 365 Agents SDK.
- **Web:** Vue 3, Vite, shadcn-vue and SignalR.
- **Auth and packaging:** ASP.NET Core Identity with passkeys; Docker Compose, with Aspire for
  local development.
- **Memory:** Hindsight as the first memory provider (**Jeff: approved**).

**Deliberately not used:** Microsoft Agent Framework or another agent framework as the loop,
because of the same churn Jeff is escaping.

## 15. Left to the builder

- Library choices within the stack (for example Discord.Net or NetCord), and schema details.
- Whether simple aggregates use Marten documents or EF Core.
- The compaction summary prompt and thresholds within §9, and the classification prompt for
  tags.
- Retrieval ranking and merging across banks.
- UI and visual design.
- The repo layout beyond §5.2, CI (GitHub Actions) and the detailed milestone plan.

## 16. Open

- **The public name.** "Porchlight" is chosen (**Jeff**). It looked clean on GitHub and NuGet
  (npm is taken) on 2026-11-09. Re-check before the first public release.
- **When the repo goes public,** and where (`jeffcj` or an org).
- **The kids.** The Jibos and Fletcher's room stay on Hermes for now. When kids join Porchlight,
  the safeguards for minors in Anthropic's policy and in the provider's terms apply. See the
  Hometend report. For a self-hosted family install those are product choices, not a SaaS
  compliance programme.
