# Say What The Network Reaches Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent says plainly what its commands reach: the public internet over https, and no other machine.

**Found (Jeff, live, 2026-11-25):** asked about a weekly backup, Bill answered "I can't reach any machine outside this workspace". Commands reach the public internet over https (the network was on and in use); they do not reach the local network or use SSH (`EgressDecision` is always given no internal destination). The prompt says the first in one paragraph and "A database on another machine can't be reached" in another, and nothing joins them.

**Architecture:** Words only, in `PlatformPrompt`'s workspace block.

**Spec:** README "The sandbox" (Network: "ssh, ping, plain http, other ports and the local network do not").

## Global Constraints

- The block stays one text for every workspace; nothing in it is per org. "Unless an admin has turned the network off" stays.
- It speaks of commands only: `web_fetch`, `web_search` and connections have their own rules.

### Task 1

**Files:** `src/Meshstead.Agent/Turns/PlatformPrompt.cs`.

- [ ] Replace `Commands reach the internet through a proxy, over https on port 443 only, unless an admin has turned the network off.` with: `Commands reach public sites on the internet through a proxy, over https on port 443 only, unless an admin has turned the network off. They can't reach other machines on the local network, and ssh, plain http and other ports don't work. When someone asks what you can reach, say both: public sites over https yes, their own machines no.`
- [ ] Remove `A database on another machine can't be reached. ` from the paragraph above it: the line now says it for every machine.
- [ ] The prompt's own tests (Core and Web `*Prompt*`). No new test: it is wording. Commit.

Deploy: core only, with the next one.
