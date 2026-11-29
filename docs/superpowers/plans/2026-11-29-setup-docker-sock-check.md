# Setup's Docker socket check: a false "cannot use" on Ubuntu 26.04

**Goal:** `deploy/setup.sh`'s closing check stops telling a user in the `docker` group that they cannot use `/var/run/docker.sock`.

**Found live (deploy 37, APPSVR2, 2026-11-29):** setup printed `jeff cannot use /var/run/docker.sock without sudo` though jeff is in
`docker` (the socket is `root:docker` 0660). Cause: Ubuntu 26.04's `/usr/bin/test` is the Rust coreutils
(`/usr/lib/cargo/bin/coreutils/test`); its `-w` decides from the mode bits against the user and primary group only, ignoring
supplementary groups (uutils 0.10.0 `test.rs`, confirmed by Codex). It fails with no `setpriv` at all and makes no access call (strace:
only a `statx`). The shell's builtin `test` asks the kernel (`faccessat2(..., W_OK, AT_EACCESS) = 0`) and is right.

## Change

- `deploy/setup.sh:400`: run the shell's builtin under setpriv instead of the external program:
  `setpriv --reuid="$installer_uid" --regid="$installer_gid" --init-groups /bin/sh -c 'test -w "$1"' sh "$docker_sock"` (same `2>/dev/null 9<&-`).
  The path is passed as an argument, never spliced into the script. `/bin/sh` (no PATH lookup) is dash on Debian/Ubuntu and bash
  elsewhere; both builtins use access/faccessat.
- No other script runs an external `test`/`[` under another identity (grep of `deploy/`: only this line).

## Tests

None added (Jeff's rule: test what a person would test). The fake `setpriv` in DeployScriptTests runs the command as the caller, so a unit
test could not see the difference: the bug is in a host binary. Verification instead:
- On APPSVR2: the new line exits 0 for jeff (in `docker`) and 1 for an account outside it (`meshstead-sandbox`, uid 1002); the old line
  exits 1 for both.
- `shellcheck deploy/setup.sh` clean (APPSVR2 `~/.local/bin/shellcheck`); the DeployScriptTests class still green on APPSVR2.

## Codex review (2026-11-29)

No blockers. Taken: `/bin/sh`; the repro fixed (a file the tested user owns uses the owner bits). Known, unchanged: `--init-groups` needs
`SUDO_UID` to name an account (sudo always gives one; without it the advisory prints, as before); the probe sees groups as they are now, so
someone added to `docker` minutes ago passes while their open terminal still lacks the group (the README's "log in again" covers it).

## Out of scope

Rust coreutils' other differences; nothing else in the scripts relies on supplementary groups through `/usr/bin/test`.
