# Hermes Parity, Codebase Audit, and 2026 Harness North Star

**Date:** 2026-12-03
**Audited commit:** `83357f9c` (Deploy 59, PR #277)
**Related docs:** [Roadmap](../roadmap.md) · [Hermes loop notes (2026-11-09)](2026-11-09-hermes-agent-loop-notes.md) · [Industry agent security practices (2026-11-16)](2026-11-16-industry-agent-security-practices.md)

## Executive Summary

Meshstead's multi-user core (`Meshstead.Core` + `Meshstead.Agent` on Marten and Wolverine) is a genuine architectural moat and aligns closely with 2026 decoupled agent-harness patterns. However, bespoke security and isolation plumbing expanded until it dominated both the codebase and the user experience, creating a "security tax multiplier" where every everyday Hermes capability required multiple PRs of wire protocol extensions, host proxies, microVM plumbing, and Settings/Admin UI. Meanwhile, requiring x86_64 Linux + `/dev/kvm` + `sudo deploy/setup.sh` + a 15-minute image build shut out home hobbyists and developers on Windows/WSL, Mac (Apple Silicon), ARM, and non-KVM VPSes.

This document records the codebase audit, Hermes feature parity comparison, 2026 harness industry research synthesis, friction points, and the north-star architecture behind the reset in [docs/roadmap.md](../roadmap.md).

---

## 1. Codebase Complexity Audit (`83357f9c`)

Meshstead contains roughly **90k LOC of production code** (71.6k C# across 16 projects + 18.5k Vue/TS) alongside **~116.5k LOC of tests** and **47 `deploy/` files**:

| Subsystem | Projects / Folders | Files | LOC | Notes |
|---|---|---:|---:|---|
| **Agent Loop & Learning** | `Meshstead.Agent` | 78 | 9,927 | Turn loop, compaction, fallback chain, `MemoryLearner`, `SkillReviewer`, jobs. |
| **Core Domain** | `Meshstead.Core` | 111 | 9,298 | Orgs, people, rooms, threads, memories, skills, jobs, delivery. |
| **MicroVM + Guest + Sandbox Infra** | `Sandbox`, `Sandbox.MicroVm`, `Sandbox.Abstractions`, `SandboxProtocol`, `GuestAgent`, `GuestProtocol` | 92 | **12,212** | Cloud Hypervisor orchestrator, vsock RPC (`GuestWire` v2), `SandboxProtocol` v9, rootfs builder, sleep/quarantine, nested `crun`. |
| **Tools — Security & Transport Plumbing** | `Tools/Sandbox`, `Egress`, `Git`, `Connections`, `Network`, `Secrets`, `Outputs` | 65 | **10,228** | **56% of `Meshstead.Tools` (18,154 LOC)** is egress relaying, Git Smart-HTTP brokering, `SecretBox`/injection, and regex command checks. |
| **Tools — Agent Capabilities & Plugins** | `Tools/{Mcp,BuiltIn,Jobs,Lists,Search,Memories,Artifacts,Skills}` + GitHub/HA plugins | ~56 | ~8,800 | ~24 built-in tools + Home Assistant plugin + dynamic MCP tools. |
| **Web Backend & SPA** | `Meshstead.Web` (17,512 LOC) + `web/src` (18,528 LOC) | — | 36,040 | `Web/Admin` (3,533), `Lifecycle` (2,016), `Auth` (1,285), `Preview` (876), `Connections`/`Secrets`/`Egress` (846). **20 Settings/Admin pages** (`web/src/app/settingsNav.ts`: 10 personal + 10 admin) orbiting 1 Chat page. |
| **Tests** | `Web.Tests` (74.6k), `Core.Tests` (22.8k), `Sandbox.MicroVm.Tests` (10.4k), `Sandbox.Tests` (6.3k), `Shared` (2.4k) | 455 | ~116,539 | Heavy verification investment, including 16.7k LOC dedicated to sandbox/microVM mechanics. |
| **Deploy & Docs** | `deploy/` (47 files), `README.md`, `docs/*.md` | — | — | `README.md` is **1,381 lines / 119 KB**, including a stale *"The container backend (frozen)"* section for a backend deleted in PR #250. |

**Recent trajectory:** Cleanup Phases 1–2 (PRs #250–#258, Dec 1) rightly removed MAC tag rules, workspace/outside taint, URL provenance hoops, and the legacy rootless-Podman container backend. Immediately afterward (PRs #268–#277), security-plumbing growth resumed in a new form: 3-tier egress allowlist → Sealed Secrets + per-command env injection (`SandboxProtocol` v9) → one-shot Firecracker-isolated `stdio` MCP runner → MCP egress/plain-env fixes → SSH/non-443 egress + chat network proposals + ephemeral SSH keys.

---

## 2. Feature Parity Matrix: Hermes Agent vs. Meshstead

Grounded in [2026-11-09-hermes-agent-loop-notes.md](2026-11-09-hermes-agent-loop-notes.md), current Hermes Agent capabilities, and Meshstead's implementation (`ToolsServices.cs`, `DecideNextHandler.cs`, `PromptBuilder.cs`, `ApprovalAuthority.cs`, `McpStdioClient.cs`, `BackendSelection.cs`):

| Pillar | Hermes Agent | Meshstead (`83357f9c`) | Assessment |
|---|---|---|---|
| **Multi-user identity, rooms & shared threads** | Explicitly single-tenant (`all callers equally trusted`); profiles are personas; `approvers: ["*"]`; any member can steer/interrupt another's turn; memory & search span users. | First-class Org → People → Private/Shared Rooms → Multi-Agent listening (`stay_quiet`), scoped `ApprovalAuthority`, per-agent room workspaces. | **Meshstead far ahead** *(core moat)* |
| **Agent loop, caching & compaction** | Byte-stable 3-tier prompt + **explicit Anthropic 4-breakpoint caching**, unlimited default steps, parallel read-only tool batches, **zero-LLM old-tool pruning** before compaction, fuzzy tool repair, mid-turn `/steer`/queue/interrupt. | Durable Wolverine/Marten crash-safe turns, byte-stable head + tail, 75% auto-compaction, provider fallback chain + cooldowns, ChatGPT encrypted reasoning replay. **Missing:** native Anthropic caching breakpoints, tool-output pruning, mid-turn steering, **60-step cap** (`RunTurn.DefaultMaxSteps`). | **Partial** *(strong durability, missing harness ergonomics)* |
| **LLM Providers** | 18+ providers (native Anthropic, OpenAI, OpenRouter, Nous Portal, local, credential pools). | `openai-compatible`, `chatgpt-account`, `echo` (`OpenAiCompatibleClientFactory.cs`). **No native Anthropic API** (leaves prompt-cache breakpoints & native thinking unused). | **Gap** |
| **Workspace & coding tools** | `terminal`, persistent background `process` (`notify_on_complete`), `read_file`, `write_file`, **`patch` (targeted edit)**, **`search_files`**, checkpoints + `/rollback`, **6 backends** (local, SSH, Docker, Daytona, Modal, Vercel). | `terminal`, `execute_code`, `read_file`, `write_file`, `list_files`, `share_file`, **`workspace_preview`** (live isolated-origin web preview), auto checkpoints + undo/redo UI. **Missing:** `edit_file`/`patch`, `grep`/`search_files`, persistent background `process`, **any non-KVM/non-x86_64 backend**. | **Split** *(preview & undo ahead; daily coding tools & portability lag)* |
| **Memory & context** | `MEMORY.md` + `USER.md`, global `session_search`, auto-loads `AGENTS.md`/`CLAUDE.md`, inline `@file/@git/@url` refs, pluggable graph providers (Honcho/Hindsight). | Scoped `memory_save/search/forget`, **automatic `MemoryLearner` + People Cards** + embeddings, room-scoped `session_search`. **Missing:** workspace `AGENTS.md` discovery, inline `@` refs, pluggable external memory provider. | **Ahead on scoping/learning; behind on workspace UX** |
| **Skills** | `SKILL.md` (`agentskills.io`), progressive disclosure, linked files, `skill_manage`, `/skill` slash commands, background review fork, bundled catalog + hub. | Progressive disclosure index, `skill_view` + `skill_manage`, versioned Marten store, room/agent/bundled precedence, **automatic `SkillReviewer`**. **Missing:** `/skill` slash command, `agentskills.io` pack import/export. | **Parity** |
| **Subagents & orchestration** | `delegate_task` (async background children, 250 steps, concurrency 10, durable completion queue) + Kanban board. | Multi-agent rooms for human-visible collaboration; **no `delegate_task` subagents**. | **Major gap** |
| **MCP** | Persistent long-lived processes (`stdio`, HTTP, SSE), reconnect circuit breaker, **tool-search folding** (>5% context). | Streamable HTTP MCP + Registry browser + agent MCP setup tools are strong. **Broken:** `stdio` MCP cold-starts and kills a subprocess **per `tools/call`** in a separate `m-{org}-{slug}` VM (`McpStdioClient.cs`), breaking stateful MCPs like Playwright; no OAuth 2.1 or `tool_search` folding. | **High friction** |
| **Browser & Multimodal** | Persistent Chromium CDP (`browser_exec` + `browser_vault`), vision input, `image_generate`, TTS/STT. | Outbound image viewing (`share_file`), **no inbound user image/file uploads for vision**, broken Playwright MCP, no TTS/STT/image gen. | **Major gap** |
| **Scheduling & proactive delivery** | Script-first cron, SHA-256 monitor gate, `[SILENT]`, deliver to any channel/room. | Gated `job_check` (skips LLM when unchanged), Web Push PWA + Telegram delivery, org pause, per-job secrets, job yolo. **Missing:** shared-room jobs, mail/event arrival triggers, "deny and carry on" overnight option. | **Near parity** |
| **Channels & surfaces** | 25+ adapters (Telegram, Slack, Discord, WhatsApp, Teams, Email, HA), CLI/TUI, Desktop, OpenAI `/v1/*` API. | Polished Web SPA + Telegram (topics, streaming drafts, per-agent bots) + Home Assistant plugin. **Missing:** Slack/Discord/Teams/Email, OpenAI `/v1/*` API, CLI. | **Focused MVP** |

---

## 3. Latest 2026 Agent Harness Industry Research

Four consensus lessons crystallized across Anthropic, OpenAI, Manus, and academic harness research in 2026:

1. **Decouple the Session, the Harness, and the Hands** *(Anthropic, "Scaling Managed Agents: Decoupling the Brain from the Hands", April 2026)*
   - Virtualize the stack into three stable interfaces: an append-only **Session log** outside the context window, a stateless **Harness loop**, and lazily provisioned **Sandbox hands** with credentials kept outside the sandbox.
   - **Validation for Meshstead:** Marten event store (Session) + Wolverine turn handlers (Harness) + external `ISandboxClient` / `ISandboxRunner` (Hands) already matches this blueprint. Protect and build on this core.
2. **The Bitter Lesson Hit Agent Harnesses** (*Freehand*, Anthropic/Pi "delete code" movement, 2026)
   - Harnesses decay fast when built around workarounds for older models or heavy workflow/policy state machines. As models improve, restrictive scaffolding turns into dead weight that actively fights frontier models.
   - High-performing harnesses give capable models **minimal, composable primitives** (shell, targeted file edit/search, memory/skills, subagent delegation, budget visibility) and decide less.
3. **Structural Containment Beats Policy Hoops** *(Willison's Lethal Trifecta, Meta's Rule of Two, OWASP LLM01/LLM06, Anthropic/Cursor 2026 — consistent with [2026-11-16-industry-agent-security-practices.md](2026-11-16-industry-agent-security-practices.md))*
   - Prompt injection remains unsolved; regex command policers and approval cards are **conveniences, not security boundaries**, and excessive prompts induce blind-approval fatigue.
   - Real multi-user safety comes from **three structural walls**:
     1. **Identity & Scope Wall (`core`):** per-person authentication, scoped rooms/memories/`session_search`, scoped personal approvals.
     2. **Execution Isolation Wall (`sandbox`):** agents never run on the host or reach Postgres, LLM API keys, or `core` data.
     3. **Credential Custody Wall (`core`):** platform secrets and other people's credentials stay out of shared workspaces.
   - Everything beyond those three walls has sharply diminishing returns and high UX/maintenance cost.
4. **Context Engineering > Scaffolding**
   - The highest-leverage harness wins come from **explicit prompt-cache breakpoints** (native Anthropic), **zero-LLM old-tool-output pruning** before summarization, **progressive disclosure for large MCP catalogs (`tool_search`)**, and **isolated subagent delegation (`delegate_task`)** so exploration doesn't bloat the parent context.

---

## 4. Where Meshstead Is Better vs. The 6 Friction Points

### Genuine Moats to Protect
- **True multi-user identity & scoping:** Person entities, private vs. shared rooms, scoped memory/`session_search`, and `ApprovalAuthority`. Single-tenant harnesses like Hermes cannot retrofit this cleanly.
- **Event-sourced durable turns (Marten + Wolverine):** Crash recovery, idempotent tool claims, clean auditability, and a clean foundation for async subagents (`delegate_task`).
- **Automatic background learning (`MemoryLearner` + People Cards) & `SkillReviewer`:** Zero-ceremony personal and room learning.
- **Per-turn workspace checkpoints + isolated-origin live web preview + Telegram UX.**

### Six Points of Friction to Solve
1. **The "Uncanny Valley" of Adoption:**
   - *Too heavy for solo/hobbyist devs:* Requires x86_64 Linux + `/dev/kvm` + `sudo deploy/setup.sh` + 15-minute image build + HTTPS + preview domain. On Windows/WSL, Mac (Apple Silicon), ARM, or standard non-KVM VPSes, `BackendSelection` falls back to `NoBackendRunner` and disables all workspace tools.
   - *Missing enterprise table stakes:* Companies expect **OIDC/SSO** (Entra/Okta/Google), **Slack/Teams**, **MCP OAuth 2.1**, and portable container/cloud sandboxes — not bespoke microVM host setup scripts.
2. **Broken `stdio` MCP Semantics (`McpStdioClient.cs`):**
   - Every `tools/call` launches a fresh subprocess inside a separate `m-{org}-{slug}` microVM, runs `initialize` → `tools/call`, and kills the process in `finally`. Stateful MCP servers — including **Playwright Browser** in Meshstead's own catalog — lose state on every call, suffer cold-start latency, and cannot see `/workspace` files.
3. **Undifferentiated Infrastructure Ownership:**
   - Maintaining a bespoke Cloud Hypervisor VMM (`Meshstead.Sandbox.MicroVm`), custom vsock guest agent (`Meshstead.GuestAgent`), custom rootfs/kernel pinning (`deploy/vm/*`), custom CLI wrappers (`deploy/workspace/*`), a 2,073-LOC Git Smart-HTTP broker, and a 2,143-LOC TCP egress relay consumes over half the tools/infra surface area (`SandboxProtocol` v9).
4. **20-Page Firewall UX (`web/src/app/settingsNav.ts`):**
   - Ten personal settings pages + ten admin pages make Meshstead feel like configuring a security appliance rather than running an AI team.
5. **Brittle, Low-Security Regex Policing (`DangerousCommands.cs`):**
   - 14 complex regex rules (including `gh api graphql` and flag clusters) that the code itself concedes are *"a guard against a mistake, not a wall"*. Keep catastrophic floors; stop growing a fragile CLI parser.
6. **Stale Documentation & First-Boot Ceremony:**
   - 1,381-line `README.md` with deleted container backend instructions, plus mandatory `setup.sh` / `.env` / `keys.sh` / UID `10002` host setup.

---

## 5. North-Star Architecture: Two-Tier Sandbox & 60-Second Self-Hosting

`BackendSelection` currently only allows `BackendKind { MicroVm, None }`, turning off workspaces completely on Windows/WSL, Mac, ARM, and non-KVM VPSes. Reviving the old 8-step rootless-Podman host-user setup (deleted in PR #250) would re-introduce the exact operational friction we want to eliminate.

Instead, `deploy/compose.yaml` **already isolates `sandbox` in its own multi-arch container** (no Postgres password, no LLM keys, no `.env`, no host mounts) and `deploy/sandbox-runtime.Dockerfile` is already multi-arch (`amd64` + `arm64`). Behind `ISandboxRunner`, Meshstead needs two clean tiers:

1. **Tier 1 — In-Sandbox Container Runner *(Default when no `/dev/kvm` — 60-second hobbyist tier)*:**
   - The `sandbox` container *is* the sandbox (no Docker socket mount, no Podman, no systemd, no `/dev/kvm`, no UID `10002` host setup).
   - Workspaces live in persistent directories (`/workspaces/<key>`) on a standard Docker named volume; checkpoints use instant hardlink snapshots (`cp -al`); preview tunnels connect to loopback inside `sandbox`.
   - ~300–400 LOC implementing `ISandboxRunner`. Works identically on **Windows/WSL2, Docker Desktop, Mac Apple Silicon, Raspberry Pi, Synology, Unraid, and \$5 VPSes**.
   - Labeled clearly in UI as **`Isolation: Container (Personal / Trusted Team — add /dev/kvm for per-workspace MicroVMs)`** — strictly safer than host-running Hermes or OpenClaw while isolating host OS, database, API keys, and per-user `core` scopes.
2. **Tier 2 — Cloud Hypervisor MicroVM Runner *(Auto/opt-in when `/dev/kvm` + VM kit is present — Linux KVM / company tier)*:**
   - Existing per-workspace kernel isolation, nested containers, `sudo`, and strict egress controls, kept frozen for maintenance/bug fixes only.

Combined with **pre-built multi-arch GHCR images**, **zero-config first boot** (default `PublicUrl` to `http://localhost:8780`, auto-generated tokens/secrets key in `/data` when unmounted), and **unwinding the 20-page UI + one-shot `stdio` MCP runner**, this gives Meshstead a single cohesive path from a 60-second personal install to multi-user company deployment — see [docs/roadmap.md](../roadmap.md) Phases 3–6 for the ordered execution plan.
