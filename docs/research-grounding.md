# Research Grounding: Why Meshstead Is Built This Way

Meshstead is built around a simple premise: **$\text{Agent} = \text{Model} + \text{Harness}$**.

Frontier reliability, latency, token efficiency, and safety come primarily from the **execution harness and context engineering** wrapped around the model — not from swapping model weights or stuffing longer instructions into a system prompt.

What makes Meshstead different from single-user local agent wrappers is that it pairs modern 2025–2026 agent-harness engineering and effortless Day-0 ergonomics with **Three Structural Security Walls** enforced in code (`core`, `Meshstead.Sandbox` / Cloud Hypervisor MicroVMs, and encrypted credential custody). Prose never carries security guarantees; deterministic runtime boundaries do.

---

## Research-to-Implementation Map

| Research / Source | Core Finding | How Meshstead Implements (or Adapts) It |
|---|---|---|
| **Anthropic** — *Effective Context Engineering for AI Agents* & *Effective Harnesses for Long-Running Agents* (2025–2026) | Avoid "context rot" with compaction + external recall, byte-stable prompt-cache prefixes, deferred tool loading (`defer_loading`), *Planner–Generator–Evaluator* separation, and prompt *Unhobbling*. | Two-tier context management ([ToolOutputPruner.cs](../src/Meshstead.Agent/Turns/ToolOutputPruner.cs) + `artifact_read` archival + structured [SummaryPrompt.cs](../src/Meshstead.Agent/Turns/SummaryPrompt.cs)); 4-breakpoint prompt caching; `tool_search` deferred loading ([UnifiedToolFolding.cs](../src/Meshstead.Agent/Turns/UnifiedToolFolding.cs), [McpToolFolding.cs](../src/Meshstead.Agent/Turns/McpToolFolding.cs)); Kanban Generator/Reviewer separation; interactive [PreCompletionVerifier.cs](../src/Meshstead.Agent/Turns/PreCompletionVerifier.cs); nested `AGENTS.md` discovery & `PlatformPrompt` unhobbling (PR `#388`). |
| **Manus** — *Context Engineering for AI Agents* (2025–2026) | Pin a live structured todo/checklist at the tail of context ("todo recitation") to prevent goal drift and premature completion on 10+ step runs; keep prefixes cache-stable. | Live structured turn checklist (`scratchpad` operations, `TurnChecklistUpdated`, compaction persistence, Wall-3 audience isolation, and `TurnChecklist.vue` pinned above the composer, PR `#392`). |
| **OpenAI Codex & LangChain** — *Harness Engineering* (2025–2026) | "Humans steer, agents execute"; decouple execution sandboxes from the loop; expose tiered reasoning effort; enforce deterministic loop & pre-completion hooks in code. | Mid-turn `SteeringNotes`; isolated `Meshstead.Sandbox` containers & Cloud Hypervisor MicroVMs (+ opt-in `meshstead-node` local device bridge, PRs `#384`–`#386`); `ReasoningEffort` (`Auto` / `Low` / `Medium` / `High` + `/effort`, PR `#388`); [DoomLoopDetector.cs](../src/Meshstead.Agent/Turns/DoomLoopDetector.cs) (identical, ping-pong, failing streaks) and [PreCompletionVerifier.cs](../src/Meshstead.Agent/Turns/PreCompletionVerifier.cs). |
| **Frictionless Self-Hosted UX & `agentskills.io`** | Day-0 setup should feel effortless like a host-first agent (Hermes-style), and platform knowledge should load progressively via modular skills instead of bloated system prompts. | 60-second Day-0 Quick Start with local Ollama/LM Studio discovery & custom starter agent naming (PRs `#391`, `#394`); chat-first encrypted inline setup cards for admin services and personal Mail & Calendar so secrets never enter chat transcripts or LLM context (PRs `#390`, `#395`); overhauled YOLO mode with a hardline security floor (PR `#389`); bundled progressive-disclosure skills ([MeshsteadBundledSkills.cs](../src/Meshstead.Core/Skills/MeshsteadBundledSkills.cs), PR `#394`). |
| **Google Cloud AI Research & Northwestern** — *Harness²: Recursive Agent Harnessing for an Open World* (`google-research/harness2`, arXiv:2610.14224, Oct 2026) | Freeze model weights and refine the 8 surrounding harness files (prompts, guardrails, memory, skills, tool guidance, scripts, subagents, middleware hooks) via a stronger editor model, contrastive probing, cross-task experience libraries, and deterministic scripts/hooks. | Already shares quiet-thread [SkillReviewer.cs](../src/Meshstead.Agent/Skills/SkillReviewer.cs), [SkillEvidence](../src/Meshstead.Core/Skills/Skill.cs), [MemoryLearner.cs](../src/Meshstead.Agent/Memories/MemoryLearner.cs), [DoomLoopDetector.cs](../src/Meshstead.Agent/Turns/DoomLoopDetector.cs), and [PreCompletionVerifier.cs](../src/Meshstead.Agent/Turns/PreCompletionVerifier.cs). Selectively adopting asymmetric reviewer models, safe structural friction telemetry, bloat pruning, and sandboxed skill `scripts/` — while rejecting live multi-probe chat loops and LLM-editable security middleware. |

---

## 1. Context Engineering, Compaction & Prompt-Cache Discipline

Long-running agents fail when raw tool outputs crowd out instructions (*context rot*) or when every turn busts the provider's prompt cache.

- **Two-tier compaction before summarization:** Meshstead first runs deterministic zero-LLM pruning ([ToolOutputPruner.cs](../src/Meshstead.Agent/Turns/ToolOutputPruner.cs)) while archiving exact payloads to `ArtifactStore` (recallable via `artifact_read`), and only then invokes structured LLM summarization ([SummaryPrompt.cs](../src/Meshstead.Agent/Turns/SummaryPrompt.cs)) with explicit `Goal`, `Decisions`, `Done`, `Open`, and `Facts to keep` sections.
- **Byte-stable cache prefixes:** System instructions, tools, and skill indexes stay in a deterministic head prefix, while volatile state (timestamps, turn checklists, steering notes) lives at the tail. Tiered TTL tracking and sibling subagent prefix-cache sharing keep multi-step and multi-agent runs fast and affordable.
- **Deferred tool loading (`tool_search`):** Drawing directly on Anthropic's Tool Search research, [UnifiedToolFolding.cs](../src/Meshstead.Agent/Turns/UnifiedToolFolding.cs) and [McpToolFolding.cs](../src/Meshstead.Agent/Turns/McpToolFolding.cs) keep ~8–12 core tools eager and fold specialty built-ins and large MCP catalogs behind `tool_search` with cache-stable schema ordering.
- **Programmatic Tool Calling (PTC / Code Mode):** [CodeModeBroker.cs](../src/Meshstead.Tools/CodeMode/CodeModeBroker.cs), [CodeModeToolPolicy.cs](../src/Meshstead.Tools/CodeMode/CodeModeToolPolicy.cs), and [CodeModeResultSanitizer.cs](../src/Meshstead.Tools/CodeMode/CodeModeResultSanitizer.cs) let sandboxed scripts discover (`GET /v1/tools`) and batch (`POST /v1/call`) eligible read-only built-in and trusted MCP tools over `http://tools.meshstead.internal` on the existing egress tunnel (`EgressListener`), returning only filtered, scrubbed summaries while enforcing Wall 1–3 boundaries with zero external network pollution.

---

## 2. Deterministic Loops, Steering & Verification Hooks

As LangChain's *Harness Engineering* and Anthropic's *Planner–Generator–Evaluator* findings show, prose instructions alone degrade over long horizons — deterministic runtime hooks close the gap:

- **Loop detection & circuit breaking:** [DoomLoopDetector.cs](../src/Meshstead.Agent/Turns/DoomLoopDetector.cs) inspects persisted `TurnStepRecord`s for identical retries, period-2 ping-pong loops (`A → B → A → B`), and consecutive tool failures, injecting a clean nudge first and tripping a circuit breaker second.
- **Pre-completion verification:** [PreCompletionVerifier.cs](../src/Meshstead.Agent/Turns/PreCompletionVerifier.cs) detects when an interactive turn edits workspace code or config (`write_file` / `edit_file`) without running a verification command (`terminal` / `execute_code`) afterward, injecting a single lightweight verification nudge before accepting completion. Kanban workflows go further with separate Generator and Reviewer agents.
- **Live structured checklist ("Todo Recitation"):** Inspired by Manus's context engineering findings, turns can maintain structured checklist items (`pending` / `in_progress` / `done`) persisted across compaction and rendered live above the composer (`TurnChecklist.vue`), preventing premature completion on multi-step work.
- **Tiered reasoning effort & prompt unhobbling:** `ReasoningEffort` (`Auto` / `Low` / `Medium` / `High`, `/effort`) matches thinking depth to task complexity across Anthropic, OpenAI/ChatGPT, and OpenAI-compatible providers, while `PlatformPrompt` unhobbling and lazy nested `AGENTS.md` discovery ([SandboxWorkspaceInstructionReader.cs](../src/Meshstead.Tools/Sandbox/SandboxWorkspaceInstructionReader.cs)) keep instructions relevant and lean.
- **Local-first verification-gated model routing:** [ModelRoutingEvaluator.cs](../src/Meshstead.Agent/Turns/ModelRoutingEvaluator.cs) pairs `PreCompletionVerifier`, `DoomLoopDetector`, `ReasoningEffort.High`, and post-compaction context overflow signals with turn-scoped escalation along `AgentDefinition.Fallbacks` (without poisoning `ProviderSkips`), so fast local models handle routine turns and frontier models take over only when deterministic harness checks signal friction.

---

## 3. Effortless Self-Hosting Without Dropping Security Walls

Host-first local agents feel effortless on Day 0, but running directly on the host trades away multi-user privacy, sandboxing, and secret custody. Meshstead bridges that gap without relaxing its **Three Structural Security Walls** ([architecture.md](architecture.md)):

1. **60-Second Day-0 Quick Start (PRs `#391`, `#394`):** Auto-detects local Ollama / LM Studio models for keyless local operation or accepts a single cloud key / ChatGPT sign-in, lets the admin name their first agent, and drops straight into a private chat with context-aware starter chips.
2. **Chat-First Encrypted Setup Cards (PRs `#390`, `#395`):** Agents can pop inline encrypted browser cards (`AdminConfigRequestCard.vue`, `MailCalConfigRequestCard.vue`) for providers, search, voice, image generation, chat channels, MCP servers, and personal Mail & Calendar. Secrets travel directly from the browser to `core`'s sealed store (`ISecretProtector`) — **never** into chat transcripts or LLM context — backed by anti-phishing preset pinning, SSRF guards, and stored-key `BaseUrl` protection.
3. **Overhauled YOLO Mode (PR `#389`):** Routine workspace, MCP, list, knowledge, calendar, and subagent actions flow smoothly under YOLO and 1-click *"Approve & auto-approve thread"*, while a code-enforced hardline floor (`TurnKey = null` on destructive ops, untrusted MCP servers, external sends, and unattended Git pushes/merges) stays non-negotiable.
4. **Progressive Platform Skills (PR `#394`):** Rather than bloating `PlatformPrompt` or letting new agents hedge about what they can do, Meshstead ships bundled `agentskills.io` skills (`meshstead-guide` and `meshstead-integrations` in [MeshsteadBundledSkills.cs](../src/Meshstead.Core/Skills/MeshsteadBundledSkills.cs)) loaded on demand via `skill_view`.

---

## 4. Lessons from Google Research's *Harness²* (arXiv:2610.14224)

Google Cloud AI Research and Northwestern University's **Harness²** (`google-research/harness2`) formalizes recursive self-improvement around frozen model weights across eight editable harness components (system prompt, guardrails, memory, skills, tool guidance, scripts, subagents, and middleware plugins) using a contrastive *Propose–Probe–Compose* task loop and a cross-task `EXPERIENCE.md` library.

### What Aligns With Meshstead
- Meshstead already operates a safer, multi-user, version-controlled version of cross-task harness evolution via quiet-thread [SkillReviewer.cs](../src/Meshstead.Agent/Skills/SkillReviewer.cs) (with `SkillEvidence` provenance and one-click Undo), [MemoryLearner.cs](../src/Meshstead.Agent/Memories/MemoryLearner.cs), and code-enforced loop/completion guards.

### What We Are Selectively Adopting
1. **Tier 1 (Shipped, PR `#396`) — `SkillReviewer` v2 (Asymmetric Editor + Safe Friction Signals + Pruning):** Allows an optional stronger reviewer model to coach cheaper/local execution models after quiet threads, feeds it strictly **harness-authored structural friction tags** (doom loops, verifier nudges, retries, failures — never raw tool stdout), and tracks skill usage/friction so stale or bloated agent-written skills can be tightened or reversibly pruned.
2. **Tier 2 (Implemented) — Runnable Sandbox `scripts/` in Skills & Lightweight Declarative Checks:** Bridges [SkillFile](../src/Meshstead.Core/Skills/Skill.cs) `scripts/` directly into `Meshstead.Sandbox` via `skill_run_script` so smaller/local models can invoke deterministic helper scripts instead of following brittle multi-step prose, and parses declarative `<!-- meshstead:verify ... -->` / YAML frontmatter `verify:` hooks in `PreCompletionVerifier`.
3. **Internal Offline Evals:** Use contrastive probing offline during Meshstead development to benchmark and tighten `PlatformPrompt` and bundled skills on smaller/local models.

### What We Deliberately Reject (and Why)
- **No live multi-probe `Propose–Probe–Compose` in interactive chat:** Running multiple parallel probes per user message multiplies API cost (5–10×) and latency, breaking self-hoster ergonomics and budget predictability.
- **No LLM self-modification of security middleware or raw tool-output ingestion in skill review:** In a single-user research benchmark, editable middleware plugins are acceptable; in a multi-user self-hosted platform, Walls 1–3 (`ApprovalAuthority`, `UnattendedGitGuard`, `EgressWindows`, `AdminUrlGuard`) must remain strictly code-owned, and [SkillReviewTranscript.cs](../src/Meshstead.Agent/Skills/SkillReviewTranscript.cs) must continue hiding raw tool outputs so indirect prompt injection in emails or web pages can never poison persistent skills.

---

## Website Messaging Takeaways

- **Research-backed harness, not prompt soup:** Every layer of Meshstead's loop — two-tier compaction, deferred `tool_search`, live structured checklists, doom-loop circuit breakers, and pre-completion verification — maps to proven 2025–2026 harness engineering.
- **Security in code, convenience in chat:** Encrypted inline setup cards and MicroVM/container sandboxes make Day-0 onboarding effortless while keeping secrets, credentials, and host access out of the LLM's reach.
- **Agents that compound safely over time:** Background skill review, evidence provenance, and one-click Undo let agents learn from friction without exposing persistent skills to prompt injection.
- **Built for both frontier and local models:** Reasoning-effort controls, deferred tool folding, bundled skills, and deterministic helper paths help local Ollama/LM Studio models punch well above their weight.
