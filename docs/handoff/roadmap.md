# Roadmap

Written 2026-11-20. Order matters: take the first item that is not done. Sizes are rough token costs for the whole item
(implementation, review, one fix round), because the owner's budget is tight; "strong" means the strongest model you have.

## State

- origin/dev: `e71eae1` (microVM backend plus the workspace changes/files panel and sandbox protocol 5; the container backend remains behind the seam).
- Live on APPSVR2: see "Live" at the end of this page (updated at each deploy).
- Test accounts and hosts: see `deployment-reference.md`.

### What exists in the microVM backend (merged, behind `Sandbox:Backend`)

Seam (`IMachineBackend`, `IWorkspaceStore`, `IEgressPlacement`, neutral `SandboxRunner`), `MicroVmBackend` (cloud-hypervisor
children of the service, block-device root plus a per-workspace sparse ext4 image, own guest agent over vsock), `MicroVmDoctor`
and `BackendSelection`, `deploy/vm/setup.sh` + `deploy/build-runtime.sh` + `deploy/compose.microvm.yaml`, takeover and
quarantine of a compromised guest, and egress over hybrid vsock with a forwarder in the guest. Not built: undo, sleep/wake
beyond what exists, nested containers in a guest, migration and backups, the `auto` default. Read the plan for the why.

## Work, in order

### 1. First microVM deploy: DONE and verified 2026-11-20

Deployed (details under "Live"). The sandbox reports `Isolation: microVM`, "Every microVM check passed", and the hardening checks
passed. The remaining checks are now done:

- A real UI turn as the test person "Claude" in a private Bill chat ran three separate terminal calls. All exited 0: a file was
  written and read, `curl` reached `https://example.com/` through `example.com:443`, and a later call read the same file and
  reported guest kernel `6.16.9+`. This proves the allowed egress path and persistence across calls, not only the refused path.
- The refused checkpoint is visible through the API with `canUndo: false`, `canRedo: false`, `whyNot: null` and
  `changedFiles: false`; the current `WorkspaceUndo` component renders no card for it. Item 3 must add the intended no-undo
  changed-files card rather than assume a no-button variant already exists.
- Jeff approved pinning the installation. `.env` now has `MESHSTEAD_SANDBOX_BACKEND=microvm`; the recreated sandbox is healthy
  and still reports `isolation: microvm` with every check passed. The configured semantics are to refuse to start rather than
  fall back to containers; that refusal path was not exercised.
- The preview warning was corrected in PR #175 and deployed in deploy 15: it now says "microVM preview: no undo yet."

### 2. Small product fixes (each under 0.3M)

- DONE, PR #173 and deploy 15: P-1 retries `PodmanBackend.InspectAsync`, `RemoveContainerAsync` and
  `PodmanExecSession.ExitCodeAsync` once when an idle-exiting `podman.socket` drops the request with `HttpRequestException`.
  Other errors are not retried; persistent transport failures stay failure-closed.
- DONE, PR #174 and deploy 15: `DatabaseBlipTests` waits for the error-queue Error log line because Wolverine records the
  tracked-session event just before writing that line. The full Web suite is green.
- DONE, PR #175 and deploy 15: `MicroVmBackend.PreviewWarning` is now "microVM preview: no undo yet."
- mise `curl` timeout in the runtime image (a PR was started; check the branch list).
- README threat-model read-through against what is now built.

### 3. What a turn changed, and a files panel: DONE and deployed 2026-11-22

Design: `docs/superpowers/specs/2026-11-20-workspace-changes-design.md`. Plan PR #177; implementation PRs #178-#181. The
manifest baseline/diff and changed-files card, three authorized read-only endpoints, desktop/phone files panel and protocol-5
fingerprint retirement are merged and live as deploy 16 (`e71eae1`). Exact-revision backend/frontend gates, real container
Playwright, live microVM manifests and live desktop/phone UI all passed. Core+sandbox deployed together. The next decision is
item 4; do not resume its parked branch without Jeff's say-so.

### 4. Undo on microVMs: decide after item 3

Branch `feat/microvm-t10-undo` (worktree `/home/jeff/source/porchlight-wt/microvm-t10`, unpushed; commits 803b6a2, 1236b1a,
based on bbeedfa) holds a finished-but-unreviewed implementation: freeze the guest filesystem, reflink-or-sparse copy of the
image, crash-safe restore, a 5 GB floor, `.partial` sweep at start. It needs a strong-model review before it can merge and
conflicts by one line (the preview-warning text) with dev. The owner asked whether undo is worth the machinery, given the
card shows no content. Do not resume it, merge it or delete it without his say-so. If kept, a per-file content diff can read
the pre-turn image; if dropped, a shadow repository outside `/workspace` is the other source for content diffs.

### 5. Credentials and git without a direct mount (backlog, after the default flip)

Design exists: connections and secrets spec (`docs/superpowers/specs/2026-11-15-connections-and-secrets-design.md`, section
C6 "placeholder mode") and the egress spec: the egress proxy outside the sandbox swaps the real secret into headers for that
secret's allowed hosts, so a machine never holds a token. A git write path rides on it. Not started.

### 6. microVM deferred work (do only when needed or asked)

- T6a: measure discard/io_uring disk growth (optional; the decision to accept growth is already made).
- T7 remainder: wire the rest of the shared contract suite to microVMs.
- T11: sleep/wake/memory beyond what exists; T12: rooms and nested containers in a guest (there is no root in a room VM).
- T13: migration (with the service stopped and verified) and backups (freeze, copy, thaw, compressed); it measures the
  undo/backup disk cost the owner asked to see before the default flips.
- T14: `auto` picks microVM where KVM is usable (x86_64 only). One-way door: once workspaces live in microVMs, a failing
  doctor under `auto` makes the sandbox refuse to run rather than fall back to stale volumes.
- Doctor check 5 (memory cap) limit: an upgrade must re-run `deploy/build-runtime.sh`.

### 7. Housekeeping

- Remove merged worktrees by exact name only (`git worktree list`; never glob): `microvm-t3` .. `microvm-t9`, `t6-1`, `t6-2`,
  `t8`, and old remote-test folders under `~/remote-tests` on APPSVR2 and the test account.
- Push the microVM plan branch (`docs/microvm-plan`, local) through the PR recipe so the plan is in the repository.
- `loginctl disable-linger meshstead-vmtest` when the test account is no longer needed (host change: needs the owner's yes).
- Update the architecture artifact (`https://claude.ai/artifact/HvUhreksGh9UuGeJykk3sa`, reflects plan revision 3).

### 8. Before a public release

Hidden-Unicode scan, secret scan of history, strip internal docs (`docs/handoff/` names the homelab), decide on CI (there is
none), licences, the open design items in `docs/superpowers`, and a review at each milestone.

## Live

Updated at each deploy by whoever deploys.

- 2026-11-22 after deploy 16: revision `e71eae1` (workspace changes/files panel and protocol 5, PRs #178-#181), sandbox still
  pinned to microVMs with the same 14 GB / 23 CPU shared cap. Core+sandbox built and deployed together. Gate on the exact merged
  commit: Core 2086/2086, Sandbox 439/439, Sandbox.Containers 456 pass + 6 expected skips, Web 2932/2932, MicroVm 232 pass + 3
  expected skips, web 690/690 and typecheck clean; all nine reviewed goldens verified. Real container-host Playwright 6/6 passed
  on the merged revision. Rollback: images `meshstead:123e7f2`, `meshstead-sandbox:123e7f2`, sandbox-account runtime
  `localhost/meshstead-sandbox-runtime:123e7f2`, tree `~/rollback/porchlight-123e7f2`, dump
  `/srv/porchlight/backups/meshstead-pre-e71eae1.dump` (323 entries, 802K). Checked: `/` and `/healthz` 200, `/api/rooms` and
  `/api/jobs` 401, the new thread-workspaces route 401 rather than 404; all three containers healthy with restarts 0; dead
  letters 0; people/rooms/checkpoints counts 3/4/23; `mt_doc_turnbaseline` exists; jobs-tick started; current core logs clean.
  Sandbox status says protocol 5, `isolation: microvm`, every check passed and the warning remains exactly
  `microVM preview: no undo yet.` A throwaway live microVM workspace proved manifest add/read/modify/delete and was deleted
  (204). Through the real UI as test person Claude in a private Bill chat, one write turn produced "Bill changed 1 file:
  deploy-e71eae1.txt"; the Files panel showed its Changed badge and current text with no download link at 1280px and in a
  full-width 360px phone sheet. The test file remains in that private test workspace. No schema/boot-unit change and no reboot.
  Compose exec/up were run from `/srv/porchlight/deploy` with `--project-directory`; invoking them from `/home/jeff` with the
  flag alone failed to find compose.yaml, so use the proven working-directory form below.
  Always run compose from `/srv/porchlight/deploy` with `--project-directory /srv/porchlight/deploy` here.
- 2026-11-21 after deploy 15: revision `123e7f2` (PRs #173-#175), sandbox still pinned to microVMs with the same 14 GB / 23 CPU
  shared cap. Gate on the exact deployed commit: Core 2061/2061, Sandbox 402/402, Sandbox.Containers 468 pass + 6 skipped,
  Web 2861/2861, MicroVm 227 pass + 3 skipped. All failures were 0; the skips are the existing network/environment-gated rows.
  Rollback: images `meshstead:6d5eaca`, `meshstead-sandbox:6d5eaca`, runtime
  `localhost/meshstead-sandbox-runtime:6d5eaca` (in the sandbox account's Podman), tree
  `~/rollback/porchlight-6d5eaca`, dump `/srv/porchlight/backups/meshstead-pre-123e7f2.dump` (323 entries).
  Checked: `/` and `/healthz` 200, `/api/rooms` and `/api/jobs` 401; core and sandbox healthy; restarts 0; dead letters 0;
  `wolverine-recurring-timer:///jobs-tick` started; sandbox status says `isolation: microvm`, every check passed and the warning
  is now exactly `microVM preview: no undo yet.` A throwaway guest command exited 0 and returned kernel `6.16.9+` and
  `deploy15-ok`; its workspace was then deleted. No schema or boot-unit change; reboot remains untested.
  Always run compose with `--project-directory /srv/porchlight/deploy` here.
- 2026-11-20 after deploy 14: revision `6d5eaca` (code of dev `cba68e8`, which adds only docs), sandbox pinned to microVMs with
  `MESHSTEAD_SANDBOX_BACKEND=microvm` (shared by the whole installation; machines share a 14 GB / 23 CPU cap chosen by `setup.sh`:
  `.env` has `MESHSTEAD_SANDBOX_MEMORY_MB=14336`, `MESHSTEAD_SANDBOX_CPUS=23`, `MESHSTEAD_SANDBOX_LIMIT_MB=14848`).
  Gate: Core 2061/2061, Sandbox 402/402, Sandbox.Containers 458 pass + 6 skipped, MicroVm 227 pass + 3 skipped, Web all pass
  except `DatabaseBlipTests`, which failed in the full run and passed 23/23 alone (known flake).
  Rollback: images `meshstead:ec81395`, `meshstead-sandbox:ec81395`, runtime `localhost/meshstead-sandbox-runtime:ec81395` (in
  the sandbox account's Podman), tree `~/rollback/porchlight-ec81395`, dump `/srv/porchlight/backups/meshstead-pre-6d5eaca.dump`
  (323 entries), original boot unit `~/rollback/meshstead-sandbox-up.service.pre-microvm`.
  Checked: smoke list, sandbox status, a real command in a guest (kernel 6.16.9, file persisted across runs, cold boot 0.5 s),
  PID 1 is the service, `/run/podman` empty and read-only, no engine socket, `/proc/1/environ` unreadable, read-only root, all caps
  dropped, restarts 0. The boot unit now uses `--project-directory`; a reboot was NOT tested (do not reboot the host to test it).
  After the UI verification and Jeff's approval, the sandbox was recreated with the `microvm` pin: it came back healthy, its status
  still said `isolation: microvm` and "Every microVM check passed on this computer", and `/`, `/healthz`, `/api/rooms` and
  `/api/jobs` answered 200, 200, 401 and 401. The stale preview warning still says "no network and no undo yet".
  Always run compose with `--project-directory /srv/porchlight/deploy` here.
- 2026-11-20 before: revision `ec81395` (deploy 13), sandbox on containers.
