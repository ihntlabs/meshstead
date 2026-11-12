# Meshstead: product direction, hosting and module boundaries (design note)

> **Renamed 2026-11-12:** circle → org; group rooms → shared rooms; "group" is reserved for a planned nestable
> subdivision with flat membership. The text below keeps the old words.

Date: 2026-11-10. Owner: Jeff Johnson. Amends the main design (`2026-11-09-porchlight-design.md`)
§2 (non-goals), §5 (architecture) and the "API keys from config only" rule. Decisions marked
**Jeff** were made in conversation on 2026-11-10; the rest are *Claude's call*.

## 1. What changed and why

- **Jeff: the name is Meshstead** (formerly Porchlight). The repo directory keeps its old name.
- **Jeff: it is a general-purpose agent harness that replaces Hermes.** Developers are the first
  audience; Jeff's family is the first deployment. What sets it apart from single-owner harnesses
  like Hermes: several equal people, visibility for each audience on every record, and shared
  rooms where agents know when to keep quiet.
- **Jeff: a hosted (SaaS) offering may follow.** This reverses the main design's non-goal. The
  hosting model below keeps the core single-circle, so nothing else in that design changes.
- **Jeff: AGPL-3.0-only core; fleet and hosting tooling stays private.** Jeff keeps sole copyright
  until outside contributions arrive, then adds a CLA if dual licensing is still wanted.
  *Claude's call:* "-only" rather than "-or-later" keeps the choice of future versions with the
  copyright holder.

## 2. Hosting: one cell per circle

- **Jeff: one container (a "cell") per circle**, the same artifact for self-hosters and the hosted
  service. Each install still serves exactly one circle, so isolation between customers comes
  from the deployment, not from code. There is no tenant id in queries and no row-level security.
- **Hosted storage:** a shared Postgres server with one database per circle. Deleting a customer
  means dropping their database and volume, which settles most "delete my data" requests without
  crypto-shredding the event log. Deleting one person inside a circle is left to later.
- **Each cell runs Wolverine in Solo mode.** The turn claim under the stream lock (cleanup branch)
  keeps a cell correct if it ever runs on more than one node. Scaling one cell out would need
  `GlobalPartitioned` with a broker, plus a SignalR backplane.
- **Watch at fleet scale:** every cell's Wolverine polls its database for scheduled work. Tune the
  polling before hundreds of cells share one server. Cells can't scale to zero (scheduled turns,
  the durable inbox and live connections all expect a running process).

## 3. Model keys and usage

- **API keys move from configuration to the circle's database, encrypted** with ASP.NET Data
  Protection, keyed per cell and persisted in the data volume (already the case). Admins enter
  them in the admin page.
  - Configuration still works and wins, for self-hosters who prefer `.env`.
  - The key is never returned by the API after it's saved; the API only reports whether one is
    set and shows its last 4 characters.
- **Every turn records the tokens it used** on `TurnCompleted`/`TurnFailed`: provider, model, and
  input/output/cached tokens where the provider reports them. That supports both a usage view
  for self-hosters and billing for the hosted service.
- **The model gateway** is a hosted-only service in front of the providers. It holds platform keys,
  enforces quotas per circle and meters usage. Cells call it through the same OpenAI-compatible
  adapter they use for any provider, so cells need no special code for it. It is part of the
  private tooling.

## 4. Module boundaries inside a cell

**Jeff: a modular monolith, not microservices.** Wolverine makes a later split a routing change,
so the boundaries go in now and the processes stay one.

| Module (project) | Owns | Exposes |
|---|---|---|
| `Meshstead.Abstractions` | hook interfaces, `TurnContext`, tool, memory and channel contracts | the only package plugins reference |
| `Meshstead.Core` (identity and circles) | people, circles, invites, roles, visibility rule | `VisibilityPolicy`, snapshots |
| `Meshstead.Core` (rooms and conversation) | rooms, threads, messages, engagement, the single read path | messages and events |
| `Meshstead.Agent` (agent loop) | turns, prompt assembly, providers, compaction | `RunTurn` and turn events |
| `Meshstead.Tools` (new in M1b) | tool registry, execution requests, approvals | tool messages to and from the sandbox |
| `Meshstead.Memory` (M1c) | memory providers, banks per audience | recall and retain messages |
| `Meshstead.Web` | HTTP endpoints, the hub, the web app | — |

Rules:
- **A module reaches another only through Wolverine messages** (local queues today) or through
  `Abstractions` contracts. No module queries another module's documents.
  - *Claude's call:* rooms and conversation may keep sharing `Meshstead.Core` with identity for
    now, because visibility is used by both. The rule is enforced with a layout test like
    `LayoutTests`, not with a project split.
- **Turn on Wolverine's `MultipleHandlerBehavior.Separated`** and
  `MessageIdentity.IdAndDestination` when the second module handles the same message. That is
  the default in Wolverine 7.
- **Separate services from the start:**
  - **the tool sandbox**, a security boundary for self-hosters too (the main design's
    `porchlight-sandbox`, now `meshstead-sandbox`), reached by messages or a narrow API;
  - **the model gateway** (hosted only);
  - **the fleet control plane** (private): provisioning, hostname routing, staged upgrades,
    billing.

## 5. Consequences for M1b

- **M1b's first decision is the step-based turn.** A turn is split into message-driven steps
  (decide, call tool, tool result, awaiting approval, resume), with its state in the thread
  stream. No step holds a worker while it waits. This was finding 1 of the 2026-11-10 audit.
- `Meshstead.Tools` exists from M1b's first tool onward.
- Token usage is recorded from M1b's first provider call onward.
- **Plan tasks are marked Pi or Claude.** Pi gets UI, docs, mechanical work and test scaffolding;
  Claude gets Wolverine/Marten, concurrency and privacy. The first Pi task runs on both Flash-Next
  and the 27B, and the results are compared.

## 6. Left open

- The tagline. Candidates: "Where people and agents live together", "A shared home for people
  and their agents".
- Domain, GitHub org, NuGet and npm names, and a trademark search. These come before the first
  public commit.
- Deleting one person's data within a circle.
- Stable Wolverine message aliases (e.g. `[MessageIdentity]`), so a future namespace move can't strand queued or scheduled messages. A queued `Porchlight.Turns.RunTurn` at the rename upgrade would likely be dead-lettered; the README says to stop `core` with no turn running.
- Whether visibility should leave `Meshstead.Core` for its own project once a third module needs
  it.
