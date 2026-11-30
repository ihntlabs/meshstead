# Provider fallback (design)

Date: 2026-11-30. Owner: Jeff Johnson; approved in conversation the same day ("agree"). Roadmap 5b item 1. Short design: a small
change.

## Why

Hermes falls back to another model when its provider fails, so it keeps answering. Meshstead has nothing: each agent has one provider
and one model, and when that provider is down, out of quota or unusable, every turn fails. On this deployment one agent runs on a
ChatGPT account, whose usage limit fails a turn straight away.

## Today

- `AgentDefinition` holds one `Provider` and one `Model`. `IAgentChatClientFactory.CreateAsync(agent)` builds the client.
- A step's provider error (`DecideNextHandler`) is a `ProviderException` with a decision: `Retry` (2 s, 8 s, 30 s, then fail the
  turn), `Compress` (summarize, then retry) or `Fail`. A timeout fails. A ChatGPT usage limit is `Fail`. A provider that is gone or has
  no usable key fails at `CreateAsync`.
- Memory learning, skill review and conversation summaries call the agent's same provider and model.

## Decided (owner)

- **The chain is per agent:** an optional ordered list of up to **two** backup provider-and-model pairs, set by an admin on the agent's
  page. Empty by default; with none, nothing changes.
- **It switches when the provider is down or unusable:** a transient error after the retries allowed, a timeout, a usage limit, an
  auth or missing-model answer (HTTP 401, 403, 404), or a provider that can't be used at all (gone, no key, unsupported kind).
- **It does not switch for** context full (the summary handles it) or any other request error: a backup would most likely fail the
  same way.
- **With a backup set, a transient error is retried once (2 s), not three times,** so people don't wait about 40 seconds per turn in an
  outage. With no backup, the retries stay as they are.
- **A provider that failed this way is skipped for 10 minutes** (for every agent whose chain names that provider and model), so the
  next turns go straight to the backup.
- **The switch happens at the failed step; the rest of that turn stays on the backup.** The next turn starts from the top of the chain
  (unless the skip still holds).
- **Background work uses the same chain:** memory learning, skill review and conversation summaries.
- **It is visible:** a quiet line on the reply, such as "Answered with deepseek-flash: ChatGPT hit its usage limit." The usage records
  already store which provider and model answered.
- When the last entry in the chain fails, the turn fails as it does today, with the last provider's reason.

## Calls made while planning (Claude's, with Codex's review)

- The last entry of a chain keeps the full retries: nothing is left to move to, so waiting beats failing.
- A step made by another provider is shown to the model as context, never as tool calls: a provider can refuse calls it did not make
  (DeepSeek's thinking mode does). This also covers an admin changing an agent's provider.
- Memory learning and skill review pick their entry and feed the skips, but don't move inside a run; their next run picks the backup.
  A summary that fails on the agent's own model moves the turn like a step.
- The line names the first entry that failed and its reason, kept across later moves; when the two model ids are the same, it names
  the providers instead.

## Calls made after the whole-branch review (Claude's)

- Out of credit (HTTP 402, as DeepSeek and OpenRouter answer an empty balance) is read as a usage limit, so it switches.
- A prompt that was never sent (its held secrets couldn't be listed, a database blip) is not the provider's failure: no skip, no switch.
- The one-retry rule applies only to an error that would switch; any other error keeps the full retries, as before this feature.
- A provider an agent names as a backup can't be deleted, as one it uses as its own model can't.
- A ChatGPT provider with no stored sign-in reads as a refused key, so it switches, as an expired sign-in does.

## Constraints

- A backup is another company: it receives the conversation. That is the admin's choice per agent; the visible line is how people
  learn of it.
- The context window is per provider and model (`ContextWindows`); a step on a backup is sized for the backup's window.
- Encrypted reasoning belongs to the account that made it and is never replayed to another provider (already true).
- Every client the factory returns raises only scrubbed `ProviderException`s; a backup's key is scrubbed like the primary's.

## Approaches

1. **Per agent, in the turn's step loop (chosen).** The step picks the first usable entry of the agent's chain and moves on when the
   decision says so. Fits "the agent's chain" and keeps tool and model choices together per agent.
2. **Per provider ("if deepseek fails, use OpenRouter").** Org-wide and fewer settings, but a backup model must suit each agent's tools
   and prompt; one provider-level choice can't.
3. **A fallback `IChatClient` wrapper.** Hides the switch inside the client, but the step must know which model answered (window,
   reasoning, the visible line, usage), so the switch belongs in the step.

## Left to the builder

Where the skip lives (in memory, per process, is enough: one cell runs one process), the exact wording of the line, how the agent
page shows the chain, and how the step records which entry it used.
