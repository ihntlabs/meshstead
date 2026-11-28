# Sandbox time-zone mount under the seal: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** The `/etc/localtime` bind that T13 (PR #233) gave the sandbox passes the compose seal: it can never make a host path, and
the seal test names it as the sandbox's one read-only extra mount.

**Architecture:** One compose change and one seal-test change. No product code.

**Tech Stack:** Docker Compose YAML; xUnit seal tests over the parsed compose file (`ComposeSealTests`, `ComposeFile.Mount`).

**Spec:** `docs/superpowers/specs/2026-11-28-workspace-backups-and-history-design.md` (the sandbox gets the host's time zone,
`/etc/localtime` read-only). This plan corrects how that mount is written; it changes nothing the spec decided.

## Why

Deploy 36 stopped at its gate: `ComposeSealTests.the_sandbox_mounts_only_the_podman_folder_and_the_egress_folder` failed on
`8ae5307`. T13 added the bind in the short-hand long form without `bind: create_host_path: false`, so:

- the seal test, which pins the sandbox's mounts exactly, fails;
- on a host without `/etc/localtime`, Compose would create it as a root-owned empty folder on the host, the outcome the seal's
  long-form rule exists to forbid for the other two mounts.

## Global Constraints

- The sandbox's mounts stay an exact list: the Podman folder, the egress folder, and now `/etc/localtime` → `/etc/localtime`,
  read-only, never creating its host path. No other mount, no wider path (not `/etc`, not `/usr/share/zoneinfo`).
- No `TZ` variable (the compose comment's reason stands: an empty `TZ` means UTC).
- A host without `/etc/localtime` fails the sandbox's start with Compose's own error. Ruling: loud failure over a silent UTC
  schedule or a created host folder — cost if wrong: an installer on such a host must create the file (or symlink it to a zone) before
  starting; the README's backup section says so in one line.

## Review Focus

1. A host where `/etc/localtime` is a symlink (Ubuntu, Debian): the bind follows it; the container sees the zone file. Expected to
   work unchanged; deploy 36's post-deploy check reads the zone the sandbox logs.
2. The microVM override (`compose.microvm.yaml`) adds `/run/meshstead-egress/vm/shared` and shadows `/run/podman`; the seal test reads
   `compose.yaml` alone, so at deploy time `docker compose config` on the staged tree must list exactly four sandbox mounts, among
   them `/etc/localtime` read-only (Codex round 1, finding 1).

Codex round 1 (2026-11-28): 1 Important (the merged microVM mount list: added above as a deploy-time check), 3 Minor (the mount
record is right; the bind follows a symlinked `/etc/localtime` and fails on a missing one; the README inventory, the seal class
summary and the spec's `TZ` wording: all three fixed in Task 1).

---

### Task 1: The mount and its seal

**Files:**
- Modify: `deploy/compose.yaml` (the sandbox's `/etc/localtime` bind)
- Modify: `tests/Meshstead.Sandbox.Containers.Tests/Seal/ComposeSealTests.cs` (the sandbox's mount list)
- Modify: `README.md` (one line in the backups section: the host needs `/etc/localtime`)

- [ ] **Step 1: The test.** Rename the fact to `the_sandbox_mounts_only_the_podman_folder_the_egress_folder_and_the_time_zone` and
  pin the third mount:

```csharp
new ComposeFile.Mount("/etc/localtime", "/etc/localtime", CreatesHostPath: false, ReadOnly: true),
```

  Its comment says why: read-only, the host's zone for the backup hour, and a missing file fails the start.

- [ ] **Step 2: Run it.** `remote-test.sh <wt> tests/Meshstead.Sandbox.Containers.Tests --filter-method "*the_sandbox_mounts_only*"`
  Expected: FAIL, the actual third mount has `CreatesHostPath = True`.

- [ ] **Step 3: The mount.** Add `bind: create_host_path: false` to the bind in `deploy/compose.yaml`; extend its comment
  ("long form, so a host without the file fails the start instead of gaining a folder there"). Add the README line.

- [ ] **Step 4: Run it.** Same command. Expected: PASS. Then the whole Containers suite
  (`remote-test.sh <wt> tests/Meshstead.Sandbox.Containers.Tests`). Expected: 0 failed. `docker compose config` on the
  staged tree on APPSVR2 is checked at deploy time (step 2 of the routine), not here.

- [ ] **Step 5: Commit** and open a PR to `dev`.
