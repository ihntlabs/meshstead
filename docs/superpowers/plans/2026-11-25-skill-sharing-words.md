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
  - the button, in the dialog and on the "ready" line, reads `Use in all of {agent}'s chats`; the ready line says `looks safe to use in all of {agent}'s chats`;
  - its step says: everyone who talks with {agent} gets it, in their private chats and in shared rooms, unless a tag rule hides it, and people in the organization can read it here; other agents never get it; the note stays; a copy already there is replaced; later changes need this again;
  - an original with a `sharedVersion` reads `Your private chat · a copy is in all of {agent}'s chats`, and with one below `version` also `· changed since`; with null neither;
  - that original's dialog has `View the shared copy`, which opens the list's row of that name with `reach: 'agent'` (no button when the list has none);
  - the copy's row reads `In all of {agent}'s chats`, its Delete button `Delete the shared copy`, and the confirm says it and its history are gone from all of {agent}'s chats for good and that chats with their own copy keep it. Undo on it is as it was.
- [ ] Implement. README "Skills" says what sharing does, in the words above. Vue suite and typecheck. Commit.

## Codex review (2026-11-25, verdict: revise)

Taken: what is said is true of tags, of people who only read, of a copy already there, and of `sharedVersion` as history (an admin may have edited the copy: the line says a copy is there, not that they are equal); Delete's words. Not taken: "Share for {agent}" (the owner liked "Use in all of Bill's chats").

Deploy: core only (the page is in it).
