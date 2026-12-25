# Research grounding: why Meshstead is built this way

Meshstead is built around one premise: `Agent = Model + Harness`.

Reliability, latency, token efficiency, and safety come primarily from the execution harness and context engineering wrapped around the model, not from stuffing longer rules into a system prompt.

For the full public reference (exact budgets, thresholds, routing rules, and security boundaries), see [`site/reference/harness-design.md`](../site/reference/harness-design.md).

---

## Research-to-implementation map

| Research / Source | Core finding | How Meshstead implements or adapts it |
| --- | --- | --- |
| **Anthropic**: *Effective Context Engineering for AI Agents*, *Effective Harnesses for Long-Running Agents*, Tool Search, Programmatic Tool Calling | Prevent context rot with compaction plus external recall, cache-stable prefixes, deferred tool loading, generator/evaluator separation, and prompt unhobbling. | Two-tier compaction ([ToolOutputPruner.cs](../src/Meshstead.Agent/Turns/ToolOutputPruner.cs) + `ArtifactStore` recall via `artifact_read` + structured [SummaryPrompt.cs](../src/Meshstead.Agent/Turns/SummaryPrompt.cs)); 4-breakpoint Anthropic caching; `tool_search` folding ([UnifiedToolFolding.cs](../src/Meshstead.Agent/Turns/UnifiedToolFolding.cs), [McpToolFolding.cs](../src/Meshstead.Agent/Turns/McpToolFolding.cs)); Kanban Generator/Reviewer separation; [PreCompletionVerifier.cs](../src/Meshstead.Agent/Turns/PreCompletionVerifier.cs); Code Mode ([CodeModeBroker.cs](../src/Meshstead.Tools/CodeMode/CodeModeBroker.cs)). |
| **Manus**: *Context Engineering for AI Agents* | Pin a live structured checklist at the tail of context ("todo recitation") to curb goal drift on long runs while keeping prefixes cache-stable. | Live structured turn checklist (`scratchpad` operations, `TurnChecklistUpdated`, compaction persistence, Wall-3 audience isolation, and `TurnChecklist.vue` above the composer). |
| **OpenAI Codex and LangChain**: *Harness Engineering* | Decouple execution sandboxes from the loop, let humans steer mid-run, expose reasoning effort tiers, and enforce deterministic loop and verification hooks in code. | Mid-turn `SteeringNotes`; isolated `Meshstead.Sandbox` containers and Cloud Hypervisor microVMs (+ opt-in `meshstead-node` local device bridge); `ReasoningEffort` (`Auto`, `Low`, `Medium`, `High`, `/effort`); [DoomLoopDetector.cs](../src/Meshstead.Agent/Turns/DoomLoopDetector.cs) and [PreCompletionVerifier.cs](../src/Meshstead.Agent/Turns/PreCompletionVerifier.cs). |
| **`agentskills.io` and host-first onboarding** | Load platform knowledge progressively via modular skills instead of bloated system prompts; keep Day-0 setup short. | Local Ollama/LM Studio discovery on quickstart; inline encrypted setup cards so secrets never enter chat transcripts or LLM context; YOLO mode with a code-enforced floor; bundled progressive-disclosure skills ([MeshsteadBundledSkills.cs](../src/Meshstead.Core/Skills/MeshsteadBundledSkills.cs)). |
| **System-One fast triage** (Gemini Decisions, TypeSafe AI Jev) | Cheap low-latency classifiers fit narrow routing and gating checks better than frontier chat calls. | Opt-in [DecisionClassifierService.cs](../src/Meshstead.Core/Decisions/DecisionClassifierService.cs) behind fail-closed `DecisionInputScrubber` for shared-room listening triage, upfront complexity routing, and quiet-thread learner gating. Security walls never depend on it. |
| **Google Cloud AI Research and Northwestern**: *Harness²* (`arXiv:2610.14224`) | Freeze model weights and refine surrounding harness artifacts via an asymmetric editor model, structural friction signals, and deterministic scripts/hooks. | Quiet-thread [SkillReviewer.cs](../src/Meshstead.Agent/Skills/SkillReviewer.cs) v2 (optional stronger reviewer, harness-authored friction tags, reversible pruning, `SkillEvidence` provenance), [MemoryLearner.cs](../src/Meshstead.Agent/Memories/MemoryLearner.cs), and runnable sandbox skill `scripts/` (`skill_run_script`). Live multi-probe chat loops and LLM-editable security middleware are rejected. |

## Core numbers (verified in source)

- **Baseline token caps ([HarnessBudget.cs](../src/Meshstead.Agent/Turns/HarnessBudget.cs)):** `PlatformPromptTokenCap = 1,500`, `StarterBaselineTokenCap = 4,500`.
- **Two-tier compaction ([Compaction.cs](../src/Meshstead.Agent/Turns/Compaction.cs)):** `PruneThreshold = 0.50`, `PruneKeepRecentSteps = 4`, `PruneMinOutputChars = 400`, `Threshold = 0.75`, `MaxSummaryTokens = 2,000`, `MaxCompactionWindow = 256,000`.
- **Doom-loop circuit breaker ([RunTurn.cs](../src/Meshstead.Agent/Turns/RunTurn.cs)):** `DefaultDoomLoopNudgeThreshold = 3`, `DefaultDoomLoopBreakThreshold = 5`.
- **System-One classifier ([DecisionClassifierSetting.cs](../src/Meshstead.Core/Decisions/DecisionClassifierSetting.cs)):** `DefaultTimeoutMs = 1,500` (`250` to `10,000`), `DefaultConfidenceThreshold = 0.75` (`0.50` to `0.99`).

## Key design choices

1. **Local-first verification-gated routing ([ModelRoutingEvaluator.cs](../src/Meshstead.Agent/Turns/ModelRoutingEvaluator.cs)):** Dedicated `EscalationModel` slot decoupled from `ProviderSkips` escalates a single turn on `HighEffort`, `DoomLoop`, `VerificationFailed`, `ContextOverflow`, or `ClassifiedComplex`.
2. **Advisor before escalation ([AdvisorInterjectionHelper.cs](../src/Meshstead.Agent/Turns/AdvisorInterjectionHelper.cs)):** Optional one-shot read-only advisor interjection runs on doom-loop or verification friction using only harness-authored metadata (never raw tool stdout).
3. **No raw tool output in persistent learning:** [SkillReviewTranscript.cs](../src/Meshstead.Agent/Skills/SkillReviewTranscript.cs) hides raw tool outputs so indirect prompt injection in emails or web pages cannot poison saved skills.
4. **No live multi-probe chat loops:** Parallel `Propose-Probe-Compose` loops multiply API cost and latency (5x to 10x) on every message; contrastive probing stays offline during development.
5. **Security walls stay in code:** `ApprovalAuthority`, `UnattendedGitGuard`, `EgressWindows`, `AdminUrlGuard`, and `SecretBox` are compiled code, never prompt rules or editable files.
