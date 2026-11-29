# Sandbox image without its own /etc/localtime: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** The sandbox's nightly workspace backups run at the host's local hour, as the T13 spec says, not at that hour in UTC.

**Architecture:** One line in the sandbox image's runtime stage, one guard test, no product code.

**Tech Stack:** Dockerfile; xUnit text test over `deploy/sandbox.Dockerfile`.

**Spec:** `docs/superpowers/specs/2026-11-28-workspace-backups-and-history-design.md` (the hour means what the owner's clock says).

## Why (found at deploy 36, 2026-11-28, revision `9439f56`)

The `aspnet:10.0` base image ships `/etc/localtime` as a symlink to `/usr/share/zoneinfo//UTC`. Docker resolves a bind's
target inside the container, so compose's `/etc/localtime` bind landed on the image's `/usr/share/zoneinfo/UTC` file. The symlink
still says `UTC`, and .NET takes the zone's id from the symlink and answers plain UTC. The sandbox logged
`Workspace backups run nightly at 03:30 (UTC)`; the host is America/New_York, so the first night would run at 22:30 local.

Probed on APPSVR2 with a throwaway image built from `meshstead-sandbox:local` and a 3-line .NET program printing
`TimeZoneInfo.Local`:

| Image | Bind | `TimeZoneInfo.Local` |
|---|---|---|
| as built | yes | `UTC`, +00:00 (the bug) |
| `rm -f /etc/localtime` | yes | `America/New_York`, -05:00, summer -04:00; 08:30Z → 03:30 |
| `rm -f /etc/localtime` | no | `UTC` (a host without the bind is unchanged) |

## Global Constraints

- The compose bind stays as PR #234 left it (read-only, `create_host_path: false`, the seal test's third mount).
- No `TZ` variable (an empty `TZ` means UTC; a set one would need a new `.env` value the installer must keep right).
- The line goes in the runtime stage, before `USER app` (removing the file needs root).

## Review Focus

1. The container's root filesystem is read-only (`read_only: true`): Docker makes the missing bind target before that applies.
   Probed with `--read-only` above: the bind lands as a regular file, `/etc/localtime`.
2. Nothing else in the image reads `/etc/localtime` expecting the symlink (the guest image is built from the runtime image, not this
   one; the core image is separate).

Codex round 1 (2026-11-28): no Critical or Important. Minor 1 taken: the deploy check probes the offsets (winter -05:00, summer -04:00),
not only the logged id, which can be an alias. Minor 2 and 3 need no change (the admin's times follow; a run without the bind is UTC, and
compose refuses a host without the file).

---

### Task 1: The image and its guard

**Files:**
- Modify: `deploy/sandbox.Dockerfile` (runtime stage)
- Modify: `tests/Meshstead.Sandbox.Containers.Tests/Seal/ComposeSealTests.cs` (one fact beside the mount fact)

- [ ] **Step 1: The test.** `the_sandbox_image_leaves_etc_localtime_to_the_bind`: in `deploy/sandbox.Dockerfile`, after the last
  `FROM` and before `USER app`, a `RUN` line contains `rm -f /etc/localtime`.

- [ ] **Step 2: Run it.** `remote-test.sh <wt> tests/Meshstead.Sandbox.Containers.Tests --filter-method "*leaves_etc_localtime*"`
  Expected: FAIL (no such line).

- [ ] **Step 3: The line.** In the runtime stage, beside the apt line: remove `/etc/localtime`, with a comment saying why (the base
  image's symlink names UTC, which .NET believes over the bound file's rules; compose binds the host's file in its place).

- [ ] **Step 4: Run it.** Same command, then the Containers suite. Expected: PASS, 0 failed.

- [ ] **Step 5: Commit**, PR to `dev`. At deploy: rebuild the sandbox image, recreate the sandbox, and check that its log names the host's zone, and probe
  `TimeZoneInfo.Local`'s winter and summer offsets in a throwaway container from the new image with the same bind.
