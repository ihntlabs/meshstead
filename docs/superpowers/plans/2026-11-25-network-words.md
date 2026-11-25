# Say What The Network Reaches Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent says plainly what its commands reach: the public internet over https, and no other machine.

**Found (Jeff, live, 2026-11-25):** asked about a weekly backup, Bill answered "I can't reach any machine outside this workspace". Commands reach the public internet over https (the network was on and in use); they do not reach the local network or use SSH (`EgressDecision` is always given no internal destination). The prompt says the first in one paragraph and "A database on another machine can't be reached" in another, and nothing joins them.

**Architecture:** Words only, in `PlatformPrompt`'s workspace block.

**Spec:** README "The sandbox" (Network: "ssh, ping, plain http, other ports and the local network do not").

## Global Constraints

- The block stays one text for every workspace; nothing in it is per org. "Unless an admin has turned the network off" stays.
- It speaks of commands only: `web_fetch`, `web_search` and connections have their own rules.

## Codex review (2026-11-25, verdict: revise)

Taken: public addresses on port 443 rather than "https only" and "no other machine" (the proxy does not look inside 443, and a public service there works); localhost said; https remotes said; the repeating third sentence dropped. The owner's note: external databases are to become reachable, with approval (roadmap).

### Task 1

**Files:** `src/Meshstead.Agent/Turns/PlatformPrompt.cs`.

- [ ] Replace `Commands reach the internet through a proxy, over https on port 443 only, unless an admin has turned the network off.` with: `When workspace network is on, commands reach public internet addresses through a proxy, on port 443 only: https sites, and git over https. Private and local network addresses, ssh, plain http and other ports are refused; this workspace's own localhost always works.`
- [ ] Replace `A database on another machine can't be reached.` with `Reach it on localhost.`
- [ ] The prompt's own tests (Core and Web `*Prompt*`). No new test: it is wording. Commit.

Deploy: core only, with the next one.
