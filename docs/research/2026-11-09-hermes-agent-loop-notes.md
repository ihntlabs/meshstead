# Hermes Agent: agent loop, identity and extension boundary (research notes)

**Date:** 2026-11-09
**Subject:** Hermes Agent (Nous Research, MIT), live install at `~/.hermes/hermes-agent` on the Hermes VM. HEAD is `4fab8771cc` on branch `local/live-20261109`. The merge-base equals the `origin/main` tip `9d97823a9b`, so the branch is 10 commits ahead and 0 behind.
**Purpose:** Notes for a clean-room .NET rewrite. They are facts about how Hermes works, not a design.
**Method:** I read a `git archive` copy of the tree and nothing else; no code from it was run. VM git commands were read-only.

Paths are relative to the repo root unless noted. "Inference:" marks anything not read directly in code.

**Orientation**
- The repo has about 900k lines of Python, excluding tests.
- Every former god file is a facade plus `<stem>_<topic>.py` siblings.
- The quickest way into an area is its `AGENTS.md` and `website/docs/developer-guide/*.md`. Those docs drift from the code; drift is flagged below where found.

---

## 1. One turn, end to end

**Entry points**
- **CLI:** `cli.py::HermesCLI` builds `AIAgent(platform="cli")`.
- **Gateway:** about 25 platform plugins, `plugins/platforms/<name>/adapter.py`. The call path is:
  1. `gateway/platforms/base.py::handle_message`, which derives the session key and runs the busy guard;
  2. `gateway/run_inbound.py`;
  3. `gateway/run_turn_prepare.py`, which takes the turn lease, loads the transcript and builds the session-context prompt;
  4. a cached `AIAgent`.
- **TUI and web dashboard:** the `tui_gateway/` JSON-RPC server. The dashboard runs the real `hermes --tui` in a PTY.
- **Desktop:** the Electron app talks to the `hermes serve` backend, and its sessions are `Platform.LOCAL` (`gateway/session_local.py`).
- **api_server:** OpenAI-compatible `/v1/chat/completions`, `/v1/responses`, `/v1/runs` and `/api/sessions/{id}/chat`, served by `gateway/platforms/api_server*.py`. It builds one agent per request.
- **Also:** ACP, cron, and kanban workers (which make an RPC to the owning gateway).

**The loop**
- `AIAgent.run_conversation` takes a durable turn lease and calls `agent/conversation_loop.py::_run_conversation_turn`.
- That resets per-turn state, because agents are reused across turns, and calls `agent/turn_context.py::build_turn_context`. In order, build_turn_context:
  1. restores the primary model if last turn used a fallback, so fallback lasts one turn;
  2. appends the user message;
  3. restores or builds the system prompt;
  4. creates the DB row only after the prompt exists (#45499: an earlier row stored a NULL prompt and caused a cache miss);
  5. runs `pre_llm_call` hooks, whose context goes into the user message, and lets a plugin veto the call;
  6. runs turn-start compaction;
  7. prefetches external memory.
- Per-turn context is stored as an `api_content` sidecar on the user row and replayed byte-identically on later turns.

**System prompt** (`agent/system_prompt.py::build_system_prompt_parts`) has three tiers, in this order:
- **Stable:** SOUL.md (or `DEFAULT_AGENT_IDENTITY`), guidance blocks (tool use, parallel tools, `STEER_CHANNEL_NOTE`, model-specific), pinned skills and the coding brief.
- **Context:**
  - the caller's `system_message`;
  - one project file, first match wins: `.hermes.md`/`HERMES.md` → `AGENTS.md` → `CLAUDE.md` → `.cursorrules`. It is read from the CWD at startup and capped.
  - the workspace snapshot and the platform hint.
- **Volatile:**
  - the skills index;
  - frozen snapshots of `MEMORY.md` and `USER.md`;
  - the memory-provider block;
  - plugin prompt sections;
  - the profile line;
  - a date-only timestamp, byte-stable for the day (#96224).

Tool schemas go in `tools[]`, not the prompt. The gateway adds its own session-context block (§7).

**Doc drift:** the docs put skills in the stable tier; the code puts them in the volatile tier.

**Prompt freeze**
- The prompt is cached (`agent._cached_system_prompt`) and rebuilt only at a compaction boundary.
- Mid-session memory writes do not change it.
- Anything else that changes mid-session rides a user message or a tool result: surface switches (#104414), skills-index deltas, `/steer`, and subdirectory `AGENTS.md` hints.
- The root `AGENTS.md` invariant: "Per-conversation prompt caching is sacred".

**Iteration**
- The loop runs `while (api_call_count < max_iterations and budget.remaining > 0) or _budget_grace_call`.
- Each pass: prepare → assemble → preflight compaction gate → retry loop (`build_api_request` / `perform_api_call` / `check_api_response` / `handle_api_error`) → normalize → `run_tool_round` or `finish_text_response`.
- Each phase is its own `agent/turn_*.py` sibling, and they share a `_LoopState` dataclass.
- **Budget:**
  - `agent.max_turns` defaults to unlimited, because caps "caused silent mid-task truncation".
  - Subagents get 250 iterations; the docs say 500/50, which is stale.
  - Restarts are refunded.
  - When the budget runs out, the agent makes one summary call with no tools (`handle_max_iterations`).
- **Tool rounds** (`agent/tool_dispatch_helpers.py::_plan_tool_batch_segments`):
  - The batch splits into ordered parallel and sequential segments.
  - Read-only tools run in parallel, with up to 8 workers; path-scoped writers conflict on overlap.
  - Results are re-ordered to call order.
  - Duplicate calls are dropped, and the assistant row is persisted before any side effect.
- **Streaming:**
  - `agent/stream_delivery.py` fans out deltas.
  - A stateful `<think>` scrubber handles tags split across chunks (#17924).
  - Single-writer tokens fence out late chunks from retries (#65991).
  - `gateway/stream_consumer.py` progressively edits one platform message.

## 2. Long conversations

**Two compaction layers**
- **Gateway hygiene** (`gateway/run_turn_hygiene.py`): runs at 85% of the window, before the agent.
- **Agent compactor** (`agent/context_compressor.py`):
  - The nominal trigger is 50%, floored to 75% for windows under 512K, because at 50% "compaction re-fires every 1-2 turns".
  - The threshold is measured against window minus `max_tokens`.
  - It runs at turn start, before each API call, after tool results, and on overflow errors.

**How a compaction works**
1. **Prune without an LLM.** Old tool results become `[Old tool output cleared to save context space]`. Tool-call arguments are never rewritten.
2. **Protect and pick boundaries.** The first 3 messages are protected. The tail gets a token budget: 2.5% of the window, clamped to 10K–25K. The last user and last assistant messages always survive, and tool-call groups are never split.
3. **Summarize.**
   - The summary comes from the auxiliary "compression" model, with the main model as fallback.
   - Input is capped at 160K chars. The summary is capped at min(5% of the window, 10K tokens).
   - Each new summary iteratively updates the previous one.
   - Sections: Goal, Constraints, Completed Actions, Active State, Errors & Fixes, Key Decisions, Relevant Files, Critical Context.
   - If summarization fails, a deterministic summary is built from extracted paths, SHAs and errors.
4. **Assemble and rebuild.**
   - The summary is wrapped in "[CONTEXT COMPACTION — REFERENCE ONLY] … Respond ONLY to the latest user message".
   - Its role is chosen to keep strict alternation (#52160, #58753).
   - Orphan tool pairs are stripped and only the 3 newest images are kept.
   - The prompt and tools are rebuilt, and a lineage child session is created.

**Anti-thrash and micro-compaction**
- Two ineffective compactions trip a breaker. A persisted probation probe re-opens it later (#14694, #100185).
- Micro-compaction (a rolling fold each turn) is off by default and breaks the cache every turn.

**Anthropic prompt caching** (`agent/prompt_caching.py`)
- At most 4 breakpoints, all with one TTL.
- **Default layout:** stable-tier prefix, end of system prompt, and the last 2 cacheable messages.
- **Native api.anthropic.com layout:** prefix, `tools[-1]`, and the last 2 completed-transaction endpoints.
- Markers are request-local and stripped before re-applying (#90971).
- TTL is 5m by default; `auto` gives 1h for human-paced sessions.
- Proxy quirks: LiteLLM returns 400 on markers on `role:tool`; OpenRouter hangs on them.
- **Doc drift:** the docs still say "system_and_3".

`trajectory_compressor.py` is an offline tool for training data. The runtime never uses it.

## 3. Failure handling

**Classification.** `agent/error_classifier.py` turns every exception into `ClassifiedError(reason, retryable, should_compress, should_rotate_credential, should_fallback)`, with about 30 reasons. Plugins may override the result through `transform_api_error_classification`.

**Retry and fallback**
- **Retries:**
  - Retry-After wins, capped at 600 s.
  - Otherwise jittered exponential backoff, 2 s base and 60 s cap. 429s back off adaptively.
  - 3 API retries, then a visible wait-and-retry ladder of 5 cycles.
- **Fallback:**
  - Rate-limit and billing errors fall back immediately; transport errors after 2 retries.
  - There is no eager fallback while the credential pool can still rotate (#11314).
  - `try_activate_fallback` swaps model and client in place, rewrites the prompt's model identity, and gives the primary a cooldown of 60 s up to 4 h.
- **Credential pools** (`agent/credential_pool.py`): fill_first, round_robin, random or least_used, with cooldowns.
- **Overflow** (`turn_overflow.py`):
  - an output-cap error clamps `max_tokens`;
  - the window shrinks only when the provider states the real limit;
  - otherwise compress and retry, at most 3 times.
  - 413 progress is counted in bytes, not tokens (#88960).

**Specific cases**
- **Malformed tool calls** (`turn_tool_validation.py`):
  - names are fuzzy-repaired;
  - unknown names get an error result while the rest of the batch runs;
  - an all-invalid batch gets 3 strikes;
  - bad JSON is retried silently 3 times, then answered with error results;
  - args that don't close with `}` or `]` count as truncated and are refused (#91717).
- **Tool exceptions** become sanitized `tool_error` strings, at most 2048 chars.
- **Tool timeouts:** 420 s per batch. `delegate_task` is exempt, after children kept running as orphans: "332 timeouts, ~$4k of orchestrator turns in one run".
- **Empty responses:** salvage the partial stream → one nudge → retry (once if a call costs more than $0.25) → fall back → "(empty)".
- **Truncated output:** up to 4 continuation nudges, or tool-call re-runs with a boosted output cap.

**Guards that read like real-bug fixes**
- The output-cap boost never re-sends the same budget (#72770) and never exceeds the model limit (#79715).
- A stream that ends without `finish_reason` is treated as `length` (#32086).
- A local server refusing far below the window means a busy slot, so no compression (#114644).
- The summary prefix says "tools remain fully active", after models narrated for 7 turns following a compaction.
- `MEDIA:` directives are scrubbed from summaries; they triggered bogus attachment sends (#14665).
- A stranded fallback index blocked all future fallbacks (#20465).
- Dumping the tool catalog on a blank tool name caused an echo loop (#47967).
- A send-path rewrite once corrupted stored history (#80498).
- Runaway-repetition partials are replaced before replay (#112764).
- "Announced but not taken" actions get a nudge (#111761).
- A hung `check_fn` probe once blocked the first turn forever (#131145).
- A flapping probe keeps its last good value.
- Mutating the cached tool list caused duplicate names, which three providers reject with a 400 (#17335).

**Doc drift:** `agent/AGENTS.md` says "never a synthetic user message injected mid-loop". The loop does inject flagged synthetic user rows: nudges, continuations and the budget-summary request.

## 4. Tools, skills, MCP

**Tools**
- **Registration.** Each module calls `tools/registry.py::register(name, toolset, schema, handler, check_fn, requires_env, is_async, max_result_size_chars, override, …)` at import time. An AST scan finds those modules.
- **Schema.** An OpenAI function body, validated at registration because a bad schema "400s the whole turn far from the offending plugin".
- **Handler.** Returns a JSON string. Its kwargs are signature-inspected (#68318).
- **Toolsets.** `toolsets.py::TOOLSETS` has `includes` and `platforms`. `_HERMES_CORE_TOOLS` plus per-platform bundles.
- **How the tool list is resolved** (`model_tools.py`):
  1. enabled minus disabled, with disabled applied last (#17309);
  2. `check_fn` filter, cached 30 s. It answers "reachable or opted in", never "may this caller use it".
  3. Tool Search folds MCP and plugin tools into `tool_search`/`tool_describe`/`tool_call` when their listing exceeds 5% of context.
- **The pin.** The tool array is pinned per session (`tools/mcp_tool_agent.py`). Existing tools keep their schema bytes and slots, and new tools are appended. `/reload-mcp` is the escape hatch.
- **Dispatch order:** coerce → alias → `tool_request` middleware → `pre_tool_call` (block or rewrite) → approval → execution middleware → `post_tool_call` → `transform_tool_result`. Agent-level tools (`todo`, `memory`, `session_search`, `delegate_task`, `clarify`) are intercepted first (`agent/inline_tool_executors.py`).
- **Result limits.** 100K chars per result (50K for MCP) and 200K per turn. Overflow spills to a file with a preview. MCP and browser output is wrapped as untrusted.
- **Approvals** (`tools/approval.py`):
  - hardline patterns block even in yolo mode;
  - then allowlist → unattended mode → a human prompt (once/session/always/deny);
  - subagents auto-deny, since a prompt would deadlock.

**Skills**
- **SKILL.md format.** YAML frontmatter plus markdown. Fields: `name`, `description` (≤60 chars), `version`, `author`, `license`, `platforms`, `metadata.hermes.{tags, category, related_skills, requires_toolsets, fallback_for_toolsets, config}`, `required_environment_variables`, `deps`. Linked dirs: `references/`, `templates/`, `assets/`, `scripts/`.
- **Discovery order:** project dirs → `~/.hermes/skills` → external dirs. Bundled skills are copied in with origin hashes, so user edits survive updates.
- **Progressive disclosure.** The prompt carries only an index of `name: description` lines with "you MUST load it with skill_view". `skill_view(name[, file_path])` loads the body or one linked file. There is no pagination, because "models read page 1 and skip the rest".
- **Slash commands.** `/skill` injects a **user message** (`agent/skill_commands.py`).
- **Self-improvement.** The agent writes skills itself with `skill_manage`, which is atomic and rolls back. A background review fork proposes updates every N turns (`agent/background_review.py`). A curator archives stale agent-created skills and never deletes them.

**MCP client** (`tools/mcp_tool*.py`)
- One asyncio loop thread, with one long-lived task per server.
- Transports: stdio, Streamable HTTP and SSE. Config under `mcp_servers.<name>` (command/url, `timeout` 300 s, `tools.include|exclude`, `trust`, `sampling`, `lazy`).
- Tool names are `mcp__<server>__<tool>`, clamped to 64 chars. Built-in tools win collisions. Descriptions are injection-scanned.
- **Reconnects** park the server after a rapid-drop budget. The budget resets only after a proven session; before that fix, one server respawned 6,212 times in 63 h (#62212).
- After a reconnect, only `readOnlyHint` calls are replayed; others return `outcome_uncertain`.
- Connections are keyed by profile scope (#106005).

## 5. Sub-agents and background work

**`delegate_task`** (`tools/delegate_tool*.py`)
- Top-level calls go to the background. It falls back to a synchronous call when nothing can consume a later result: one-shot runs, stateless HTTP, kanban workers.
- Default depth 1 (flat) and concurrency 10; the docs say 2 and 3.
- **The child:**
  - is a fresh `AIAgent(platform="subagent")`, with no memory, no clarify, and its own 250-iteration budget;
  - gets the goal as its first user message;
  - gets toolsets intersected with the parent's, minus `delegate_task, clarify, memory, send_message, cronjob_manage`.
- **Synchronous results** come back as a JSON tool result. Summaries are capped at 24K chars, spill to file, and are labelled self-reports the parent must verify.
- **Background results** go to `process_registry.completion_queue`.
  - Each surface drains the queue **between turns** and injects `[ASYNC DELEGATION COMPLETE — id]` plus the original task as a new user turn. The model is told to end its turn and not poll.
  - Delivery is durable in SQLite and written exactly once per `delegation_id`, inside the writer transaction (`hermes_state_detached_results.py`).
- **Background shell processes** (`notify_on_complete`) report through the same queue.

**Kanban** (`hermes_cli/kanban_db*.py`)
- A SQLite (WAL) board with compare-and-swap claims.
- `dispatch_once` reclaims dead runs (pid plus start-time fingerprint) and claims cards under per-profile caps, with one slot reserved for review.
- It spawns a worker client with `HERMES_HOME` set to the assignee profile. The client runs no agent itself: it RPCs `kanban.run` to that profile's gateway and polls a receipt.
- Workers must end with `kanban_complete`, `kanban_block` or `kanban_request_review`.
- A respawn guard covers cooldowns, auth blockers, recent success, and an open PR comment (patch 0010).

## 6. Interrupts and concurrency

**A message that arrives mid-turn**
- `gateway/platforms/base.py` keeps an `asyncio.Event` per session key. Commands such as `/stop` and approvals bypass it.
- `gateway/run_busy.py` applies `busy_input_mode`, default `interrupt`, with `queue` and `steer` options:
  - `interrupt` aborts in-flight tools. It is demoted to queue while subagents or a compaction are running (#30170).
  - `queue` keeps a per-key FIFO of at most 32 messages.
  - `steer` adds a standalone user row after the latest tool result.
- **Inference:** a steer carries `user_id` only inside an origin JSON block, with no `[sender]` prefix. In a shared thread, member B can interrupt or steer member A's turn, and `STEER_CHANNEL_NOTE` grants a steer "the same authority as their original request".

**Locks**
- `gateway/turn_lease.py`: an in-process lease per session id.
- `agent/turn_facade_lease.py::DurableTurnLease`: a cross-process `state.db` row lease with a 300 s TTL, so Desktop, CLI and gateway never run one session at the same time.
- Run generations keep a displaced turn's finalizer from clearing a newer one.

**Agent cache.** 128 agents, 1 h idle TTL. The cache key includes model, credentials, toolsets, the memory provider's identity, and `user_id` (`run_agent_cache.py::_agent_config_signature`). A per-user rebuild in a shared thread trades "prompt-cache warmth for correct memory attribution".

**Multiplexing** (`gateway.multiplex_profiles`, on by default)
- One process serves every profile. Each profile has its own adapters, bot tokens, pairing store, `state.db`, memory provider and cron tick.
- Each event gets a frozen `RoutingIdentity` (`gateway/session_identity.py`). `_profile_runtime_scope(home)` binds contextvars for the home, secrets and terminal.
- `agent/secret_scope.py::get_secret` fails closed when no scope is bound.
- The cost: every off-turn path (eviction, ticks, callbacks, thread hops) must re-bind scope by hand. An unbound read is a "silent default-profile leak", and a family of lint rules polices this.
- Per-turn session variables (`HERMES_SESSION_USER_ID` and others) moved from env vars to contextvars (`gateway/session_context.py`).

## 7. Identity (the key section)

**Stated posture**
- `SECURITY.md` §2: "Hermes Agent is a single-tenant personal agent". §2.6: "all callers are equally trusted. Hermes Agent does not model per-caller capabilities inside a single adapter."
- `gateway/owner_identity.py`: "Hermes is single-user."

**Source object.** `gateway/session.py::SessionSource` carries `platform, chat_id, chat_name, chat_type (dm|group|channel|thread), user_id, user_name, thread_id, user_id_alt, is_bot, guild_id, role_authorized, profile, shared_session`. `SessionContext` adds `actor_user_*` because Telegram observe mode removes the sender from `source`.
- **Telegram** (`plugins/platforms/telegram/adapter.py::_build_message_event`): `user_id=str(user.id)`, `user_name=full_name`. In observe mode, `user_id=None`, the session is shared, and the text gets a `[name|id]` prefix.
- **Discord:** `user_id=str(author.id)`, `user_name=display_name`, and a role check from `DISCORD_ALLOWED_ROLES`.

**Authorization** (`gateway/authz_mixin.py::_principal_authorized`)
- Order: local authority → trusted inbound → chat grants → `{PLATFORM}_ALLOW_ALL_USERS` → roles → pairing store → `{PLATFORM}_ALLOWED_USERS` ∪ `GATEWAY_ALLOWED_USERS` → deny.
- The result is a **boolean**. Nothing maps a sender to a person, a role or a capability set.
- Only slash commands have a second access axis (`gateway/slash_access.py`).
- `approvals.approvers` defaults to `["*"]`: any admitted member can approve another member's dangerous command.

**Pairing** (`gateway/pairing.py`)
- An unauthorized DM gets an 8-character code with a 1 h TTL. Only a salted hash is stored, in a per-profile `platforms/pairing/{platform}-pending.json`.
- Limits: rate limit and lockout after 5 failures.
- `hermes pairing approve` writes `{user_id: {user_name, approved_at}}` and mirrors it into the allowlist.
- Approval grants access only. There is no person record, and nothing links someone's Telegram id to their Discord id.

**Session keys** (`build_session_key`): `<ns>:<platform>:<chat_type>:<chat_id>[:<thread>][:<user>]`.
- DMs are keyed per chat.
- Groups are per user when `group_sessions_per_user` is set (true by default and in the live config).
- Threads are **shared** unless `thread_sessions_per_user` is set.
- `gateway.profile_routes` can send a `user_id` to a profile (`gateway/profile_routing.py`). This is the only person-to-profile link.

**What the LLM is told.** `build_session_context_prompt`, pinned per session (`run_turn_prepare.py` ~L765), contains:
- `## Current Session Context`, with a note that names are untrusted labels;
- `**Source:** Telegram ("DM with Alice")`;
- in per-user sessions, `**User:** "<user_name>"`;
- in shared sessions, `**Session type:** Multi-user … messages are prefixed with [sender name]`, with a per-message `[name] text` prefix (`run_inbound.py::_prefix_inbound_sender_context`). The prefix appears only when the session is shared and a name exists.
- `privacy.redact_pii` hashes ids.

The model never gets a stable person identity, only a display name. Built-in memory addresses "the user" in the singular (`USER PROFILE (who the user is)`).

**Where identity is absent or dropped**
1. **Desktop:**
   - `gateway/session_local_recovery.py::local_source` sets `user_id = uid:<n>` (the OS uid) with no name.
   - `run_turn_prepare.py` L765: `context_prompt = "" if source.platform == Platform.LOCAL`. No context block at all.
   - The description is the constant "CLI terminal".
2. **Web UI/dashboard:** `tui_gateway/session_transports.py::_transport_auth_user_id` maps every login to `host_owner_subject()`, and returns `None` for the legacy token, stdio and the PTY. `owner_identity.principal_subject` collapses all logins into "the owner": "shared access, not shared identity".
3. **api_server:**
   - `gateway/session_api.py` L185 hard-codes `user_id='api'`.
   - `_create_agent` passes no user, and there is no context prompt.
   - Auth is one shared `API_SERVER_KEY`. The OpenAI `user` field is ignored.
   - A body `author` ("It only labels memory") exists only on `/api/sessions/{id}/chat` and `/v1/runs`.
4. **CLI/TUI:** no `user_id`, or the owner subject.
5. **Steer and queued messages:** the user appears only inside origin JSON.
6. **Plugins:**
   - `pre_llm_call` gets `sender_id=agent._user_id`.
   - Prompt-section session info (`agent/system_prompt.py::_plugin_session_info`) has session, model, provider, platform, profile, cwd and client, but **no user**.

**Profiles are personas, not people**
- A profile is an agent instance with its own config, `.env`, SOUL.md, `state.db`, memory, skills, cron and bot tokens. The user guide: "memory is treated as part of the agent's identity, like SOUL.md".
- The live install has 7 profiles (atlas, casey, dana, jibo, jibo-fletcher, morgan, scout), each with a SOUL.md. Several are dev-team agents.
- The human owner is singular per OS user.

**Memory scoping**
- **Built-in memory:** `memories/{MEMORY.md, USER.md}`, **one per profile**, shared by every sender on every channel, frozen at session start.
- **`session_search`:** spans the profile's whole `state.db` across users. `sessions.user_id` exists but is never used as a filter.
- **Provider API:** `_memory_provider_init_kwargs` passes `user_id, user_name, chat_*, gateway_session_key, agent_identity` at init. `on_turn_start(author_id, …)` and `sync_turn(turn_author=…)` are offered per turn. `prefetch()` gets only `session_id`.
- **Hindsight** (VM copy, `~/.hermes/plugins/hindsight` v1.2.4; copies also installed per profile):
  - The bank is `bank_id` (default `"hermes"`) from the profile's scoped config. An optional `bank_id_template` takes `{profile} {workspace} {project} {platform} {user} {session}` (`settings.py::_resolve_bank_id_template`).
  - `initialize()` freezes `user_id/chat_*` into retain metadata.
  - `sync_turn(user_content, assistant_content, *, session_id)` does not accept `turn_author`, and the speaker label is a static "User".
  - So memory is per profile unless the template uses `{user}`. I did not read the live `.env`, so the configured template is unknown.

## 8. Scheduling (cron)

**Storage** (per profile, `<HERMES_HOME>/cron/`)
- Files: `jobs.json` (atomic write plus flock), `executions.db`, `deliveries.db`, and `output/<job>/<ts>.md` (newest 50 kept).
- Key job fields:
  - definition: `id`, `name`, `prompt`, `skills`, `script`, `no_agent`, `monitor_script|monitor_url` with `monitor_state{last_output_hash}`, `context_from`;
  - schedule: `schedule{kind: once|interval|cron, …}`, `repeat`;
  - state: `enabled`, `state`, `next_run_at`, `last_status`, `failure_streak`;
  - delivery: `deliver`, `origin{platform, chat_id, thread_id, user_id}`, `failure_deliver`;
  - optional: `enabled_toolsets`, `workdir`, `timezone`, `grace_minutes`, `catch_up`.
- api_server jobs have no origin (#69304).

**Ticking**
- A supervised 60 s gateway thread ticks each profile under its scope (`cron/scheduler_thread.py`, #111010).
- Each tick takes a non-blocking `.tick.lock` and advances `next_run_at` **before** dispatch (at-most-once).
- Each job is claimed with a compare-and-set `fire_claim` (300 s TTL plus heartbeat).
- Missed runs: inside the grace window (half the period, clamped to 2 min–2 h) the job fires late. Past it, missed runs collapse into one catch-up run.

**Running a job**
- Each run gets a fresh session and `AIAgent(platform="cron", load_soul_identity=True, skip_memory=False)`. The docs say True; the code says False.
- `cronjob`, `messaging` and `clarify` are always disabled.
- A 600 s inactivity watchdog applies.
- A hint is prepended: don't use send_message, how to use `[SILENT]`, and the run time.

**Script-first jobs**
- Scripts must live under `HERMES_HOME/scripts/`.
- A final stdout line of `{"wakeAgent": false}` skips the model, and empty stdout is a silent skip.
- Otherwise stdout feeds the prompt as `## Script Output`. A failed script adds `## Script Error` and the agent still runs.
- `no_agent` jobs deliver stdout verbatim.
- The monitor gate (`cron/monitor.py`) SHA-256-hashes the output: unchanged is a silent `no_change`; changed injects a diff of at most 4 KB.

**The hourly-gate pattern is local usage, not a core feature**
- Live jobs on `0 * * * *` set `monitor_script` to `~/.hermes/scripts/eastern_triage_slot.py` or `eastern_brief_day.py`.
- The script prints a slot token that changes only when a local Eastern slot is crossed (DST-safe).
- So the monitor gate wakes the agent once per slot. It stands in for missing timezone-aware schedules.

**Delivery**
- Output is saved first, then queued in `deliveries.db` or sent directly through the adapter. It never goes into a conversation.
- Targets: `local`, `origin` (falling back to the home channel), `platform`, `platform:chat_id[:thread]`, `all`, `bot-chat[:profile]`, `room:<id>`.
- **`[SILENT]`** (`gateway/response_filters.py::is_autonomous_silence_response`):
  - delivery is suppressed when the trimmed, case-insensitive text, or its first or last line, exactly equals a marker (`[SILENT]`, `SILENT`, `NO_REPLY`, CJK variants), or starts with a bracketed marker;
  - a marker mid-sentence is still delivered (#51438);
  - only successful runs can be silent.
- `[CRON_FAILURE]` as the first line marks the run failed.

## 9. The extension boundary

**What the plugin API exposes**
- **Manifest:** `plugin.yaml` with `name, kind, provides_tools, provides_hooks, requires_env, config_schema`, plus a `register(ctx)` function.
- **`PluginContext`** (`hermes_cli/plugins_context*.py`) offers:
  - `register_tool`, `register_hook`;
  - `register_middleware` (`llm_request|llm_execution|tool_request|tool_execution`);
  - `register_system_prompt_section` (frozen per session, bounded);
  - `register_command` / `register_cli_command`, `register_platform`;
  - provider registrations (memory, context engine, delegation, media, web search, browser, terminal, secret source);
  - `register_redaction_patterns`, `post_message` / `inject_message`, `spawn_task`, `llm`, `get_config` / `set_config`, `subscribe` / `emit`, `dispatch_tool`, `call_mcp`.
- **Hooks:** about 50 in `VALID_HOOKS` (`hermes_cli/plugins.py`). These cover pre/post tool and LLM calls, `transform_tool_result`, `transform_llm_output`, stream observers, API request and error, error classification, session lifecycle, `pre_gateway_dispatch` (skip or rewrite before auth), approvals, kanban, compaction, `pre_command` and `gateway_platform_event`.
- **Compatibility:** payloads are additive and signature-inspected; `ctx` methods are never removed.
- **Imports:** allowed imports are listed in `hermes_cli/data/plugin_api.json`, and `scripts/boundary_lint.py` fails CI on new core↔plugin crossings.
- **Isolation:** `plugins.isolation: host` runs plugins out of process. The only things that cannot cross are the methods in `HOST_UNSUPPORTED_CTX_METHODS`.

**What it cannot do (observed)**
- see the current speaker's identity in prompt sections;
- change the frozen prompt mid-session;
- make a channel's toolset exact;
- route one message through a hardened delivery path;
- make a redaction mandatory on inbound and persisted text;
- keep per-turn state keyed by turn id;
- fix bundled adapters (Telegram and Teams are in-tree plugins) without editing upstream files.

**Local delta**
- `git status` is clean. The branch is `origin/main` plus 10 commits.
- `~/.hermes/patchset/manifest.json` says: "We do not upstream to Hermes. These patches are the permanent local delta". `~/.hermes/scripts/hermes-patchset.py` handles status, apply and test after each fetch.
- Diffstat: 29 files, +2022/−24, mostly tests.

| # | Files | What and why | What it says about the API |
|---|---|---|---|
| 0001 | `hermes_cli/gateway_session_store.py` | An inherited `HERMES_SESSION_SOURCE` from kanban/cron shells failed `session.create`'s closed Literal (4001). Normalize it. | Context in env vars leaks across processes. |
| 0002 | `plugins/platforms/telegram/adapter.py` | Monkeypatch `send`/`send_draft` at import to log content fingerprints, to attribute duplicate deliveries. | No outbound-delivery observer. |
| 0003 | `providers/base.py`, `models_catalog_static.py`, `tools/tts_tool_providers.py` | Gzip-safe `/models` probe (it was silently empty); current Kimi ids (unknown ids "silently answer from K2.8 Preview"); ElevenLabs `voice_settings`. | Vendor drift lives in core. |
| 0004–5 | `model_tools.py::_execute_tool`, `agent/tool_executor.py` | Forward `tool_call_id`/`turn_id` to plugin handlers and the `tool.started` event, "so a handler can bind side effects to one invocation". | Tools lacked invocation identity. |
| 0006, 0008 | `plugins/platforms/teams/adapter.py` | Persist sent activity ids so thread replies pass `require_mention`; keep conversation ids opaque (parsing `;messageid=` misrouted replies). | Adapter fixes in upstream files. |
| 0007 | `agent/redact.py`, `gateway/plugin_messages.py` | Hard-coded Atlas export-URL redaction, applied even when redaction is off. `post()` special-cases `plugin_id == 'atlas-export'` into a no-retry, no-truncation, no-error-echo send. | Sensitive delivery and mandatory redaction were added to core by plugin name. The plugin also reads `ctx._manager.home_path` (private). |
| 0009 | `hermes_cli/tools_config.py::_get_platform_tools` | Teams: "an explicit list is an exact capability selection, not permission to append globally enabled plugins, MCP servers…". | Per-channel capability limits are not enforced by core. |
| 0010 | `hermes_cli/kanban_db_dispatch.py::check_respawn_guard` | Only the PR comment's author trips the guard; a reviewer card had been frozen for 24 h. | Multi-agent workflow logic lives in core. |

**Earlier local work, not in today's delta**
- api_server session toolset allowlists made execution-authoritative (`gateway/platforms/api_server_session_toolsets.py`, branches `fix/t_f3956161-*`, `fix/t_09f45838-*`);
- kanban delivery receipts (parked);
- destructive-git detection (`tools/approval_detection.py`);
- continuation delivery (`tui_gateway/session_notifications.py`).

Inference: these were dropped or deferred at the 11-09 rebase. Most of them are, again, per-surface capability scoping.

**Atlas profile plugins** (`~/.hermes/profiles/atlas/plugins/`) work inside the API:
- `atlas-tools`: 12 tools plus a prompt section.
- `atlas-export`.
- `atlas-data-guard`: blocks a CRM figure unless `atlas_db_query` ran this turn.
  - Mechanism: `post_tool_call` sets a flag in a module-global set keyed by session id; `transform_llm_output` replaces an unqueried reply with a refusal.
  - Docstring: "Instructions in a skill she never loads, and in a system prompt she skims, did not stop it. This does."
  - The turn boundary is inferred from the output hook, because there is no per-turn state API.

## 10. Lessons for a rewrite (prioritized)

**Keep**
1. **A byte-stable system prompt and tool array per session, with compaction as the only cache break.** Mid-session changes ride user rows or tool results. This is the biggest cost lesson.
2. **SKILL.md with progressive disclosure:** index in the prompt, `skill_view` on demand, linked files, no pagination, agent-authored skills, and a curator that archives and never deletes.
3. **A small error-decision record** (retry / compress / rotate / fallback), fallback scoped to one turn, credential pools with cooldowns, and overflow handling that trusts only provider-stated limits.
4. **Exactly-once durable delivery of detached results,** injected between turns as a user row that restates the original task.
5. **The cron shape:** script-first jobs, the wake and hash gates, advance-before-dispatch, delivery outside the conversation, and strict `[SILENT]` matching.
6. **Fail-safe tool handling:** validate schemas at registration, refuse truncated args, replay only read-only calls, spill large results, mark output untrusted, and treat subagent summaries as unverified.

**Avoid**
1. **Process-global and env-var context, patched over with contextvars and lint rules.** Multiplexing profiles in one process turned every off-turn path into a possible cross-profile leak (patch 0001 is one symptom).
2. **Turn deadlines with no notion of who owns the work.** Orphaned children cost real money, and a long tail of exemptions followed.
3. **Overlapping layers:** five compaction paths, three cron locks plus claims, two turn leases, and docs that disagree with the code on defaults.
4. **Platform adapters in the core tree,** where local fixes are edits to upstream files.

**What makes a clean multi-user core hard**
1. **No person entity.** Identity is `(platform, user_id, display name)`, authorization is a boolean, pairing binds to no person, and accounts aren't linked across platforms. Profiles are personas.
2. **Local and API surfaces erase identity:** the OS uid with no context block (Desktop), "the owner" (dashboard), `user_id='api'` (api_server). Every surface has to authenticate a person and carry them into the turn.
3. **Memory is per profile and talks about a singular "user".** `session_search` spans all users. Hindsight freezes the speaker at init and ignores the per-turn author. Scope (person, household, persona) has to be a core argument on every memory read and write.
4. **Shared threads mix speakers.** One member can interrupt or steer another's turn with "the same authority", any member can approve another's dangerous command, and the agent cache trades caching against attribution. Turn ownership and per-speaker authority need explicit rules.
5. **Per-channel and per-audience capability scoping was the most common reason for local core patches** (0009, the api_server allowlists, 0007, the data guard). The extension API needs, at minimum:
   - exact per-surface toolsets;
   - per-turn state keyed by `turn_id`/`tool_call_id`;
   - a sensitive-output delivery class;
   - mandatory inbound and persisted redaction;
   - outbound delivery observers;
   - the speaker's identity in every hook and prompt-section context.
