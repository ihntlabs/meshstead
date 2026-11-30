# Roadmap: replacing Hermes, in order — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Put the owner's 2026-11-30 prioritization of the remaining Hermes uses into `docs/handoff/roadmap.md`, so "take the first item not done" reaches delivery, Telegram, mail and the board.

**Architecture:** Docs only. One new section (5b) after 5a, and two one-line edits that point at it. No code.

**Tech Stack:** Markdown.

**Spec:** the conversation of 2026-11-30 with the owner, and the audit it reviewed (`hermes-audit-2026-11-30.md`, kept outside the
repository because it names the homelab). The standing designs it argues from: `docs/release-0.1.0.md`,
`docs/superpowers/specs/2026-11-10-hermes-parity-roadmap-design.md`, `docs/superpowers/specs/2026-11-16-scheduling-design.md`.

## Global Constraints

- Owner rulings, verbatim in meaning: **0.1.0 does not ship first**; **Hermes's memories are imported once into Meshstead's own memory "to really test our own memory provider"**, with no Hindsight provider; **agent collaboration and the work board go together**, as one item.
- Generic naming: no names of the owner's household or devices' brand names in the new text. Features are named by what they do.
- Claims about the code must hold on `origin/dev` (`b348ed08`): no web push, no provider fallback, no search over past conversations; in-tree plugins implement `IMeshsteadPlugin` (`Meshstead.Plugins.GitHub`, `Meshstead.Plugins.HomeAssistant`); the platform prompt says an agent's message never starts another agent's turn.
- Nothing in 5b is designed yet; each item gets its own design, plan and Codex review before it is built.

## Codex review (2026-11-30)

Five findings, all taken: section 2's open fixes and the S2/S3 designs named in 5b's intro; web push credited to the main
design; the browser is an MCP server with approvals in core (parity design and release plan agree); household and device details
trimmed. Left as it is: 5a item 5's "memory in downloads" (there since deploy 22; meaning unclear, the owner's to say).

## Review Focus

- The order of 5a's open items against 5b: a reader taking "the first not done" must not be left with two competing lists.
- A claim in 5b that the code or the standing designs contradict.
- A personal detail that slipped into the generic text.

---

### Task 1: Write 5b and the two pointers

**Files:**
- Modify: `docs/handoff/roadmap.md` (insert 5b before `### 6. microVM deferred work`; edit 5a item 5's first line; edit section 8)

- [ ] **Step 1: Insert this section before `### 6. microVM deferred work (do only when needed or asked)`**

```markdown
### 5b. Replacing Hermes, in order (owner, 2026-11-30)

From an audit of everything the owner uses Hermes for (2026-11-30; the report is kept outside the repository because it names the
homelab). Rulings that day: **0.1.0 does not ship first**, so these come before a public release (section 8); **Hermes's memories
are imported once into Meshstead's own memory**, to test it on real data, and no Hindsight provider is built; **agent collaboration
and the work board go together**, as one item.

Where things live: **the contract is core, the outside service is a plugin.** Core is what enforces a promise (who is speaking, who
may see what, approvals, delivery and quiet hours) and the contracts plugins attach to. A plugin covers one outside service, as
`Meshstead.Plugins.GitHub` and `Meshstead.Plugins.HomeAssistant` do (in-tree, `IMeshsteadPlugin`). A channel is a plugin on the
channel contract, which can also run out of process. Small outside services are skills and scripts in a workspace, not plugins.

This list replaces the order of 5a's open items 4, 5 (its next steps) and 7. 5a's items 6 (the test cut) and 8 (a hosted sandbox),
and SSH hosts, are taken when the owner asks. Section 2's two open small fixes ride along with any PR and block nothing. Take the
first not done. Items 2 (S2) and 6 (S3) have a design, `2026-11-16-scheduling-design.md`; the rest have none yet. Fallback goes
before S2, which that spec had as next. "Both" means the owner's own use and any install; "product" means any install; "owner"
means this deployment only.

1. **Provider fallback chain** (core; both; small). When a provider fails, the turn moves to the next one in the agent's chain.
   Hermes falls back to another model; Meshstead has nothing (parity M1d).
2. **Delivery to a person** (core, then a plugin; both; large). Scheduling S2: delivery to a person, quiet hours, delivery classes,
   job yolo and one shadowed job. Web push notifications (the main design's "web push later" for the PWA), so delivery needs no
   channel. Then the
   channel contract and link codes (core) and Telegram as the first channel (an in-tree plugin).
3. **Outside services on an allow-list, with the guard adding credentials** (core; both; medium). 5a item 5's "commands reaching an
   outside service" and 5a item 7, together. This is what lets small services (notes, recipes, a printer, DNS filtering) be skills
   and scripts instead of plugins.
4. **Mail and calendar** (plugins; both; large). Standards first, JMAP and IMAP, then CalDAV; Google's own APIs after, since a
   self-hoster cannot easily get a Google OAuth app approved. Core gains a general "something arrived" trigger for jobs (S4's
   `new_mail`, made general). Then the morning brief, mail triage and the mail sweep are ported as jobs.
5. **Home Assistant tools** (plugin; both; small to medium). Was 5a item 4: the plugin has no tools and no way to connect it.
6. **Shared-room jobs** (core; both; medium). Scheduling S3: a job that posts to a shared room, read in the web app (password
   sign-in made that workable for people without passkeys).
7. **MCP client, then a browser over it** (the client is core, the browser an MCP server; product; medium each). The browser's
   approvals and per-person browser profiles live in core (release plan, 0.3).
8. **Search past conversations** (core; product; small to medium). Through the read path, so it finds only what the audience may see.
   Hermes has `session_search`; Meshstead has none.
9. **Import Hermes's memories** (owner; small to medium). A one-time import of the Hindsight banks and the MEMORY.md and USER notes
   into Meshstead's memory, each as its agent's own, to test our memory on real data.
10. **Agent teams and the work board, together** (core, with plugins on top; product; large). Agents hand work to each other through
    cards. The card names the person whose authority it runs under (approval cards go to them), carries a budget and a record of who
    handled it (so a card bouncing between agents stops), and belongs to a room (the visibility rule holds). Delegation, with each
    result returned exactly once. Issue-tracker and coding-agent dispatch are plugins on top (parity M4). Today an agent's message
    never starts another agent's turn; only a person brings one in.
11. **The owner's tail** (owner; last). Devices on an OpenAI-compatible endpoint, each linked to a person, and voice; a Teams adapter; an invoicing connection (money, so approval cards); the agent's own mailbox (needs a fresh
    design; the 2026-11-15 one is archived); porting the skills once the tools they need exist. Host scripts stay host cron, not
    Meshstead.

Later, product, not ordered: plugin loading and the published SDK (when a plugin from outside is wanted; first-party plugins work
without it); more channels (Discord, Matrix, Slack) over the out-of-process protocol; vision input (core) and image generation (a
plugin); the secrets-provider contract (core) with a Bitwarden plugin; result cards (0.2) in place of the desktop app's panes and widgets.
```

- [ ] **Step 2: In 5a item 5, replace `Next for it: the Hindsight provider,` with `Next for it: a one-time import of Hermes's memories (5b item 9; owner, 2026-11-30: no Hindsight provider),`**

- [ ] **Step 3: In section 8, add after its heading the line `After 5b: 0.1.0 does not ship first (owner, 2026-11-30).`**

- [ ] **Step 4: Check**

Run: `grep -n -E "^### 5b|5b item 9|After 5b" docs/handoff/roadmap.md`
Expected: three lines, in that order.
Run: `grep -n -i -E "amanda|jibo|ocuclaw|faceclaw|jules@|atlas|mercury|trmnl" docs/handoff/roadmap.md`, and compare against the same grep on `origin/dev`.
Expected: no new lines.

- [ ] **Step 5: Commit, push the branch, open a PR to `dev`**

```bash
git add docs/handoff/roadmap.md docs/superpowers/plans/2026-11-30-roadmap-hermes-priorities.md
git commit -m "docs(roadmap): replacing Hermes, in order (5b)"
```
