# Models & Local-First Routing

Meshstead works with cloud APIs, subscription sign-ins, and local OpenAI-compatible servers. You can run routine turns on a fast local model first and escalate to a larger model only when needed.

## Supported providers

- **Anthropic:** includes 4-breakpoint prompt caching and tiered cache TTL tracking (interactive 1h system+tools / 5m messages vs. background 5m tiers on `api.anthropic.com`).
- **OpenAI / ChatGPT:** API keys or account sign-in.
- **Google Gemini:** native `Google.GenAI` SDK (`v1beta`) with `ThoughtSignature` round-tripping and per-generation thinking effort.
- **OpenRouter, DeepSeek, Groq, Mistral, xAI:** drop-in cloud providers with `Retry-After` handling.
- **Local models (Ollama, LM Studio, keyless `openai-compatible`):** SSRF-guarded automatic model discovery during Day-0 Quick Start and in **Admin → Agents & Models**.
- **Voice TTS / STT:** OpenAI-compatible `/v1/audio/*` endpoints and channel voice note transcription/replies.
- **OpenAI-compatible `/v1/*` API:** issue scoped personal API keys under **Settings → Secrets & API Keys**.

## Reasoning effort & prompt caching

Each agent and individual chat turn supports configurable **Reasoning Effort** (`Auto`, `Low`, `Medium`, `High`) via the inline composer pill or `/effort`.

- A live **prompt-cache countdown HUD** in the chat header shows remaining cache lifetime.
- **Warm-cache effort protection** avoids needlessly invalidating an active prompt cache mid-conversation.
- Compacted tool outputs are archived byte-for-byte in `ArtifactStore` with recall pointers instead of bloating context.

## Local-first verification-gated routing

Homelab and privacy-first setups often want a local model (such as Ollama or LM Studio) to handle everyday turns, calling a stronger cloud model only when a turn hits genuine difficulty.

Enable an opt-in per-agent **`ModelRoutingPolicy`** (`ModelRoutingEvaluator`) to configure:

- **Dedicated escalation model slot:** decoupled from ordinary provider fallback chains, so a single escalated turn never poisons `ProviderSkips` for subsequent turns.
- **Automatic single-turn escalation triggers:**
  - `ReasoningEffort.High` requested for the turn
  - `DoomLoopDetector` circuit-break triggered
  - `PreCompletionVerifier` detects unverified or failing checks
  - Post-compaction `ContextOverflow`
  - Optional System-One classifier complexity flag (`FallbackReason.ClassifiedComplex`)
- **One-click in-chat escalate/retry:** manually re-run any finished turn on your escalation model directly from the chat UI.
- **Advisor consultation (`ask_advisor`):** let a primary model consult a stronger read-only advisor model mid-turn, or enable `useAdvisorBeforeEscalation` to interject advisor guidance before escalating.
- **Subagent `model_tier`:** pass a per-call tier when delegating subagents via `delegate_task`.

## Opt-in System-One decision classifier (`IDecisionClassifier`)

Off by default and vendor-neutral, `IDecisionClassifier` provides lightweight, low-latency triage using either:

- **Google Gemini Decisions API** (reusing an existing Gemini provider key or a standalone key)
- **TypeSafe AI Jev** (`POST /v1/systemone`)

Enabled uses:

- Shared-room `TurnMode.Optional` listening triage (deciding whether an agent should chime in)
- Upfront complexity & auto-effort routing (`FallbackReason.ClassifiedComplex`, always bypassed on `OffRecord` threads)
- Quiet-thread gating so `MemoryLearner` and `SkillReviewer` skip no-op background passes

All inputs pass through the fail-closed `DecisionInputScrubber` before leaving `core`. Security Walls 1 to 3 **never** depend on the classifier; they remain deterministic in code.

## Harness token budget

The `v0.1.0` slim harness keeps baseline prompt overhead small:

- `PlatformPrompt` target: `<= 1,500` tokens
- Starter agent baseline target: `<= 4,500` tokens
- Large built-in and MCP toolsets fold behind deferred `tool_search` schema loading.

Inspect live budgets and recent routing decisions under **Admin → Agents & Models**. For the engineering and research behind compaction, caching, verification hooks, and routing, see [Harness Design & Research](/reference/harness-design).
