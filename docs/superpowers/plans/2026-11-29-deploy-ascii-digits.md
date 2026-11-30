# Deploy scripts: number checks accept only 0-9

**Goal:** a setting that is not a plain number gets the script's own clear refusal, never a shell arithmetic error.

**Found (simple install, 2026-11-29; reproduced on APPSVR2, bash 5.3.9):** under a UTF-8 locale such as the host's `en_US.UTF-8`,
bash's `[[ $x =~ ^[0-9]{1,3}$ ]]` matches other scripts' digits (`٣`, `３`, `²`, `߃`): the bracket range follows the locale's
collation. `deploy/backup.sh` with `MESHSTEAD_BACKUP_DAYS=３` passes its check, then `(( 10#$days ... ))` fails with
`10#: invalid integer constant` and exits 1. Nothing is deleted or run, so it is safe, but the message is wrong and the night has no
backup with no clear reason. `[[:digit:]]` is 0-9 only in the same locale (checked on APPSVR2).

## Change

Replace `[0-9]` with `[[:digit:]]` in each regex that checks a value read from a setting, a command or the environment (deploy/):
- `backup.sh:31`, `backup-workspaces.sh:17` (days)
- `keys.sh:52` (uid)
- `containers/build-runtime.sh:24` (uid)
- `setup.sh:57` (SUDO_UID/GID), `:175` (sandbox uid/gid), `:193` (an IPv4 address), `:252` and `:259` (memory, cpus)
- `vm/build-images.sh:40` (uid/gid), `:102` and `:105` (sizes read from commands)

- `setup.sh:197-198` (IPv6 hextets, before `16#` arithmetic): `[0-9A-Fa-f]` → `[[:xdigit:]]` (Codex).

A digit check is not the whole fix where arithmetic follows (Codex: `MESHSTEAD_SANDBOX_MEMORY_MB=08` passes and `memory + 512`
reads it as octal): each value checked and then used in arithmetic or `[ -eq ]` is read as decimal once, right after its check
(`memory=$(( 10#$memory ))`, and so for cpus, uid/gid, sizes; backup days already use `10#`). Where arithmetic follows, the check
also bounds the length (`{1,9}`: memory in MB, cpus, sizes), so `10#` never wraps (Codex round 2: `9223372036854775296 + 512` goes
negative).

Also changed: `setup.sh:47`, the localhost URL's port (Codex round 2: setup writes the URL before anything else reads it).
Left as is: `setup.sh:135` (parsing `docker compose version`, which prints ASCII). A comment at the first use in each file says why
`[[:digit:]]`.

Rulings (round 2): a malformed memory or cpus value keeps today's behavior, setup writing its own default (as it already does for `abc`);
uid/gid compared as strings with ASCII zero padding (`01002`) is a different input, out of scope (they come from `SUDO_UID` and `id`).

## Tests

`tests/deploy/backup_retention_test.sh` already lists `٣` among the refused values, and it passes today because the arithmetic error
is also a non-zero exit. Tighten it, don't add one: run the scripts under `en_US.UTF-8` when `locale -a` lists it (as `en_US.UTF-8` or
`en_US.utf8`; otherwise as now, with a line saying the locale case was skipped), add `３` to the list, and assert that every refused value's output says
`must be a whole number from 1 to 365`. RED today on APPSVR2 (for `٣` and `３`): the run on unfixed code must fail there before the fix counts.

One DeployScriptTests row (it runs setup.sh with fakes): `MESHSTEAD_SANDBOX_MEMORY_MB=08` and no limit set → setup succeeds and writes
`MESHSTEAD_SANDBOX_LIMIT_MB=520`. RED today (arithmetic error).

Verification: the shell test on APPSVR2; `shellcheck` on the changed scripts; the DeployScriptTests class (it runs setup.sh with fakes)
green on APPSVR2.
