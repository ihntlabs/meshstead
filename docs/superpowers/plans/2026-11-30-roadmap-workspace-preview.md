# Roadmap: live preview of a workspace's web app — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Put the owner's 2026-11-30 ruling ("A goes in the roadmap") into `docs/handoff/roadmap.md` as 5b item 3, right after delivery.

**Architecture:** Docs only. One new item in 5b, the items after it renumbered, and the two places that cite an item by number
updated. No code.

**Tech Stack:** Markdown.

**Spec:** the conversation of 2026-11-30 with the owner. An agent can build a whole web app in its workspace, but nobody can open
it: a workspace microVM has no inbound IP network (core reaches the guest only through the sandbox service, which opens
authenticated per-request vsock connections), the microVM prompt says "reach a service at localhost:<port>" and "-p publishing does
nothing" (`src/Meshstead.Agent/Turns/PlatformPrompt.cs`), and a shared HTML file is shown as its text or offered as a download,
never run (`src/Meshstead.Core/Artifacts/MediaSniffer.cs`). Option A was offered: a live preview relayed by
core into the VM, for the people who may see that workspace, on an expiring link, with the app isolated from the Meshstead session.
Option B (a static build published as files) was offered as a follow-up. A tunnel out and an opening into the VM were offered as
rejected. The owner: "A goes in the roadmap." Placement was offered as "right after delivery, or ahead of it if you'll use it
sooner"; the owner did not choose ahead, so it goes after.

**Found while planning:** previews are already designed, as dev workspaces slice D4
(`docs/superpowers/specs/2026-11-12-dev-workspaces-design.md` §7 and
`docs/superpowers/specs/2026-11-17-dev-workspaces-reconciliation.md` C11 and its slice table): one host per preview under a
wildcard domain that is a different site from Meshstead's (or `<label>.localhost` for local installs), a single-use ticket, a
`__Host-` cookie, an interstitial, header hygiene, the network-off CSP, declared ports only, and a `preview` card. D4 may not ship
before D3's declared servers exist (dev design 331-332). Neither is built, and both were written for containers (the tunnel runs
over `control.sock`), so the item points at that design and says it is re-read for microVMs before it is planned.

## Global Constraints

- Generic naming: the item is named by what it does; no agent or household names.
- Claims about the code must hold on `origin/dev` (`46f8d28a`): no port forwarding or preview exists under `src/`.
- The item cites the standing design (D4, and D3 before it) rather than restating it, and names what it costs an install (a
  wildcard domain and certificate, except local installs).
- Executed plans under `docs/superpowers/plans/` are records of their day and are not renumbered.

## Codex review (2026-11-30)

Round 1, five findings, all taken: previews are already designed (dev D4, needing D3), so the item cites that design; "no inbound"
is about IP networking (core reaches the guest through the sandbox's vsock connections); the prompt quote is the microVM one; a
shared HTML file may be offered as a download instead of shown as text. Its finding that the 2026-11-30 roadmap plan's numbers go
stale is answered by the rule above: executed plans are records.

Round 2, three findings, all taken: "no inbound IP connection" (the guest accepts the host's vsock); isolation rests on a
separate site and on keeping Meshstead's cookies out, which the item now says; 5b's intro no longer says the rest have no design.

## Review Focus

- A reference to a 5b item by number, anywhere in `docs/`, left pointing at the wrong item after the renumbering.
- A claim in the new item that the code contradicts.

---

### Task 1: Add 5b item 3 and renumber

**Files:**
- Modify: `docs/handoff/roadmap.md`

- [ ] **Step 1: Insert this item after 5b item 2 (Delivery to a person) and before `3. **Outside services`**

```markdown
3. **Live preview of a workspace's web app** (core; both; medium to large). An agent can build a whole web app in its workspace,
   but nobody can open it: the microVM takes no inbound IP connection, and a shared HTML file is never run. Designed as dev
   workspaces slice D4 (`2026-11-12-dev-workspaces-design.md` §7, reconciliation C11): people who may see the room open the app
   on its own preview host, under a domain that is a different site from Meshstead's, with Meshstead's cookies kept out of the
   app's requests, a ticket, an interstitial and declared ports only. It needs D3's declared servers first. Neither is built, and
   both were written for containers, so they are re-read for microVMs before planning. An install other than a local one needs
   that second domain, with a wildcard record and certificate. A static build published as files, served while the VM sleeps,
   can follow. Not a tunnel out, and not an opening into the VM (owner, 2026-11-30).
```

- [ ] **Step 2: Renumber the old items 3 to 11 as 4 to 12.**

- [ ] **Step 3: Update the two citations by number**

- In 5b's intro, `Items 2 (S2) and 6 (S3) have a design, `2026-11-16-scheduling-design.md`; the rest have none yet.` becomes
  `Items 2 (S2) and 7 (S3) have a design, `2026-11-16-scheduling-design.md`, and item 3 has dev workspaces D4; the rest have none yet.`
- In 5a item 5, `(5b item 9;` becomes `(5b item 10;`.

- [ ] **Step 4: Check**

Run: `grep -n -E "^(1[0-2]|[1-9])\. \*\*" docs/handoff/roadmap.md | sed -n '/Provider fallback/,/owner.s tail/p'`
Expected: twelve lines numbered 1 to 12, item 3 the live preview, item 12 the owner's tail.
Run: `grep -rn -E "5b item [0-9]+|Items 2 \(S2\) and [0-9]+" docs/ | grep -v docs/superpowers/plans/` (executed plans are records, left as written)
Expected: `5b item 10` (Hindsight import), `Items 2 (S2) and 7 (S3)`, and the provider-fallback spec's `5b item 1`; nothing else.

- [ ] **Step 5: Commit, push the branch, open a PR to `dev`**

```bash
git add docs/handoff/roadmap.md docs/superpowers/plans/2026-11-30-roadmap-workspace-preview.md
git commit -m "docs(roadmap): live preview of a workspace's web app (5b item 3)"
```
