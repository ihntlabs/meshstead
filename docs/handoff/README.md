# Handing this repository to another agent harness

Read this page first, then `roadmap.md` (what to build, in order) and `deployment-reference.md` (how the live install is
deployed and checked); `start-prompt.md` is the brief for the coordinator who takes the project over. They are written for
an agent that has never seen this repository and does not share any memory with the agent that wrote them. Nothing here
depends on a particular harness or model. The previous coordinator has stopped; from here the new coordinator plans,
delegates to sub-agents, reviews, merges and deploys.

Status: written 2026-11-20 (origin/dev at 6d5eaca). Internal: these three files name the owner's homelab host and
accounts; strip or generalise them before the repository goes public (it is on the public-release checklist).

## What this is

Meshstead (working name in the repo; also called Porchlight) is a self-hosted, multi-person chat product with agents:
rooms, people, agents with tools, a sandboxed machine per workspace where agents run commands, a web UI. Backend is .NET
with the Critter Stack (Wolverine for messaging and HTTP, Marten on Postgres for documents and events); the web UI is Vue
under `web/`. The owner is Jeff Johnson. He is the only authority on decisions; do not route a judgment call elsewhere.

Read `README.md` at the repository root for the product and its threat model, `docs/testing.md` for how tests are written,
and the design notes under `docs/superpowers/specs/` and plans under `docs/superpowers/plans/` for any area you touch.
The sandbox backend you will meet most is described in
`docs/superpowers/plans/2026-11-19-microvm-sandbox-backend.md`.

## Working agreement

### Quality bar (not negotiable, whatever the budget)

- Idiomatic Wolverine and Marten. Read the relevant Critter Stack documentation before guessing an API
  (`https://wolverinefx.net/llms-full.txt`, `https://martendb.io/llms-full.txt`). One HTTP endpoint per file, pure-function
  handlers (load, validate, handle), declarative persistence where it fits, no injected `IDocumentSession` for a read an
  attribute can do. Existing endpoints under `src/Meshstead.Web/` are the house style; copy their shape.
- Keep tests proportionate: test what could really break, one or two cases per rule. A weak test is a finding only where it guards
  secrets, privacy, authorization, persistence or concurrency; elsewhere it is a nit. Fix one by tightening or deleting it, not by
  adding more. Mutation proofs (make the line wrong, see red, restore, compare a checksum) are for those areas; for plain code try
  one or two, and note a surviving mutant instead of adding a row for it. (Owner, 2026-11-25.)
- Self-hosting must stay simple (one compose stack, an installer, a doctor). Avoid new concepts; one primitive over special
  cases. A review must also ask what can be deleted.
- Neutral words in product text and code: org, circle, room, person, team. Never "household".
- No hidden Unicode in source, no secrets in the repository (the scan is part of the merge recipe below).

### Git, branches, PRs

- Branch from a freshly fetched `origin/dev`, in a git worktree (`git worktree add -b <branch> <path> origin/dev`). Never
  branch from another feature branch. If a branch's merge-base is not `origin/dev` it is wrong.
- PRs target `dev`. `main` is the owner's. Never push `dev` or `main`. Feature branches are pushed to `origin`
  (`jeffcj/meshstead`, private).
- Per-PR recipe, in order: implementation report -> review -> one fix round -> `git fetch`; confirm `origin/dev` is an
  ancestor of your branch and `git merge-tree --write-tree origin/dev HEAD` exits 0; scan added lines for hidden Unicode and
  for secrets; push; `gh pr create --base dev` (the body says what changed, what was proven and how, and what was not);
  wait a few seconds; `gh pr merge --merge`. There is no CI in the repository, so the evidence is your own full test run
  plus the review.
- `gh` is authenticated as `jeffcj`. If a bare `gh` is not found, it is at `~/.local/bin/gh` on the laptop.

### Reviews

Every PR gets a review by a different agent from the implementer (a sub-agent of the coordinator is fine), a model at least as
strong as the work needs. Anything
touching a security boundary, persistence, concurrency or who-may-see-what gets the strongest model available and a deep
review; mechanical work can use a lighter one. A review states findings, with a failing scenario for each, and checks
Wolverine and Marten idiom explicitly. The implementer fixes in one round. If an agent hits any security doubt it STOPS and
reports; do not decide it yourself. That stop rule has found real holes before they were live.

### Running tests

- Tests run on APPSVR2 (24 cores), not the laptop. The helpers are untracked files in the owner's checkout:
  `/home/jeff/source/porchlight/.superpowers/remote-test.sh <worktree> <test-project-dir> [dotnet test args]`
  (copies the worktree, runs `dotnet test` in its own folder, prints failures, exits with the test's code),
  `remote-web.sh` for the Vue tests, and `remote-test-vm.sh` for the microVM tests (it runs as the KVM test account
  `meshstead-vmtest`). Run them one at a time; they queue for a slot (`~/bin/ms-slot`). Filters use
  `--filter-class "*Name*"` (Microsoft.Testing.Platform), not `--treenode-filter`.
- Never run a test, build or any command in the background of a subagent and then wait on it: run it in the foreground. A
  `( ... ) &` wrapper makes a background-task notice fire at once; wait for the `exit=` line in the output file.
- Known flakes (re-run alone; passing alone is accepted, and say so in the PR): `StalledEngineTests` (a Podman socket that
  idle-exits), `TelemetryEndpointHostTests` (a 13 s collector timeout), `DatabaseBlipTests` (a race, queued for a fix),
  `CheckpointTests.the_helper_has_exactly_its_own_flags`.
- Golden files in `tests/Meshstead.Sandbox.Containers.Tests/Seal/Golden` pin the container backend's Docker calls byte for
  byte. A change that moves them is a change to the frozen fallback backend: it needs a stated reason in the PR.

### Host safety (APPSVR2 is also the owner's development machine)

- Do not kill processes, prune images or volumes, or edit system files on the host unless the task says to. Do the "is a
  build running" check and any prune as separate commands.
- Never print `deploy/.env` or any token, key or password. Never put them in a PR, a commit or a log you save.
- Host changes (`useradd`, `usermod`, systemd units, sudoers, linger) need the owner's yes for each one, unless the task
  names it. A destructive or outward-facing action is confirmed first; approval for one does not cover the next.
- Deploys of reviewed work to APPSVR2 are pre-authorised (see `deployment-reference.md`); tell the owner afterwards.

### Talking to the owner

Short, plain, one recommendation with its reason and at most one yes/no question. Say what is live, what is merged but not
deployed, and what is parked. Credit his rulings. Tell him the cost shape (size of the next step, which model) in a line
before a big step: his weekly usage budget is tight, and cost-cutting means fewer and lighter agents and fewer mutation
rounds, never sloppier code. Do not claim a result you did not see; report failures with the output.

## Settled decisions you should not reopen

- Workspace machines: one persistent machine per scope; a checkbox ("Containers in its machine") is an admin-only flag.
- Sandbox backend (`Sandbox:Backend` = `auto` | `microvm` | `containers`) is per installation, never per room. The
  container backend is a frozen fallback behind the `IMachineBackend` seam; the microVM backend runs cloud-hypervisor as
  children of the sandbox service. Existing workspaces are disposable test data: nothing is migrated.
- Disk growth from discard and a per-machine disk limit are accepted (no custom seccomp for io_uring).
- Undo today exists on containers only. Whether it is built for microVMs is parked until the changes view below exists.

## Layout of the documentation set

- `README.md` (this page): rules.
- `start-prompt.md`: the brief to paste into the harness that coordinates from here.
- `roadmap.md`: current state, the ordered work with size and who-should-do-it, parked and deferred items.
- `deployment-reference.md`: the live install, the deploy routine, the microVM set-up, the smoke checks, rollback.
