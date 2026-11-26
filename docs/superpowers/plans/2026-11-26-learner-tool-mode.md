# Learner tool mode Implementation Plan

**Goal:** The memory learner works on providers whose thinking mode refuses a forced tool choice (DeepSeek: `"Thinking mode does not support this tool_choice"`), so learning stops failing on every run on the live install.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md` (Learning). No behaviour in the spec changes.

## Change

- `src/Meshstead.Agent/Memories/MemoryLearner.cs`: `ToolMode = ChatToolMode.RequireSpecific(LearningPrompt.ToolName)` becomes `ChatToolMode.Auto`, as `SkillReviewer` already does with the same providers. The system prompt already says "Always call memory_learned, returning an empty facts list if nothing lasting was shared". A reply with no `memory_learned` call already goes down the existing invalid-payload path (outcome `failed`, cursor kept), so nothing is lost and it is tried again after the next turn.
- Same file: the model-call warning logs the provider's message for a `ProviderException` (as turn failures already show it; provider errors pass the existing key scrubbing), not only the type name, so the next failure says why.

## Tests

None added: the fake chat client cannot reproduce a provider refusing `tool_choice`, and the existing learning tests already drive the learner through `FakeChatClient` replying with a `memory_learned` call, which `Auto` permits. Verified live instead: one quiet chat on APPSVR2 after deploy, and a `LearnedMemory` row appears (or the log names the reason).

Run: `dotnet test --project tests/Meshstead.Web.Tests --filter "FullyQualifiedName~Memories"` → all pass.
