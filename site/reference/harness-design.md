# Harness design and research

Meshstead is built around one premise: `Agent = Model + Harness`.

Reliability, latency, token spend, and safety depend mostly on the loop wrapped around the model, not on stuffing longer rules into a system prompt. A well-structured harness handles context rot, catches repetition before it burns a budget, forces verification after edits, and enforces security in compiled code instead of asking the model to behave.

Single-user local coding wrappers can trade away isolation and cost predictability because one person sits at the keyboard. Meshstead runs for households and small teams sharing one server, so it pairs 2025 and 2026 harness engineering with three structural security walls separated across processes and storage boundaries.

## Research-to-implementation map

| Source | Core finding | How Meshstead implements or adapts it |
| --- | --- | --- |
| **Anthropic**, *Effective Context Engineering for AI Agents*, *Effective Harnesses for Long-Running Agents*, Tool Search, Programmatic Tool Calling | Prevent context rot with compaction plus external recall, cache-stable prompt prefixes, deferred tool loading, and generator/evaluator separation. | Two-tier compaction (`ToolOutputPruner.cs`, `ArtifactStore` recall via `artifact_read`, `SummaryPrompt.cs`); 4-breakpoint Anthropic caching; `tool_search` folding (`UnifiedToolFolding.cs`, `McpToolFolding.cs`); Kanban Generator/Reviewer separation; `PreCompletionVerifier.cs`; Code Mode (`CodeModeBroker.cs`). |
| **Manus**, *Context Engineering for AI Agents* | Pin a live structured checklist at the tail of context ("todo recitation") to curb goal drift on long runs while keeping prefixes cache-stable. | Structured turn checklist (`scratchpad` updates, `TurnChecklistUpdated`, persisted across compaction, audience-isolated, rendered in `TurnChecklist.vue` above the composer). |
| **OpenAI Codex and LangChain**, *Harness Engineering* | Decouple execution sandboxes from the loop, let humans steer mid-run, expose reasoning effort tiers, and enforce loop and verification hooks in code. | Mid-turn `SteeringNotes`; isolated `Meshstead.Sandbox` containers and Cloud Hypervisor microVMs (plus `meshstead-node run --clone`); `ReasoningEffort` (`Auto`, `Low`, `Medium`, `High`, `/effort`); `DoomLoopDetector.cs` and `PreCompletionVerifier.cs`. |
| **`agentskills.io`** and host-first onboarding | Load platform and workflow knowledge progressively on demand instead of bloating baseline system prompts; keep Day-0 setup short. | Bundled progressive-disclosure skills (`MeshsteadBundledSkills.cs`) loaded through `skill_view`; local Ollama/LM Studio discovery on quickstart; inline encrypted setup cards so secrets never enter chat transcripts. |
| **System-One fast triage** (Gemini Decisions, TypeSafe AI Jev) | Cheap, low-latency classifiers handle narrow routing and gating checks better than invoking a frontier chat model. | Opt-in `IDecisionClassifier` (`DecisionClassifierService.cs`) behind fail-closed `DecisionInputScrubber` for shared-room listening triage, upfront complexity routing, and quiet-thread learner gating. Security walls never call it. |
| **Google Cloud AI Research and Northwestern**, *Harness²* (`arXiv:2610.14224`) | Freeze model weights and refine surrounding harness artifacts (skills, memory, scripts, hooks) using asymmetric reviewer models and structural friction signals. | Quiet-thread `SkillReviewer` v2 with optional stronger reviewer model, harness-authored friction tags (never raw tool stdout), reversible skill pruning, `SkillEvidence` provenance, and runnable sandbox `scripts/` (`skill_run_script`). Live multi-probe chat loops and LLM-editable security middleware are rejected. |

## 1. Context engineering, slim budgets, and prompt-cache discipline

Long runs degrade when raw tool output crowds out instructions, and provider costs spike whenever dynamic state invalidates a cached prefix.

### Deterministic baseline budgets

`src/Meshstead.Agent/Turns/HarnessBudget.cs` tracks baseline prompt weight with a zero-dependency `(chars + 3) / 4` estimator shared between the admin inspector and automated tests:

- `PlatformPromptTokenCap`: `1,500` tokens
- `StarterBaselineTokenCap`: `4,500` tokens (system prompt + skills index + eager tool schemas)

The admin **Agents & Models** view displays live block-by-block token counts and eager versus folded tool totals so prompt bloat is visible before it ships.

### Head and tail prefix stability

`src/Meshstead.Agent/Turns/PromptBuilder.cs` separates stable context from volatile context:

- **Stable head prefix:** system instructions, agent identity, eager tool schemas, and the skill index stay byte-stable across turns.
- **Volatile tail:** current timestamps, live turn checklists, mid-turn steering notes, escalation handoff notes, and deferred-tool counts sit at the end where changes do not bust the cached prefix.

On Anthropic (`api.anthropic.com`), Meshstead places four cache breakpoints with tiered TTL tracking (1 hour for interactive system and tool prefixes, 5 minutes for message history and background passes). Warm-cache effort protection avoids dropping an active cache mid-conversation, and the chat header shows remaining cache lifetime.

### Two-tier compaction with byte-for-byte recall

`src/Meshstead.Agent/Turns/Compaction.cs` and `ToolOutputPruner.cs` compress context in two stages before losing detail:

1. **Zero-LLM pruning (`PruneThreshold = 0.50`):** Older completed tool outputs above `PruneMinOutputChars` (`400` chars) outside the newest `PruneKeepRecentSteps` (`4` steps) are replaced with compact archival pointers pointing to `ArtifactStore`. The exact payload stays intact and readable on demand via `artifact_read(id: "...")`. Steps from the active turn are excluded from pruning so the mid-turn prefix stays cache-stable. Attachments are bounded separately (`PruneAttachments`, default `2` recent `DataContent` items within `5 MiB`).
2. **Structured LLM summarization (`Threshold = 0.75`):** Only when pruning is not enough does Meshstead summarize older history (`MaxSummaryTokens = 2,000`, `MaxInputChars = 120,000`, `TailShare = 0.20` kept verbatim) into explicit `Goal`, `Decisions`, `Done`, `Open`, and `Facts to keep` sections. A soft `MaxCompactionWindow` cap (`256,000` tokens) keeps 1M-context models from drifting into expensive long-context pricing tiers.

### Deferred tool loading (`tool_search`)

`src/Meshstead.Agent/Turns/UnifiedToolFolding.cs` and `McpToolFolding.cs` keep core chat, workspace, memory, skills, web, and device tools eager while folding specialty built-in groups (`Admin`, `Boards`, `Lists`, `Vault`, `Jobs`, `Home Assistant`, and `Knowledge` unless pinned for the turn) plus MCP catalogs behind `tool_search`. Discovered tools unfold in first-discovery order so the tool array remains cache-stable across subsequent steps.

### Programmatic tool calling (Code Mode)

`src/Meshstead.Tools/CodeMode/CodeModeBroker.cs`, `CodeModeToolPolicy.cs`, and `CodeModeResultSanitizer.cs` let sandboxed scripts discover (`GET /v1/tools`) and batch (`POST /v1/call`) eligible read-only built-in and trusted MCP tools over `http://tools.meshstead.internal` on the existing egress tunnel (`EgressListener`). Large intermediate results stay inside the sandbox script; only filtered, secret-scrubbed summaries return to model context.

## 2. Deterministic loops, steering, and verification hooks

Prose instructions like "double-check your work" fade after ten tool calls. Meshstead enforces loop control and verification in code.

### Doom-loop detection and circuit breaking

`src/Meshstead.Agent/Turns/DoomLoopDetector.cs` reads persisted `TurnStepRecord` entries after each step and tracks three failure modes:

- **Identical calls:** consecutive steps calling the same tools with canonicalized identical JSON arguments.
- **Alternating ping-pong loops:** period-2 repetition (`A -> B -> A -> B`).
- **Repeated failures:** consecutive steps where the same tool overlaps and fails or is refused, even if arguments vary slightly.

Defaults live in `src/Meshstead.Agent/Turns/RunTurn.cs`:

- `DefaultDoomLoopNudgeThreshold = 3`: injects a corrective tail notice telling the agent to change strategy.
- `DefaultDoomLoopBreakThreshold = 5`: disables tool calls for one final step so the agent reports what happened instead of spinning.

### Pre-completion verification

`src/Meshstead.Agent/Turns/PreCompletionVerifier.cs` checks whether a turn modified code or configuration files (`write_file` or `edit_file` on source, build, script, or config extensions, ignoring prose like `.md` and `.txt`) without running a verification command (`terminal`, `execute_code`, or `skill_run_script`) afterward.

When unverified edits remain and the turn has headroom for two more steps, the harness injects at most one verification nudge listing up to five unverified paths (plus any declarative `verify:` commands from an active skill). User denials settle the check so the agent never nags. On Kanban boards, `CardWorkflowSaga` goes a step further by separating Generator and Reviewer agents.

### Live structured checklists, steering, and reasoning effort

- **Turn checklist ("todo recitation"):** Agents maintain structured `pending`, `in_progress`, and `done` items persisted across compaction and rendered above the composer (`TurnChecklist.vue`), preventing premature completion on multi-step tasks.
- **Mid-turn steering:** Users can send `SteeringNotes` while a turn runs so humans stay in control without cancelling and losing progress.
- **Tiered reasoning effort:** `Auto`, `Low`, `Medium`, and `High` (composer pill or `/effort`) map directly to provider thinking parameters across Anthropic, OpenAI/ChatGPT, Google Gemini (with `ThoughtSignature` round-tripping), and compatible endpoints.
- **Lazy nested `AGENTS.md` discovery:** `SandboxWorkspaceInstructionReader.cs` loads repo-local instructions only when working in that workspace instead of stuffing every project rule into the global prompt.

## 3. Multi-model orchestration: local-first routing, advisor, and System-One triage

Homelab and small-team installs rarely want to send every "add milk to the grocery list" turn to a frontier model. Meshstead combines three complementary routing mechanisms.

### Local-first verification-gated routing

`src/Meshstead.Agent/Turns/ModelRoutingEvaluator.cs` lets a fast local model (Ollama or LM Studio) handle routine turns and escalate to a dedicated `EscalationModel` slot on a single turn when deterministic friction signals fire:

- `FallbackReason.HighEffort`: user explicitly requested `ReasoningEffort.High`.
- `FallbackReason.DoomLoop`: `DoomLoopDetector` tripped `CircuitBreak`.
- `FallbackReason.VerificationFailed`: edits remained unverified after a nudge, or a verification command exited non-zero after edits.
- `FallbackReason.ContextOverflow`: prompt still exceeded the primary model's window after compaction.
- `FallbackReason.ClassifiedComplex`: optional System-One classifier flagged upfront complexity.

Because `EscalationModel` is projected at chain index `0` as a turn-scoped override, escalating one hard turn never mutates `ProviderSkips` or poisons later routine turns. Escalated handoff notes are strictly harness-authored (`BuildEscalationHandoffNote`) and never copy raw tool stdout/stderr. Users can also click to escalate and re-run any finished turn manually from chat.

### Advisor interjection and subagent tiers

- **Advisor (`ask_advisor` and `AdvisorInterjectionHelper.cs`):** Agents can consult a stronger read-only advisor mid-turn. With `UseAdvisorBeforeEscalation` enabled, Meshstead attempts a one-shot advisor interjection on doom-loop or verification friction before switching the full turn to the escalation model. Advisor prompts carry only harness-authored metadata (trigger, edited paths, declared verify commands, tool names and outcomes), never raw tool output.
- **Subagents (`delegate_task`):** Parent agents can delegate bounded tasks with a per-call `model_tier` and sibling prefix-cache sharing.

### Opt-in System-One decision classifier

Off by default, `src/Meshstead.Core/Decisions/DecisionClassifierService.cs` provides fast, low-latency triage using either:

- **Google Gemini Decisions API** (`gemini-decision-2`, reusing an existing Gemini provider key or a standalone key)
- **TypeSafe AI Jev** (`jev-latest`, `/v1/systemone`)

Defaults in `DecisionClassifierSetting.cs` enforce a tight `1,500 ms` timeout (`250 ms` to `10,000 ms`) and `0.75` confidence threshold (`0.50` to `0.99`). It gates three non-security behaviors:

1. Shared-room `TurnMode.Optional` listening triage (whether an agent should chime in).
2. Upfront complexity and auto-effort routing (always bypassed on `OffRecord` threads).
3. Quiet-thread gating so `MemoryLearner` and `SkillReviewer` skip no-op background passes.

Every input passes through the fail-closed `DecisionInputScrubber` before leaving `core`. If the classifier times out, fails, or flags a secret, callers fail open to normal behavior. Walls 1 to 3 never consult the classifier.

## 4. Recursive harness evolution and where Meshstead draws the line

Google Cloud AI Research and Northwestern's *Harness²* (`arXiv:2610.14224`) studies recursive self-improvement around frozen model weights by refining eight harness components (prompts, guardrails, memory, skills, tool guidance, scripts, subagents, and middleware) with a stronger editor model and cross-task experience libraries.

### What Meshstead adopts

- **Asymmetric `SkillReviewer` v2:** After quiet threads, an optional stronger reviewer model evaluates agent-written skills using strictly harness-authored structural friction tags (doom loops, verifier nudges, retries, failures) and `SkillEvidence` provenance. Stale or bloated skills can be tightened or reversibly pruned with one-click Undo.
- **Runnable sandbox skill `scripts/`:** `skill_run_script` lets smaller local models execute deterministic helper scripts inside `Meshstead.Sandbox` instead of re-deriving fragile multi-step shell sequences from prose. Skills can also declare `verify:` commands picked up by `PreCompletionVerifier`.
- **Offline evals:** Contrastive probing stays offline during Meshstead development to benchmark and tighten `PlatformPrompt` and bundled skills on smaller models.

### What Meshstead deliberately rejects

- **No live multi-probe chat loops:** Running parallel `Propose-Probe-Compose` probes on every user message multiplies API cost and latency (5x to 10x), breaking predictability for self-hosters.
- **No LLM self-modification of security middleware:** In a multi-user server, authorization, approval authority, egress floors, and secret custody (`ApprovalAuthority`, `UnattendedGitGuard`, `EgressWindows`, `AdminUrlGuard`) are compiled code, never editable files.
- **No raw tool stdout in `SkillReviewer`:** `SkillReviewTranscript.cs` hides raw tool outputs so indirect prompt injection in emails, web pages, or repositories cannot poison persistent skills across future chats.

## 5. Why security walls stay in compiled code

Prompt instructions fail under adversarial input and long contexts. Meshstead treats prompts as UX guidance and puts every real boundary in separate processes and compiled code:

- **Wall 1 (`core`):** Per-person authentication (passkeys, passwords, OIDC), private versus shared room scoping, audience-scoped memory and `session_search`, and `ApprovalAuthority` bound to the approving person.
- **Wall 2 (`sandbox` and `meshstead-node`):** Commands run inside Cloud Hypervisor KVM microVMs (Linux `x86_64`, no network interface, seccomp and landlock), a shared unprivileged container on the quickstart tier (personal or trusted-LAN use), or isolated local Git clones via `meshstead-node run --clone`.
- **Wall 3 (`core`):** Provider keys, Vault secrets, Git credentials, and OAuth tokens are encrypted at rest with AES-256-GCM (`SecretBox`). Sandboxes see opaque `meshstead_sec_*` placeholders swapped in only on approved outbound hosts.

YOLO mode follows the same rule: routine workspace and read/write actions flow smoothly under thread auto-approval, while destructive operations, untrusted MCP servers, external sends, and unattended Git pushes remain blocked in code regardless of prompt wording.

## Related pages

- [Architecture](/reference/architecture): process topology and solution layout.
- [Models & Local-First Routing](/guide/models-and-routing): configuring providers, routing policies, and the decision classifier.
- [Security Model](/deploy/security): deployment hardening and security walls.
- [Workspaces & Sandbox](/guide/workspaces): microVM, container, local `--clone`, and SSH targets.
