# The Agent Knows Its Model Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent's system prompt says which model and provider it runs on, as Hermes's does, so it can answer "what model are you?" and reason about its own limits.

**Architecture:** One sentence appended to `PromptBuilder.NameLine`, the line that opens every system prompt and that the admin "platform prompt" panel shows. It uses only the agent's stored `Provider` and `Model`, so the system head stays byte-stable per agent (the prompt cache holds until the admin changes the model).

**Tech Stack:** .NET 10, xUnit + Shouldly.

**Spec:** Jeff, 2026-11-27: "We should also tell the model in the harness what model and provider it is using. Hermes knows and sometimes that's helpful."

## Global Constraints

- The system head must stay the same for every room and turn of an agent (comment at `PromptBuilder.cs:162`): the sentence depends on nothing but the agent.
- Stored names are one line (`OneLine`), as the name line already does for the display name and org.
- A backtick in a stored model or provider name becomes `'` (the agent id is a validated slug; these are free text).
- Exact copy: `` Your model is `{model}`, from the provider `{provider}`. `` appended after the attribution sentence with one space. When the model is empty or whitespace, the sentence is left out. When the provider is empty, `` Your model is `{model}`. ``

## Review Focus

1. A model id with a backtick or a line break (stored text): kept to one line, and a backtick can't end the quote early.
2. An agent saved with a new model: the rendered head is the same bytes for the same stored agent, org and product; saving a new model changes it from the next step on.
3. The skills reviewer and the learner use their own prompts: unchanged, by design.

## Codex review (2026-11-27) and rulings

1. More pinned assertions than listed (Medium): taken. Every test that pins the head through the newline (`PromptBuilderTests.cs:156`, `:1190`, `:1211`, `SpeakerTests.cs:60`) gets the sentence; the `ShouldStartWith(... Labs.")` ones stay.
2. "Configured" model (Low): not taken in the copy. The stored pair is what the reply client is made from (`DecideNextHandler.cs:185`); the exceptions are a configured provider shadowing a stored name (still the name the agent uses) and the test-only echo provider. Cost if wrong: an agent on a shadowed provider names the right provider name for a different address.
3. Cache wording (Low): taken (Review Focus 2).
4. Admin preview test compares with the same helper (Low): taken only as the backtick rule above; the Core test asserts the sentence itself, which the preview shares. Not adding a Web assertion.

---

### Task 1: The name line says the model

**Files:**
- Modify: `src/Meshstead.Agent/Turns/PromptBuilder.cs:488-500` (`NameLine` and its doc comment)
- Test: `tests/Meshstead.Core.Tests/PromptBuilderTests.cs` (near the name-line tests at :1190-1216)

**Interfaces:**
- Produces: `NameLine(AgentDefinition agent, string? orgName, ProductAttribution? product = null)` unchanged in signature; its text gains the sentence.

- [ ] **Step 1: Failing test** `The_name_line_says_the_model_and_provider`:
  - `Jules` with `Provider = "chatgpt"`, `Model = "gpt-6-luna"` → `NameLine(...)` ends with `` Labs. Your model is `gpt-6-luna`, from the provider `chatgpt`. ``
  - `Model = " "` → ends with `Labs.` (no sentence).
  - `Model = "a\nb"` → contains `` `a b` ``; `Model = "a`b"` → contains `` `a'b` ``; `Provider = ""` → ends with `` Your model is `gpt-6-luna`. ``
- [ ] **Step 2:** `dotnet test tests/Meshstead.Core.Tests --filter "FullyQualifiedName~PromptBuilderTests"` → the new test FAILS.
- [ ] **Step 3:** Implement in `NameLine`; update the doc comment's example.
- [ ] **Step 4:** Same filter → PASS. Update the tests that pin the head past the attribution (ruling 1).
- [ ] **Step 5:** Full Core and Web suites on APPSVR2 (Web: `AgentPlatformPromptTests`, `SpeakerTests` read the name line). Commit `feat: an agent is told its model and provider`.
