# Skill Sharing Words Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A person knows what sharing a skill does before they do it, sees afterwards that it is shared, and can stop.

**Owner (Jeff, 2026-11-25):** "What actually happens when I 'share' a skill from the skills page? There's no indication it is shared or even an explanation of what that does.. 'share' would indicate it could be used by either other agents or other people... I think it just makes it usable in shared rooms, and that's fine, but... UX."

**Architecture:** Words and state on the page only. The server already answers all of it: `SkillRow.sharedVersion` (the version last shared, while the shared copy is live and the reader may see it), and the shared copy is a row of its own with the same name and `reach: 'agent'`.

**Tech Stack:** Vue 3 with TanStack Query. No server change.

**Spec:** `docs/superpowers/plans/2026-11-25-skills-page.md`.

## What sharing does (unchanged)

It copies the name, description, steps and files, never the note, to a skill of the agent's own. Everyone in the org who talks with that agent, in private or in a room, may have it used and may read it (tags still hide it). Other agents never have it. The original stays in its chat and is the one used there; a later change to it reaches the copy only when it is shared again.

## Global Constraints

- The words name the agent (`{agent}`, its display name) and never say "share with" alone.
- Stopping acts on the copy only: the same Delete the copy's row has (an admin), or the sharer's Undo, which stays where it is.
- Tests: what a person would write.

### Task 1: the page

**Files:** `web/src/features/settings/{skillsApi.ts,pages/SkillsPage.vue}`, `web/tests/SkillsPage.spec.ts`, `README.md`.

**Interfaces:** `SkillRow` gains `sharedVersion: number | null` in TypeScript.

- [ ] Failing tests:
  - the button reads `Use in all of {agent}'s chats`; its step says who will have it (everyone who talks with {agent}, in their private chats too), that other agents will not, that the note stays here, and that later changes need sharing again;
  - an original with `sharedVersion` equal to `version` reads `Your private chat · also in all of {agent}'s chats`, a lower one `... · changed since it was shared`, and null neither;
  - the original's dialog has `View the shared copy`, which opens the copy's row;
  - the copy's row reads `In all of {agent}'s chats`, its Delete button `Stop using it everywhere`, and its confirm that the chats with their own copy keep it;
  - the "ready" line's button reads the same as the dialog's.
- [ ] Implement. README "Skills" says what sharing does, in the words above. Vue suite and typecheck. Commit.

Deploy: core only (the page is in it).
