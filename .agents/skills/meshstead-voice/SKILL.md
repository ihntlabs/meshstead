---
name: meshstead-voice
description: >-
  Meshstead product voice, landing page copy, docs, README, and release note
  standards. Use alongside human-writing whenever writing or editing copy in
  site/**, README.md, docs/**, release notes, or user-facing onboarding text.
---

# Meshstead voice

Use this skill together with `human-writing` whenever you write or edit public-facing Meshstead copy (`site/**`, `README.md`, `docs/**`, release notes, or onboarding text).

## Audience and tone

Meshstead is built for people self-hosting AI agents on a home server, NAS, or VPS, and for small teams sharing agents without handing household or company data to a hosted SaaS.

Write in plain, concrete engineering prose. Aim for the register of Caddy, Syncthing, Tailscale, or SQLite documentation: clear about what the software does, honest about limits, and free of SaaS hype.

## Landing page and README rules

- **No internal code symbols on marketing pages.** Keep C# types, method names, and internal keys (`ApprovalAuthority`, `ConnectionTokenRefresher`, `SecretHostMismatch`, `session_search`, `meshstead_sec_*`) in `site/reference/**` and `docs/**`. On the homepage and in `README.md`, describe what the person sees and what the boundary enforces.
- **No QA or internal-process phrasing.** Never write things like "Real Chromium captures" or "verified in Playwright" in product copy. Show the screenshot and label what is in it.
- **No platform-matrix chains in hero subtext.** Do not pack `Linux, macOS (Apple Silicon & Intel), Windows (WSL2), ARM64, and non-KVM VPSes` into one hero line. State that it runs anywhere Docker runs and link to the quickstart for host details.
- **No generic SaaS kickers.** Cut labels like "Architecture by default", "Built for real life", and "Grow at your own pace". Use a plain 1 to 3 word label (`Security`, `Screenshots`, `Deployment`) or omit the kicker.
- **One point per card.** Keep feature cards to one or two short sentences. Never list every LLM provider or integration in a single comma chain; name two or three familiar examples and link to the docs.

### Three-question copy gate

Run every headline, card, and callout through these three questions:

1. Can a developer picture what actually happens when they use it?
2. Can they verify the claim by running Meshstead?
3. Could a random AI wrapper paste this exact sentence onto its own homepage?

If the answer to question 3 is yes, rewrite the line until it names Meshstead's actual behavior.

## Docs and release notes

- **Answer first.** Put the command, config snippet, or behavior at the top of the page before explaining the design behind it.
- **Use real paths and commands.** Cite exact files and commands (`deploy/compose.quickstart.yaml`, `deploy/setup.sh`, `meshstead-node`, `bridge-v1`) rather than placeholders when a real path exists.
- **State limits in one plain sentence.** Example: "Cloud Hypervisor microVMs require Linux x86_64 with `/dev/kvm`; all other hosts use container sandboxes."

## Meshstead before and after examples

**Hero subtitle**
> Before: Run one calm, private workspace for your household or small team. Everyone gets their own account, private 1-on-1 chats, and shared rooms — while agents work in isolated sandboxes and reach you across the web, Telegram, Discord, Slack, and custom `bridge-v1` bridges.
>
> After: Host one AI workspace for your household or team. Everyone gets their own login, private 1-on-1 chats, and shared rooms. Agents run inside isolated sandboxes and reply over the web, Telegram, Discord, Slack, or your own HTTP bridge.

**Security wall card**
> Before: Instead of trusting prompts to behave, Meshstead enforces identity, isolation, and credential custody in separate processes and storage boundaries. ... Workspaces receive opaque `meshstead_sec_*` placeholders injected only on pinned outbound hosts.
>
> After: Meshstead separates user accounts, agent execution, and API credentials into distinct processes. Agents only see placeholder tokens inside their sandbox; the core service swaps in real keys only when a request targets an approved host.

**Showcase header**
> Before: Real Chromium captures. See Meshstead across desktop and mobile. Switch between live workspace previews, local Git clone isolation, Kanban agent boards, out-of-process bridges, and mobile approval cards.
>
> After: Screenshots. Inside the app. Browse workspace previews, local Git clones, Kanban boards, custom channel bridges, and mobile approval prompts.

**Model routing card**
> Before: Mix Anthropic, OpenAI, Google Gemini, OpenRouter, DeepSeek, Groq, Ollama, and LM Studio. Run turns on a fast local model first and escalate automatically only when verification flags friction.
>
> After: Connect local models through Ollama or LM Studio alongside cloud providers like Anthropic and OpenAI. Start routine turns on a local model and escalate to a larger model only when checks fail.

## Terminology hygiene

- Use Meshstead's standard nouns consistently: `core`, `sandbox`, `room`, `agent`, `meshstead-node`, `bridge-v1`.
- Never mention internal design tools, UI libraries, or screenshot automation in public copy.
