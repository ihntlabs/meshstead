# Meshstead: Reach A — an agent on your own box (design note)

Date: 2026-11-11. Owner: Jeff Johnson. Reads with the roadmap
(`2026-11-10-hermes-parity-roadmap-design.md`, M1c) and the M1c-1 plan
(`docs/superpowers/plans/2026-11-11-m1c-1-sandbox-and-workspaces.md`). Comes after M1c-1 and before
minimal skills; Self-update (the last section) is the milestone straight after it. Decisions marked
**Jeff** were made on 2026-11-11; the rest are *Fable's call*.

## Principle (Jeff)

In the agent's own workspace or box it builds freely, the way Jules does on Hermes. Ordinary work
(writing files, installing packages, building, testing, running Claude Code) needs no card. Cards
appear only for the dangerous-command list, and "always allow" silences a pattern. The only thing off
limits is the core, and that's enforced by where it lives (a compiled image on another box or user),
not by a rule the agent has to follow.

## Why this is small

Meshstead is a compiled .NET app in a container image. An agent with a shell cannot hot-patch it the
way Jules edits Hermes's Python, so self-editing needs a guidance line, not machinery.

What stays real is whose account the shell uses. On APPSVR2, `jeff` is in `docker`, `lxd` and `sudo`
and has passwordless sudo. A shell as `jeff` is root on the box that holds the family's data
(`docker exec` into Postgres, the `.env`). So the agent gets its own user.

## Reach A is five things

**1. An SSH runner (Jeff).** `terminal`, `execute_code` and the file tools run over SSH on a box the
person chooses: the Hermes model. It is a second `ISandboxRunner`.
- **Jeff: an admin enables reach once per person; the person then adds boxes** in Settings: host,
  port, user, start folder. Meshstead makes one SSH key pair per box and shows the public half to
  install. The agent never sees the private half.
- The person's private workspace with that agent then runs on the box instead of the sealed container.
  Room workspaces stay sealed. `Workspaces.For` stays the only place a workspace is chosen, and no tool
  takes an argument that names a box.
- File tools reuse `FileArgv` unchanged: every file operation is already a command.
- Limits are M1c-1's: 180 s a command by default, up to 600 s; 1,000,000 bytes each of stdout and
  stderr, the rest read and dropped, and the result says it was cut.
- **Jeff: each command, and each job, runs as a systemd user unit on the box** (`systemd-run --user`,
  with `RuntimeMaxSec`). On a timeout or an abandoned call the runner stops the unit, which ends the
  whole tree, including a child that called `setsid`. If the connection has dropped, the box ends it at
  the deadline by itself. Lingering must be on for the user. **The plan's first task tries this on
  APPSVR2**: that stdin, output and the exit code pass through `ssh` without a terminal, and that
  `RuntimeMaxSec` ends a child that called `setsid`. The fallback is `setsid` plus `timeout`, which a
  determined child can escape.
- Nothing of Meshstead's environment is sent to the box. Commands, output and the key are never logged.
- **There is no undo on a box.** Checkpoints are skipped and no Undo is shown. Undo there is git.

**2. Its own unix user (Jeff).** The runner logs in as a user made for the agent, for example `bill`:
not in `docker`, `lxd` or `sudo`.
- Setup is once, by hand: `adduser`, install the public key, switch lingering on. The README says how.
- **Jeff: `bill` uses Jeff's Claude subscription**, logged in on the box. Switch to a capped API key
  if its usage crowds Jeff's.
- **Jeff: the agent has a free GitHub machine account** with read access to `jeffcj/meshstead`. It
  forks into its own account and opens PRs into Jeff's repo. It has no write access there, so it
  cannot merge, push to `main` or touch workflows. No branch protection or paid plan is needed. Its
  token sits in `bill`'s home, put there by hand; Meshstead stores neither login.
- **Jeff: the agent never gets a token for a service that runs as the box's owner** (a coding-agent
  server such as T3, for example). Such a token would hand the agent the owner's account.
- The README carries one checklist line: "check the user can't sudo or use docker". There is no
  automated preflight.

**3. The cards stay as they are (Jeff).** M1c-1's dangerous-command list and owner-only approval,
with once / for this turn / always. No new card types, no project rooms, no per-host cards.
- One detail: an "always allow" is kept per box. A rule given in the sealed workspace, where
  `git push --force` can reach nothing, should not silently cover a box where it can.

**4. Background jobs (Jeff).** Start, poll, stop, so a long build or a Claude Code session is not cut
off at ten minutes.
- `job_start` returns an id at once. `job_status` gives the state, the exit code and the tail of the
  output. `job_stop` ends it. `job_list` shows this workspace's jobs.
- A job outlives its tool call and its turn. It belongs to the person; they can also stop it from
  Settings.
- Starting one passes the same dangerous-command check as `terminal`.
- Starting limits, to be tuned: 4 running jobs per box, 2 hours by default and 24 at most, 50 MB of
  output kept.
- **Jeff: a finished job wakes the agent, once.** A notice goes into the job's thread and one turn
  starts there. A turn woken by a job cannot itself be woken by a job it starts, so there are no chains.

**5. A guidance line in the agent's prompt (Jeff).** "Don't touch the deployed app. To change
yourself, work in your fork; ask for an update or open a pull request."

## A few tests that matter

Real `sshd`, in the seal suite's style, each with a control:
- `a_command_over_its_time_is_killed_with_children_that_left_the_session` (control: the same child
  started outside a unit survives).
- `a_command_whose_connection_drops_ends_by_its_own_deadline`.
- `a_job_outlives_its_turn_and_stopping_it_ends_its_whole_tree`.
- `a_finished_job_wakes_one_turn_and_that_turns_job_wakes_none`.
- `amandas_turn_never_runs_on_jeffs_box` (arguments naming his box change nothing).
- `a_rule_from_the_sealed_workspace_does_not_cover_the_box` (control: it covers the sealed one).
- `the_private_key_is_in_no_response_log_or_exception`.

## Self-update (the next milestone)

**Jeff:** "I want a .NET Hermes… self-evolving, just not badly." It uses Reach A's box and adds two
things: one card and one small service.

**The flow**
1. When the user asks, the agent pulls the repo on its box, branches, edits, builds, runs the full
   suite, commits and pushes to its fork.
2. **An admin-only update card:** "Bill wants to update himself to `<sha>`", with a summary, diff
   stats, the agent's test result, View diff, and Update / No.
3. **The updater** does the rest. It is a small, separate service on the host: not the core, not the
   agent, with one job. It takes a fresh clone at that sha, builds the image itself (never a binary
   the agent built), re-runs the suite, takes a backup, swaps, runs a health check and a smoke test,
   and rolls back to the kept previous image if unhealthy.

**Guardrails (Jeff)**
- **The agent cannot call the updater.** Only the core holds its token, and the core calls it only
  after the approval is recorded as `ApprovalDecided`.
- **The updater never updates itself this way.** That is done by hand.
- **A diff that touches approvals, the sandbox, auth or the updater client gets a red card**, and
  Update does not work until the diff has been opened.
- **"Go back to the previous version" stays one click.**

**Three details that keep those guardrails honest** (*Fable's call*)
- **The card's facts come from the updater, not the agent.** The diff, its stats and the "touches
  approvals" check are worked out from the updater's own clone, against the commit now running. The
  agent's summary and test result are shown as the agent's claims.
- **The build and the suite run the agent's code**, so the updater runs them in a container with no
  engine socket and no secrets. Otherwise a test in the diff would run as root on the host before
  anyone pressed Update.
- **A green suite is not review.** The diff can change the tests too. The re-run shows the agent's
  result can be repeated; View diff is the review.

**The PR path stays** for changes Jeff wants to review on GitHub: the agent opens a PR from its fork
into `jeffcj/meshstead`, Jeff merges, and the update card then names the merged commit.

## Still open

1. **Owner-run services on a box's own loopback.** A coding-agent server running as the owner may
   trust callers on the same machine. T3 0.1.3, for one, refuses an unauthenticated caller from the
   LAN (checked read-only today); whether it treats a local caller differently is checked when
   planning, and the README tells people to check their own.
2. **The Meshstead host as the box.** `bill` on APPSVR2 is safe only once M1c-1's service user owns
   the deploy files (approved for Tasks 20–21).
3. **How the updater knows a request is the core's.** A shared token, as with the sandbox, is the
   simple answer; whether the request should also carry the recorded approval for the updater to check.
4. **Where the updater runs relative to Docker.** It needs the engine to swap images, which is root on
   the host, so it should be as small as possible and reachable only by the core.
5. **How long a full suite run inside the updater takes, and whether the card waits for it.** The
   updater could build and test before the card appears, so Update is quick, or after, so nothing is
   built until someone says yes.
6. **What "smoke test" means.** For example: sign in, one turn with the fake model, one sandbox command.
7. **A rollback after the database changed.** Putting the old image back does not undo a schema or
   event change the new one made. Restore the backup, or roll back only when nothing was migrated?
