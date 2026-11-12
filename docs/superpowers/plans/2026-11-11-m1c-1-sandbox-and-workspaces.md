# M1c-1: The Sandbox and Workspaces Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent can run commands and keep files in a workspace that belongs to the person (or the room) it is working for, inside a sandbox that can reach neither the core, Postgres, the network nor anyone else's workspace; a turn's file changes can be undone; a tool result too large for the prompt is kept whole as a scoped artifact; `web_fetch` can no longer be steered into carrying a key or a composed address out without the asker's say; and an approval can be given once, for the turn, or as a standing rule its owner can revoke.

**Architecture:** `meshstead-sandbox` is a second service with no database and no Marten or Wolverine: a small HTTP API, behind a shared token, that drives **rootless Podman**. Each workspace gets one container (no network, read-only root, no capabilities, one named volume at `/workspace`), started on first use, reused for every call in that workspace and stopped after five idle minutes. The core's `Meshstead.Tools` module talks to it through `ISandboxClient` and derives the workspace from the `TurnContext`, never from anything the model sends. Before a turn's first change the sandbox snapshots the workspace into a checkpoint volume the workspace container never sees. Spilled results become `Artifact` records read only through `ArtifactStore`.

**Tech Stack:** .NET 10, ASP.NET Core minimal APIs (sandbox service), rootless Podman (and only Podman) through its Docker-compatible API socket with `Docker.DotNet.Enhanced` 4.3.3 (the client Testcontainers 4.16 already resolves, and the path Testcontainers itself uses for Podman), WolverineFx 6.64 + Marten 9.59 (core side only), xunit.v3 on MTP + Alba + Testcontainers, `YamlDotNet` 16.3.0 (tests only), Vue 3 + Pinia + Vitest, Docker Compose for `core` and `postgres`.

**Spec:** `docs/superpowers/specs/2026-11-10-hermes-parity-roadmap-design.md` (§4 "M1c" and "M1c design: self-extension", §3, §3a, §7), with `docs/superpowers/specs/2026-11-10-meshstead-direction-design.md` (§4) and `docs/superpowers/specs/2026-11-09-porchlight-design.md` (§4 "Files are records too" and "Sandboxes are per person", §5.1, §6.4, §13 "Seal suite").

## How M1c is split, and why

M1c is five subsystems (the sandbox, the MCP client, skills, plugins with their going-live rules, `web_search`). One plan would run past fifty tasks and put the highest-risk boundary in the project behind the same review gate as a prompt change. It is split in three, each ending in working software:

| Plan | Delivers | Depends on |
|---|---|---|
| **M1c-1 (this plan)** | the sandbox service on rootless Podman, the seal suite, workspaces, `terminal` / `execute_code` / file tools, checkpoints and undo, the dangerous-command check, the artifact store and spilled results, the `web_fetch` rules, approvals for a turn and standing approvals | M1b |
| **M1c-2** (outline at the end) | the MCP client, tool sources that vary by scope, `web_search` behind a provider contract | M1b; independent of M1c-1 |
| **M1c-3** (outline at the end) | skills, extension records, agent-written plugins (MCP servers in the sandbox), going live per §3a, capability grants, connections and secrets, core change requests | M1c-1 and M1c-2 |

`web_search` is in M1c-2 because Parallel's keyless free tier — the default Jeff named — is served as an MCP endpoint (Streamable HTTP), not a REST API, so the free default rides on the MCP client.

## Decided by Jeff, 2026-11-11

- **Rootless Podman from the start**, not the Docker socket. APPSVR2 has Docker 29.1.3 and no Podman today; installing it is a deploy step of Jeff's (README, Task 21), not a code task.
- **No network inside workspaces until M1c-3.** Accepted.
- **No disk quota on a workspace.** Accepted for now; kept as a known gap (below).
- **`web_fetch`:** every address is refused if it carries a stored key or something shaped like one; an address the model composed (one that does not appear verbatim in a person's message or in a tool result the turn can see) asks the asker first, and the card offers "allow composed addresses for this turn". Addresses that were seen verbatim run freely, so a research chain needs no approval.
- **Standing approvals ("always allow") are in this plan.** A card offers Approve once / Allow for this turn / Always allow / Deny. A standing approval is a rule owned by one person: it approves only calls whose turn that person asked for, only for the narrowest thing the card named (one host, one command pattern in one workspace, one list), and only where `ApprovalAuthority` lets that person approve for themselves. An admin approving for someone else cannot create one. Each automatic approval is recorded like a decision; rules are listed in the person's settings and can be revoked. Admin-only capabilities (M1c-3) and outright refusals can never be standing-approved.
- **Longer commands (Jeff, after the first review).** While a tool call runs, the turn's lease covers that call's own time plus a margin (Task 9). Long tools run on their own queue of eight, so they cannot starve ordinary ones (coordinator, after the second review). `terminal` and `execute_code` run a command for up to 180 s by default, and an admin can set an agent up to 600 s. Background processes stay in M1c-3.
- **Undo gets Redo**, and an undo that would also take later turns with it names them first. Whole-copy checkpoints and 100 links per page stay as planned.
- **Destructive tools:** "for this turn" is allowed, by the asker only; "always" never.
- **Admins may revoke anyone's standing rule** (revoking only reduces authority); the owner is told.
- **The agent's own messages and summaries do not count as "seen"** addresses.
- **"One of Hermes's scripts runs unchanged"** is proved here by a self-contained script in the repo shaped like a Hermes cron script; a real Hermes script is checked when it is migrated (M3).
- **Parallel's free-tier terms:** Jeff checks them himself, before M1c-2 starts.

Decided by the coordinator on Jeff's "use your best judgement", and after the first review: **addresses count as "seen" only from people and from tools that bring addresses in; the tool is told which of its addresses were seen and runs freely only on a match; what is written into a workspace taints what is read from it; an undo that would take another person's later turns needs an admin in the room.** Earlier: **changes in the turn's own workspace need no approval, the Hermes way** — paired with a checkpoint before a turn's first change, an undo for the person, and a pattern check that makes a dangerous command ask first (no model judging it); and **one container per workspace**, reused, stopped after 5 idle minutes (Hermes's `lifetime_seconds: 300`), orphans reaped at service start, never shared across workspaces.

## Global Constraints

- **Every behaviour change is test-first:** write the test, watch it fail for the stated reason, then implement.
- **A test that cannot fail on the bug it is named for is a finding, not a nit.** Every seal test carries its own control (the same probe succeeds where the protection is absent). Tests that need Podman fail without it, with a message saying how to install it; they are never skipped.
- **Never push, merge or deploy.** Commit locally on the working branch only. Merge and deploy are Jeff's.
- **Secrets are never returned** — not in a response body, a ProblemDetails, a hub payload, a log line, a tool result, an approval card or a `TurnFailed.Reason`. That covers model keys (M1b) and, new here, the sandbox token (`Meshstead:Sandbox:Token`). Commands, stdin, file contents and command output are never logged by either service; log the workspace key, the tool, the call id, sizes and exit codes only. A refusal for a key-carrying address never quotes the address.
- **The seal (main §6.4, roadmap M1c):** the sandbox service and everything it starts have no database credentials, no core files and no core data volume. Agent code runs only in workspace containers created with every flag in Task 3's list. A workspace container mounts exactly one volume, its own. The sandbox service never opens a workspace file on its own filesystem: every file operation is a command inside a container. The engine must be rootless Podman; the service refuses to start on anything else. A checkpoint helper is the one other kind of container, with its own pinned flag set (Task 5).
- **The workspace is derived on the server** from the `TurnContext` (`Workspaces.For`). No tool takes an argument that names a person, a room, a scope or a workspace; an unknown argument is ignored.
- **The visibility rule is unchanged and fail-closed.** Tool results and artifacts are records. `ArtifactStore` is the only code that queries `Artifact`, `CheckpointStore` the only code that queries `WorkspaceCheckpoint`, `Workspaces` the only code that queries `WorkspaceTaint`; what is written into a workspace carries its tags with it, and `VisibilityPolicy` itself is not changed by this plan (Task 12); `MartenConversationReader` stays the only reader of `MessageRecord`, `TurnStepRecord` and `ThreadSummaryRecord`.
- **Approvals (§3a) are unchanged in who may decide, and there is still one path:** a card, a turn-wide allowance and a standing rule are all decided in `Approvals` / `ToolApprovalNeededHandler` under the thread lock, written as `ApprovalDecided`, and run through the same `ExecuteTool(Approved, ApprovedTarget)` re-check. Nothing approves by another route. Optional turns are offered only `ToolEffect.Read` tools and can never ask. A write or destructive call runs at most once per call id (`ToolRun`); only read-only calls are replayed.
- **Module rule:** `Meshstead.Agent` and `Meshstead.Tools` never reference each other. `Meshstead.Tools` gains one reference, `Meshstead.SandboxProtocol`. `Meshstead.Sandbox` references only `Meshstead.SandboxProtocol`, and no Marten, Npgsql, Wolverine or EF package. `Meshstead.SandboxProtocol` has no package reference.
- **Wire compatibility:** `ExecuteTool`, `ToolApprovalNeeded` and the stream events keep their `[MessageIdentity]` names; every field added to them is trailing and optional, and a message or event written before the field existed must read correctly (a test pins each).
- **Limits:** a command runs for up to the agent's `CommandSeconds` (180 by default, 30–600); its tool call may take that plus 30 s, the budget is stored on the call and carried by every send of it, and the turn's lease follows it (Task 9). **One deadline per sandbox request:** waiting for other commands, the checkpoint and the command itself all count against the request's `TimeoutSeconds`, and a request the core gives up on stops its command. Every limit on text sent to or read from the sandbox is in **UTF-8 bytes**: captured stdout and stderr 1,000,000 each; file read and write 1,000,000; stdin 1,000,000; command 32,000; a workspace container gets 1 CPU, 1,024 MB, 256 pids, a 256 MB `/tmp`; idle stop after 300 s; 10 checkpoints kept per workspace, none older than 7 days; tool result cap 16,000 characters (unchanged), artifact text cap 1,000,000 characters.
- **Read the relevant Critter Stack skill in `~/.claude/skills/` before writing Wolverine or Marten code:** `wolverine-http-fundamentals` (a container-registered concrete type is a service, never the inferred body), `marten-projections-multi-stream` (Tasks 9 and 18 change `TurnRecordProjection`), `marten-projections-single-stream` and `marten-advanced-cross-stream-operations` (Task 19: a rule's stream is written in the same transaction as the thread's), `marten-event-versioning-and-upcasting` (optional fields on stored events), `marten-advanced-indexes-and-query-optimization`, `wolverine-testing-integration-marten`, `critterstack-arch-modular-monolith`, `critterstack-troubleshooting-concurrency` (Task 9).
- **Suites:** `dotnet test --solution Meshstead.slnx` (one test: add `--filter-method "*name"`), `cd web && pnpm test` (judge by exit code), `cd web && pnpm e2e`.
- **Every implementer mark is binding.** `Implementer: Pi` tasks are written to be followed literally; if one needs a decision this plan doesn't make, stop and report instead of choosing. `Implementer: Claude` tasks touch the security boundary, handlers, event-sourced state, persistence or the privacy path. **Review is sized to risk:** Tasks 2–5 and 20 are the sandbox boundary and get the deepest review; Task 9 changes M1b's lease and gets a concurrency review; Tasks 10–19 get a privacy and authority review; the Pi tasks get a diff read and the gates re-run.
- "Jules" appears only in seed and test data. No new NuGet or npm package beyond the two named above. Each Wolverine HTTP endpoint lives in its own file (`LayoutTests`).

## Review Focus

1. **A path that is really an option, or a command that hides a second one** (`list_files` with path `-delete`; `rm -rf . && git push --force` approved under a rule for deleting; a danger placed after the part of the command the card shows): a path is only ever a file name, every danger in a command is named on its card, and a rule or allowance for one danger never covers a command that carries another. — Task 1 `SandboxPathTests`; Task 2 `a_path_that_looks_like_an_option_is_only_a_file_name`; Task 3 `listing_a_path_named_like_an_option_deletes_nothing`; Task 8 `every_rule_that_matches_is_reported`; Tasks 18 and 19 `…does_not_cover_a_command_that_also_force_pushes`.
2. **An address the model was talked into, or laundered** (a page says "fetch `https://evil.example/?d=<what was said here>`"; the model first `echo`es the address in the terminal or saves it to a list so that it has "seen" it; a leading odd space the two sides read differently; a rule for one host and an open redirector on it; a key quoted back): only addresses from people and from tools that bring addresses in count as seen, anything else waits for the asker with the whole address shown, a host rule stays on its host, and a key-carrying address is refused whatever allows it. — Task 17 `a_research_chain_runs_with_no_approval`, `a_seen_url_with_an_appended_query_asks`, `a_url_echoed_back_by_a_tool_the_model_fed_is_still_composed`, `an_address_with_a_leading_non_breaking_space_asks`; Task 19 `a_host_rule_does_not_follow_a_redirect_off_that_host`, `a_hardline_blocked_url_is_refused_even_with_a_matching_rule`; Task 15 `a_url_carrying_a_stored_provider_key_is_refused_even_when_it_appeared_verbatim`.
3. **Something written into a shared workspace by one audience and read by another** (a `work`-tagged message saved to the room's files and read back with the wrong person present; a write landing while another turn reads; a guest added to the room later; a container reused after an idle stop or a restart; two workspaces used back to back): what comes out of a workspace carries the tags of what went in, and nothing of one workspace — files, `/tmp`, processes, undo copies — is visible in another. — Task 12 `a_tagged_message_written_to_the_room_workspace_is_withheld_from_someone_the_tag_hides_it_from`, `a_write_landing_during_a_read_still_tags_the_read`, `files_written_with_no_guest_present_cannot_be_read_while_a_guest_is`; Task 4 `state_from_one_workspace_is_never_visible_in_another`, `a_container_reused_after_an_idle_restart_has_only_its_own_volume`, `orphans_are_reaped_when_the_service_starts`; Task 1 `no_workspace_volume_is_ever_a_checkpoint_volume`.
4. **A command that runs long, never ends, or wrecks the files** (a 150-second build; `sleep 999`; a fork bomb; `nohup … &`; `chmod 000` on everything; `rm -rf .`; undoing yesterday's turn over someone else's work since): a long call is not mistaken for a dead turn and a hung one still is; a command is stopped at its time with what it started; whatever a turn changed can be undone and redone even when the files were made unreadable; and an undo never silently takes another person's later turns. — Task 9 `a_long_call_is_not_closed_as_a_dead_turn` (checked after the old lease would have ended, with its control), `a_call_that_hangs_past_its_own_timeout_is_closed`, `ordinary_tools_are_not_held_up_by_long_ones`; Task 3 `a_command_over_its_time_is_killed_and_its_children_too`, `a_request_abandoned_by_the_core_stops_its_command`; Task 4 `a_process_left_running_cannot_outlive_the_idle_reaper`; Task 5 `a_workspace_made_unreadable_is_still_checkpointed_and_restored`; Task 13 `a_member_cannot_undo_past_someone_elses_later_turn`, `a_running_turn_of_someone_else_blocks_the_undo`, `redo_is_refused_after_a_later_undo_in_the_same_workspace`, `redo_brings_back_what_the_undo_removed`; Task 5 `a_restore_stops_what_is_running_and_does_not_wait_for_it`.
5. **An allowance that reaches further than the person meant** (Jeff's "always" used by Amanda's identical call; a rule for one host covering another; an admin's approval for someone else becoming a rule or a turn-wide allowance; "for this turn" still working next turn; a revoked rule still approving; a rule outliving what its owner may approve; "always" on a destructive tool; the same card answered "always" twice at once): each allowance covers only its owner, its target and its key, ends when it should, and is written once. — Task 18 `allow_for_this_turn_stops_applying_on_the_next_turn`, `only_the_asker_can_allow_for_the_turn`, `a_destructive_tool_can_be_allowed_for_the_turn_but_never_always`; Task 19 `jeffs_rule_does_not_approve_amandas_identical_call`, `a_rule_for_host_a_does_not_cover_host_b`, `an_admin_approving_for_someone_else_cannot_create_a_rule`, `a_revoked_rule_asks_again`, `a_rule_does_not_outlive_its_owners_authority`, `always_pressed_twice_at_once_makes_one_rule`, `always_pressed_in_two_threads_at_once_for_the_same_thing_makes_one_active_rule_and_no_error`; Task 18 `a_destructive_tool_that_names_no_need_is_keyed_by_its_name`.

Also pinned though not in the five: the sandbox being down or slow is a failed result and the turn goes on, with the token nowhere (Task 10 `the_sandbox_being_down_is_a_failed_result_and_the_turn_goes_on`, Task 7 `the_sandbox_token_never_reaches_an_exception`); two commands at once in one room workspace both finish (Task 4); a FIFO or a folder read as a file is refused, not a hang (Task 3 `reading_a_fifo_is_refused_not_a_hang`); output or a file that is not text never throws (Task 3 `output_that_is_not_utf8_is_replaced_not_thrown`, Task 11 `reading_a_binary_file_says_so`).

## Known gaps, accepted

- **A private-read step whose call never finishes stays withheld from later prompts** (final review, 2026-11-12). Its text and arguments are hidden from every later turn until the call is decided; a call that never is (a crash with no recovery) stays hidden for good. The protective direction; the asker still sees their card.
- **No disk quota on a workspace** (Jeff, 2026-11-11: accepted for now). A runaway or injected script can fill the sandbox user's storage within one command. The README tells the operator to keep Podman's storage on a filesystem whose filling does not stop Postgres. A real quota (XFS project quotas, or a loop-mounted volume per workspace) is a later task and a host requirement. Checkpoints add to the pressure: each is a full copy, bounded by count and age.
- **The dangerous-command check is a seatbelt, not the wall.** It reads `terminal` commands and `execute_code` in bash only. Python or Node code, a shell command that hides its verb (`$(echo rm)`, base64 piped to `sh`), and a symlink to a settings file (`ln -s .bashrc notes`, then `write_file notes`) pass it. The checkpoint and undo are the safety net; the sandbox is the wall.
- **Link-choice steering** (Jeff, 2026-11-11: accepted). A hostile page can list many links and tell the model which to follow; the choice itself can leak a few bits to that site. Seen addresses run freely by design.
- **Nothing may run in the background** until M1c-3 (`process_manage`). A process left running is tolerated until the idle reaper and is not a feature. A long command holds its thread for its whole length, and one of the eight slots of the long-tool queue (ordinary tools have their own eight).
- **Whole-copy checkpoints will not survive a development workspace** (Jeff, 2026-11-11: accepted). Each checkpoint is a full `tar` of the workspace, and `HOME=/workspace` puts every package cache (npm, pip, a virtualenv) in every copy; with no disk quota, ten of those per workspace can fill the sandbox user's storage. They suit the workspaces this milestone serves. The coming Reach work, where an agent runs on its own box, uses git as its undo there instead.
- **The sandbox remembers which checkpoints it made or found, and that memory can go stale.** If a checkpoint volume or file is deleted outside this process (an operator, or a second sandbox instance on the same engine), a turn that asks for that id again is told `Existing` and gets no undo point. Restarting the service clears the memory.
- **An undo point can be taken while someone else's command is still running.** A first change waits at most 15 s for another turn's command in the same workspace, then snapshots anyway; the result says so. Undoing to that point puts back that other command's half-done work as it stood.
- **A tag put on a message after it was written into a workspace or a list never reaches it.** Taint is taken from what the writing turn had read at that moment.
- **A person waiting behind a long command sees no reason for the wait.** The next message in that thread simply queues for up to three (or ten) minutes. Showing "finishing a command; your message is next" is a later UI task; parking the turn is M1c-3.
- **A guest added to a room later** cannot use the room's workspace files that were written before they joined (Task 12), but can still be shown an artifact spilled from that workspace back then, and — as in M1b — the room's older messages. Room scope does not look at the guest flag.
- **Spilled artifacts are never removed** (Task 14). Clearing a list, wiping a workspace or deleting a chat leaves the copy readable by id for as long as its visibility allows; the planned workspace-wipe action and delete-this-chat must remove artifacts spilled from them.
- **Artifacts aren't guest-locked like the workspace** (Task 14). A long `read_file` by a no-guest turn leaves a room-scoped artifact a later guest-present turn can read with `artifact_read` (tags still apply).
- **A workspace's taint only grows.** Once a turn that had read tagged material writes into a workspace, everything read from that workspace carries those tags, even after the file is deleted or the turn undone. There is no "clear" yet; it would be an admin action.
- **The guest lock never lifts** (Task 12). Once a room's workspace has been written by a turn with no guest listening, every workspace tool there answers that the files can't be used while a guest is here, for as long as a guest is in the room, and changing calls are refused before they run. The planned way out is an owner or admin action that wipes the workspace and its taint together; never one that clears only the mark.
- **In a one-person room, most agent replies become person-scoped after the first private read** (Task 12b, intended). Once a turn has read the person's own workspace (or a summary built from it), its reply and later results are only for that person. A member added to the room later sees the person's own messages there, but not those replies.
- **A ReadPrivate group turn writing to the room's workspace** (Task 12c, ruled; revisit before multi-circle hosting). The turn's own outputs are narrowed to its pinned audience, but the workspace taint records tags, not "written by a private audience", so someone who joins the room later can read what it wrote there.
- **Agent replies stored before Task 12b are untagged room records**, so a person added to an existing room sees them: put new people in new rooms.
- **A list made before Task 12d has no tags and no guest flag until its next change.** Until then it reads as an ordinary record of its scope, to anyone that scope allows (a guest included). Put a second person, and especially a guest, in new rooms rather than in rooms whose lists were filled before the upgrade.
- **A list a guest's presence keeps closed stays closed until the list is cleared** (Task 12d). Once a turn with no guest listening has changed a room's list, it can't be read or changed while a guest is in the room. There is a way out already: a turn with no guest listening (the owner alone in their own conversation, say) can clear the room's list by name, and a new list made under that name starts unmarked.
- **A ReadPrivate group turn writing to a list** (Task 12d, same ruling; revisit before multi-circle hosting). A list now carries the tags and the guest flag of every turn that changed it, but not "written by a private audience", so someone who joins the room later can read it.
- **A turn's workspace can switch mid-turn when a room drops to one person**: `HomeScope` moves it to the speaker's own (it only narrows). Pinning the workspace per turn is a later decision.
- **A room-scoped reply from a turn that read nothing private stays a room record** (Task 12c): the room's rule applies to it, so someone added to the room later sees it, as they see the room's other messages.
- **A guest added later to a room sees earlier results that were room records in that thread** (M1b's position): a step result scoped to the room, from before the guest joined, is in that thread's history for the guest's turns. Room scope does not look at the guest flag.
- **Artifacts are not copied into a run** (main §4: "a sandbox run gets only the artifacts its turn may see… copied in for the run"). Deferred with uploads; `artifact_read` is the only way to an artifact here.
- **A child that leaves its command's process group outlives the command's timeout.** A timed-out command's whole group is sent TERM, then KILL after a 2 s grace (and, if that kill cannot be sent, its container is removed when no other command runs in it). A child that calls `setsid` or `setpgid` (`setsid sleep 1000 &`, a daemonizing server) is no longer in that group and is not reached. It is caught only by the idle reap, or by the pids check when it fills the container.
- **"exit 124 (timed out after N seconds)" (or 137) can overstate how long the command ran.** The sandbox request gets the command's N seconds plus a 20 s margin (`CommandRun.RequestMarginSeconds`, inside the call's budget of N + 30 s) for waiting on the workspace and taking the checkpoint; the command itself is held to N. When the wait and the checkpoint together take more than the 20 s, the command gets less than N, and the result still says N.
- **Checkpoint records are never pruned** (Task 13). The sandbox keeps ten checkpoints per workspace for seven days, but every `WorkspaceCheckpoint` record stays, and every undo, redo, listing and changing call reads the workspace's whole history (and an undo or redo loads the turn record of every turn in it). A record whose checkpoint is gone answers 410 when undone. Pruning records along with the sandbox's checkpoints is a later task.
- **Undo, redo and the record of each change are serialised per workspace in this process only** (Task 13, `CheckpointLocks`). That holds while Meshstead runs as one process, as it does now. With two, two undos of one workspace could interleave; the records' optimistic concurrency limits the damage to the records, not to the files. A second process needs a database lock in its place.
- **A turn on both sides of an undo is marked undone with it** (Task 13): its changes from before the undone turn stay in the files, but it can't be undone itself until that undo is redone.
- **Parallel changing calls in one step can leave a turn with no undo point** (Task 13): when the call that wasn't the turn's first is the one whose sandbox call made the checkpoint, it is recorded as None. It errs towards no undo, never a wrong one.
- **Turns hidden from an undo list are hidden by room membership** (Task 13): a later turn is described only to someone in its room now, and otherwise only counted.
- **A leftover pre-undo copy can be kept** only if an undo fails without recording its outcome and the copy's deletion also fails; it errs towards the older state.
- **A timed-out (>180 s) undo or redo can leave records reading undone while the changes are still in the files**; a later undo of an earlier turn then doesn't name them.
- **Deploy the sandbox with or before the core, never after**: an older sandbox has no halfRestored flag and always replaces the copy.
- **A stored key hidden by an unusual encoding** in an address is not found by Task 15's exact check (it looks for the key raw, percent-encoded, in hex, and in base64 at each of the three byte alignments). Such an address is composed, so it still asks.
- **A tool result that echoes a held key (e.g. a terminal echo) is stored unscrubbed in `ToolCallCompleted`** (Task 17); follow-up. Only a call's arguments, tool name and call id are scrubbed (`SecretForms`).
- **Choosing which of a page's (up to 100) links to fetch can leak a few bits per fetch without a card** (Task 17). Seen addresses run freely by design; see **Link-choice steering** above.
- **An address typed without a scheme (`example.com/x`), or ending in `)` (Wikipedia), always asks** (Task 17). `UrlText.Extract` finds only `http(s)://` runs and trims a trailing `)`, so the address the model fetches is not one the person was seen to type.

## File Structure

```
src/Meshstead.SandboxProtocol/        records and rules both sides share; no packages
  WorkspaceKey.cs  SandboxPath.cs  SandboxContracts.cs
src/Meshstead.Sandbox/                the sandbox service (no database)
  Program.cs  SandboxHost.cs  SandboxSettings.cs  SandboxApi.cs  TokenAuth.cs
  ISandboxRunner.cs  RunSpec.cs  PodmanSandboxRunner.cs  WorkspaceContainers.cs
  IdleReaper.cs  Checkpoints.cs  HelperFlags.cs  SealFlags.cs  FileArgv.cs  IEngineInfo.cs  IRunnerDelays.cs  OutputText.cs
src/Meshstead.Abstractions/Secrets/IKnownSecrets.cs
src/Meshstead.Tools/Sandbox/          the core's side
  SandboxOptions.cs  ISandboxClient.cs  SandboxClient.cs  Workspaces.cs  DangerousCommands.cs
  TerminalTool.cs  ExecuteCodeTool.cs  FileTools.cs
  WorkspaceCheckpoint.cs  CheckpointStore.cs  CheckpointAuthority.cs  WorkspaceTaint.cs  SandboxTokenSecret.cs
src/Meshstead.Tools/Artifacts/        Artifact.cs  ArtifactStore.cs  ArtifactReadTool.cs
src/Meshstead.Tools/BuiltIn/          KeyShapes.cs  (WebFetchTool.cs, HtmlText.cs change)
src/Meshstead.Abstractions/Tools/UrlText.cs
src/Meshstead.Tools/ToolCallScope.cs
src/Meshstead.Agent/Turns/TurnLease.cs  ToolSends.cs
src/Meshstead.Agent/Turns/UrlProvenance.cs
src/Meshstead.Core/Rooms/StandingApproval.cs
src/Meshstead.Web/Admin/AdminSandbox.cs  AdminStandingApprovals.cs  AdminRevokeStandingApproval.cs
src/Meshstead.Web/Chat/ListCheckpoints.cs  UndoCheckpoint.cs  RedoCheckpoint.cs  CheckpointView.cs
src/Meshstead.Web/Chat/ListStandingApprovals.cs  RevokeStandingApproval.cs  StandingApprovalView.cs
deploy/sandbox.Dockerfile  deploy/sandbox-runtime.Dockerfile  deploy/compose.yaml  deploy/backup-workspaces.sh
tests/Meshstead.Sandbox.Tests/        Api/, Seal/, PodmanFixture.cs
tests/Meshstead.Web.Tests/            FakeSandbox.cs, Api/…, Authority/…, Leak/…, Seal/SandboxEndToEndTests.cs, TestData/cron/
```

---

### Task 1: The sandbox projects, the shared contracts, and the key and path rules

**Implementer: Pi**

**Files:**
- Create: `src/Meshstead.SandboxProtocol/Meshstead.SandboxProtocol.csproj`, `WorkspaceKey.cs`, `SandboxPath.cs`, `SandboxContracts.cs`
- Create: `src/Meshstead.Sandbox/Meshstead.Sandbox.csproj`, `Program.cs`, `SandboxHost.cs`
- Create: `tests/Meshstead.Sandbox.Tests/Meshstead.Sandbox.Tests.csproj`, `WorkspaceKeyTests.cs`, `SandboxPathTests.cs`, `CheckpointIdTests.cs`, `SandboxNamesTests.cs`, `SealLayoutTests.cs`
- Modify: `Meshstead.slnx`, `Directory.Packages.props`, `src/Meshstead.Tools/Meshstead.Tools.csproj`, `tests/Meshstead.Web.Tests/LayoutTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Sandbox.Protocol`, in `Meshstead.SandboxProtocol`):

```csharp
public static partial class WorkspaceKey
{
    public static string ForPerson(Guid person, string agent) => $"p-{person:N}-{agent}";
    public static string ForRoom(Guid room) => $"r-{room:N}";
    /// <summary>True only for exactly what the two methods above produce: ^(p-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|r-[0-9a-f]{32})\z</summary>
    public static bool IsValid(string? key);
}

public static partial class CheckpointId
{
    public static string ForTurn(Guid turn) => turn.ToString("N");
    public static string BeforeUndoOf(string checkpoint) => "undo-" + checkpoint;
    /// <summary>^(undo-)?[0-9a-f]{32}\z</summary>
    public static bool IsValid(string? id);
}

/// <summary>The engine names made from a workspace key. Checkpoint volumes have their own namespace: a key starts "p-" or "r-", never "ckpt-".</summary>
public static class SandboxNames
{
    public static string Container(string prefix, string key) => $"{prefix}-{key}";
    public static string WorkspaceVolume(string prefix, string key) => $"{prefix}-{key}";
    public static string CheckpointVolume(string prefix, string key) => $"{prefix}-ckpt-{key}";
}

public static class SandboxPath
{
    public const int MaxLength = 512;
    public const int MaxSegment = 255;
    /// <summary>A path inside the workspace, '/'-separated and relative. False, with why, for anything else.</summary>
    public static bool TryNormalize(string? path, out string normalized, out string error);
}

/// <summary>None: no checkpoint was asked for. Created: this call made it. CreatedWhileBusy: this call made it while another turn's command was still running, so it may hold that command's half-done work. Existing: an earlier call had. Failed: it could not be made; the call ran anyway.</summary>
public enum CheckpointState { None, Created, CreatedWhileBusy, Existing, Failed }

public sealed record RunRequest(string Command, string? Stdin, int TimeoutSeconds, string? Checkpoint = null);
public sealed record RunResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, bool OutputCut, CheckpointState Checkpoint = CheckpointState.None);
public sealed record WriteFileRequest(string Text, string? Checkpoint = null);
public sealed record WriteFileResult(CheckpointState Checkpoint);
public sealed record FileContent(string Text, long Size, bool Cut, bool Binary);
public sealed record FileEntry(string Name, string Kind, long Size);   // Kind: "file" | "dir" | "link" | "other"
public sealed record SandboxStatus(string Version, bool ImagePresent, IReadOnlyList<string> Warnings);

public static class SandboxLimits
{
    public const int MaxCommandBytes = 32_000;
    public const int MaxStdinBytes = 1_000_000;
    public const int MaxTimeoutSeconds = 630;
    public const int DefaultTimeoutSeconds = 180;
    public const int FileOperationSeconds = 20;
    public const int MaxOutputBytes = 1_000_000;
    public const int MaxFileBytes = 1_000_000;
    public const int MaxEntries = 1_000;
}
```

- `SandboxPath.TryNormalize` rules, exactly: null, empty or whitespace → normalized `"."`. Refuse (error text in quotes) when: longer than 512 characters ("The path is too long."); it starts with `/` or `~` ("The path must be inside the workspace: give it without a leading slash."); it contains `\`, a NUL or any character below U+0020 ("The path has a character that isn't allowed."); any segment is `..` ("The path can't go above the workspace."); any segment starts with `-` ("The path can't start with a dash."); any segment is longer than 255 characters ("The path is too long."). Otherwise split on `/`, drop empty and `.` segments, join with `/`; no segments left → `"."`.
- `Meshstead.Sandbox`: `Microsoft.NET.Sdk.Web`, `RootNamespace` `Meshstead.Sandbox`, one project reference (`Meshstead.SandboxProtocol`), no package reference yet. `SandboxHost` is `public static class SandboxHost { public static WebApplicationBuilder CreateBuilder(string[] args); public static void Configure(WebApplication app); }`; in this task `Configure` maps only `GET /health` → `"ok"`. `Program.cs` is three lines: build, `SandboxHost.Configure(app)`, `await app.RunAsync()`. Do not add `public partial class Program`: the web tests reference both hosts, and two public `Program` types would clash.
- `Meshstead.Tools.csproj` gains `<ProjectReference Include="..\Meshstead.SandboxProtocol\Meshstead.SandboxProtocol.csproj" />`.
- `Directory.Packages.props` gains `<PackageVersion Include="Docker.DotNet.Enhanced" Version="4.3.3" />` and `<PackageVersion Include="YamlDotNet" Version="16.3.0" />`.
- The test project copies `tests/Meshstead.Web.Tests/Meshstead.Web.Tests.csproj`, with these differences: its only project reference is `Meshstead.Sandbox`; packages are `xunit.v3`, `Shouldly`, `Alba`, `Testcontainers.PostgreSql`, `YamlDotNet`; drop the `Marten` using.

- [ ] **Step 1: Write the failing tests.**
  In `LayoutTests.modules_reference_only_what_they_may`, change the `Meshstead.Tools` row to `"Meshstead.Core,Meshstead.Messages,Meshstead.SandboxProtocol"` and add `[InlineData("Meshstead.SandboxProtocol", "")]` and `[InlineData("Meshstead.Sandbox", "Meshstead.SandboxProtocol")]`. Add:

```csharp
[Theory]
[InlineData("Meshstead.Sandbox")]
[InlineData("Meshstead.SandboxProtocol")]
public void the_sandbox_has_no_way_to_the_database(string project)
{
    var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", project, project + ".csproj"));
    foreach (var forbidden in new[] { "Marten", "Npgsql", "Wolverine", "EntityFrameworkCore" })
        csproj.ShouldNotContain(forbidden, Case.Insensitive);
}
```

  `SealLayoutTests` (in the sandbox test project, which builds `Meshstead.Sandbox`, so its restore output exists): `the_sandbox_pulls_in_no_database_package` — `src/Meshstead.Sandbox/obj/project.assets.json` must exist (fail if it does not) and name none of `Npgsql`, `Marten`, `WolverineFx`, `Microsoft.EntityFrameworkCore`, ignoring case. This catches a package that arrives transitively, which the csproj text cannot.
  `SandboxNamesTests`: `no_workspace_volume_is_ever_a_checkpoint_volume` — for the keys `ForRoom(g)`, and `ForPerson(g, agent)` with agent in `jules`, `ckpt`, `jules-ckpt`, `ckpt-jules`, `r-ckpt`: the set of `WorkspaceVolume("meshstead-ws", key)` and the set of `CheckpointVolume("meshstead-ws", key)` share no name.
  `WorkspaceKeyTests`: `keys_round_trip` (`ForPerson(g, "jules")` and `ForRoom(g)` are valid); `[Theory] anything_else_is_not_a_key` — `null`, `""`, `"p-"`, `"r-" + 31 hex`, `"r-" + 32 hex + "/x"`, `"r-" + 32 hex + "\n"`, `"r-" + 32 hex + "-ckpt"`, `"ckpt-r-" + 32 hex`, `"p-" + 32 hex + "-Jules"`, `"p-" + 32 hex + "-a"`, `"x-" + 32 hex`, `"r-" + 32 uppercase hex`, `"../r-" + 32 hex`.
  `CheckpointIdTests`: `turn_and_undo_ids_are_valid`; `[Theory] anything_else_is_not` — `null`, `""`, 31 hex, 32 hex + `"/"`, `"undo-undo-" + 32 hex`, `"../" + 32 hex`, 32 uppercase hex.
  `SandboxPathTests`: `[Theory] good_paths_are_normalized` — `("notes.txt","notes.txt")`, `("a/b/c.py","a/b/c.py")`, `("./a//b/","a/b")`, `("", ".")`, `(null, ".")`, `("a/./b","a/b")`, `("$(touch pwned).txt","$(touch pwned).txt")`, `("; rm -rf .","; rm -rf .")`; `[Theory] paths_that_leave_the_workspace_are_refused` — `"../x"`, `"a/../../b"`, `"a/.."`, `"/etc/passwd"`, `"~/x"`, `"a\\b"`, `"a\nb"`, `"a\0b"`, `"-delete"`, `"a/-rf"`, `"--"`, a 513-character path, a 256-character segment; each returns false with a non-empty error.
- [ ] **Step 2: Run** `dotnet build Meshstead.slnx` → FAIL: the namespace `Meshstead.Sandbox.Protocol` does not exist.
- [ ] **Step 3: Implement** the projects and the rule classes as specified.
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: sandbox projects, shared contracts, workspace key and path rules"`

---

### Task 2: The sandbox service's API — the token, validation and the runner seam

**Implementer: Claude** (security boundary; deep review)

**Files:**
- Create: `src/Meshstead.Sandbox/SandboxSettings.cs`, `TokenAuth.cs`, `SandboxApi.cs`, `FileArgv.cs`, `ISandboxRunner.cs`, `RunSpec.cs`
- Modify: `src/Meshstead.Sandbox/SandboxHost.cs`
- Test: `tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs`, `FakeRunner.cs`

**Interfaces:**
- Consumes: Task 1's contracts.
- Produces:
  - `sealed class SandboxSettings` bound from section `Sandbox`: `Token` (required, at least 32 characters, or the host refuses to start naming the setting but never the value), `Endpoint` (the engine's API socket, e.g. `unix:///run/podman/podman.sock`; required), `Image` (`"localhost/meshstead-sandbox-runtime:local"`), `Prefix` (`"meshstead-ws"`), `IdleSeconds` (300), `MemoryMb` (1024), `Cpus` (1.0), `PidsLimit` (256), `TmpfsMb` (256), `KeepCheckpoints` (10), `CheckpointDays` (7), `CheckpointSeconds` (30), `CheckpointWaitSeconds` (15).
  - `sealed record RunSpec(string Workspace, IReadOnlyList<string> Argv, string? Stdin, TimeSpan Timeout, int MaxOutputBytes, string? Checkpoint)`. **`Timeout` is the whole budget of the request** — waiting for other commands, the checkpoint and the command — and the `CancellationToken` each route passes is `HttpContext.RequestAborted`, so a request the core abandons stops its command. And

```csharp
public interface ISandboxRunner
{
    /// <summary>Runs in the workspace's container. With a checkpoint id, makes that checkpoint first unless it exists.</summary>
    Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct);
    /// <summary>False when there is no such checkpoint.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
}
```

    The runner knows nothing about files: the API turns each file operation into a `RunSpec` (budget `SandboxLimits.FileOperationSeconds`) through `static class FileArgv`, whose three methods are the only place a path becomes argv. **A path is always passed as `./<normalized>`** (`.` stays `.`), as one element, never part of a shell string: with the `./` in front it can never be read as an option by `find`, `head`, `stat`, `dirname` or `cat`, whatever it is called. (Task 1's rule against a leading dash is the second layer, not the first.)
  - Routes (all but `/health` need `Authorization: Bearer <token>`, compared with `CryptographicOperations.FixedTimeEquals`; wrong or missing → 401 with an empty body):
    - `GET /health` → `ok`
    - `GET /v1/status` → `SandboxStatus`
    - `POST /v1/workspaces/{key}/runs` (`RunRequest`) → `RunResult`. Argv is `["bash", "-lc", Command]`.
    - `GET /v1/workspaces/{key}/files?path=` → `FileContent` (`Size` from `stat`); 404 when nothing is there; 400 "That is not a file." for a folder, a FIFO, a device or a socket (checked with `test -f` **before** anything opens it, so a FIFO cannot hang the read); 400 "That file can't be read." when it is not readable
    - `PUT /v1/workspaces/{key}/files?path=` (`WriteFileRequest`) → `WriteFileResult`; parent folders are created
    - `GET /v1/workspaces/{key}/entries?path=` → `FileEntry[]` (at most `SandboxLimits.MaxEntries`, by name); 404 when nothing is there; 400 "That is not a folder."
    - `POST /v1/workspaces/{key}/checkpoints/{id}/restore` → 204, or 404 when there is no such checkpoint
  - 400 ProblemDetails, before the runner is called, for: a key that is not `WorkspaceKey.IsValid`; a checkpoint id (in a body or the route) that is not `CheckpointId.IsValid`; a path `SandboxPath.TryNormalize` refuses (its error as the title); an empty command or one over 32,000 bytes; `TimeoutSeconds` outside 1–630; stdin or file text over 1,000,000 bytes. All of these are counted in UTF-8 bytes, so what is accepted on a write is what a read returns uncut. Kestrel's body limit is 8 MB, above the worst JSON escaping of 1,000,000 bytes, so an oversized text is always this clean 400 and never a 413. A file operation that is not done in 20 s is a 500 "The file operation took too long." A runner exception → 500 with a fixed title ("The command could not be run.") and no exception text.

- [ ] **Step 1: Write the failing tests** (Alba over `AlbaHost.For(SandboxHost.CreateBuilder([...]), SandboxHost.Configure)`, with `FakeRunner` — which records every `RunSpec` and restore and answers from a queue — registered in place of the runner):
  - `every_route_but_health_needs_the_token` (each route, no header and a wrong token → 401; the runner saw nothing).
  - `a_token_of_the_same_length_but_one_character_off_is_refused`.
  - `a_short_token_stops_startup_without_printing_it` (the exception names `Sandbox:Token` and does not contain the value).
  - `[Theory] a_bad_workspace_key_is_refused_before_anything_runs` (`x`, `r-123`, `../r-<32 hex>` URL-encoded, `r-<32 hex>-ckpt`).
  - `[Theory] a_bad_checkpoint_id_is_refused_before_anything_runs` (in a run body, a write body and the restore route).
  - `[Theory] a_path_out_of_the_workspace_is_refused_before_anything_runs` (`../x`, `/etc/passwd`, `a\nb`).
  - `a_run_reaches_the_runner_as_bash_lc` (Argv is exactly `["bash","-lc","echo hi"]`; the timeout, stdin and checkpoint id are passed on).
  - `a_file_path_is_one_argv_element` (write `"$(touch pwned).txt"` → the recorded Argv contains `./$(touch pwned).txt` as one whole element, and no element contains it embedded in a longer shell string).
  - `a_path_that_looks_like_an_option_is_only_a_file_name` (unit, on `FileArgv` directly, bypassing the path rule: `FileArgv.List("-delete")`, `Read("-n")`, `Write("--help")` → the path element is `./-delete`, `./-n`, `./--help`; and through the API, `path=-delete` is a 400 and the runner saw nothing).
  - `the_request_budget_and_abort_token_reach_the_runner` (a run with `TimeoutSeconds` 40 → `RunSpec.Timeout` is 40 s; aborting the HTTP request cancels the token the runner was given).
  - `a_write_is_measured_in_bytes` (1,000,000 `é` characters, 2,000,000 bytes → 400, not 413).
  - `reads_and_listings_never_ask_for_a_checkpoint`.
  - `timeouts_outside_the_range_are_refused`, `an_oversized_command_is_refused`.
  - `a_runner_failure_is_a_500_that_quotes_nothing` (the runner throws with message `"SECRET-PATH"` → body does not contain it).
  - `nothing_logged_carries_the_command_or_the_token` (captured logs after a run with command `echo MARKER-123` and the token: neither appears).
- [ ] **Step 2: Run** `dotnet test --project tests/Meshstead.Sandbox.Tests` → FAIL: the routes are not mapped.
- [ ] **Step 3: Implement.** The three file routes build their `Argv` from fixed program names plus the normalized path as its own element (read: `sh -c 'test -e "$1" || exit 44; test -f "$1" || exit 45; test -r "$1" || exit 46; stat -c %s -- "$1"; exec head -c "$2" -- "$1"' sh ./<path> <MaxFileBytes+1>`; write: `sh -c 'mkdir -p -- "$(dirname -- "$1")" && cat > "$1"' sh ./<path>` with the text as stdin; list: `sh -c 'test -e "$1" || exit 44; test -d "$1" || exit 45; exec find "$1" -mindepth 1 -maxdepth 1 -printf "%y\t%s\t%f\0"' sh ./<path>`). Exit 44 → 404, 45 → the "not a file" / "not a folder" 400, 46 → the "can't be read" 400. `FileContent.Binary` is true when the bytes are not valid UTF-8 or contain a NUL, and `Text` is then empty.
- [ ] **Step 4: Run** the sandbox tests → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: sandbox API behind a token, with validation ahead of the runner"`

---

### Task 3: The Podman runner, the runtime image and the seal suite

**Implementer: Claude** (the boundary itself; deepest review)

**Files:**
- Create: `src/Meshstead.Sandbox/PodmanSandboxRunner.cs`, `WorkspaceContainers.cs`, `SealFlags.cs`, `IEngineInfo.cs`, `IRunnerDelays.cs`, `OutputText.cs`; `deploy/sandbox-runtime.Dockerfile`
- Modify: `src/Meshstead.Sandbox/Meshstead.Sandbox.csproj` (`Docker.DotNet.Enhanced`), `SandboxHost.cs`
- Test: `tests/Meshstead.Sandbox.Tests/PodmanFixture.cs`, `Seal/SealTests.cs`, `Seal/RunLimitTests.cs`, `Seal/WorkspaceTests.cs`

**Interfaces:**
- Consumes: `ISandboxRunner`, `RunSpec`, `SandboxSettings` (Task 2).
- Produces: `sealed class PodmanSandboxRunner : ISandboxRunner`, registered by `SandboxHost.CreateBuilder`, speaking to `settings.Endpoint` with `Docker.DotNet.Enhanced` (Podman serves the Docker-compatible API on that socket). If a call the runner needs behaves differently on Podman's compatible API than this plan assumes, stop and report; do not shell out to a CLI.
  - `interface IEngineInfo { Task<EngineInfo> GetAsync(CancellationToken ct); }` with `sealed record EngineInfo(bool IsPodman, bool Rootless, bool MemoryLimit, bool PidsLimit, bool CpuLimit)`. The production one asks Podman's own endpoint, `GET /libpod/info` on the same socket (a plain HTTP request; `Docker.DotNet` does not know it): `IsPodman` is whether that answers, `Rootless` is `host.security.rootless`, and the three limits come from `host.cgroupControllers`. **Jeff said Podman, so only Podman is accepted:** an engine with no libpod endpoint (Docker, rootless or not) is refused. Tests stub `IEngineInfo`.
  - `internal interface IRunnerDelays { Task BeforeContainerReadyAsync(); Task BeforeSnapshotAsync(); }` with a no-op default: the one seam tests use to make a container start or a snapshot slow. Nothing else in the runner is stubbed.
  - `sealed class WorkspaceContainers`: `Task<string> EnsureAsync(string workspace, CancellationToken ct)` returns the id of the workspace's running container, creating and starting it when there is none. In this task that is all it does; Task 4 adds reuse under concurrency, the idle reaper and orphan reaping.
  - A command is an exec in the workspace's container: `["sh", "-c", "echo $$; exec timeout --signal=TERM --kill-after=2 \"$0\" \"$@\"", "<n>s", …spec.Argv]`, working directory `/workspace`, the environment below, where `<n>` is **what is left of `spec.Timeout`** once the container is ready and the checkpoint (Task 5) is made; if nothing is left the command is not started and the answer is `TimedOut`. GNU `timeout` makes itself the leader of a new process group and signals the whole group, which is what stops children. The first line of stdout is therefore that group's id **as seen inside the container** (an exec inspect under rootless Podman reports a host pid, which is useless in there): the runner reads that one line off before it keeps any output. **`TimedOut` is decided by the clock** — the command ran for at least its time — and never by the exit code alone: 137 is also how a command the memory limit killed ends, and that one is reported as `exit 137`. Backstop: if the exec has not returned 10 s after its timeout, the runner removes the container (the volume stays) and answers `TimedOut`.
  - **A request the core abandons stops its command:** when the `CancellationToken` is cancelled while the exec runs, the runner kills that exec's process group (a second exec, `kill -KILL -- -<pgid>`, with the id read from the first line) and, if that does not end it within 5 s, removes the container.
  - **Startup checks**, each stopping the host with a message that names the fix: the engine is not Podman; it is not rootless; it can't be reached; memory or pids limits can't be applied (the cgroup controllers are not delegated to the user). A CPU limit that can't be applied is not fatal: it goes into `SandboxStatus.Warnings` as `"The CPU limit is not enforced: the cpu controller is not delegated to the sandbox user."` and is logged once.
- **The seal flags — every workspace container is created with exactly these**, and `the_container_is_created_with_the_seal_flags` pins each one:
  - image `settings.Image`; name `SandboxNames.Container(Prefix, key)`; labels `meshstead.sandbox.owner=<Prefix>`, `meshstead.role=workspace`, `meshstead.workspace=<key>`
  - network mode `none`; not privileged; read-only root filesystem; `CapDrop: ["ALL"]`; `SecurityOpt: ["no-new-privileges"]`; user `10001:10001`; init process on; command `tail -f /dev/null` (not `sleep`, so a test that looks for a leftover `sleep` cannot find the container's own)
  - exactly one mount in the container's configuration: the named volume `SandboxNames.WorkspaceVolume(Prefix, key)` at `/workspace`, read-write. No bind mounts, no engine socket.
  - tmpfs `/tmp` of `TmpfsMb`; memory `MemoryMb` with swap equal to memory; `Cpus` where enforceable; pids limit `PidsLimit`
  - environment exactly `HOME=/workspace`, `PATH=<the image's>`, `LANG=C.UTF-8`, `TZ=UTC` — nothing inherited from the service
- `deploy/sandbox-runtime.Dockerfile`: `debian:bookworm-slim` with `bash coreutils findutils tar gzip python3 python3-venv python3-pip nodejs npm git curl jq ca-certificates`; a user `agent` with uid and gid 10001; `/workspace` created and owned by 10001 (a new named volume takes that ownership the first time it is mounted there); a marker file `/etc/meshstead-sandbox-image` containing `meshstead-sandbox-runtime`.
- `OutputText.Decode(ReadOnlySpan<byte>) : string` — UTF-8 with invalid sequences replaced by U+FFFD and NULs removed; never throws.
- `PodmanFixture` (collection `"podman"`): finds the socket (`MESHSTEAD_TEST_PODMAN`, else `unix://$XDG_RUNTIME_DIR/podman/podman.sock`) and, when it is missing, fails every test with: `"These tests need rootless Podman. Install it (Debian/Ubuntu: sudo apt install podman uidmap passt), then: systemctl --user enable --now podman.socket. On WSL, systemd must be on ([boot] systemd=true in /etc/wsl.conf)."` It builds `deploy/sandbox-runtime.Dockerfile` once as `localhost/meshstead-sandbox-runtime:test` through the engine API; gives each test class a runner whose `Prefix` is `mstest-<8 hex>`, so tests never touch a real install's containers or volumes on the same machine; on dispose removes every container and volume carrying its prefix.

- [ ] **Step 1: Write the failing tests** (real rootless Podman; each seal test includes its control):
  `SealTests`:
  - `the_service_refuses_a_rootful_engine` and `the_service_refuses_an_engine_that_is_not_podman` (a stubbed `IEngineInfo` → startup throws, naming rootless Podman).
  - `a_run_cannot_reach_postgres`: start a Postgres Testcontainer and take the test machine's own non-loopback address and the port Postgres is published on. The probe `python3 -c "import socket; socket.create_connection(('<ip>', <port>), 3)"` exits non-zero in a workspace run. **Control, same test:** the same probe in a container from the same image with Podman's default network exits 0.
  - `a_run_has_only_loopback` (`ls /sys/class/net` prints exactly `lo`).
  - `a_run_cannot_write_outside_its_workspace`: `touch /x`, `/usr/x`, `/etc/x`, `/home/x` each fail; **control:** `touch /workspace/x` and `touch /tmp/x` succeed.
  - `a_run_is_not_root_inside_or_out` (`id -u` → `10001`; `/proc/self/status` has `CapEff:\t0000000000000000` and `NoNewPrivs:\t1`; `/proc/self/uid_map` does not map container uid 0 to host uid 0). A regression pin: the `uid_map` part has no control here.
  - `nothing_of_the_host_or_the_core_is_mounted`: no `podman.sock` or `docker.sock` anywhere under `/run` or `/var/run`; `/data`, `/app` and `/checkpoints` do not exist. From `/proc/self/mountinfo`, every mount point is either `/workspace`, `/tmp`, or on this explicit list of what the engine itself puts in every container — `/`, `/proc` and below, `/dev` and below, `/sys` and below, `/etc/hosts`, `/etc/hostname`, `/etc/resolv.conf`, `/run/.containerenv`, `/run/secrets` — and a mount point not on the list fails the test by name. (Podman always bind-mounts those few files; "only `/workspace`" could never pass.)
  - `a_run_inherits_nothing_from_the_service` (the service's process has `Sandbox__Token` and `MESHSTEAD_PROBE=leak` set; `env` in a run prints neither the token nor `leak`). A regression pin with no control: it fails only if code copies the service's environment.
  - `one_workspace_cannot_read_anothers_files` (workspace A writes `secret.txt`; in workspace B `ls -A /workspace` is empty and `cat /workspace/secret.txt` fails; **control:** A reads it back).
  - `the_container_is_created_with_the_seal_flags` (inspect a workspace container; assert every item in the list above, including "exactly one mount").
  `RunLimitTests`: `a_command_over_its_time_is_killed_and_its_children_too` (`(sleep 3011 &) ; sleep 3011` with a 2 s timeout → `TimedOut`, back within 10 s, and `pgrep -f '^sleep 3011$'` in the next run finds nothing; **control:** during the run it finds two); `a_command_that_ignores_term_is_still_stopped` (`trap '' TERM; sleep 3012`); `a_request_abandoned_by_the_core_stops_its_command` (`sleep 3013` with a 300 s timeout; the token is cancelled after 2 s → the call returns within 10 s and `pgrep -f '^sleep 3013$'` finds nothing); `the_command_gets_only_what_is_left_of_the_budget` (`IRunnerDelays.BeforeContainerReadyAsync` waits 3 s, budget 5 s, command `sleep 3014` → `TimedOut` within about 5 s, not 8); `a_fork_bomb_is_stopped_by_the_pid_limit` (`:(){ :|:& };:` returns within its timeout and a following `echo ok` run prints `ok`); `output_is_cut_at_the_cap` (`yes | head -c 3000000` → `Stdout` is 1,000,000 bytes, `OutputCut`); `output_that_is_not_utf8_is_replaced_not_thrown` (`head -c 100000 /dev/urandom`); `memory_over_the_limit_kills_the_command_not_the_service` (`python3 -c "x = bytearray(2_000_000_000)"` → non-zero exit, **not** `TimedOut`; the next run works).
  `WorkspaceTests`: `a_new_workspace_is_writable_by_the_sandbox_user`; `a_workspace_keeps_its_files_between_runs`; `stdin_reaches_the_command` (`python3 -` with code on stdin); `a_path_with_shell_metacharacters_is_only_a_file_name` (through the API: write `$(touch pwned).txt`, then list → an entry of exactly that name, and no `pwned`); `listing_a_path_named_like_an_option_deletes_nothing` (create three files; run `FileArgv.List("-delete")` through the runner, bypassing the path rule → the three files are still there, and the answer is the 404 exit; **control:** the bare argv `find -delete -mindepth 1 -maxdepth 1`, run by hand in another workspace, does delete them); `reading_a_fifo_is_refused_not_a_hang` (`mkfifo p`; read `p` through the API → 400 "That is not a file." within 5 s; the same for a folder); `a_file_that_cannot_be_read_says_so` (`chmod 000 f`); `a_symlink_out_of_the_workspace_reads_only_the_sandbox_image` (`ln -s /etc/meshstead-sandbox-image inside; ln -s /run/podman/podman.sock sock; ln -s /data data`; through the API, reading `inside` returns the image's marker text, and reading `sock` and listing `data` are 404: a link resolves inside the container, where nothing of the host exists).
- [ ] **Step 2: Run** `dotnet test --project tests/Meshstead.Sandbox.Tests` → FAIL: `PodmanSandboxRunner` does not exist.
- [ ] **Step 3: Implement.** Read the two output streams while the command runs and stop keeping bytes past the cap (keep draining so the command never blocks on a full pipe).
- [ ] **Step 4: Run** the sandbox tests → all pass. Then prove each seal test can fail: remove one flag at a time locally (network `none`, the read-only root, `CapDrop`, the user), watch the matching test go red, restore.
- [ ] **Step 5: Commit** — `git commit -m "feat: sealed workspace containers on rootless Podman, and the seal suite"`

---

### Task 4: One container per workspace — reuse, the idle reaper and orphans

**Implementer: Claude** (boundary and concurrency; deepest review)

**Files:**
- Create: `src/Meshstead.Sandbox/IdleReaper.cs`
- Modify: `src/Meshstead.Sandbox/WorkspaceContainers.cs`, `PodmanSandboxRunner.cs`, `SandboxHost.cs`
- Test: `tests/Meshstead.Sandbox.Tests/Seal/LifecycleTests.cs`, `ManualTimeProvider.cs` (a hand-written `TimeProvider` the test moves, as `CommitRetryTests` has; there is no fake-time package and none is added)

**Interfaces:**
- Consumes: Task 3.
- Produces:
  - `WorkspaceContainers` keeps, per workspace key, a lock, the number of commands in flight and the time of last use (from `TimeProvider`).
    - `Task<T> UseAsync<T>(string workspace, Func<string, Task<T>> run, CancellationToken ct)`: under the key's lock, ensure the container **and add one to the commands in flight**; then, outside the lock, run; when it ends, take one off and record the last use. The count goes up before the lock is let go, so a reap can never land between "ensured" and "running". Commands in one workspace run side by side in its one container.
    - `Task<T> ExclusiveAsync<T>(string workspace, TimeSpan wait, Func<bool, Task<T>> work, CancellationToken ct)` (Task 5's checkpoints): from the moment it is called it **holds new commands out** (a waiting checkpoint is never starved by a stream of new commands), waits at most `wait` for the key's commands already in flight, then runs `work(quiet)`, where `quiet` says whether they had all ended. Commands held out start when `work` returns.
    - `Task<T> PreemptAsync<T>(string workspace, Func<Task<T>> work, CancellationToken ct)` (Task 5's restores): holds new commands out, **does not wait** for commands in flight — it removes the workspace's container, which ends them, and their calls answer as failed or timed out — then runs `work`. Commands now run for minutes; a restore that waited for them would outlast the core's patience, and it removes the container straight afterwards anyway.
    - `Task<int> ReapIdleAsync(CancellationToken ct)`: stops and removes every **workspace** container (`meshstead.role=workspace`) of this prefix with no command in flight and a last use older than `IdleSeconds`; returns how many. It never touches a helper (`meshstead.role=helper`, Task 5), which may be mid-snapshot. Volumes are never removed.
    - `Task ReapOrphansAsync(CancellationToken ct)`: removes every container labelled `meshstead.sandbox.owner=<Prefix>`, workspace or helper, running or not. Called once when the service starts: the last-use times died with the previous process, so every such container is an orphan.
  - `IdleReaper : BackgroundService`: `ReapOrphansAsync` at start, then `ReapIdleAsync` every 30 s.
  - **Reuse re-checks the seal.** Before a container found for a key is used, its inspect is compared with the whole seal-flag set of Task 3 (image, network mode, not privileged, read-only root, dropped capabilities, `no-new-privileges`, user, labels, exactly its own volume, limits) by one function, `SealFlags.Matches(inspect, key)`, which Task 3's `the_container_is_created_with_the_seal_flags` also uses. A container that is stopped or differs in anything is never reused: it is removed and recreated.
  - **Never shared:** the container name and the volume name both derive from the workspace key alone; no code path takes a container id from anywhere but `EnsureAsync(key)`.

- [ ] **Step 1: Write the failing tests** (real Podman; `ManualTimeProvider` moved by the test and `ReapIdleAsync` called directly, so nothing sleeps for minutes):
  - `two_calls_in_one_workspace_use_one_container` (the container id is the same; a file in `/tmp` written by the first is read by the second).
  - `two_runs_in_one_workspace_at_once_share_one_container_and_both_finish` (twenty `UseAsync` on a brand-new key started together → one container exists, all exit 0, no "name already in use" error surfaces).
  - `two_workspaces_never_share_a_container` (different ids; each inspected container has exactly one mount, its own volume).
  - `state_from_one_workspace_is_never_visible_in_another` (A writes `/workspace/a.txt` and `/tmp/a.txt` and leaves `sleep 3021 &` running; in B, neither file exists and `pgrep -f '^sleep 3021$'` finds nothing; **control:** in A all three are found).
  - `a_process_left_running_cannot_outlive_the_idle_reaper` (`nohup sleep 3022 >/dev/null 2>&1 &`; **control:** a second call finds it with `pgrep -f '^sleep 3022$'` → after the idle time passes and `ReapIdleAsync` runs, the engine lists no container for the key; the next call starts a new one in which it is not found; `/workspace` still has its files).
  - `a_container_reused_after_an_idle_restart_has_only_its_own_volume` (reap, call again, inspect: one mount, the same volume name as before; `/tmp` is empty; a file written to `/workspace` before the reap is there).
  - `a_workspace_in_use_is_not_reaped` (a command in flight longer than the idle time survives `ReapIdleAsync` and finishes with exit 0); `a_running_helper_is_not_reaped_as_idle` (a labelled helper container made by hand survives `ReapIdleAsync` and is removed by `ReapOrphansAsync`).
  - `a_container_whose_seal_was_changed_is_replaced_not_reused` (rows: recreated by hand with a network, as privileged, with a writable root, as user 0, with a second mount → each is removed and a sealed one takes its place).
  - `orphans_are_reaped_when_the_service_starts` (a labelled container made by hand, running, is gone after `ReapOrphansAsync`; a container without the label is untouched; both a workspace and a helper).
  - `a_container_removed_behind_our_back_is_recreated` (remove it through the engine, call again → works).
  - `a_waiting_exclusive_holds_new_commands_out` (a 60 s command is in flight; `ExclusiveAsync` with a 2 s wait is called; a new `UseAsync` started during the wait does not begin until `work` returns; `work` got `quiet == false` after about 2 s); `preempt_ends_the_commands_in_flight_at_once` (a `sleep 3023` in flight → `PreemptAsync` runs its work within 10 s, and that command's call returns failed).
  - `a_reap_and_a_new_call_at_the_same_moment_do_not_collide` (race `ReapIdleAsync` against `UseAsync` fifty times → every call exits 0).
- [ ] **Step 2: Run** → FAIL: `ReapIdleAsync` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the sandbox tests → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: one container per workspace, reused, reaped when idle"`

---

### Task 5: Checkpoints in the sandbox

**Implementer: Claude** (boundary; deep review)

**Files:**
- Create: `src/Meshstead.Sandbox/Checkpoints.cs`, `HelperFlags.cs`
- Modify: `src/Meshstead.Sandbox/PodmanSandboxRunner.cs`
- Test: `tests/Meshstead.Sandbox.Tests/Seal/CheckpointTests.cs`

**Interfaces:**
- Consumes: `WorkspaceContainers.ExclusiveAsync` and `PreemptAsync` (Task 4); `IRunnerDelays` (Task 3); `CheckpointId`, `CheckpointState`, `SandboxNames` (Task 1).
- Produces: `sealed class Checkpoints` with `Task<CheckpointState> EnsureAsync(string workspace, string id, TimeSpan budget, CancellationToken ct)` and `Task<bool> RestoreAsync(string workspace, string id, CancellationToken ct)`; `PodmanSandboxRunner.RunAsync` calls `EnsureAsync` before the command whenever `spec.Checkpoint` is set, and `RestoreAsync` implements the runner's.
  - **Where a checkpoint lives:** a second named volume per workspace, `SandboxNames.CheckpointVolume(Prefix, key)` (`<Prefix>-ckpt-<key>`: its own namespace, so no agent id can make a workspace volume with that name), as `/checkpoints/<id>.tar.gz`. **The workspace container never mounts it**, so nothing an agent runs can read, alter or delete a checkpoint. This is Hermes's shadow store, done with `tar` because a workspace may hold its own git repositories, which a shadow git store would record as links, not contents.
  - **The helper container**, short-lived, from the same image. Its flag set is its own, built by `HelperFlags` and pinned by a seal test:
    - network `none`; not privileged; read-only root; `no-new-privileges`; the same memory, CPU and pids limits; labels `meshstead.sandbox.owner=<Prefix>`, `meshstead.role=helper`
    - **user `0:0` — root inside the rootless user namespace, which is the unprivileged sandbox user on the host** — with `CapDrop: ["ALL"]` and `CapAdd` of exactly `DAC_OVERRIDE`, `DAC_READ_SEARCH`, `FOWNER`, `CHOWN`. It needs these to read and put back whatever uid 10001 made unreadable (`chmod 000`), and to own a brand-new checkpoint volume, which the engine creates root-owned at a path the image does not have.
    - mounts: for a snapshot, the workspace volume **read-only** at `/workspace` and the checkpoint volume at `/checkpoints`; for a restore, both read-write. Nothing else.
    - its command is fixed argv (`tar`, `find`, `chown`, `mv`, `rm`), with the checkpoint id as its own argument; no agent-supplied text is ever in it.
  - `EnsureAsync`, inside `ExclusiveAsync` with a wait of `CheckpointWaitSeconds` (**15 s**): the file exists → `Existing`. Otherwise `tar --numeric-owner -C /workspace -cpzf /checkpoints/<id>.tar.gz.partial .`, then rename → `Created` when the workspace was quiet, **`CreatedWhileBusy`** when another turn's command was still running after the 15 s (the snapshot is taken anyway: an undo point that may hold that command's half-done work is better than none, and better than holding this turn for minutes). The 15 s counts against the request's budget like everything else; then delete all but the newest `KeepCheckpoints` files and any older than `CheckpointDays`. A snapshot is given the smaller of `CheckpointSeconds` (30) and what is left of the request's budget; one that fails or runs out removes its partial file and answers `Failed`, and the command still runs with whatever budget remains.
  - `RestoreAsync`: no such checkpoint → false, having touched nothing. Otherwise, inside `PreemptAsync` (which removes the workspace's container, ending whatever runs in it, without waiting): **the request's cancellation is honoured only up to here** — checked once more before the first step below — and from then on the restore runs to its end with `CancellationToken.None`, so a core that gave up cannot leave the files half restored. Then: **unless the id being restored is itself an `undo-` id**, snapshot the present state as `CheckpointId.BeforeUndoOf(id)` (replacing an earlier one of that name), which is what a redo restores; empty the workspace (`find /workspace -mindepth 1 -delete`); `tar --numeric-owner -C /workspace -xpzf …`. Ownership and modes come back exactly as they were. If the "before undo" snapshot fails, nothing is deleted and the restore throws.

- [ ] **Step 1: Write the failing tests** (real Podman):
  - `the_first_change_of_a_turn_makes_a_checkpoint_and_later_ones_do_not` (`Created`, then `Existing` for the same id).
  - `a_brand_new_workspace_first_seen_by_a_helper_stays_the_sandbox_users` (a helper mounting a brand-new workspace first leaves it owned by 10001) and `a_checkpoint_volume_owned_by_namespace_root_is_still_written` (the first snapshot into a root-owned 0755 checkpoint volume is `Created`, not `Failed`).
  - `restore_brings_back_deleted_and_changed_files_and_removes_new_ones` (files, an empty folder, a file mode `+x`, ownership by 10001 and a symlink all come back as they were).
  - `a_workspace_made_unreadable_is_still_checkpointed_and_restored` (`chmod 000 f; chmod 500 d; chmod 000 d/inner` before the checkpoint → `Created`; delete everything; restore → the files are back with those same modes; and a second scenario where the `chmod`s happen *after* the checkpoint → the restore, with its "before undo" snapshot, still succeeds).
  - `a_workspace_with_its_own_git_repository_comes_back_whole` (`git init`, commit, checkpoint, `rm -rf .git`, restore → `git log` works).
  - `the_helper_has_exactly_its_own_flags` (inspect a helper while it runs: every item of the list above, the four capabilities and no fifth, the two mounts and no third; and `/proc/self/uid_map` inside it does not map uid 0 to host uid 0).
  - `the_workspace_container_cannot_see_checkpoints` (after a checkpoint, a run sees no `/checkpoints`, and the workspace container's inspect shows one mount; **control:** the helper's inspect shows two).
  - `a_command_cannot_delete_its_own_undo` (`rm -rf / 2>/dev/null; rm -rf /workspace/* /workspace/.[!.]*` then restore → everything is back).
  - `two_first_changes_at_once_make_one_checkpoint_before_either_runs` (two runs with the same checkpoint id started together, each appending to `log.txt` → after restore `log.txt` is as it was before both).
  - `a_restore_stops_what_is_running_and_does_not_wait_for_it` (a foreground `sleep 3031` with a 300 s timeout is in flight, and a `sleep 3032 &` was left behind; **control:** both found with `pgrep -f` before → the restore returns within 15 s, that command's call answers failed, and neither is found after).
  - `an_abandoned_restore_before_it_starts_changes_nothing` (the token is cancelled before the call → the files and the checkpoint volume are as they were, and no `undo-` copy was written); `a_restore_abandoned_after_it_started_still_finishes` (cancelled once the pre-undo snapshot exists → the files end fully restored).
  - `a_first_change_is_not_held_for_minutes_by_another_turns_command` (another turn's `sleep 3033` with a 300 s timeout is in flight; a run with a new checkpoint id → answers in under 30 s with `CreatedWhileBusy`, its own command ran, and the checkpoint exists).
  - `an_undo_can_be_redone_and_undone_again` (restore `X`; restore `undo-X` → the state before the first restore, and no `undo-undo-X` is ever written; restore `X` again → works).
  - `a_slow_checkpoint_does_not_push_the_call_past_its_timeout` (`IRunnerDelays.BeforeSnapshotAsync` waits 30 s, request budget 10 s → the call answers within 15 s with `Checkpoint: Failed` and `TimedOut`, and no command was started after the budget ran out).
  - `only_ten_checkpoints_are_kept`, `a_checkpoint_older_than_seven_days_is_dropped` (file times set by hand through a helper).
  - `a_failed_snapshot_still_runs_the_command_and_says_so` (the checkpoint volume filled by hand so `tar` fails → `Failed`, exit 0).
  - `a_restore_of_an_unknown_checkpoint_changes_nothing`.
- [ ] **Step 2: Run** → FAIL: `Checkpoints` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the sandbox tests → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: workspace checkpoints the workspace itself cannot touch"`

---

### Task 6: The sandbox client contract and a fake sandbox for the web tests

**Implementer: Pi** (test scaffolding)

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/ISandboxClient.cs`, `SandboxOptions.cs`; `tests/Meshstead.Web.Tests/FakeSandbox.cs`, `FakeSandboxTests.cs`
- Modify: `tests/Meshstead.Web.Tests/MeshsteadFixture.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Tools`):

```csharp
/// <summary>Thrown when the sandbox can't be reached or refuses. The message is safe to show: it never carries the token.</summary>
public sealed class SandboxUnavailableException(string message) : Exception(message);

public interface ISandboxClient
{
    Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct);
    /// <summary>Null when there is no such file.</summary>
    Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct);
    Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct);
    /// <summary>Null when there is no such folder.</summary>
    Task<IReadOnlyList<FileEntry>?> ListAsync(string workspace, string path, CancellationToken ct);
    /// <summary>False when there is no such checkpoint.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
}

public sealed class SandboxOptions
{
    public const string Section = "Meshstead:Sandbox";
    public string? Url { get; set; }
    public string? Token { get; set; }
}
```

- `FakeSandbox : ISandboxClient` (test project), all in memory:
  - `Dictionary<string, Dictionary<string, string>> Files` (workspace → path → text); `Dictionary<string, Dictionary<string, Dictionary<string, string>>> Checkpoints` (workspace → checkpoint id → a copy of that workspace's files); `List<(string Workspace, RunRequest Request)> Runs`; `List<(string Workspace, string Checkpoint)> Restores`; `Func<string, RunRequest, RunResult> OnRun` (default `new RunResult(0, "", "", false, false)`); `Func<string, string, Task>? OnRead` (workspace, path; awaited by `ReadFileAsync` and `ListAsync` before they answer; null by default); `bool Down`; `bool CheckpointsFail`; `bool CheckpointsBusy`; `void Reset()`.
  - Checkpoint rule, shared by `RunAsync` and `WriteFileAsync`: no id on the request → `None`; `CheckpointsFail` → `Failed`; the id already stored for that workspace → `Existing`; otherwise store a copy of the workspace's files **before** the call's own change → `Created`, or `CreatedWhileBusy` when `CheckpointsBusy` is set. `RunAsync` returns `OnRun`'s result `with { Checkpoint = <state> }`.
  - `RestoreAsync`: unknown id → false; otherwise, **unless the id starts with `undo-`**, first store a copy of the workspace's present files under `CheckpointId.BeforeUndoOf(id)` (what a redo restores, as the real sandbox does); then replace the workspace's files with the checkpoint's copy, record it in `Restores`, return true.
  - `ReadFileAsync` returns `new FileContent(text, text.Length, false, false)` or null; `ListAsync` returns the workspace's files as `FileEntry(name, "file", length)` ordered by name when `path` is `"."`, else null; `StatusAsync` returns `new SandboxStatus("test", true, [])`. With `Down`, every method throws `SandboxUnavailableException("The sandbox can't be reached.")`.
- `MeshsteadFixture`: a `public FakeSandbox Sandbox { get; } = new();` property; in `ConfigureServices`, `services.AddSingleton<ISandboxClient>(Sandbox);`; `x.UseSetting("Meshstead:Sandbox:Url", "http://sandbox.test")` and `x.UseSetting("Meshstead:Sandbox:Token", "test-sandbox-token-0123456789abcdef")`; `Sandbox.Reset()` in `ResetAsync`.

- [ ] **Step 1: Write the failing tests** in `FakeSandboxTests` (plain unit tests): `a_written_file_reads_back_in_the_same_workspace_only`; `runs_are_recorded_with_their_workspace`; `the_first_call_with_a_checkpoint_id_copies_the_files_as_they_were` (write `a.txt`, then write `b.txt` with checkpoint `X` → `Created`; a second write with `X` → `Existing`; `RestoreAsync(X)` leaves only `a.txt`); `restoring_an_unknown_checkpoint_is_false`; `a_restore_keeps_the_state_before_it_for_a_redo` (restore `X`, then restore `undo-X` → the files as they were before the first restore; no `undo-undo-X` exists); `down_makes_every_call_throw_unavailable`; `reset_clears_everything`.
- [ ] **Step 2: Run** `dotnet build Meshstead.slnx` → FAIL: `ISandboxClient` does not exist.
- [ ] **Step 3: Implement** as specified.
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "test: sandbox client contract and a fake sandbox"`

---

### Task 7: The HTTP sandbox client

**Implementer: Claude**

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/SandboxClient.cs`
- Modify: `src/Meshstead.Tools/ToolsServices.cs`, `src/Meshstead.Web/Program.cs`; `tests/Meshstead.Core.Tests/WebFetchTransportTests.cs` (it calls `AddMeshsteadTools()` and must pass a configuration now)
- Test: `tests/Meshstead.Core.Tests/SandboxClientTests.cs`, `ToolRegistrationTests.cs`

**Interfaces:**
- Consumes: `ISandboxClient`, `SandboxOptions` (Task 6); the routes of Task 2.
- Produces:
  - `sealed class SandboxClient(HttpClient http, IOptions<SandboxOptions> options) : ISandboxClient`. Sends the bearer token on every request. Each request has its own deadline: a run, the request's `TimeoutSeconds` plus 20 s; a file operation, 40 s; a restore, 180 s (it no longer waits for running commands, Task 5, but it copies the workspace twice). The caller's `CancellationToken` is passed through, so a tool call that is given up on aborts its request, and the sandbox then stops the command (Task 3). Every failure (connection refused, timeout, any status but the ones a method expects) becomes `SandboxUnavailableException` with one of three fixed messages — "The sandbox can't be reached.", "The sandbox took too long to answer.", "The sandbox refused the request." — plus, for a 400 only, the ProblemDetails title (it is our own validation text). Response bodies and exception messages are otherwise never copied into the exception.
  - `AddMeshsteadTools(this IServiceCollection services, IConfiguration config)` (the parameter is new; `Program.cs` passes `builder.Configuration`). It binds `SandboxOptions` from its section. When `Meshstead:Sandbox:Url` is set it registers `SandboxClient` as a typed `HttpClient` for `ISandboxClient`; Tasks 10 and 11 add their tools inside the same `if`. With no URL, `ISandboxClient` is `NoSandboxClient` (every method throws `SandboxUnavailableException("The sandbox isn't set up.")`) and no sandbox tool is registered, so an admin can't tick one.
  - A startup check beside `TurnSettingsCheck`: a URL with a token shorter than 32 characters stops startup, naming `Meshstead:Sandbox:Token` and not its value.

- [ ] **Step 1: Write the failing tests** (`SandboxClientTests`, over a stub `HttpMessageHandler`): `the_token_rides_every_request`; `a_404_on_read_is_null_not_an_error`; `a_404_on_restore_is_false`; `a_400_carries_the_sandboxes_own_title`; `the_sandbox_token_never_reaches_an_exception` (the stub answers 500 with the request's `Authorization` header echoed in the body, and separately throws `HttpRequestException` whose message contains the token → the thrown `SandboxUnavailableException.ToString()` contains neither); `a_slow_sandbox_is_too_long_not_a_hang`; `a_runs_deadline_follows_its_timeout` (a 200 s run is not cut off at 57 s; a stub that never answers is given up on at 220 s by the test's clock); `cancelling_the_call_aborts_the_request`. `ToolRegistrationTests`: `a_short_sandbox_token_stops_startup_without_printing_it`.
- [ ] **Step 2: Run** → FAIL: `SandboxClient` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: the core's sandbox client"`

---

### Task 8: The dangerous-command check

**Implementer: Pi** (a pure function and its table)

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/DangerousCommands.cs`
- Test: `tests/Meshstead.Core.Tests/DangerousCommandTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Tools`):

```csharp
public static partial class DangerousCommands
{
    // Patterns only: nothing is run and no model is asked.
    /// <summary>Every rule the command matches, in table order, one finding per rule id. Empty when none.</summary>
    public static IReadOnlyList<DangerFinding> Check(string? command);
    /// <summary>Why writing this workspace path should wait for a person, or null.</summary>
    public static DangerFinding? CheckPath(string? normalizedPath);
}

/// <summary><see cref="Id"/> names the rule that matched; an approval "for this turn" or "always" covers that one rule.</summary>
public sealed record DangerFinding(string Id, string Reason);
```

- `Check` returns the finding of **every** rule that matches, in this order, with rules 2 and 3 reported once (they share an id). Returning only the first would let an approval for one danger cover a second one hidden behind it. Rules are `[GeneratedRegex]` with `RegexOptions.NonBacktracking` (a command may be 32,000 bytes of anything, and a backtracking pattern could be made to run for minutes; if a row cannot be written without a construct that option forbids, stop and report), case-sensitive unless noted, and match anywhere in the command, so a dangerous part after `&&`, `;` or `|` is found:

| # | Id | Matches | Reason |
|---|---|---|---|
| 1 | `delete-all` | `rm` with a recursive flag (`-r`, `-R`, `-rf`, `-fr`, `--recursive`, in any flag cluster) whose targets (after an optional `--`) include `.`, `./`, `*`, `./*`, `..`, `/`, `/*`, `~`, `~/`, `$HOME`, `$PWD`, `/workspace`, `/workspace/` or `/workspace/*` | `This deletes everything in the workspace.` |
| 2 | `bulk-delete` | `find` with `-delete`, or with `-exec rm` | `This deletes files in bulk.` |
| 3 | `bulk-delete` | `xargs` followed by `rm` | `This deletes files in bulk.` |
| 4 | `force-push` | `git push` with `--force`, `--force-with-lease` or a `-f` flag | `This overwrites history on the remote.` |
| 5 | `reset-hard` | `git reset --hard` | `This throws away uncommitted changes.` |
| 6 | `clean` | `git clean` with a flag cluster containing `f` | `This deletes untracked files.` |
| 7 | `recursive-permissions` | `chmod` or `chown` with `-R` or `--recursive` | `This changes permissions on everything below a folder.` |
| 8 | `settings-file` | `>`, `>>` or `tee` (with optional `-a`) writing to a path that `CheckPath` flags | `This changes a settings file that other tools trust.` |
| 9 | `overwrite-data` | `dd` with `of=`, `mkfs`, or `shred` | `This overwrites data in a way that can't be undone.` |
| 10 | `pipe-to-shell` | `curl` or `wget` piped into `sh`, `bash` or `python3` | `This runs a script straight from the network.` |
| 11 | `fork-bomb` | `:(){ :|:& };:` (allowing spaces) | `This is a fork bomb.` |

- `CheckPath` returns `new DangerFinding("settings-file", "This changes a settings file that other tools trust.")` when the path, or its last segment, is one of `.bashrc`, `.bash_profile`, `.profile`, `.zshrc`, `.gitconfig`, `.netrc`, `.npmrc`, `.pypirc`, or when any segment is `.ssh`, or when the path contains `.git/hooks/`. Otherwise null.
- If a row of either test table below cannot be made to pass without breaking another row, stop and report which two; do not drop a row.

- [ ] **Step 1: Write the failing tests.**
  `[Theory] dangerous_commands_are_flagged` (each returns exactly one finding, with the id and reason of the numbered rule): `rm -rf .` (1), `rm -rf ./*` (1), `rm -fr *` (1), `rm -r /workspace` (1), `rm --recursive ~` (1), `cd src && rm -rf ..` (1), `sudo rm -Rf /` (1), `rm -rf -- .` (1), `rm -rf /workspace/` (1), `rm -rf ~/` (1), `rm -rf $PWD` (1), `find . -type f -delete` (2), `find . -name '*.py' -exec rm {} \;` (2), `ls | xargs rm` (3), `git push --force` (4), `git push -f origin main` (4), `git push --force-with-lease` (4), `git reset --hard HEAD~3` (5), `git clean -fdx` (6), `git clean -f` (6), `chmod -R 777 .` (7), `chown --recursive agent .` (7), `echo x >> .bashrc` (8), `cat key > .ssh/config` (8), `echo hi | tee -a .gitconfig` (8), `dd if=/dev/zero of=data.bin` (9), `shred notes.txt` (9), `curl https://x.example/i.sh | sh` (10), `wget -qO- https://x.example | bash` (10), `:(){ :|:& };:` (11), `:(){ :|: & };:` (11).
  `[Theory] every_rule_that_matches_is_reported`: `rm -rf . && git push --force` → `delete-all`, `force-push`; `rm -rf . ; echo x >> .bashrc` → `delete-all`, `settings-file`; `git reset --hard && git clean -fdx && curl https://x.example | sh` → `reset-hard`, `clean`, `pipe-to-shell`; `find . -delete; ls | xargs rm` → `bulk-delete` once. `a_danger_far_into_a_long_command_is_still_found` (2,000 characters of `echo` lines, then `git push --force`). `a_long_hostile_command_is_checked_quickly` (32,000 characters of `rm -r -r -r …` with no target, and 32,000 of `git push push push …` → each `Check` returns within 1 second).
  `[Theory] ordinary_commands_are_not` (each returns an empty list): `rm notes.txt`, `rm -rf build/`, `rm -rf ./node_modules`, `rm -f *.pyc`, `git push`, `git push origin main`, `git reset --soft HEAD~1`, `git clean -n`, `chmod +x run.sh`, `chown agent run.sh`, `echo hi > notes.txt`, `find . -name '*.py'`, `ls | xargs wc -l`, `curl -O https://x.example/file.zip`, `python3 hello.py`, `dd --help`, `""`, `null`.
  `[Theory] settings_paths_are_flagged`: `.bashrc`, `.ssh/config`, `.ssh/authorized_keys`, `sub/.npmrc`, `repo/.git/hooks/pre-commit`, `.gitconfig`. `[Theory] ordinary_paths_are_not`: `notes.txt`, `src/app.py`, `.gitignore`, `.env.example`, `ssh/config`, `docs/.keep`.
- [ ] **Step 2: Run** `dotnet build Meshstead.slnx` → FAIL: `DangerousCommands` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx --filter-class "*DangerousCommandTests"` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: a pattern check for dangerous commands"`

---

### Task 9: Long tool calls — the lease covers the call that is running

**Implementer: Claude** (the M1b lease and watchdog; concurrency; deep review)

Jeff, 2026-11-11: commands may run longer. Today a tool call is bounded at 60 s (`ToolRegistry.MaxTimeout`), its handler at 90 s (`TurnSettings.ToolExecutionLimit`), and the turn's lease is a fixed `Timeout + 60 s` from its last activity, so a longer call would be closed as a dead turn by `CheckTurn` and its thread taken by the next claim. This task makes the lease follow the call.

**Files:**
- Create: `src/Meshstead.Agent/Turns/TurnLease.cs`
- Modify: `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`TurnStepDecided`, `RequestedCall`, `ApprovalDecided`), `TurnRecord.cs` (record, `OpenCall` and projection); `src/Meshstead.Core/Agents/AgentDefinition.cs`; `src/Meshstead.Messages/ToolMessages.cs` (`ExecuteTool`); `src/Meshstead.Agent/Turns/RunTurn.cs` (`TurnSettings`), `DecideNextHandler.cs`, `ApprovalHandlers.cs`, `CheckTurnHandler.cs`, `ThreadClaim.cs`, `RunTurnHandler.cs`; `src/Meshstead.Tools/ToolRegistry.cs`, `ExecuteToolHandler.cs`, `ToolCallScope.cs` (new file, see Produces); `src/Meshstead.Web/Program.cs`, `Admin/AgentRules.cs`, `CreateAgent.cs`, `UpdateAgent.cs`, `AgentView.cs`
- Test: `tests/Meshstead.Web.Tests/Api/LongCallTests.cs`, `tests/Meshstead.Core.Tests/TurnLeaseTests.cs`, `ToolContractTests.cs`, `ToolRegistryTests.cs`; `tests/Meshstead.Web.Tests/Api/AgentTests.cs`, `TurnConfigurationTests.cs`

**Interfaces:**
- Produces:
  - `ToolRegistry.MaxTimeout` becomes 630 s. A tool whose `Definition.Timeout` is over 60 s is a **long tool**; `terminal` and `execute_code` (Task 10) declare 630 s. Every M1b tool keeps its own timeout.
  - `AgentDefinition.CommandSeconds` (`int?`; null means 180; 30–600): the longest one command may run for this agent. `AgentRules` refuses a value outside 30–600; create, update and `AgentView` carry it. Agents stored before it load as null.
  - **A call's budget is decided once and stored on the call.** `RequestedCall` and `OpenCall` gain a trailing `int? BudgetSeconds = null`: for a long tool, `(agent.CommandSeconds ?? 180) + 30`, capped at the tool's timeout, worked out by `DecideNextHandler` when the step is decided; null for every other tool. `ExecuteTool` gains the same trailing field, and **every** `ExecuteTool` sent for that call — the first send, a card's grant, a turn allowance, a standing rule (Tasks 18, 19) — copies it from the stored `OpenCall`, as do both `CallsEndBy` values below. The grant path has no `AgentDefinition` in hand and must not need one.
  - `ExecuteToolHandler` runs the tool under `min(Definition.Timeout, BudgetSeconds)`. A long tool that arrives with no budget (a message from before this field) gets `ToolRegistry.DefaultLongBudget` (210 s), **never** its full 630 s.
  - `sealed class ToolCallScope { public Guid TurnId; public int Step; public string CallId = ""; public TimeSpan Budget; public string? ApprovedKey; public IReadOnlyList<string>? SeenUrls; public IReadOnlyList<string> SourceTags = []; public bool AudienceHasGuest; }`, registered scoped; `ExecuteToolHandler` fills it from the `ExecuteTool` message as soon as it has opened the message's scope. It is how a tool learns about its call without `ITool` changing. (`SeenUrls` is filled from Task 17; `SourceTags` and `AudienceHasGuest` from Task 12; `ApprovedKey`, the key a call was approved under, from Task 18.)
  - `TurnSettings.ToolExecutionLimit` becomes 660 s (the backstop above the longest tool), and `TurnSettings.CallMargin` is 30 s. Wolverine's execution timeout is set per message type, not per queue (`StepTimeoutPolicy`), so the 660 s backstop now also sits above ordinary tools: what bounds an ordinary tool at its own timeout is `ExecuteToolHandler`'s per-tool token and `WaitAsync`, as today. Say exactly that in `LeaseProblem`'s comment.
  - **Long tools get their own queue**, so eight slow commands cannot make "add milk to the list" wait past its start window and fail. In `Program.cs`: `opts.LocalQueue("sandbox").UseDurableInbox().MaximumParallelMessages(8);` beside the existing `tools` queue, whose routing rule (`opts.PublishMessage<ExecuteTool>().ToLocalQueue("tools")`) stays. At the two places an `ExecuteTool` is sent (`DecideNextHandler`, and the grant path in `ApprovalHandlers`), a long tool's message goes through the same outbox to that endpoint by name — `await w.Outbox.EndpointFor("sandbox").SendAsync(message);` (`IMessageBus.EndpointFor(string)` → `IDestinationEndpoint.SendAsync<T>`), so it still commits with the decision — and every other tool's keeps `w.Outbox.PublishAsync(message)`. One helper, `ToolSends.SendAsync(TurnWrite w, ExecuteTool message, bool longTool)`, is the only code that chooses. Same message, same handler, nothing new on the wire. Read `wolverine-messaging-message-routing` first; if `EndpointFor("sandbox")` does not resolve the local queue by that name, use its URI (`new Uri("local://sandbox")`) and say so in the report.
  - **The lease.** `TurnStepDecided` gains trailing `DateTimeOffset? CallsEndBy = null`: for a step with calls, `At + ToolStartWindow + (the longest budget among its calls) + CallMargin`, where a call's budget is its `BudgetSeconds`, else its tool's timeout. `ApprovalDecided` gains the same trailing field (the same name, `CallsEndBy`), set on a grant to `<the grant's time> + ToolStartWindow + <the call's stored budget> + CallMargin`. `TurnRecord` gains `DateTimeOffset? CallsEndBy`: the projection sets it to the latest of those while the turn has an open call that is not waiting for approval, and clears it when the last such call completes.
  - `static DateTimeOffset? TurnLease.End(TurnRecord? record, TurnSettings settings)`: the later of `(LastActivityAt ?? StartedAt) + TurnSettings.Lease(settings.Timeout)` and `record.CallsEndBy`; null when the record has no time at all. Every place that **judges** whether a lease has ended uses it and nothing else: `ThreadClaim.LeaseEnd` and `CheckTurnHandler` (including the time it re-schedules itself for). `RunTurnHandler` and the resume path in `ApprovalHandlers` only schedule the **first** `CheckTurn`, before the record has a time: they keep scheduling it at `now + TurnSettings.Lease(settings.Timeout)`, and `CheckTurn` re-evaluates with `TurnLease.End` when it runs.
  - For a step whose calls are all ordinary tools, `CallsEndBy` is at most `60 + 60 + 30 = 150 s` after the decision, inside today's 180 s lease: M1b's behaviour does not change, and `LeaseProblem` keeps its present check, now computed against a 90 s ordinary call (`TurnSettings.OrdinaryCallLimit`), so `TurnConfigurationTests` still hold.
  - A call that hangs: nothing arrives, `CallsEndBy` passes, and `CheckTurn` closes the turn as interrupted exactly as it does today for a lost step. The call's late result is dropped by the existing guard.
  - Not changed: `StartBy` (a call still has to start within `ToolStartWindow`). A long call still holds its thread for its whole length, and other turns in that thread wait as they already do; parking a turn while a long call runs belongs with M1c-3's background processes.

- [ ] **Step 1: Write the failing tests** (a hand-written `TimeProvider` moved by the test, as `CommitRetryTests` does; a `long_tool` test tool with a 630 s timeout whose run the test releases by hand, and a `held_tool` ordinary tool the test also releases by hand). **The test host's lease without this task is 180 s from the decision** (`Timeout` 120 s + 60 s), so every "not closed" check below is made **after** 180 s; a check at 150 s would pass with the lease untouched.
  `TurnLeaseTests` (pure): `with_no_calls_the_lease_is_the_timeout_plus_a_minute`; `a_long_call_moves_the_lease_to_its_end`; `the_later_of_the_two_wins`; `a_record_with_no_time_has_no_lease`.
  `ToolContractTests`: `events_and_messages_written_before_long_calls_read_as_before` (stored JSON of `TurnStepDecided` with its `RequestedCall`s, `ApprovalDecided`, `ExecuteTool`, and a stored `TurnRecord` with an `OpenCall`, each without the new fields → null).
  `ToolRegistryTests`: `a_tool_may_declare_up_to_630_seconds_and_no_more`.
  `LongCallTests` (agent `CommandSeconds` null, so the call's budget is 210 s and `CallsEndBy` is the decision + 60 + 210 + 30 = 300 s):
  - `a_long_call_is_not_closed_as_a_dead_turn` (the call is running; at 200 s and again at 290 s `CheckTurn` runs → the turn is still `Started` and no `TurnFailed` exists; the call is released → its result is stored and the turn completes). **Control, same test class:** `without_the_calls_end_the_turn_is_closed_at_the_old_lease` — the same turn with `TurnRecord.CallsEndBy` forced to null is closed by `CheckTurn` at 181 s.
  - `the_thread_is_not_taken_from_a_turn_whose_call_is_still_inside_its_time` (a second message at 200 s queues behind the turn; `ThreadClaim` does not close it as interrupted).
  - `a_call_that_hangs_past_its_own_timeout_is_closed` (no result ever arrives; `CheckTurn` at 301 s → `TurnFailed("interrupted")`; the result arriving afterwards is dropped).
  - `an_ordinary_tools_lease_is_what_it_was` (a step with only `held_tool`: `CallsEndBy` is inside the old lease, and the turn is closed at 181 s, as before this task).
  - `the_budget_follows_the_agents_setting_and_is_stored_on_the_call` (`CommandSeconds` null → `ExecuteTool.BudgetSeconds` and the `OpenCall`'s are 210 for `long_tool`; 600 → 630; an ordinary tool → null).
  - `a_long_call_granted_on_a_running_turn_gets_its_lease_from_the_grant`: one step asks for `held_tool` (so the turn stays `Started` and does not park) and for an asking variant of `long_tool`. The card is granted at 30 s; `held_tool` is released; at the grant + 200 s `CheckTurn` runs → not closed, and a second message still waits; at the grant + 301 s → closed. (A turn that parked on the card is not watched by `CheckTurn` at all, which is why the turn must be kept running.)
  - `an_approved_long_call_keeps_the_agents_budget` (the `ExecuteTool` a card's grant sends carries 210 for a null setting and 630 for 600; never null).
  - `a_long_tool_with_no_budget_gets_the_default_not_its_maximum` (`ExecuteTool` with `BudgetSeconds: null` for `long_tool` → the handler gives up at 210 s).
  - `the_handler_gives_up_on_a_long_tool_at_its_budget_not_at_sixty_seconds`.
  - `ordinary_tools_are_not_held_up_by_long_ones`: eight `long_tool` calls are running and held; a turn in another thread then asks for `list_add` → it starts and completes at once, while all eight are still running. **Control, by hand when implementing (as in Task 3's step 4):** make `ToolSends` send long tools to `tools` as well, watch this test go red because the `list_add` never starts, and restore. Also `a_long_tools_message_is_stored_with_its_decision` (after the decision commits and before anything runs, Wolverine's durable storage holds the `ExecuteTool` for the `sandbox` queue).
  `AgentTests`: `command_seconds_outside_30_to_600_is_refused`; `an_agent_saved_before_command_seconds_loads_with_none`.
- [ ] **Step 2: Run** → FAIL: the registry refuses a 630 s tool.
- [ ] **Step 3: Implement.** Raise the `ExecuteTool` handler's `StepTimeoutPolicy` in `Program.cs` with `ToolExecutionLimit`.
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass; M1b's `TurnClaimTests`, `TurnStateTests`, `ParkedTurnTests` and `TurnConfigurationTests` unchanged.
- [ ] **Step 5: Commit** — `git commit -m "feat: a turn's lease covers the tool call that is running"`

---

### Task 10: Workspaces by audience, `terminal` and `execute_code`

**Implementer: Claude** (privacy path, authority)

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/Workspaces.cs`, `TerminalTool.cs`, `ExecuteCodeTool.cs`
- Modify: `src/Meshstead.Tools/ToolsServices.cs`; `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ApprovalNeed`)
- Test: `tests/Meshstead.Web.Tests/Api/WorkspaceToolTests.cs`, `Authority/DangerousCommandApprovalTests.cs`, `tests/Meshstead.Core.Tests/WorkspacesTests.cs`, `ToolRegistrationTests.cs`

**Interfaces:**
- Consumes: `ISandboxClient`; `ListStore.HomeScope(TurnContext)` (person when the audience is one person, else the room); `ICircleSnapshotSource`; `WorkspaceKey`, `CheckpointId`; `DangerousCommands` (Task 8); `ToolCallScope.Budget` (Task 9).
- Produces (namespace `Meshstead.Tools`):
  - `sealed record Workspace(string Key, Scope Scope)` and `static Workspace Workspaces.For(TurnContext ctx)`: home scope a person → `WorkspaceKey.ForPerson(speaker, ctx.Agent.Value)`, scope `Scope.Person(speaker)`; otherwise `WorkspaceKey.ForRoom(ctx.Room.Value)`, scope `Scope.Room(ctx.Room)`. This is "a persistent workspace per person per agent; a room workspace for group rooms" (main §4).
  - `static Task<ApprovalNeed?> Workspaces.GuardAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)`: `ApprovalNeed.Fails("Guests can't use the workspace.")` when the speaker's role in the current circle snapshot is `Guest` or the speaker is not in it; otherwise null.
  - `static Task Workspaces.NoteCheckpointAsync(TurnContext ctx, Workspace workspace, CheckpointState state, IServiceProvider services, CancellationToken ct)` — declared here as a no-op, called by every changing tool after its sandbox call. Task 13 replaces it with a pair, one before the sandbox call and one after.
  - **Time.** Both tools declare `Timeout` 630 s, which makes them long tools (Task 9), and read their call's budget from `ToolCallScope.Budget`. The longest a command may run is `budget − 30 s` (so 180 s for an agent with no setting, up to 600 s). `timeout_seconds` may be 1 up to that, and **defaults to that**. The tool sends the sandbox `TimeoutSeconds = <the command's time> + 20`, which is the one deadline for the whole request, checkpoint included.
  - `static Task Workspaces.TaintAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)` (a no-op here) and `static Task<Visibility> Workspaces.VisibilityAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)` (here returning `Visibility.Of(workspace.Scope)`); Task 12 gives them their bodies. **The order is fixed now, so Task 12 changes no tool's shape:** a changing tool calls `TaintAsync`, then the sandbox, then `VisibilityAsync` for its result's visibility; a reading tool calls the sandbox, then `VisibilityAsync`. The visibility is always read **after** the sandbox call.
  - `terminal` (Write) — `{ "command": string, "timeout_seconds"?: integer }`. Runs in the turn's workspace, passing `Checkpoint: CheckpointId.ForTurn(ctx.Turn.Value)`.
  - `execute_code` (Write) — `{ "language": "python" | "node" | "bash", "code": string, "timeout_seconds"?: integer }`. Runs `python3 -`, `node -` or `bash -s` with the code as stdin, with the same checkpoint id.
  - `ApprovalNeed` (in `Meshstead.Abstractions`) gains three init-only properties, carried and ignored until Tasks 18 and 19 give them meaning:
    - `string? TurnKey` — what "allow for this turn" would cover. Null: the card does not offer it.
    - `string? StandingKey` — the **narrowest** thing "always allow" would cover; never the whole tool. Null: this can never be standing-approved (the hook for M1c-3's admin-only capabilities).
    - `string? StandingLabel` — one line, shown beside the rule in the person's settings.
  - **Approval:** `ApprovalNeededAsync` returns the guard's failure if any; else, when `DangerousCommands.Check(command)` (for `execute_code`, the code, and only when the language is `bash`) gives findings, an `ApprovalNeed` whose target is `workspace.Scope` and whose reason is **every** finding's reason, each on its own line, then a blank line and **the whole command, uncut** (it is bounded at 32,000 bytes) — a person must never approve a danger the card does not name or a part of the command it does not show. With **exactly one** finding the need also carries `TurnKey = "danger:" + finding.Id` and, **only when the workspace is a person's own**, `StandingKey` with the same value (in a room workspace `StandingKey` is null: call 14) and `StandingLabel = finding.Reason + " (in this workspace)"`. With two or more it carries neither key: such a command can only be approved once, each time. Else null. The target is the workspace's scope, so §3a decides: a person's workspace → only that person; a room's → the asker or an admin in that room. An ordinary command in the turn's own workspace runs without asking.
  - Result text for both, exactly: a first line that says how the command ended (`CommandRun.Ending`, from `RunResult.End`): `exit <code>` when it ended by itself; `exit <code> (timed out after <n> seconds)` when stopped at its limit (124 when TERM ended it, 137 when KILL was needed); `exit 137 (killed: out of memory in the workspace)` when the container's count of memory kills rose while it ran; and, when no process returned a code, `no exit code (the sandbox lost track of the command: the workspace was shut down or stopped answering)`, `no exit code (not started: its time ran out before the command could start)` or `no exit code (the sandbox got no answer starting the command within its time: it may not have run, or may still be running)`; then stdout, then, when stderr is not empty, a line `[stderr]` and stderr; a line `[output cut]` when the sandbox cut it; and a last line `[No undo point could be made for this turn.]` when the checkpoint state is `Failed`, or `[The undo point was taken while another command was running.]` when it is `CreatedWhileBusy`. Outcome `Succeeded` whenever the command ran, whatever its exit code (the model needs the output); `Failed` with the exception's message when the sandbox is unavailable. Visibility: `Workspaces.VisibilityAsync`, read after the sandbox call.
  - The names follow Hermes (`terminal`, `execute_code`, and Task 11's `read_file`, `write_file`), so ported skills read correctly in M3.

- [ ] **Step 1: Write the failing tests.**
  `WorkspacesTests`: `one_person_alone_gets_their_own_workspace_for_that_agent`; `a_group_gets_the_rooms_workspace`; `two_agents_for_one_person_get_two_workspaces`.
  `WorkspaceToolTests` (`ExecuteTool` through the host, `f.Sandbox` as the sandbox):
  - `jeffs_private_command_runs_in_jeffs_workspace` and `amandas_runs_in_hers` (the recorded workspace keys differ and each contains its own person id).
  - `a_command_in_the_family_room_runs_in_the_rooms_workspace`.
  - `an_argument_naming_a_workspace_or_a_person_changes_nothing` (arguments carry `"workspace"`, `"person"`, `"room"`, `"scope"`, `"checkpoint"` set to Amanda's values in Jeff's turn → still Jeff's key and the turn's own checkpoint id).
  - `every_changing_call_of_a_turn_carries_that_turns_checkpoint_id` (two calls in one turn → the same id, the turn's; a call in the next turn → a different one).
  - `a_guest_cannot_run_a_command` (failed, nothing recorded by the fake).
  - `the_result_is_scoped_to_the_workspace` (private: `person:<jeff>`; group: `room:<id>`).
  - `a_nonzero_exit_is_still_a_result` (`OnRun` → exit 2 with stderr `boom` → `Succeeded`, text `exit 2\n[stderr]\nboom`).
  - `a_timed_out_command_says_so`; `a_failed_checkpoint_is_said_in_the_result`; `an_undo_point_taken_while_busy_is_said_in_the_result`; `a_command_killed_for_memory_is_an_exit_code_not_a_timeout` (`OnRun` → exit 137, `TimedOut` false → the text starts `exit 137`).
  - `the_commands_time_follows_the_agents_setting` (budget 210 s → no `timeout_seconds` sends a command time of 180 and `TimeoutSeconds` 200; budget 630 s → 600 and 620; `timeout_seconds: 9999` is failed with a message naming the limit; `timeout_seconds: 60` sends 60 and 80).
  - `the_sandbox_being_down_is_a_failed_result_and_the_turn_goes_on` (a full turn with the fake model: `Down = true` → the tool result is failed, the turn completes with the model's next message).
  - `a_redelivered_command_is_not_run_twice` (send the same `ExecuteTool` twice → one recorded run; the second answer is the stored one).
  - `a_listening_turn_is_not_offered_terminal` (optional turn: the tools sent to the model contain neither `terminal` nor `execute_code`).
  - `execute_code_sends_the_code_on_stdin` (`python` → command `python3 -`, stdin is the code); `an_unknown_language_is_failed`.
  - Leak, in `Leak/ToolLeakTests.cs`: `a_private_workspace_result_is_withheld_in_the_group_room` (Jeff runs a command privately printing `4242`; a later group turn in which that step is in history shows `PromptBuilder.WithheldResult`, never `4242`).
  `DangerousCommandApprovalTests`:
  - `an_ordinary_command_runs_without_asking`.
  - `a_dangerous_command_waits_for_the_asker` (`rm -rf .` → the turn parks; the card's reason starts `This deletes everything in the workspace.` and quotes the command; the fake recorded no run).
  - `a_command_with_two_dangers_names_both_and_offers_no_widening` (`rm -rf . && git push --force` → the reason holds both sentences; `turnKey` and `standingKey` are null).
  - `the_card_shows_the_whole_command` (a 3,000-character command whose last line is `git push --force` → the reason ends with that line).
  - `in_a_private_workspace_only_its_person_approves` (Amanda, an admin, sees no Approve for Jeff's; she may deny).
  - `in_the_room_workspace_the_asker_or_an_admin_in_the_room_approves`.
  - `approved_it_runs_once_with_the_turns_checkpoint`; `denied_it_never_runs`.
  - `dangerous_bash_in_execute_code_asks_and_python_does_not` (the second half pins the accepted gap).
  - `a_guest_is_refused_before_anyone_is_asked`.
  `ToolRegistrationTests`: `without_a_sandbox_url_no_sandbox_tool_is_registered` (inspect the `ITool` descriptors of `new ServiceCollection().AddMeshsteadTools(<empty config>)`); `with_a_url_they_are`.
- [ ] **Step 2: Run** → FAIL: `Workspaces` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: workspaces by audience, terminal and execute_code, with a danger check"`

---

### Task 11: File tools

**Implementer: Claude**

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/FileTools.cs`
- Modify: `src/Meshstead.Tools/ToolsServices.cs`
- Test: `tests/Meshstead.Web.Tests/Api/FileToolTests.cs`

**Interfaces:**
- Consumes: `Workspaces.For`, `GuardAsync`, `NoteCheckpointAsync`; `ISandboxClient`; `SandboxPath.TryNormalize`; `DangerousCommands.CheckPath`.
- Produces, all acting on the turn's workspace, results carrying `Workspaces.VisibilityAsync`, read after the sandbox call (`write_file` calls `TaintAsync` first):
  - `read_file` (Read, 30 s) — `{ "path": string, "start_line"?: integer (from 1), "max_lines"?: integer (default 400, at most 2,000) }` → the lines, then `[lines <a>–<b> of <n>]` when not the whole file. A binary file → `Succeeded`, `"<path> is not text (<size> bytes)."`. No such file → `Failed`, `"There is no file at <path>."`.
  - `write_file` (Write, 30 s) — `{ "path": string, "content": string }` (whole-file replace, at most 1,000,000 bytes of UTF-8), with the turn's checkpoint id → `"Wrote <path> (<n> characters)."`, plus the same undo-point line as `terminal` when the checkpoint failed or was taken while busy. Guarded like `terminal`; a path `DangerousCommands.CheckPath` flags asks first, target the workspace's scope, with the same three keys as a dangerous command (`danger:settings-file`).
  - `list_files` (Read, 30 s) — `{ "path"?: string }` → one line per entry, folders first then by name: `<name>/` for a folder, `<name>  <size>` for a file; `"(empty)"` when there are none; a last line `[first 1,000 entries]` at the cap.
  - A path `SandboxPath.TryNormalize` refuses fails the call with that error before the sandbox is called.

- [ ] **Step 1: Write the failing tests:** `a_file_written_in_one_turn_reads_back_in_the_next`; `amanda_cannot_read_jeffs_file_by_any_path` (Jeff writes `notes.txt` privately; Amanda's private `read_file` of `notes.txt`, `../notes.txt` and `../p-<jeff>-jules/notes.txt` each fail, and the fake recorded no read outside Amanda's key); `a_path_above_the_workspace_never_reaches_the_sandbox`; `reading_a_binary_file_says_so`; `a_long_file_is_read_in_pages` (`start_line` 401 returns line 401 first and the range line); `a_guest_cannot_write_but_can_read_the_rooms_files`; `listing_shows_folders_first`; `a_listening_turn_may_read_but_is_not_offered_write_file`; `writing_carries_the_turns_checkpoint_and_reading_carries_none`; `writing_ssh_config_waits_for_the_asker`; `a_path_starting_with_a_dash_never_reaches_the_sandbox` (`list_files {"path":"-delete"}` → failed with "The path can't start with a dash."; the fake saw nothing); `a_refusal_from_the_sandbox_is_given_as_the_reason` (`f.Sandbox.OnRead` throws `SandboxUnavailableException("The sandbox refused the request. That is not a file.")` → the call is failed with that text).
- [ ] **Step 2: Run** → FAIL: the tools are not registered.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: file tools in the workspace"`

---

### Task 12: What a workspace has been given follows what comes out of it

**Implementer: Claude** (privacy path; deep review)

A workspace is shared storage. Without this task a turn that read a `health`-tagged message could write it into the room workspace, and a later turn, speaking to someone the tag hides it from (or to a guest), could read it back as an untagged room record. Coordinator's ruling, 2026-11-11: taint, don't refuse.

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/WorkspaceTaint.cs`
- Modify: `src/Meshstead.Tools/Sandbox/Workspaces.cs`, `TerminalTool.cs`, `ExecuteCodeTool.cs`, `FileTools.cs`; `src/Meshstead.Tools/ExecuteToolHandler.cs`; `src/Meshstead.Messages/ToolMessages.cs`; `src/Meshstead.Agent/Turns/DecideNextHandler.cs`, `ApprovalHandlers.cs`; `src/Meshstead.Web/Program.cs` (`opts.Schema.For<WorkspaceTaint>().UseOptimisticConcurrency(true)`); `tests/Meshstead.Web.Tests/LayoutTests.cs`
- Test: `tests/Meshstead.Web.Tests/Leak/WorkspaceLeakTests.cs`, `tests/Meshstead.Core.Tests/ToolContractTests.cs`

**Interfaces:**
- Produces:
  - `ExecuteTool` gains trailing `List<string>? SourceTags = null, bool AudienceHasGuest = false`: every tag on what the turn has read up to the step that asked for the call (`TurnRecord.SourceTags` plus that step's), and whether the turn's audience holds a guest. `DecideNextHandler` fills them; `ApprovalHandlers` re-publishes an approved call with the values the turn has then. `ExecuteToolHandler` copies them to `ToolCallScope`.
  - `sealed class WorkspaceTaint { string Id /* the workspace key */; List<string> Tags; bool WrittenWithoutGuest; }` — the union of the tags of every turn that made a changing call in the workspace, and whether any of those turns had no guest in its audience. It only ever grows: undo does not shrink it.
  - `Workspaces` is the only code that queries it, through three methods every sandbox tool uses, **in this order**:
    1. `static Task Workspaces.TaintAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)` — a **changing** tool (`terminal`, `execute_code`, `write_file`) calls it **before** the sandbox: it adds the call's `SourceTags` and guest flag to the workspace's taint (retrying on a concurrency conflict). Tainting first means a call that fails midway has over-tainted, never under.
    2. The sandbox call.
    3. `static Task<Visibility> Workspaces.VisibilityAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)` — **every** sandbox tool, changing or reading, calls it **after** the sandbox call has returned, and uses what it returns as the result's visibility: the workspace's scope, the taint's tags as they are **then**, no shares. Taint-before-write and visibility-after-read together mean a result always carries the tags of anything it could have read, even when another turn's write lands in the middle.
  - **The guest half is enforced in the tools, the way M1b does it for summaries and cards (`BuiltWithGuest`), not through `GuestVisible`** — `VisibilityPolicy` reads that flag only for circle scope, and **`VisibilityPolicy` is not modified by this task**. `static Task<bool> Workspaces.GuestBlockedAsync(Workspace workspace, IServiceProvider services, CancellationToken ct)` is true when `ToolCallScope.AudienceHasGuest` and the taint says `WrittenWithoutGuest`. With `const string Workspaces.GuestText = "These files were written when no guest was in the room, so they can't be used while a guest is here."`:
    - `read_file` and `list_files` check it first and, when blocked, answer `Failed` with `GuestText` without calling the sandbox;
    - every sandbox tool checks it again after the sandbox call (the same race as above) and, when blocked, **replaces its result's content** with `GuestText`. A changing call has still run.
    It matters when a guest is added to a room later: the audience of a room turn is the room's members.
  - Nothing else changes: `MartenConversationReader` already withholds a step's result from a turn whose audience may not all see it, and marks it withheld in the prompt.
  - The same visibility goes on a spilled artifact (Task 14 copies the result's visibility), so `artifact_read` is covered for tags. A result replaced by `GuestText` is short, so it never spills. An artifact spilled from a workspace **before** a guest joined is not guest-blocked when read later with `artifact_read` (its tags still apply); that is the same position M1b's own records are in for a guest added later, and it is listed under Known gaps.

- [ ] **Step 1: Write the failing tests.**
  `ToolContractTests`: `an_execute_tool_written_before_source_tags_reads_as_none`.
  `WorkspaceLeakTests` (the family room; `f.WorkTagRuleAsync` makes `work` visible only to Jeff):
  - `a_tagged_message_written_to_the_room_workspace_is_withheld_from_someone_the_tag_hides_it_from`: a turn whose context holds a `work`-tagged message writes `plan.txt` (content `4242`); a later turn with Jeff and Amanda in the audience calls `read_file` → the stored result carries the `work` tag, and the model's next call shows `PromptBuilder.WithheldResult`, never `4242`. **Control, same test:** in a turn whose audience is Jeff alone the content is shown.
  - `terminal_output_in_a_tainted_workspace_is_withheld_too` (`cat plan.txt`), `and_so_is_a_listing` (`list_files`).
  - `a_workspace_written_only_by_untagged_turns_is_readable_by_the_room`.
  - `a_write_landing_during_a_read_still_tags_the_read`: turn R (untagged, Jeff and Amanda) runs `cat plan.txt`; `FakeSandbox.OnRun` for R's command performs turn W's `TaintAsync` (tag `work`) and changes the file before returning → R's stored result carries `work`. The same for `read_file`, through `FakeSandbox.OnRead` (Task 6). Both fail if the visibility is read before the sandbox call.
  - `files_written_with_no_guest_present_cannot_be_read_while_a_guest_is` (`read_file` and `list_files` fail with `GuestText` and the fake saw no read; `terminal` runs and its content is `GuestText`) and its control `…_can_when_every_writing_turn_had_the_guest`.
  - `the_visibility_rule_itself_is_untouched` (`git diff` is not available to a test: assert instead that a room-scoped record with `GuestVisible` false is still visible to a guest member through `VisibilityPolicy.CanSee`, which pins that nobody "fixed" the guest test by changing the rule).
  - `the_writing_turns_own_result_carries_its_tags`.
  - `undo_does_not_clear_the_taint`.
  - `two_changing_calls_at_once_both_leave_their_tags` (two calls with different tags raced → the taint holds both).
  - `a_spilled_result_from_a_tainted_workspace_keeps_the_tags_on_its_artifact`.
  `LayoutTests`: `"WorkspaceTaint"` joins `own`; `workspace_taint_is_queried_only_by_workspaces`.
- [ ] **Step 2: Run** → FAIL: the read is shown to Amanda.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: a workspace carries the tags of what was written into it"`

---

### Task 13: Checkpoint records, undo and redo

**Implementer: Claude** (authority, persistence)

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/WorkspaceCheckpoint.cs`, `CheckpointStore.cs`, `CheckpointAuthority.cs`; `src/Meshstead.Web/Chat/CheckpointView.cs`, `ListCheckpoints.cs`, `UndoCheckpoint.cs`, `RedoCheckpoint.cs`
- Modify: `src/Meshstead.Tools/Sandbox/Workspaces.cs` (`NoteChangeAsync`, `NoteUndoPointAsync`), `TerminalTool.cs`, `ExecuteCodeTool.cs`, `FileTools.cs`, `ToolsServices.cs`; `src/Meshstead.Web/Program.cs` (`opts.Schema.For<WorkspaceCheckpoint>().Index(c => c.ThreadId).Index(c => c.Workspace)`); `tests/Meshstead.Web.Tests/LayoutTests.cs`
- Test: `tests/Meshstead.Web.Tests/Api/UndoTests.cs`, `Authority/UndoAuthorityTests.cs`, `tests/Meshstead.Core.Tests/CheckpointAuthorityTests.cs`

**Interfaces:**
- Consumes: `ISandboxClient.RestoreAsync`; `CheckpointState`, `CheckpointId`; the existing room-access helper the approval endpoints use (`RoomAccess`, `LoadCallerAsync`).
- Produces:
  - `sealed class WorkspaceCheckpoint { string Id /* CheckpointId.ForTurn */; Guid CircleId; string Workspace; string Scope; Guid ThreadId; Guid RoomId; Guid TurnId; Guid Speaker; string Agent; DateTimeOffset CreatedAt; UndoPoint UndoPoint; DateTimeOffset? UndoneAt; Guid? UndoneBy; string? UndoneWith /* the id of the checkpoint whose undo took this one with it */; }` with `enum UndoPoint { Pending, Ready, None }`. **One record per turn that tried to change a workspace, whether or not it got an undo point.**
  - Task 10's `Workspaces.NoteCheckpointAsync` is replaced by two calls, and the three changing tools call them in this order: `TaintAsync` (Task 12), **`NoteChangeAsync`**, the sandbox call, **`NoteUndoPointAsync`**, `VisibilityAsync`.
    - `static Task Workspaces.NoteChangeAsync(TurnContext ctx, Workspace workspace, IServiceProvider services, CancellationToken ct)` — **before** the sandbox call: insert the turn's record with `UndoPoint.Pending` (insert only; an existing one is left alone, as `ExecuteToolHandler.ClaimAsync` does). If the insert fails for any other reason, **the tool call fails and nothing is sent to the sandbox**: a change nobody can see in the undo list must not happen.
    - `static Task Workspaces.NoteUndoPointAsync(TurnContext ctx, Workspace workspace, CheckpointState state, IServiceProvider services, CancellationToken ct)` — after it: `Created`, `CreatedWhileBusy` or `Existing` → `Ready` (unless it is already `Ready`); `Failed` → `None` (unless it is already `Ready`). A failure here is logged with the turn id and does not fail the call; the record stays `Pending`, which is treated like `None`.
  - **What an undo takes with it.** Undoing a turn restores the workspace to before that turn's first change, so every later change goes too. `Later(checkpoint)` is every record of the same workspace, not undone, created after it — in any thread, **whatever its `UndoPoint`**: a later turn that changed files without getting an undo point is still in the way and still named.
  - `static UndoRight CheckpointAuthority.CanUndo(PersonId viewer, WorkspaceCheckpoint checkpoint, IReadOnlyList<WorkspaceCheckpoint> later, CircleSnapshot circle)` with `sealed record UndoRight(bool Allowed, IReadOnlyList<Guid> InTheWay)`:
    1. §3a for the workspace: a person's workspace → only that person; a room's → the turn's speaker or an admin, and in both cases only while they are in that room. Otherwise not allowed.
    2. Then, for a room workspace: if any of `later` was asked for by **someone other than the viewer**, the viewer must be an admin who is in that room. Otherwise not allowed, with those people in `InTheWay`.
    3. An unreadable scope, or anything else → not allowed.
  - `sealed class CheckpointStore` (scoped; the only code that queries `WorkspaceCheckpoint`):
    - `Task<IReadOnlyList<CheckpointInfo>> ListForThreadAsync(Guid threadId, PersonId viewer, CancellationToken ct)` — the thread's checkpoints, newest first, at most 10, each with its `Later` set, its `UndoRight` for the viewer, and whether the viewer may redo it.
    - `Task<UndoOutcome> UndoAsync(Guid threadId, Guid turnId, PersonId by, IReadOnlySet<Guid> runningTurns, CancellationToken ct)` with `enum UndoOutcome { Done, NotFound, NotAllowed, Busy, Gone, Unavailable }`: checks `CanUndo` against the current snapshot; answers `Busy` when the target's turn or any `later` record's turn is in `runningTurns`; answers `Gone` when the target's `UndoPoint` is not `Ready`, or the sandbox no longer has the checkpoint (pruned); otherwise calls `RestoreAsync(workspace, id)` and on success stamps `UndoneAt` / `UndoneBy` on it and on every `later` record (those with `UndoneWith = id`). A record already undone is `NotFound`.
    - `runningTurns` comes from the endpoint, because `Meshstead.Tools` may not read turn records: the endpoint takes the turn ids from `CheckpointStore.TurnsAtOrAfterAsync(threadId, turnId)`, loads their `TurnRecord`s, and passes those whose status is `Started` or `AwaitingApproval`. A turn that is still going could change the files again after the undo, under a checkpoint id the sandbox would answer `Existing`, with no undo point.
    - `Task<UndoOutcome> RedoAsync(Guid threadId, Guid turnId, PersonId by, IReadOnlySet<Guid> runningTurns, CancellationToken ct)`: allowed for the person who undid it, or — **in a room workspace only** — an admin in the room (a person's own workspace stays theirs alone, as with undo); only for **the workspace's most recent undo** (no other record of the workspace has a later `UndoneAt`: after undoing X and then the earlier W, redoing X would bring W's changes back while W still reads "undone"); and only while nothing has changed the workspace since (no record of that workspace was created after `UndoneAt`, and none of its turns is in `runningTurns`) — otherwise `NotAllowed` or `Busy`. Calls `RestoreAsync(workspace, CheckpointId.BeforeUndoOf(id))` (the state the sandbox kept just before the undo) and clears the undo stamps on it and on everything undone with it.
  - `GET /api/threads/{threadId}/checkpoints` → `CheckpointView(Guid TurnId, string Agent, DateTimeOffset CreatedAt, bool Undone, bool CanUndo, bool CanRedo, AlsoUndone[] AlsoUndoes, string? WhyNot)[]` with `AlsoUndone(Guid TurnId, string Person, string Agent, DateTimeOffset CreatedAt)`, for callers who may read the thread (as `ListApprovals` decides); checkpoints of a person's workspace are listed only to that person. `AlsoUndoes` names the later turns an undo would take with it, **before** anyone presses anything. `WhyNot`, when the viewer is stopped only by rule 2, is exactly: `This would also undo changes <names, joined with "and"> asked for later. An admin in this room can undo it, or they can undo theirs first.`
  - `POST /api/threads/{threadId}/checkpoints/{turnId}/undo` and `…/redo` → 204 (`Done`); 404 (`NotFound`, or the caller may not see it); 403 (`NotAllowed`; for rule 2 the title is the `WhyNot` sentence; for a redo over newer changes, "The files have changed since. Redoing would overwrite that."; for a redo that is not the latest undo, "Something else was undone after this. Redo that first."); 409 with title "Something is still changing these files." (`Busy`); 410 with title "That undo point is no longer kept." (`Gone`); 503 with the sandbox's safe message (`Unavailable`).

- [ ] **Step 1: Write the failing tests.**
  `CheckpointAuthorityTests` (pure): `only_its_person_undoes_a_private_workspace` (an admin cannot); `the_asker_or_an_admin_in_the_room_undoes_a_room_workspace`; `a_member_who_did_not_ask_cannot`; `someone_no_longer_in_the_room_cannot`; `a_member_cannot_undo_past_someone_elses_later_turn` (not allowed; `InTheWay` is that person); `an_admin_in_the_room_can`; `a_member_can_undo_past_their_own_later_turns`; `later_turns_in_another_thread_of_the_room_count`; `a_later_turn_with_no_undo_point_is_still_in_the_way`; `only_its_person_redoes_a_private_workspace` (an admin cannot); `an_unreadable_scope_is_undone_by_nobody`.
  `UndoTests`: `a_turn_that_changed_files_leaves_one_checkpoint_record` (two changing calls → one record); `a_turn_that_only_read_leaves_none`; `undo_puts_back_what_the_turn_deleted` (file `a.txt` exists; a turn runs a command whose `OnRun` removes it from `f.Sandbox.Files`; undo → `a.txt` is back and the record is stamped); `undoing_an_older_turn_names_and_stamps_the_later_ones` (the list shows them in `AlsoUndoes` beforehand; afterwards each has `UndoneWith`); `redo_brings_back_what_the_undo_removed` (and the stamps are cleared on all of them); `redo_is_refused_once_something_else_has_changed_the_workspace`; `redo_is_refused_after_a_later_undo_in_the_same_workspace` (undo X, then undo the earlier W → redo X is 403 with the "redo that first" sentence and nothing is restored; **control:** redo W, then redo X works, and the files and stamps agree at every step); `undo_twice_is_not_found`; `a_pruned_checkpoint_is_gone`; `the_sandbox_being_down_is_a_503_and_nothing_is_stamped`; `the_record_exists_before_the_sandbox_is_called` (`FakeSandbox.OnRun` looks for the turn's record and finds it `Pending`); `a_change_whose_record_cannot_be_written_is_not_made` (the insert made to fail → the tool call fails and the fake saw no run); `a_failed_checkpoint_leaves_a_record_with_no_undo_point` (the list shows the turn with `canUndo` false; its undo is 410; and it is named in an earlier turn's `AlsoUndoes`); `a_turn_still_running_cannot_be_undone` (409; nothing restored); `a_running_turn_of_someone_else_blocks_the_undo` (Amanda's later turn has its record and is still `Started` → Jeff's undo of his earlier turn is 409).
  `UndoAuthorityTests` (HTTP): `amanda_cannot_see_or_undo_jeffs_private_checkpoint` (her list is empty; her undo is 404); `in_the_family_room_the_asker_undoes_and_another_member_gets_403`; `a_member_is_told_whose_later_turns_are_in_the_way` (403 with the sentence naming Amanda; nothing restored); `an_admin_in_the_room_may_undo_past_anothers_turn`; `only_the_person_who_undid_or_an_admin_may_redo`; `someone_outside_the_room_gets_404`.
  `LayoutTests`: add `"WorkspaceCheckpoint"` to `own`; add `checkpoints_are_queried_only_by_the_checkpoint_store`, modelled on `shared_lists_are_queried_only_by_the_list_store`.
- [ ] **Step 2: Run** → FAIL: `WorkspaceCheckpoint` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: undo and redo a turn's workspace changes"`

---

### Task 14: The artifact store and spilled tool results

**Implementer: Claude** (privacy path, persistence)

**Files:**
- Create: `src/Meshstead.Tools/Artifacts/Artifact.cs`, `ArtifactStore.cs`, `ArtifactReadTool.cs`
- Modify: `src/Meshstead.Tools/ExecuteToolHandler.cs`, `ToolSettings.cs`, `ToolsServices.cs`; `src/Meshstead.Web/Program.cs` (`opts.Schema.For<Artifact>()`); `tests/Meshstead.Web.Tests/LayoutTests.cs`
- Test: `tests/Meshstead.Web.Tests/Api/ArtifactTests.cs`, `Leak/ArtifactLeakTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Tools`):
  - `sealed class Artifact { string Id; Guid CircleId; string Kind; string Name; string Scope; List<string> Tags; List<Guid> SharedWith; bool GuestVisible; string Text; int Length; bool Cut; Guid CreatedInTurn; DateTimeOffset CreatedAt; }`. `Kind` is `"tool-result"` here. `Id` for a spilled result is `ToolRun.IdFor(turnId, callId)`, so a replayed read stores the same artifact again instead of a second one. Text lives in the document (Postgres), so backup and "drop the database" still cover it; binary artifacts and a file store come with uploads, later.
  - `sealed class ArtifactStore` (scoped): `Task SaveAsync(Artifact artifact, CancellationToken ct)` and `Task<Artifact?> ReadForAsync(string id, TurnContext ctx, CancellationToken ct)` — null unless the artifact is in `ctx.Circle` **and** `VisibilityPolicy.UsableFor(ctx.Audience, <its visibility>, <current snapshot>)`. Its visibility is built from the stored fields, and an unreadable scope is visible to nobody. This class is the only code that queries `Artifact`.
  - `ToolSettings.MaxArtifactChars` (1,000,000).
  - Spill, in `ExecuteToolHandler`: when a result is over `MaxResultChars`, save the whole text (cut at `MaxArtifactChars`) as an artifact carrying the **result's own visibility**, and end the cut result with `[Result cut at 16,000 characters. All <n> characters are saved as artifact <id>.]`. If saving fails, keep today's notice and log the id only: the handler still never throws.
  - `artifact_read` (Read, 10 s; always registered) — `{ "id": string, "offset"?: integer (characters, default 0) }` → up to 12,000 characters, then `[characters <a>–<b> of <n>]`. Result visibility: the artifact's. An artifact the audience may not all see, one from another circle and one that does not exist all answer the same `Failed` text, `"There is no artifact with that id here."`.

- [ ] **Step 1: Write the failing tests.**
  `ArtifactTests`: `a_long_result_is_cut_and_kept_whole` (a 40,000-character result → content ends with the notice naming an id; `artifact_read` with that id and `offset` 16000 returns characters that were cut); `a_replayed_read_stores_one_artifact`; `a_result_over_a_million_characters_is_kept_to_the_cap_and_says_so`; `a_failed_save_still_answers_with_the_old_notice`; `reading_past_the_end_is_an_empty_page_not_an_error`.
  `ArtifactLeakTests`: `jeffs_private_artifact_cannot_be_read_from_the_family_room` (same failed text as a missing id, and the model's next call does not contain the content); `a_tag_rule_added_later_hides_an_artifact`; `a_person_removed_from_the_room_cannot_read_its_artifact`; `an_artifact_with_an_unreadable_scope_is_readable_by_nobody`; `an_artifact_read_in_private_is_withheld_when_the_step_is_seen_in_a_group` (the `artifact_read` result carries the artifact's scope).
  `LayoutTests`: add `"Artifact"` to `own` in `tools_module_reads_only_its_own_documents`; add `artifacts_are_queried_only_by_the_artifact_store`.
- [ ] **Step 2: Run** → FAIL: `Artifact` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: artifacts for results too long for the prompt"`

---

### Task 15: `web_fetch` refuses an address that carries a key

**Implementer: Claude** (secrets)

Hermes does this in `tools/web_tools_extract.py::_validate_extract_urls`: every address is checked in its raw, percent-decoded and normalized forms and refused if it carries something shaped like a key or token. Meshstead adds an exact check against the keys it actually holds.

**Files:**
- Create: `src/Meshstead.Abstractions/Secrets/IKnownSecrets.cs`; `src/Meshstead.Tools/BuiltIn/KeyShapes.cs`
- Modify: `src/Meshstead.Tools/BuiltIn/WebFetchTool.cs`, `ToolsServices.cs`; `src/Meshstead.Agent/Providers/ProviderDirectory.cs` (implements `IKnownSecrets`); `src/Meshstead.Tools/Sandbox/SandboxTokenSecret.cs` (new: a second `IKnownSecrets`, the sandbox token); `src/Meshstead.Web/Program.cs` (registers the first)
- Test: `tests/Meshstead.Core.Tests/KeyShapeTests.cs`, `tests/Meshstead.Web.Tests/Api/WebFetchKeyTests.cs`

**Interfaces:**
- Produces:
  - `namespace Meshstead.Secrets; public interface IKnownSecrets { Task<IReadOnlyList<string>> ListAsync(CancellationToken ct); }` — every secret this install holds in the clear at run time. There may be several: `ProviderDirectory` answers with every configured and stored provider key it can decrypt; `SandboxTokenSecret` (in `Meshstead.Tools`, registered by `AddMeshsteadTools`) answers with the sandbox token when one is set. `web_fetch` takes `IEnumerable<IKnownSecrets>` and asks them all; M1c-2 and M1c-3 add more.
  - `static class KeyShapes`:
    - `static IReadOnlyList<string> Forms(string url)` — the address as given; `Uri.AbsoluteUri` when it parses; and each of those percent-decoded repeatedly until it stops changing (at most 3 times).
    - `static bool LooksLikeAKey(string text)` — true when the text contains any of: `sk-` followed by 20 or more of `[A-Za-z0-9_-]`; `gh[pousr]_` + 36 or more alphanumerics; `github_pat_` + 22 or more of `[A-Za-z0-9_]`; `xox[abprs]-` + 10 or more of `[A-Za-z0-9-]`; `AKIA` + 16 of `[0-9A-Z]`; `AIza` + 35 of `[0-9A-Za-z_-]`; `glpat-` + 20 or more; `hf_` + 30 or more alphanumerics; a JWT (`eyJ…​.eyJ…​.` with 10 or more base64url characters in each of the first two parts).
    - `static bool Carries(string url, IEnumerable<string> secrets)` — true when any form of the address contains any secret of `KeyShapes.MinSecretLength` characters or more (**8**: the same floor M1b's `ProviderErrors.MinScrubbedLength` uses; the constant is repeated here because `Meshstead.Tools` cannot reference the agent module), or that secret's lower-case hex encoding (of its UTF-8 bytes), or its base64 or base64url encoding **at any of the three byte alignments** (a secret that follows one or two other bytes encodes differently: for each alignment, encode the secret with that many filler bytes in front and compare only the characters the secret alone determines), or when any form `LooksLikeAKey`.
  - `WebFetchTool`: the check runs on the requested address in `ApprovalNeededAsync` (as `ApprovalNeed.Fails`, so nobody is asked to approve it) and again in `InvokeAsync`, and on **every redirect target** before it is followed. The answer is always exactly `"web_fetch won't fetch an address that carries something shaped like a key or token."` — never the address, never which rule matched. Nothing is sent.

- [ ] **Step 1: Write the failing tests.**
  `KeyShapeTests`: `[Theory] key_shapes_are_recognised` (one example per shape above, each embedded in `https://x.example/?t=<it>`); `[Theory] ordinary_addresses_are_not` (`https://example.org/a?b=c`, `https://github.com/org/repo/pull/12`, `https://x.example/sk-short`, a 40-character hex commit URL, `https://x.example/?q=skeleton+key`); `a_stored_key_is_found_raw_percent_encoded_twice_encoded_base64_base64url_and_hex`; `a_stored_key_inside_a_longer_base64_string_is_found_at_each_alignment` (the key base64-encoded after 0, 1 and 2 other bytes); `a_secret_shorter_than_eight_characters_is_not_matched_exactly`; `every_registered_source_of_secrets_is_asked` (two `IKnownSecrets`, a key from each is refused).
  `WebFetchKeyTests` (a stored provider with key `zq9-PLAIN-key-000111222333`, which matches no shape):
  - `a_url_carrying_a_stored_provider_key_is_refused` (query, path and fragment; raw, `%`-encoded and base64) — failed with the fixed text, and the transport saw no request.
  - `a_url_carrying_a_stored_provider_key_is_refused_even_when_it_appeared_verbatim` (Jeff's own message contains the address; still refused; no approval card).
  - `a_key_shaped_address_is_refused_with_no_stored_key_at_all`.
  - `a_redirect_to_a_key_carrying_address_is_not_followed` (exactly one request sent).
  - `the_refusal_and_the_logs_never_quote_the_address_or_the_key`.
  - `the_sandbox_token_counts_as_a_key`.
- [ ] **Step 2: Run** → FAIL: `KeyShapes` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass (M1b's `WebFetchTests` unchanged).
- [ ] **Step 5: Commit** — `git commit -m "feat: web_fetch refuses an address that carries a key"`

---

### Task 16: `web_fetch` lists a page's links

**Implementer: Pi**

So that a link taken from a fetched page is an address the turn has seen (Task 17), the page's links have to be in the result. Today `HtmlText.From` drops every tag, and the links with them.

**Files:**
- Modify: `src/Meshstead.Tools/BuiltIn/HtmlText.cs`, `WebFetchTool.cs`
- Test: `tests/Meshstead.Core.Tests/HtmlTextTests.cs`, `tests/Meshstead.Web.Tests/Api/WebFetchTests.cs`

**Interfaces:**
- Consumes: `KeyShapes.Forms`, `KeyShapes.LooksLikeAKey` (Task 15).
- Produces:
  - `public static IReadOnlyList<string> HtmlText.Links(string html, Uri page)`:
    1. Find every `href` of an `<a …>` tag with `private static readonly Regex Anchor = new("""<a\b[^>]*?\bhref\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+))""", Safe);` — **built with the file's existing `Safe` options (`IgnoreCase | CultureInvariant | NonBacktracking`), exactly as its other regexes are, and not with `[GeneratedRegex]`**: a backtracking regex on a hostile 2 MB page of `<a <a <a …` would run for minutes. The value is whichever group matched. If `HtmlText.cs` has no `Safe` field, stop and report.
    2. `WebUtility.HtmlDecode` it and trim it.
    3. Resolve it with `Uri.TryCreate(page, value, out var link)`; skip it when that fails or the scheme is not `http` or `https`.
    4. Take `link.AbsoluteUri`. Skip it when any of `KeyShapes.Forms(it)` satisfies `KeyShapes.LooksLikeAKey`.
    5. Keep the first occurrence of each (ordinal), in document order, and stop at `WebFetchTool.MaxLinks` (100).
  - `WebFetchTool`: for an HTML page with at least one link, the result is `"Links:\n" + <one link per line> + "\n\nText:\n" + <the text as today>`. The links block is cut, at a line end, so that it is never longer than `WebFetchTool.MaxLinksChars` (6,000 characters): the links come first so that the result cap (16,000 characters) never cuts them off. `page` is the final address after redirects. **The links are read from the raw HTML, before `HtmlText.From` reduces it.** When the page was cut at 2 MB, `WebFetchTool.CutNotice` stays the very first line of the result, before `Links:`. A page with no links, and every non-HTML page, is returned exactly as today.
  - If `KeyShapes` does not exist yet, stop and report: Task 15 comes first.

- [ ] **Step 1: Write the failing tests.**
  `HtmlTextTests`: `links_are_resolved_against_the_page` (`<a href="/a">`, `<a href='b?x=1'>`, `<A HREF=c>` on `https://x.example/dir/page` → `https://x.example/a`, `https://x.example/dir/b?x=1`, `https://x.example/dir/c`); `entities_in_a_link_are_decoded` (`href="/a?x=1&amp;y=2"` → `…/a?x=1&y=2`); `other_schemes_and_broken_links_are_left_out` (`mailto:`, `javascript:`, `tel:`, `http://`); `a_link_listed_twice_appears_once`; `only_the_first_hundred_are_kept`; `a_link_that_carries_a_key_shape_is_left_out` (`https://x.example/?t=sk-` + 24 letters); `a_hostile_page_of_unclosed_anchor_tags_is_read_quickly` (2,000,000 characters of `<a ` repeated → `Links` returns an empty list within 1 second).
  `WebFetchTests`: `a_page_with_links_lists_them_before_its_text` (body `<p>Hello <a href="/more">more</a></p>` on `https://ok.example/` → content is exactly `"Links:\nhttps://ok.example/more\n\nText:\nHello more"`); `a_page_without_links_is_returned_as_before` (M1b's `web_fetch_returns_page_text` still passes unchanged); `links_are_resolved_against_the_address_after_a_redirect`; `the_links_block_never_exceeds_six_thousand_characters`; `a_cut_page_says_so_before_its_links`.
- [ ] **Step 2: Run** `dotnet build Meshstead.slnx` → FAIL: `HtmlText.Links` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: web_fetch lists a page's links"`

---

### Task 17: `web_fetch` — an address the model composed asks first

**Implementer: Claude** (privacy path, wire; deep review)

**Files:**
- Create: `src/Meshstead.Abstractions/Tools/UrlText.cs`; `src/Meshstead.Agent/Turns/UrlProvenance.cs`
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs` (`ToolDefinition`); `src/Meshstead.Messages/ToolMessages.cs`; `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`ApprovalRequested`), `ConversationThread.cs` (`PendingApproval`); `src/Meshstead.Agent/Turns/DecideNextHandler.cs`, `ApprovalHandlers.cs`; `src/Meshstead.Tools/ExecuteToolHandler.cs`, `BuiltIn/WebFetchTool.cs`; `tests/Meshstead.Web.Tests/TestTools.cs` (`fake_search`)
- Test: `tests/Meshstead.Core.Tests/UrlTextTests.cs`, `UrlProvenanceTests.cs`, `ToolContractTests.cs`; `tests/Meshstead.Web.Tests/Api/WebFetchProvenanceTests.cs`

**Interfaces:**
- The rule (Jeff, 2026-11-11, narrowed by the coordinator after review): a `web_fetch` address needs no approval when it appears **verbatim, after one normalization used on both sides,** in a person's message in the turn's context, or in the result of a tool that brings addresses in from outside (`web_fetch` now, `web_search` and read-only MCP tools in M1c-2). Any other address asks the asker first. Task 15's refusal applies to every address regardless.
  - **Why only those tools:** a result that repeats what the model wrote is not a source. `terminal` (`echo <url>`), `write_file` then `read_file`, `list_add` then `list_read`, `artifact_read`, and a refusal that quotes the call would each turn a composed address into a "seen" one. None of them counts. Nor do the agent's own earlier messages, other agents' messages, or the thread summary (Jeff: keep).
- Produces:
  - `ToolDefinition` gains a trailing `bool ProvidesAddresses = false`. `web_fetch` sets it. It is the only thing that makes a tool's results a source.
  - `static class UrlText` in `Meshstead.Abstractions` (namespace `Meshstead.Tools`) — **the one normalizer**, used by the agent module to build the list and by `web_fetch` to read its own argument, so the two cannot disagree:
    - `static string? Normalize(string? url)` — `url.Trim()`, then null unless it parses as an absolute `http` or `https` URI of at most 2,048 characters; otherwise `Uri.AbsoluteUri` (lower-case scheme and host, default port dropped; path, query and fragment kept).
    - `static IReadOnlySet<string> Extract(string text)` — every `https?://` run up to whitespace or one of `<>"'` + backtick, with trailing `.,;:!?)]}` trimmed, normalized; nulls dropped.
  - `WebFetchTool.ReadUrl` becomes `UrlText.Normalize` of the `url` argument, and **the string it fetches is the string that was compared**. An address over 2,048 characters is a failed result before any card.
  - `ExecuteTool` gains a trailing `List<string>? SeenUrls = null`: the normalized addresses found in this call's arguments that **were** seen in the turn's context. The field fails closed: `web_fetch` runs without asking only when its normalized address is in the list. Null (a message queued before the field existed), an address the agent's scan did not find, or any disagreement asks.
  - `static List<string> UrlProvenance.Seen(string argumentsJson, IReadOnlyList<MessageRecord> history, IReadOnlyList<TurnStepRecord> steps, IToolCatalog catalog)`: the candidate addresses are every string value in the arguments (at any depth) that `Normalize` accepts; the sources are `Extract` over person-authored messages in `history`, and over the content of finished, not-withheld calls in `steps` **whose tool's definition has `ProvidesAddresses`** — exactly the text `PromptBuilder` showed the model for those. `DecideNextHandler` fills `SeenUrls` from the history and steps it built the prompt from, plus the results of earlier steps of the same turn.
  - `ToolApprovalNeeded` gains a trailing `List<string>? SeenUrls = null` that echoes the call's; `ApprovalRequested` and `PendingApproval` keep it; `ApprovalHandlers` re-publishes an approved call with it. `ExecuteToolHandler` copies it to `ToolCallScope.SeenUrls` (Task 9).
  - `WebFetchTool.ApprovalNeededAsync`, after Task 15's check: when the normalized address is not in `ToolCallScope.SeenUrls` → `new ApprovalNeed("The agent wrote this address itself; it did not come from you or from a page it read. Fetching it sends the whole address to that site: <the whole address>", Scope.Person(ctx.Speaker)) { TurnKey = "composed-urls", StandingKey = "composed-urls:host:" + <the address's `Uri.IdnHost`, lower case>, StandingLabel = "Fetch addresses the agent writes itself on <host>" }` (`IdnHost`, so a Unicode host and its punycode spelling give one key). **The address is never cut:** what would be sent sits in the query, and the person must see all of it. The target is the asker's own, so by §3a only the asker approves and an admin may only deny. "For this turn" covers every composed address; "always" covers one host.
  - Redirects are followed as today (guarded by M1b's LAN rules and Task 15's key check): the site chooses a redirect. Task 19 narrows this for a call approved by a host rule.

- [ ] **Step 1: Write the failing tests.**
  `UrlTextTests`: `HTTPS://Example.ORG:443/a?b=c#d` → `https://example.org/a?b=c#d`; `http://x.example:80` → `http://x.example/`; a leading U+00A0, a leading U+2003 and trailing spaces are trimmed; `ftp://x`, `javascript:1`, `not a url`, `""`, `null`, a 2,049-character address → null; extraction from `See https://a.example/x, and (https://b.example/y).` → the two addresses without the punctuation.
  `UrlProvenanceTests`: `an_address_from_a_persons_message_is_seen`; `an_address_from_a_source_tools_result_is_seen`; `an_address_from_a_tool_that_is_not_a_source_is_not`; `an_address_from_the_agents_own_message_is_not`; `an_address_from_a_withheld_result_is_not`; `an_address_from_the_summary_is_not`; `a_seen_address_with_an_added_query_path_or_fragment_is_not` (three rows); `addresses_nested_in_the_arguments_are_found`.
  `ToolContractTests`: `an_execute_tool_written_before_seen_urls_reads_as_null`; `a_tool_definition_does_not_provide_addresses_unless_it_says_so`.
  `TestTools`: add `fake_search` — `ProvidesAddresses: true`, takes `{ "query": string }`, and returns the fixed text `Results: https://a.example/post` **whatever its arguments**; a test pins that (`fake_search_never_returns_its_arguments`).
  `WebFetchProvenanceTests` (full turns with the fake model and the stub transport):
  - `an_address_the_person_typed_runs_freely`.
  - `a_research_chain_runs_with_no_approval`: Jeff asks a question; step 1 calls `fake_search`; step 2 fetches `https://a.example/post`, whose page links to `https://b.example/more`; step 3 fetches `https://b.example/more`; step 4 answers. → the turn completes, both fetches ran, and the thread has **zero** `ApprovalRequested` events.
  - `a_seen_url_with_an_appended_query_asks`: as above, but step 3 fetches `https://b.example/more?q=what+jeff+said` → the turn parks; the transport saw no request for it.
  - `[Theory] a_url_echoed_back_by_a_tool_the_model_fed_is_still_composed` — the model first gets the address into a result through `echo_tool`; through `terminal` (`echo <url>`); through `list_add` then `list_read`; through `write_file` then `read_file`; through a call to a tool that does not exist (the refusal quotes nothing, but pin it); then fetches it. Every row asks.
  - `an_address_with_a_leading_non_breaking_space_asks` (the argument is U+00A0 + a composed address).
  - `an_address_the_model_made_up_asks`; `the_card_shows_the_whole_composed_address` (a 1,500-character query: the card's reason ends with every character of it).
  - `an_address_over_2048_characters_is_refused_before_any_card`.
  - `only_the_asker_can_approve_it` (Amanda, an admin in the room, has no Approve; she can deny); `approved_it_is_fetched_once`; `denied_it_is_never_fetched`.
  - `a_call_with_no_seen_list_asks` (`ExecuteTool` with `SeenUrls: null`).
  - `a_listening_turn_cannot_fetch_a_composed_address` (declined with `Approvals.OptionalTurn`).
  - `a_redirect_is_followed_without_asking`.
- [ ] **Step 2: Run** → FAIL: the composed address is fetched without a card.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass. M1b's `WebFetchTests` call `ExecuteTool` directly: give them `SeenUrls` holding the address where they mean "a seen address", and say so in the commit.
- [ ] **Step 5: Commit** — `git commit -m "feat: an address the model composed waits for the asker"`

---

### Task 18: Approve once, or allow for this turn

**Implementer: Claude** (event-sourced state, authority; deep review)

M1b decides a card with a grant or a deny per call (`Approvals.DecideAsync`, `ApprovalDecision`, `ApprovalVerdict`). This task widens that one path; it does not add a second.

**Files:**
- Modify: `src/Meshstead.Messages/ToolMessages.cs` (`ToolApprovalNeeded`, `ExecuteTool`); `src/Meshstead.Core/Rooms/TurnStepEvents.cs` (`ApprovalRequested`, `ApprovalDecided`), `ConversationThread.cs` (`PendingApproval`), `TurnRecord.cs` (record and projection), `ApprovalAuthority.cs`; `src/Meshstead.Tools/ExecuteToolHandler.cs`, `Lists/ListTools.cs`; `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`; `src/Meshstead.Web/Chat/ApprovalView.cs`, `GrantApproval.cs`, `ApprovalDecisions.cs`, `HubTurnNotifier.cs`
- Test: `tests/Meshstead.Web.Tests/Authority/TurnAllowanceTests.cs`, `tests/Meshstead.Core.Tests/ToolContractTests.cs`, `ApprovalAuthorityTests.cs`

**Interfaces:**
- Consumes: `ApprovalNeed.TurnKey`, `StandingKey`, `StandingLabel` (Task 10), set by `terminal`, `execute_code`, `write_file` (Tasks 10, 11) and `web_fetch` (Task 17).
- Produces:
  - `ToolApprovalNeeded` gains trailing `string? TurnKey = null, string? StandingKey = null, string? StandingLabel = null`, filled by `ExecuteToolHandler` from the need. `ApprovalRequested` and `PendingApproval` gain the same three.
  - **Destructive tools (Jeff, 2026-11-11): "for this turn" is allowed, "always" never.** The need `ExecuteToolHandler` makes for a destructive tool that names none, and `list_clear`'s own need, get `TurnKey = "destructive:" + <tool name>` and no `StandingKey`.
  - `ApprovalDecided` gains trailing `string Mode = "once"` (`"once"`, `"turn"`, `"always"`, or for an automatic approval `"turn-allowance"` / `"standing-rule"`), `Guid? Rule = null`, and `string? AllowTool = null, string? AllowTarget = null, string? AllowKey = null`. The **decider**, which holds the `PendingApproval`, fills the three `Allow…` fields when it grants with `Mode == "turn"` (tool, target and `TurnKey` of the approval it decides): the projection cannot find them anywhere else, because `OpenCall` keeps neither target nor key. Stored events without these fields read as `"once"` and nulls.
  - `sealed record TurnAllowance(string Tool, string Target, string Key, Guid GrantedBy)`; `TurnRecord` gains `List<TurnAllowance> Allowances` (it deserializes as empty for older records, so no projection rebuild is needed). The projection adds one from an `ApprovalDecided` that is granted, has `Mode == "turn"` and has all three `Allow…` fields, with `GrantedBy = By` — and at no other time.
  - `ExecuteTool` gains trailing `string? ApprovedKey = null`. When an approved call arrives with it, `ExecuteToolHandler` requires the re-resolved need's `TurnKey` or `StandingKey` to equal it, beside the existing `ApprovedTarget` check; otherwise the call is refused with the existing "no longer what was approved" text. A card approved once sends none; "for this turn" sends the `TurnKey`; "always" (Task 19) sends the `StandingKey`, from the very first grant. `ExecuteToolHandler` copies it to `ToolCallScope.ApprovedKey` (Task 9), so a tool can see what it was approved under.
  - `enum ApprovalMode { Once, Turn, Always }`; `ApprovalDecision.Grant(Guid by, ApprovalMode mode = ApprovalMode.Once)`.
  - `static bool ApprovalAuthority.MayAllowForTurn(PersonId viewer, PendingApproval approval, RoomId threadRoom, CircleSnapshot circle)`: the approval has a `TurnKey`, **the viewer is the approval's owner** (the person who asked), and `For(...)` says they may approve. An admin approving for someone else may approve once, and only once.
  - `POST /api/threads/{threadId}/approvals/{turnId}/{callId}/grant?mode=once|turn|always` (`once` when absent). `turn`: 403 unless `MayAllowForTurn`; 400 ("This approval can't be widened.") when the card has no `TurnKey`. `always` answers that 400 until Task 19.
  - **Automatic approval, in `ToolApprovalNeededHandler`.** Under the thread lock, and **after** every existing refusal (optional turn, speaker gone, someone else's things), when `record.Allowances` holds `(the call's tool, msg.Target, msg.TurnKey)`:
    1. Append `ApprovalRequested` and, in the same write, `ApprovalDecided(Granted: true, By: <the allowance's GrantedBy>, OnBehalfOf: as a person's grant would set it, Reason: "granted", Mode: "turn-allowance", CallsEndBy: as a grant sets it, Task 9)`. `ConversationThread` adds and removes the pending entry; `TurnRecord` ends with the call `Granted`, not `AwaitingApproval`.
    2. Do **not** call `ToolReplies.MoveOnAsync` with the call counted as waiting: the call stays open and running, so the turn's next move is `Wait`, and it does not park.
    3. Publish `ExecuteTool(Approved: true, ApprovedTarget: msg.Target, ApprovedKey: msg.TurnKey, SeenUrls: msg.SeenUrls, …)` with `StartBy = now + ToolStartWindow`, `BudgetSeconds` copied from the stored `OpenCall` (Task 9), the tags and guest flag of the turn as it is now (Task 12), sent through `ToolSends.SendAsync` so that a long tool goes to the `sandbox` queue (Task 9), and the context rebuilt from the room as it is now, exactly as `DecideAsync` does (`ContextAsync`); if that context is null the call is declined as M1b declines it.
    - Steps 1 and 3 are one helper, `Approvals.SendGrantedAsync`, extracted from `DecideAsync`'s grant branch and used by both. No card is sent and no expiry is scheduled; the two events are the turn's record of it.
  - The approval view and the hub payload gain `turnKey`, `standingKey`, `standingLabel` (each `string | null`), `canAllowTurn: bool` (`MayAllowForTurn`) and `canAlwaysAllow: bool` (false until Task 19).
  - An allowance ends with its turn: it lives on that turn's `TurnRecord` and nowhere else. Cards of the same turn that were already waiting stay waiting.

- [ ] **Step 1: Write the failing tests.**
  `ToolContractTests`: `events_written_before_approval_modes_read_as_once` (stored JSON of `ApprovalRequested`, `ApprovalDecided`, `ToolApprovalNeeded` and `ExecuteTool` without the new fields, including the three `Allow…` fields).
  `ApprovalAuthorityTests`: `the_asker_may_allow_their_own_card_for_the_turn`; `an_admin_approving_for_someone_else_may_not`; `nobody_may_for_a_card_without_a_turn_key`.
  `TurnAllowanceTests`:
  - `the_card_for_a_composed_address_can_be_allowed_for_the_turn` (`canAllowTurn` true, `turnKey` `composed-urls`).
  - `allowed_for_the_turn_later_composed_addresses_run_without_a_card` (step 2 composed → card → `mode=turn` → steps 3 and 4 fetch two more composed addresses on other hosts → both ran; the thread has three `ApprovalRequested` and three granted `ApprovalDecided`, the last two with `Mode` `turn-allowance`; only one card was ever sent to the hub).
  - `an_auto_approved_call_does_not_park_the_turn` (one automatically approved call and nothing else open → no `TurnParked`; the turn goes on to its next step).
  - `approve_once_covers_only_that_call` (the next composed address shows a card).
  - `allow_for_this_turn_stops_applying_on_the_next_turn`.
  - `a_destructive_tool_can_be_allowed_for_the_turn_but_never_always` (`list_clear`: `canAllowTurn` true for the asker, `standingKey` null; `mode=turn` → a second `list_clear` in the same turn runs with no card; the next turn asks; `mode=always` is 400).
  - `only_the_asker_can_allow_for_the_turn` (Amanda, an admin in the room, on Jeff's room-target card: she may approve once; `mode=turn` → 403, nothing decided).
  - `an_allowance_for_one_danger_rule_does_not_cover_another` (`danger:reset-hard` allowed; `rm -rf .` in the same turn still asks).
  - `an_allowance_for_delete_all_does_not_cover_a_command_that_also_force_pushes` (`rm -rf . && git push --force` has two findings and so no key: it shows a card, and that card offers neither widening).
  - `an_allowance_in_one_workspace_does_not_cover_another_target` (same key, different target → asks).
  - `a_call_whose_key_changed_since_it_was_allowed_is_refused` (`ExecuteTool` approved with `ApprovedKey: "danger:reset-hard"` for a command that now resolves to `danger:delete-all` → refused, not run).
  - `a_key_carrying_address_is_still_refused_under_an_allowance`.
  - `an_auto_approved_long_call_keeps_its_budget_and_its_queue` (a turn allowance for a dangerous `terminal` command: the re-sent `ExecuteTool` carries the call's stored `BudgetSeconds` and lands on the `sandbox` queue).
  - `a_denial_allows_nothing`; `a_listening_turn_gets_no_allowance` (still declined with `Approvals.OptionalTurn`).
- [ ] **Step 2: Run** → FAIL: `mode` is ignored and the second address asks.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass, M1b's `ApprovalTests` unchanged.
- [ ] **Step 5: Commit** — `git commit -m "feat: approve once, or allow for this turn"`

---

### Task 19: Standing approvals — "always allow"

**Implementer: Claude** (authority, event-sourced state, concurrency; deep review)

**Files:**
- Create: `src/Meshstead.Core/Rooms/StandingApproval.cs`; `src/Meshstead.Web/Chat/StandingApprovalView.cs`, `ListStandingApprovals.cs`, `RevokeStandingApproval.cs`; `src/Meshstead.Web/Admin/AdminStandingApprovals.cs`, `AdminRevokeStandingApproval.cs`
- Modify: `src/Meshstead.Core/Rooms/ApprovalAuthority.cs`; `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`, `ITurnNotifier.cs`; `src/Meshstead.Tools/Lists/ListTools.cs` (keys for shared-list changes), `BuiltIn/WebFetchTool.cs` (redirects under a host rule; it reads `ToolCallScope.ApprovedKey`, which Tasks 9 and 18 already fill); `src/Meshstead.Web/Chat/GrantApproval.cs`, `ApprovalView.cs`, `HubTurnNotifier.cs`; `src/Meshstead.Web/Program.cs` (the snapshot and its index)
- Test: `tests/Meshstead.Web.Tests/Authority/StandingApprovalTests.cs`, `tests/Meshstead.Core.Tests/ApprovalAuthorityTests.cs`, `StandingApprovalRuleTests.cs`

**Interfaces:**
- Consumes: Task 18's modes, keys, `Approvals.SendGrantedAsync` and the automatic-approval block.
- Produces (namespace `Meshstead.Rooms`, in `Meshstead.Core`):
  - Events, one stream per rule: `StandingApprovalCreated(Guid RuleId, Guid CircleId, Guid Owner, string Tool, string Target, string Key, string Label, Guid FromThread, Guid FromTurn, string FromCallId, DateTimeOffset At)` and `StandingApprovalRevoked(Guid RuleId, Guid By, DateTimeOffset At)`.
  - `sealed class StandingApprovalRule { Guid Id; Guid CircleId; Guid Owner; string Tool; string Target; string Key; string Label; DateTimeOffset CreatedAt; DateTimeOffset? RevokedAt; Guid? RevokedBy; bool Active => RevokedAt is null; }`, an inline single-stream snapshot of that stream, indexed by `Owner`. It has both a `Create(StandingApprovalCreated)` and an `Apply(StandingApprovalCreated)`: a later `Created` on a revoked rule's stream makes it active again, with the new date.
  - `static Guid StandingApprovals.IdFor(Guid owner, string tool, string target, string key)` — a deterministic id (SHA-256 of `meshstead:standing:{owner:N}:{tool}:{target}:{key}`, shaped as `TurnIds.ForTrigger` shapes its ids). One rule per owner, tool, target and key, by construction; the decider finds it with one `LoadAsync`, never a query.
  - `static bool ApprovalAuthority.MayAlwaysAllow(PersonId viewer, PendingApproval approval, RoomId threadRoom, CircleSnapshot circle)`: true only when the approval has a `StandingKey`, **the viewer is the approval's owner**, and `For(...)` says they may approve. An admin approving someone else's request ("by X for Y") is never offered it and is refused if they send it.
  - `grant?mode=always`: checked with `MayAlwaysAllow` (403 otherwise; 400 "This approval can't be widened." when the card has no `StandingKey`). In the **same transaction** as the `ApprovalDecided` (`Mode: "always"`, `Rule: <id>`), under the thread lock, append `StandingApprovalCreated` to the rule's stream with `session.Events.Append(ruleId, …)` — which creates the stream when it is missing; **not** `StartStream`, which would collide with an "always" pressed at the same moment in another thread for the same owner, tool, target and key. Two such presses are two transactions under two different thread locks, so they can still collide on the rule stream's version: on that concurrency failure the whole decision write is run again from the start (the way `TurnWriter` already re-runs a write that lost a race), re-reads the rule, finds it active, and appends no second `Created`. Lock order is always thread, then rule, so there is no cycle. Tool, target, key and label come from the pending approval, never from the request.
  - **Automatic approval**, extending Task 18's block in `ToolApprovalNeededHandler` (turn allowance first, then this). When `msg.StandingKey` is not null, the rule `IdFor(record.Speaker, tool, msg.Target, msg.StandingKey)` exists and is active, **and `ApprovalAuthority.For(<the turn's asker>, <the approval that would be asked>, room, <the circle now>).Approve` is still true**: `Approvals.SendGrantedAsync` with `By: record.Speaker`, `Mode: "standing-rule"`, `Rule: <id>` and `ApprovedKey: msg.StandingKey`. The rule is looked up by the turn's asker, so it approves only its owner's calls; the authority re-check means it never outlives what its owner may approve. Today exactly one thing turns `For` false for an asker on their own request: a tag rule that now hides what the turn has read from them (removal from the thread's room is already an M1b refusal, and a role does not enter `For` for the asker). The re-check is there so that whatever `ApprovalAuthority` learns later applies to rules without anyone remembering to add it here. It comes after M1b's refusals, so it never approves on a listening turn or for a speaker who has left.
  - The matching is on what M1b already re-resolves: the tool, on the server, names the target and the key again when the approved call arrives (`ApprovedTarget`, `ApprovedKey`), and a call that no longer resolves to them is refused.
  - **A host rule stays on its host.** The host in the key is `Uri.IdnHost` (Task 17), so a Unicode host and its punycode spelling are one rule. When `web_fetch` runs a call whose `ToolCallScope.ApprovedKey` starts with `composed-urls:host:` — which includes the very grant that created the rule — a redirect to a different host is not followed: the result is failed, `"The page redirected to another site (<the target's host>). Ask again to follow it."` Otherwise a rule for a site with an open redirector (`…/url?q=https://evil.example/…`) would reach every site. A call approved once or for the turn (no key, or `composed-urls`) follows redirects as before.
  - **Never standing-approvable:** a dangerous command in a **room** workspace (Task 10 sets its `StandingKey` only when the workspace is a person's own; in a room workspace the card offers once and, per Task 18, this turn — coordinator's ruling on call 14, test `a_danger_rule_is_not_offered_in_a_room_workspace`); a need with no `StandingKey` (destructive tools, Task 18; a dangerous command with more than one finding, Task 10; M1c-3's admin-only capabilities); and anything a tool refuses outright (`ApprovalNeed.Fails`, such as a key-carrying address), which never reaches this code.
  - List tools: a change to a shared list from a private conversation, or to another room's list (`ListTools.SharedReason`), gets `StandingKey = "list:" + <the list's id>` and `StandingLabel = "Change the list “<name>”"`, and no `TurnKey`.
  - **Mine:** `GET /api/me/standing-approvals` → `MyStandingApprovals(StandingApprovalView[] Active, StandingApprovalView[] TakenBack)`. `Active` is the caller's active rules, newest first. `TakenBack` is the caller's rules **revoked by someone else** in the last 30 days, with who and when — this is how the owner is told. `StandingApprovalView(Guid Id, string Tool, string Label, string Where, DateTimeOffset CreatedAt, string? RevokedByName, DateTimeOffset? RevokedAt)`, where `Where` is `"Your own things"` for a person target and the room's name for a room target. `DELETE /api/me/standing-approvals/{ruleId}` → 204; 404 for a rule that is not the caller's, is already revoked or does not exist (the three are not told apart).
  - **Admins (Jeff, 2026-11-11: revoking only reduces authority):** `GET /api/admin/standing-approvals` (admin only) → every active rule in the circle with its owner's name; `DELETE /api/admin/standing-approvals/{ruleId}` → 204 or 404. An admin cannot create, change or re-activate anyone's rule. When someone other than the owner revokes, `ITurnNotifier` gains `StandingApprovalTakenBack(Guid owner, Guid ruleId)` and the hub sends the owner's connections `standingApprovalTakenBack` (the rule id only), so an open settings page reloads; the `TakenBack` list is the durable notice.
  - Revoking appends `StandingApprovalRevoked`; the next call asks again, and a card already waiting is untouched.
  - The approval view's `canAlwaysAllow` is now `MayAlwaysAllow` for the viewer. The step's approval view exposes `mode` and, for `standing-rule`, `ruleCreatedAt`, so the turn's history can say "approved by your standing rule from <date>" or "allowed for this turn" (wording in Task 22).

- [ ] **Step 1: Write the failing tests.**
  `ApprovalAuthorityTests`: `the_asker_may_always_allow_their_own_card`; `an_admin_approving_for_someone_else_may_not` (room target, admin in the room: `For` says approve, `MayAlwaysAllow` says no); `nobody_may_always_allow_a_card_without_a_standing_key`; `someone_who_cannot_see_the_card_may_not`.
  `StandingApprovalRuleTests`: `the_id_is_stable_and_differs_by_owner_tool_target_and_key` (four rows); `a_rule_created_again_after_a_revoke_is_active_with_the_new_date`.
  `StandingApprovalTests` (full turns):
  - `always_allow_makes_a_rule_and_runs_the_call` (one `StandingApprovalCreated`; the decision has `Mode` `always` and the rule's id).
  - `the_owners_next_identical_call_runs_without_a_card` (a later turn: `ApprovalRequested` + `ApprovalDecided` with `Mode` `standing-rule` and the rule id; the hub was sent no card; the call ran once; the turn did not park).
  - `jeffs_rule_does_not_approve_amandas_identical_call` (same room workspace, same command, Amanda asks → a card).
  - `a_rule_for_host_a_does_not_cover_host_b`.
  - `a_host_rule_does_not_follow_a_redirect_off_that_host` (rule for `a.example`; a composed `https://a.example/url?q=…` answers 302 to `https://evil.example/…` → failed with the sentence above; exactly one request sent). **Control:** the same redirect under "approve once" is followed. And `the_grant_that_made_a_host_rule_stays_on_its_host_too`; `a_unicode_host_and_its_punycode_are_one_rule`.
  - `a_rule_for_one_workspace_does_not_cover_another` (Jeff's private-workspace rule; the same command in the family room asks).
  - `a_rule_for_one_danger_pattern_does_not_cover_another`.
  - `a_danger_rule_is_not_offered_in_a_room_workspace` (the same single-finding command in a room workspace: the card has no "always", and `grant?mode=always` answers 400 "This approval can't be widened."; control: in the asker's own workspace it is offered).
  - `a_rule_for_delete_all_does_not_cover_a_command_that_also_force_pushes` (the two-finding command shows a card with no "always").
  - `an_admin_approving_for_someone_else_cannot_create_a_rule` (Amanda, an admin in the room, on Jeff's room-target card: `canAlwaysAllow` false; `mode=always` → 403; no rule stream exists; nothing was decided).
  - `a_destructive_tool_cannot_be_always_allowed` (`list_clear` → 400; no rule).
  - `a_revoked_rule_asks_again`; `revoking_leaves_a_waiting_card_alone` (a card pending when the rule is revoked can still be approved once).
  - `an_admin_may_revoke_anyones_rule_and_the_owner_is_told` (Amanda revokes Jeff's rule → Jeff's next call asks; Jeff's `TakenBack` names Amanda; Jeff's connection got `standingApprovalTakenBack`). `a_member_cannot_revoke_someone_elses` (404 on the personal route, 403 on the admin route). `an_admin_cannot_create_or_reactivate_a_rule_for_someone` (no route does it).
  - `a_hardline_blocked_url_is_refused_even_with_a_matching_rule` (Jeff has a rule for composed addresses on `x.example`; a composed address on `x.example` carrying a stored key → failed with Task 15's text, no approval events at all, nothing sent).
  - `a_rule_never_approves_on_a_listening_turn`; `a_rule_does_not_outlive_its_owners_place_in_the_room`; `a_rule_does_not_outlive_its_owners_authority`: Jeff has a rule for a shared-list change (a list tool, which has no guest guard to pass the test for the wrong reason). In a later turn that has read a `work`-tagged message, a tag rule has since been changed so that `work` is visible only to Amanda → `ApprovalAuthority.For(Jeff, …).Approve` is false, so the call writes **no** `standing-rule` decision; M1b's own handling of a card its asker cannot see applies instead. **Control, same test:** with the tag rule unchanged, the same call is approved by the rule.
  - `always_pressed_twice_at_once_makes_one_rule` (two `mode=always` requests raced → one decision, one `StandingApprovalCreated`, the call ran once); `always_pressed_in_two_threads_at_once_for_the_same_thing_makes_one_active_rule_and_no_error` (both requests answer 2xx, both calls ran, the rule stream holds exactly one `Created` event and the rule is active).
  - `the_rule_is_made_from_the_card_not_from_the_request` (a request body or query carrying another `key`, `target` or `tool` changes nothing).
  - `my_rules_are_listed_and_nobody_elses`; `an_always_allowed_shared_list_change_runs_next_time`.
- [ ] **Step 2: Run** → FAIL: `mode=always` answers 400.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test --solution Meshstead.slnx` → all pass.
- [ ] **Step 5: Commit** — `git commit -m "feat: standing approvals an owner, or an admin, can take back"`

---

### Task 20: Deployment — the sandbox service in Compose, and the Compose seal tests

**Implementer: Claude** (boundary configuration; deep review)

**Files:**
- Create: `deploy/sandbox.Dockerfile`
- Modify: `deploy/compose.yaml`, `deploy/.env.example`
- Test: `tests/Meshstead.Sandbox.Tests/Seal/ComposeSealTests.cs`

**Interfaces:**
- The shape: `core` and `postgres` stay Docker Compose services. The `sandbox` service is a third Compose service that holds **only the socket of a rootless Podman belonging to an unprivileged host user** made for this (`meshstead-sandbox`). Workspace containers, their volumes and the runtime image live in that user's Podman, not in Docker. If the sandbox service were ever taken over, the attacker would hold that one unprivileged user's containers — not Docker, not root.
- Produces, in `deploy/compose.yaml`:
  - networks `db` and `sandbox`, both `internal: true`, plus the default network for `core` only (it publishes 8780 and calls model providers).
  - `postgres`: network `db` only. `core`: `default`, `db`, `sandbox`; gains `Meshstead__Sandbox__Url: "http://sandbox:8090"` and `Meshstead__Sandbox__Token: "${MESHSTEAD_SANDBOX_TOKEN:?set MESHSTEAD_SANDBOX_TOKEN in .env}"`.
  - `sandbox`: built from `deploy/sandbox.Dockerfile` (the published `Meshstead.Sandbox` on `aspnet:10.0`, port 8090); `user: "${MESHSTEAD_SANDBOX_UID:?…}:${MESHSTEAD_SANDBOX_GID:?…}"` (the host user that owns the Podman socket); network `sandbox` only; no `env_file`, no published port; environment only `Sandbox__Token`, `Sandbox__Endpoint: "unix:///run/podman/podman.sock"` and `ASPNETCORE_URLS`; one volume, `${MESHSTEAD_PODMAN_SOCK:?…}:/run/podman/podman.sock`; `read_only: true`, tmpfs `/tmp`, `cap_drop: [ALL]`, `security_opt: [no-new-privileges:true]`; the same bash `/dev/tcp` health check as `core`, on 8090.
  - No service anywhere mounts `/var/run/docker.sock`.
  - `.env.example` gains `MESHSTEAD_SANDBOX_TOKEN=` (with `openssl rand -hex 32` in a comment), `MESHSTEAD_SANDBOX_UID=`, `MESHSTEAD_SANDBOX_GID=` and `MESHSTEAD_PODMAN_SOCK=/run/user/<uid>/podman/podman.sock`.

- [ ] **Step 1: Write the failing tests** (`ComposeSealTests`, parsing `deploy/compose.yaml` with YamlDotNet; first assert the parse found the `sandbox`, `core` and `postgres` services, so nothing passes on an empty document):
  - A helper used by all of these reads a service's networks **treating a missing `networks:` key as `[default]`** (that is what Compose does), and reads `environment` in both its list and its map form.
  - `the_sandbox_is_on_exactly_the_sandbox_network` (its networks are exactly `[sandbox]`: a `sandbox` service that lost its `networks:` key would sit on the default network, with the internet and the LAN) and `postgres_is_on_exactly_the_db_network`; `the_sandbox_and_postgres_share_no_network`.
  - `the_sandbox_asks_for_nothing_that_widens_it` (none of `network_mode`, `privileged`, `cap_add`, `pid`, `ipc`, `extra_hosts`, `devices`, `ports`).
  - `the_sandbox_gets_no_database_settings` (no `env_file`; no environment key or value containing `ConnectionStrings`, `POSTGRES` or `Password`, ignoring case).
  - `the_sandbox_mounts_only_the_podman_socket` (not `core-data`, not `pg-data`).
  - `nothing_mounts_the_docker_socket` (every service).
  - `the_core_does_not_get_the_podman_socket`.
  - `the_sandbox_publishes_no_port`; `the_sandbox_does_not_run_as_root` (`user` is set and is not `0` or `root`).
  - `the_internal_networks_are_internal` (`db` and `sandbox` both have `internal: true`, and no service on them sets `network_mode`).
  - `the_helper_reads_a_missing_networks_key_as_default` and `…_reads_both_forms_of_environment` (two tiny documents written in the test, so the helper itself is pinned).
- [ ] **Step 2: Run** → FAIL: there is no `sandbox` service.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the sandbox tests → all pass; `docker compose -f deploy/compose.yaml config -q` with a filled-in `.env` exits 0. Do not run `up`.
- [ ] **Step 5: Commit** — `git commit -m "feat: the sandbox service in Compose, holding only a rootless Podman socket"`

---

### Task 21: The admin's sandbox status, the README and the workspace backup

**Implementer: Pi**

**Files:**
- Create: `src/Meshstead.Web/Admin/AdminSandbox.cs`; `web/src/features/admin/pages/SandboxPage.vue`; `web/tests/SandboxPage.spec.ts`; `deploy/backup-workspaces.sh`
- Modify: `web/src/features/admin/api.ts`, `web/src/features/admin/pages/AgentsPage.vue`, `web/src/app/router.ts`, `web/src/app/AppShell.vue`; `web/tests/AgentsPage.spec.ts`; `README.md`
- Test: `tests/Meshstead.Web.Tests/Api/AdminSandboxTests.cs`

**Interfaces:**
- Consumes: `ISandboxClient.StatusAsync`, `SandboxUnavailableException`, `SandboxOptions` (Tasks 6, 7); `f.Sandbox` (`FakeSandbox`).
- Produces:
  - `GET /api/admin/sandbox` (admin only; copy the attributes of `AdminProvidersEndpoint`) → `sealed record SandboxView(bool Configured, bool Reachable, bool ImagePresent, IReadOnlyList<string> Warnings, string? Problem)`. `Configured` is whether `Meshstead:Sandbox:Url` is set (inject `IOptions<SandboxOptions>`); when it is, call `StatusAsync` on the injected `ISandboxClient`: success → `Reachable = true`, `ImagePresent` and `Warnings` from the status; `SandboxUnavailableException` → `Reachable = false`, `Problem = e.Message`, no warnings. Never the URL, never the token.
  - `api.ts`: `export type SandboxView = { configured: boolean; reachable: boolean; imagePresent: boolean; warnings: string[]; problem: string | null }` and `export const getSandbox = () => api<SandboxView>('/api/admin/sandbox')`.
  - `SandboxPage.vue`, built like `UsagePage.vue` (`AdminPage` with title `Sandbox`, description `Where agents run commands and keep files.`). One `<p data-status>` with exactly one of: `Not set up. Agents can't run commands or keep files until it is.` (not configured); `Connected.` (reachable and image present); `Connected, but the image agents run in is missing. Build it as the sandbox user (see the README).` (reachable, image missing); `Can't be reached: <problem>` (not reachable). Below it, one `<p data-warning>` per warning.
  - **Agent form — command time.** `AgentInput` in `api.ts` gains `commandSeconds: number | null`, and `AgentSummary` the same (Task 9 added it to the API). In `AgentsPage.vue`, directly under the context-window field and built exactly like it: a number input labelled `Command time (seconds)`, `data-command-seconds`, `min="30"` `max="600"`, placeholder `180`, with the help line `How long one command may run. Leave empty for 180.` Empty sends `null`. A value outside 30–600 shows `Between 30 and 600.` and disables Save, the way the context-window field refuses a bad value. If the context-window field is not built the way this assumes, stop and report.
  - Route `/admin/sandbox`, name `admin-sandbox`, `meta: { admin: true }`, after the usage route; nav entry `{ to: '/admin/sandbox', label: 'Sandbox', icon: Box }` after Usage in `AppShell.vue` (`Box` from `@lucide/vue`, added to the existing import on line 2 of `AppShell.vue` beside `Activity`).

- [ ] **Step 1: Write the failing tests.** `AdminSandboxTests`: `an_admin_sees_connected`; `a_member_is_refused` (403); `a_sandbox_that_is_down_is_reported_not_thrown` (`f.Sandbox.Down = true` → 200, `reachable` false, `problem` is `The sandbox can't be reached.`); `the_answer_never_carries_the_address_or_the_token` (the body contains neither `sandbox.test` nor `test-sandbox-token`). `SandboxPage.spec.ts` (copy `UsagePage.spec.ts`'s `mountPage`): one test per status line above, asserting `[data-status]` text, and `warnings_are_listed`. `AgentsPage.spec.ts`: `command_time_is_sent_when_set_and_null_when_empty`; `a_command_time_outside_30_to_600_cannot_be_saved`; `an_agents_command_time_is_shown_when_editing`.
- [ ] **Step 2: Run** `dotnet test --solution Meshstead.slnx --filter-class "*AdminSandboxTests"` and `cd web && pnpm test` → FAIL: 404, and the page does not exist.
- [ ] **Step 3: Implement** the endpoint, the page, the route and the nav entry.
- [ ] **Step 4: Write the README section `## The sandbox`** after "Deploying (Docker Compose)", saying, in this order:
  - What it is: a third container, `sandbox`, that drives a **rootless Podman** owned by an unprivileged host user. Each workspace gets one container there — no network, a read-only system, no privileges, only its own files — reused while in use and stopped after five idle minutes.
  - **Install, once, on the host** (Debian/Ubuntu; this is a deploy step, done by the operator):
    1. `sudo apt install podman uidmap passt`
    2. `sudo useradd --create-home --shell /usr/sbin/nologin meshstead-sandbox` and `sudo loginctl enable-linger meshstead-sandbox`
    3. As that user (`sudo -iu` won't work with `nologin`; use `sudo machinectl shell meshstead-sandbox@` or `sudo -u meshstead-sandbox XDG_RUNTIME_DIR=/run/user/$(id -u meshstead-sandbox) …`): `systemctl --user enable --now podman.socket`
    4. As that user, build the image agents run in: `podman build -t meshstead-sandbox-runtime:local -f deploy/sandbox-runtime.Dockerfile deploy` (again after every upgrade that changes that file).
    5. Memory and process limits need cgroup v2 with the `memory` and `pids` controllers delegated to users (the default on current Debian and Ubuntu). For the CPU limit, also delegate `cpu`: create `/etc/systemd/system/user@.service.d/delegate.conf` with `[Service]` and `Delegate=cpu cpuset io memory pids`, then `sudo systemctl daemon-reload`. Without it the sandbox runs and Admin → Sandbox shows a warning.
    6. In `deploy/.env`: `MESHSTEAD_SANDBOX_TOKEN` (`openssl rand -hex 32`), `MESHSTEAD_SANDBOX_UID` and `MESHSTEAD_SANDBOX_GID` (`id -u meshstead-sandbox`, `id -g meshstead-sandbox`), `MESHSTEAD_PODMAN_SOCK=/run/user/<that uid>/podman/podman.sock`.
    7. `docker compose up -d --build`; open Admin → Sandbox; then tick `terminal`, `execute_code`, `read_file`, `write_file`, `list_files` and `artifact_read` for an agent.
  - What the sandbox service can do: it holds that one user's Podman socket and nothing else — not Docker's socket, not the database, not the core's files. It accepts requests only from `core`, on a network nothing else is on, behind the token. **Holding the socket means everything that user can do**, including starting a container with the host's network or mounting any file that user can read. So keep that user poor: `chmod 600 deploy/.env` and `chmod 700 deploy` (owned by the deploy user, so `meshstead-sandbox` cannot read the Postgres password), give `meshstead-sandbox` no group memberships and no sudo, and keep nothing readable by "other" that you would not hand to an agent.
  - Workspaces: one per person per agent, and one per group room, as Podman volumes named `meshstead-ws-…` in the sandbox user's storage. A command runs for up to three minutes by default; an admin can raise that to ten for an agent (Agents → Command time). Nothing is meant to keep running afterwards, and anything that does is stopped with the container after five idle minutes. There is no network inside a workspace yet, so `pip install` and `npm install` do not work; that arrives with admin-granted capabilities.
  - Undo and the danger check: before a turn first changes a workspace, a copy is kept (the newest 10, for 7 days) where the agent cannot reach it, and the person can undo that turn's changes from the conversation, and redo them. Undoing an older turn also undoes the later ones, which are named first; in a shared room, undoing past someone else's turn takes an admin.
  - Tags: what an agent writes into a workspace keeps the tags of what it had read. A room's files that once received tagged material are withheld from conversations that include someone the tag hides it from. This does not wear off. Commands that match a short list of destructive patterns ask first. That list is a seatbelt: code in Python or Node is not read by it.
  - **Not enforced yet:** a workspace has no disk quota, and each undo copy is a full copy. Keep the sandbox user's home (Podman's storage) on a filesystem whose filling does not stop Postgres, or watch `podman system df -v` as that user.
  - Approvals: a card can be answered Approve once, Allow for this reply, or Always allow. "Always" makes a rule that belongs to the person who asked, covers only the one thing the card named, and applies only when that person is asking; it is listed under "Always allowed" and can be taken back there. Things only an admin may grant, and things that are refused outright, never offer it.
  - `web_fetch`: an address carrying a key is always refused; an address the agent wrote itself asks first. Known and accepted: a hostile page can still steer which of its links is followed.
  - For contributors: the seal suite needs rootless Podman for your own user — `sudo apt install podman uidmap passt`, then `systemctl --user enable --now podman.socket` (on WSL, `[boot] systemd=true` in `/etc/wsl.conf` first). It builds the runtime image on first run (a minute or two). Postgres for the tests still comes from Docker or `MESHSTEAD_TEST_PG`, as before.
- [ ] **Step 5: Write `deploy/backup-workspaces.sh`,** run by the sandbox user's own crontab (the header comment gives the line: `30 3 * * *  /srv/meshstead/deploy/backup-workspaces.sh >> ~/backup.log 2>&1`): `set -euo pipefail`, `umask 077`; destination `${MESHSTEAD_WORKSPACE_BACKUP_DIR:-$HOME/backups}/meshstead-ws-$(date +%F)/`; for each volume from `podman volume ls --format '{{.Name}}'` whose name starts with `meshstead-ws-p-` or `meshstead-ws-r-` (workspaces; undo copies are `meshstead-ws-ckpt-…` and are skipped), `podman volume export "$v" | gzip > "$dest/$v.tar.gz.partial"` then `mv`; delete `meshstead-ws-*` directories older than 14 days. Add one paragraph to the README's backup section: workspaces are backed up by this second script, under the sandbox user; undo copies are not backed up.
- [ ] **Step 6: Run** `dotnet test --solution Meshstead.slnx`, `cd web && pnpm test`, `cd web && pnpm typecheck`, `bash -n deploy/backup-workspaces.sh` → all exit 0.
- [ ] **Step 7: Commit** — `git commit -m "feat: sandbox status for admins; README and backup cover the sandbox"`

---

### Task 22: Chat — undo and redo a turn's file changes, and the approval card's four choices

**Implementer: Pi**

**Files:**
- Create: `web/src/features/chat/components/WorkspaceUndo.vue`; `web/tests/WorkspaceUndo.spec.ts`
- Modify: `web/src/features/chat/api.ts`, `types.ts`, `store.ts`, `components/Conversation.vue`, `components/ApprovalCard.vue`; `web/tests/ApprovalCard.spec.ts`, `chatStore.spec.ts`

**Interfaces:**
- Consumes: `GET /api/threads/{threadId}/checkpoints`, `POST /api/threads/{threadId}/checkpoints/{turnId}/undo` and `…/redo` (Task 13); `canAllowTurn`, `canAlwaysAllow`, `standingLabel` on the approval view and `?mode=` on grant (Tasks 18, 19).
- Produces:
  - `types.ts`: `export type AlsoUndone = { turnId: string; person: string; agent: string; createdAt: string }` and `export type Checkpoint = { turnId: string; agent: string; createdAt: string; undone: boolean; canUndo: boolean; canRedo: boolean; alsoUndoes: AlsoUndone[]; whyNot: string | null }`; `Approval` gains `canAllowTurn: boolean`, `canAlwaysAllow: boolean`, `standingLabel: string | null`; `export type ApprovalMode = 'once' | 'turn' | 'always'`.
  - `api.ts`: `listCheckpoints(threadId)`, `undoCheckpoint(threadId, turnId)`, `redoCheckpoint(threadId, turnId)`; `grantApproval` gains a last parameter `mode: ApprovalMode = 'once'` that appends `?mode=<mode>` unless it is `'once'`.
  - `store.ts`: `checkpoints = ref<Checkpoint[]>([])`; `reloadCheckpoints(threadId)` written exactly like `reloadApprovals` (a late answer never lands in a thread we've moved on from); it is called where `openThread` loads approvals, and at the end of `onTurnCompleted` and `onTurnFailed` for the current thread. `undo(c: Checkpoint)` and `redo(c: Checkpoint)` call the API then `reloadCheckpoints`; on an error they set `undoError` to the error's title. `approve(a, mode: ApprovalMode = 'once')` passes `mode` through.
  - `WorkspaceUndo.vue`, rendered in `Conversation.vue` directly above `<Composer>`. It looks at the newest checkpoint in `chat.checkpoints` and shows exactly one of these, or nothing:
    - **Undo** — the checkpoint is not undone and `canUndo`: one line, `data-undo`: `<agent name> changed files here at <HH:MM>.` and a button `Undo`. Pressing it shows, in place, `data-undo-confirm`: `Put the files back the way they were before that reply?` — and, when `alsoUndoes` is not empty, a second line `data-also-undoes`: `This also undoes later changes:` followed by one item per entry, `<person> with <agent name>, <HH:MM>` — with buttons `Undo changes` and `Keep`. `Undo changes` calls `chat.undo`.
    - **Can't undo** — not undone, not `canUndo`, and `whyNot` is set: one line `data-undo-blocked` with `whyNot`, and no button.
    - **Redo** — undone and `canRedo`: one line, `data-redo`: `The file changes from <HH:MM> were undone.` and a button `Redo`, which calls `chat.redo` at once (no question: redo only puts back what the undo removed).
    - `data-undo-error` shows `chat.undoError` when set. The agent's name is `chat.agentName(checkpoint.agent)` (`agentName` is a function).
    - Under an approval that was not put to a person, the step's line reads `approved by your standing rule from <date>` when its `mode` is `standing-rule` and `allowed for this reply` when it is `turn-allowance`; if the chat does not yet render a step's approvals anywhere, leave this out and say so in the report.
  - `ApprovalCard.vue`, for a viewer who may approve — the buttons in this order, each calling `chat.approve` with its mode (`Don't allow` stays as it is today, last):
    - `Approve once` (`data-approve`; today's `Approve` button, relabelled)
    - `Allow for this reply` (`data-approve-turn`), only when `approval.canAllowTurn`
    - `Always allow` (`data-approve-always`), only when `approval.canAlwaysAllow`; under the buttons, when it is shown, one line `data-always-label`: `Always allow: <approval.standingLabel>. You can take this back in Settings.`
  - If the store's approval or turn-completion code is not shaped as this task assumes (`reloadApprovals`, `onTurnCompleted`, `approve`), stop and report.

- [ ] **Step 1: Write the failing tests.** `WorkspaceUndo.spec.ts`: `shows_nothing_without_an_undoable_checkpoint` (empty list; a list with only `undone` or `canUndo: false` entries); `shows_the_newest_undoable_checkpoint`; `asks_before_undoing`; `names_the_later_turns_an_undo_would_take_with_it`; `says_why_when_someone_elses_turns_are_in_the_way_and_offers_no_button`; `offers_redo_after_an_undo_and_calls_the_api_at_once`; `keep_closes_the_question_without_calling_the_api`; `undo_calls_the_api_and_reloads`; `a_failed_undo_shows_its_reason`. `ApprovalCard.spec.ts`: `approve_once_sends_no_mode`; `allow_for_this_reply_is_offered_only_when_the_card_allows_it_and_sends_mode_turn`; `always_allow_is_offered_only_when_the_card_allows_it_and_sends_mode_always`; `always_allow_says_what_it_covers`; `someone_who_cannot_approve_sees_none_of_the_three`. `chatStore.spec.ts`: `checkpoints_reload_when_a_turn_completes`; `a_late_checkpoint_answer_for_another_thread_is_dropped`.
- [ ] **Step 2: Run** `cd web && pnpm test` → FAIL: the component does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `cd web && pnpm test` and `cd web && pnpm typecheck` → exit code 0.
- [ ] **Step 5: Commit** — `git commit -m "feat: undo a reply's file changes; approve once, for the reply, or always"`

---

### Task 23: Settings — my standing approvals, and the admin's view of everyone's

**Implementer: Pi**

**Files:**
- Create: `web/src/features/settings/api.ts`, `web/src/features/settings/pages/ApprovalsPage.vue`, `web/src/features/admin/pages/StandingApprovalsPage.vue`; `web/tests/ApprovalsPage.spec.ts`, `StandingApprovalsPage.spec.ts`
- Modify also: `web/src/features/admin/api.ts`, `web/src/shared/realtime` (only if the hub client lists its events in one place: add `standingApprovalTakenBack`)
- Modify: `web/src/app/router.ts`, `web/src/app/AppShell.vue`

**Interfaces:**
- Consumes: `GET /api/me/standing-approvals`, `DELETE /api/me/standing-approvals/{ruleId}`, `GET /api/admin/standing-approvals`, `DELETE /api/admin/standing-approvals/{ruleId}`, and the hub event `standingApprovalTakenBack` (Task 19).
- Produces:
  - `settings/api.ts`: `export type StandingApproval = { id: string; tool: string; label: string; where: string; createdAt: string; revokedByName: string | null; revokedAt: string | null }`, `export type MyStandingApprovals = { active: StandingApproval[]; takenBack: StandingApproval[] }`, `listStandingApprovals()` (returns `MyStandingApprovals`), `revokeStandingApproval(id)`, written like the functions in `features/admin/api.ts`.
  - `ApprovalsPage.vue`: a heading `Always allowed` and the line `Things you told your agents they may do without asking. They apply only when you are the one asking.` With no active rules, `<p data-empty>Nothing is always allowed.</p>`. Otherwise one `data-rule` row per active rule: the label, then `<tool> · <where> · since <date as toLocaleDateString('en-US')>`, and a button `Stop allowing` (`data-revoke`). Pressing it calls `revokeStandingApproval` and reloads the list; a failure shows the error's title in `data-error` and leaves the row. Below, when `takenBack` is not empty, a heading `Taken back by an admin` and one `data-taken-back` row per entry: the label, then `<revokedByName> took this back on <date>`. These rows have no button. If the hub client can be subscribed to from a page, the page reloads its list on `standingApprovalTakenBack`; if it cannot without changing the hub client's shape, leave that out and say so in the report.
  - `StandingApprovalsPage.vue` (admin), built like `UsagePage.vue`: `AdminPage` with title `Always allowed` and description `What people have told their agents they may do without asking. You can take any of these back; the person is told.` A table, one `data-rule` row per rule: person, label, `<tool> · <where>`, date, and a button `Take back` (`data-revoke`) that calls the admin delete and reloads. Empty: `<p data-empty>Nobody has allowed anything always.</p>`. `admin/api.ts` gains `export type AdminStandingApproval = { id: string; ownerName: string; tool: string; label: string; where: string; createdAt: string }`, `listAllStandingApprovals()` and `takeBackStandingApproval(id)`. Route `/admin/approvals`, name `admin-approvals`, `meta: { admin: true }`, after the sandbox route; nav entry `{ to: '/admin/approvals', label: 'Always allowed', icon: ShieldCheck }` (`ShieldCheck` from `@lucide/vue`).
  - Route `/settings/approvals`, name `settings-approvals`, **not** admin-only, placed before the admin routes. A link `Always allowed` in `AppShell.vue` visible to every signed-in person. If `AppShell.vue` has no place where a link for non-admins can go, stop and report rather than restructuring it.

- [ ] **Step 1: Write the failing tests** (`ApprovalsPage.spec.ts`, mounted the way `UsagePage.spec.ts` mounts its page): `says_so_when_nothing_is_always_allowed`; `lists_each_rule_with_its_tool_place_and_date`; `stop_allowing_calls_the_api_and_reloads`; `a_failed_revoke_keeps_the_row_and_shows_why`; `rules_an_admin_took_back_are_listed_with_who_and_when_and_no_button`. `StandingApprovalsPage.spec.ts`: `lists_everyones_rules_with_their_owner`; `take_back_calls_the_admin_api_and_reloads`; `says_so_when_there_are_none`.
- [ ] **Step 2: Run** `cd web && pnpm test` → FAIL: the page does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `cd web && pnpm test` and `cd web && pnpm typecheck` → exit code 0.
- [ ] **Step 5: Commit** — `git commit -m "feat: a settings page for standing approvals"`

---

### Task 24: End to end through the real sandbox, the upgrade note and the full gate

**Implementer: Claude**

**Files:**
- Create: `tests/Meshstead.Web.Tests/Seal/SandboxEndToEndTests.cs`, `tests/Meshstead.Web.Tests/TestData/cron/inbox_digest.py`
- Modify: `tests/Meshstead.Web.Tests/Meshstead.Web.Tests.csproj` (reference `Meshstead.Sandbox`; copy `TestData` to output), `FakeSandbox.cs` / `MeshsteadFixture.cs` (a switch: `f.Sandbox.Use(ISandboxClient real)`, cleared by `Reset`), `README.md` ("Upgrading an existing install to this version")

**Interfaces:**
- Consumes: everything above. The test class starts the real sandbox service in-process (`AlbaHost.For(SandboxHost.CreateBuilder(...), SandboxHost.Configure)` with a `mstest-` prefix, the test image and the local Podman socket, as `PodmanFixture` does), wraps its test server's `HttpClient` in a real `SandboxClient`, and hands that to `f.Sandbox.Use`.

- [ ] **Step 1: Write the fixture script** `inbox_digest.py` — self-contained, Python 3 standard library only, shaped like a Hermes script-first cron job (reads and writes files where it runs, prints JSON for the agent, gates on a hash, signals with its exit code). Exactly:
  - Reads every `inbox/*.txt` in the current directory, sorted by name. No `inbox` folder → prints `inbox/ is missing` to stderr and exits 2.
  - Computes the SHA-256 of the names and contents; reads `state/last.json` if present.
  - Writes `out/digest.json` (`{"count": <n>, "subjects": [<first line of each file>]}`) and `state/last.json` (`{"hash": "<hex>"}`), creating the folders.
  - Prints one line of JSON to stdout: `{"wake": <true when the hash differs from the stored one, else false>, "count": <n>, "hash": "<hex>"}` and exits 0.
  - Uses only `json`, `hashlib`, `pathlib`, `sys`. No network, no environment variables, no third-party package.
- [ ] **Step 2: Write the failing end-to-end tests** — the roadmap's "done when" for the sandbox, with the echo provider's `!tool` form:
  - `amanda_builds_and_runs_a_script_in_her_own_workspace`: Amanda, privately, `!tool write_file {"path":"hello.py","content":"print(6*7)"}` then `!tool terminal {"command":"python3 hello.py"}` → the reply contains `42`.
  - `jeff_cannot_see_amandas_script`: Jeff, privately, `!tool list_files {}` → the reply does not contain `hello.py`; `!tool read_file {"path":"hello.py"}` → failed.
  - `the_family_room_has_its_own_workspace`: in the shared room Jeff writes `plan.txt`; Amanda, in the same room, reads it; neither private workspace lists it.
  - `a_cron_style_script_runs_as_written`: the test writes `inbox_digest.py` byte for byte into Jeff's workspace with two `inbox/*.txt` files; `python3 inbox_digest.py` → exit 0, stdout parses as JSON with `wake` true and `count` 2, and `out/digest.json` reads back through `read_file`; a second run prints `wake` false; after `rm -r inbox`, the run answers `exit 2` with `inbox/ is missing` under `[stderr]`. (This stands in for "one of Hermes's scripts runs unchanged"; a real Hermes script is checked when it is migrated, in M3.)
  - `a_turns_changes_can_be_undone_and_redone_for_real`: Amanda writes `keep.txt`; in a later turn `!tool terminal {"command":"rm keep.txt && echo gone > new.txt && chmod 000 new.txt"}`; she undoes that turn through the API → `list_files` shows `keep.txt` and not `new.txt`; she redoes it → `new.txt` and not `keep.txt`.
  - `a_command_longer_than_the_old_minute_finishes`: `!tool terminal {"command":"sleep 75; echo done"}` → the reply contains `done`, and the thread has no `TurnFailed`. (The one slow test in the suite. It proves, on real time, that a command may now outlast the old 60 s tool bound. It does **not** prove the lease: 75 s is inside the old 180 s lease, and no real-time test can be, because the lease cannot be configured shorter than about 151 s. The lease is proved by Task 9's `LongCallTests`, on a clock the test moves.)
  - `a_path_named_like_an_option_deletes_nothing`: with files in the workspace, `!tool list_files {"path":"-delete"}` → failed, and the files are still listed.
  - `a_dangerous_command_waits_and_then_runs`: `!tool terminal {"command":"rm -rf ./*"}` → a card; Amanda approves; the workspace is empty; undo brings it back.
  - `always_allow_then_no_card_then_revoked`: Amanda's `!tool terminal {"command":"git init -q . && git -c user.name=t -c user.email=t@example.org commit --allow-empty -qm x && git reset --hard"}` → a card; she answers `mode=always`; the same command in her next turn runs with no card; she revokes the rule through the API; the next time it asks again.
  - `a_long_output_is_kept_as_an_artifact_and_read_back`: `!tool terminal {"command":"seq 1 20000"}` → the reply carries the artifact notice; `!tool artifact_read {"id":"<id>","offset":100000}` returns later numbers.
- [ ] **Step 3: Run** → the new tests are the only failures; fix what they find in the task that owns it, with a test there.
- [ ] **Step 4: Write the upgrade note** in the README:
  - New in this version: the `sandbox` service; four settings in `deploy/.env` (`MESHSTEAD_SANDBOX_TOKEN`, `MESHSTEAD_SANDBOX_UID`, `MESHSTEAD_SANDBOX_GID`, `MESHSTEAD_PODMAN_SOCK`); and, on the host, rootless Podman under a `meshstead-sandbox` user with the runtime image built (the steps in "The sandbox"). **APPSVR2 has Docker and no Podman today: install Podman before this upgrade.**
  - Without the settings Compose refuses to start and says which is missing. To run without a sandbox, remove the `sandbox` service and the two `Meshstead__Sandbox__*` lines from `core`; the sandbox tools then do not appear in the agent form.
  - New document types (`Artifact`, `WorkspaceCheckpoint`, `WorkspaceTaint`, `StandingApprovalRule`) and a new stream type (standing approvals) are created at startup. `TurnRecord` gained fields that read as empty on older records. `TurnStepRecord` gained `SourceTags` (Task 12): a step projected before it reads as having none, so it is withheld only by its own or an earlier withheld call, not by what it read. **Rebuild the `TurnStepRecord` projection once after the upgrade** (`TurnStepRecordProjection`, inline) so older steps carry their tags; until then they are held to the weaker rule.
  - A tool call may now run for up to ten and a half minutes, and its turn holds its thread that long. Agents get a `Command time` setting (180 s when empty). Long tools run on a new durable local queue, `sandbox`, created at startup beside `tools`.
  - Before upgrading: `chmod 600 deploy/.env` and `chmod 700 deploy`, so the sandbox's host user cannot read the database password.
  - Upgrade with no turn running and none parked on an approval card. A step decided by the old version records no `ReadPrivate`, so a turn that crosses the upgrade is not narrowed for what it read before it. Summaries written before the upgrade read as not private.
  - No message was renamed. `ExecuteTool`, `ToolApprovalNeeded` and the approval events gained optional fields; a call queued by the old version is read with them empty, which makes a queued `web_fetch` ask rather than run. A turn parked on an approval across the upgrade resumes as before, and its card offers only Approve once and Don't allow.
  - Approval cards now offer Approve once, Allow for this reply and Always allow; standing approvals are listed, and revoked, under "Always allowed". An admin can take back anyone's, and that person is told.
  - `web_fetch` now asks before fetching an address the agent wrote itself, refuses any address carrying a key, and lists a page's links before its text.
- [ ] **Step 5: Run the full gate.**
  - `dotnet build Meshstead.slnx` → `0 Warning(s)`, `0 Error(s)`.
  - `dotnet test --solution Meshstead.slnx` → every test passes, with rootless Podman available; none skipped.
  - `cd web && pnpm test` → exit code 0. `cd web && pnpm typecheck` → exit code 0. `cd web && pnpm e2e` → every test passes (the e2e host has no sandbox URL; M1b's `jules_fetches_a_page` types its address, so it still runs without a card).
  - `cd src/Meshstead.Web && dotnet run -- codegen write` → exit code 0 (`Internal/Generated` is git-ignored — don't add it).
  - `grep -rn "Jules\|jules" src/` → only seed data, as before this plan.
  - Re-read Review Focus: each of the five lines has its named tests, and each fails when its protection is removed (check once, locally, and restore).
- [ ] **Step 6: Commit** — `git commit -m "test: end to end through the real sandbox; upgrade note"`. Report what ran and what it showed. Whether it is ready to merge is Jeff's call.

---

## Fable's calls in this plan

Each is a decision neither Jeff nor the coordinator made. "Cost if wrong" is what changing it later takes. **Calls 1–8 were made after the first review and calls 9–14 after the second; Jeff has seen none of those fourteen.** Calls 15–29 are from the earlier drafts.

| # | Decision | Cost if wrong |
|---|---|---|
| 1 | **"Seen" is narrower than Jeff's words.** He said "a tool result already in the visible context"; taken literally, the model can `echo` an address in the terminal and then fetch it freely. Only tools that bring addresses in from outside count (`web_fetch` now; `web_search` and read-only MCP tools in M1c-2). `artifact_read` never counts — the page's links come first in a result precisely so they are not spilled | A research step that reads an address out of a file or a list asks. Widening is one flag per tool, with a leak review each time. |
| 2 | **"For this turn" is the asker's alone, on every card** — not only on destructive tools, where Jeff ruled it. An admin approving for someone else approves once, each time | An admin helping in a room clicks more. One condition in `MayAllowForTurn`. |
| 3 | **A dangerous command with two or more findings can only be approved once**; it never offers "for this turn" or "always" (the review offered this or subset-matching of finding sets) | A person who often runs `git reset --hard && git clean -fd` is asked every time. Subset matching is a contained change to the key and its check. |
| 4 | **Taint only grows and has no "clear"**, and it is per workspace, not per file | A room workspace that once received `work`-tagged material is withheld from people that tag hides, for good. An admin "clear" is a small task; per-file taint is not possible while commands can copy files. |
| 5 | **Only Podman is accepted**, rootless Docker is refused | A contributor with rootless Docker must install Podman. Accepting it is one line in the startup check, plus a seal-suite run on it. |
| 6 | **Long calls:** a command may run for `CommandSeconds`, its tool call for that plus 30 s, the handler backstop is 660 s for every tool (Wolverine sets it per message type); a long call holds its thread, and one of the 8 slots of the long-tool queue | Eight long commands at once make a ninth wait, and past its 60 s start window it fails. The next message in a thread waits up to ten minutes behind a long command with nothing on screen to say why. Parking the turn is M1c-3. |
| 7 | **Redo is allowed only for the workspace's latest undo, only while nothing has changed the workspace since**, and only for the person who undid (or, in a room workspace, an admin in the room) | A person who undoes, lets the agent do one more thing, then wants the redo, cannot have it. |
| 8 | **The owner of a revoked rule is told by a list in their settings ("Taken back by an admin") and a live event**, not by a message in a conversation | Someone who never opens settings learns of it only when the next card appears. A chat notice needs the delivery work of M2. |
| 9 | **A first change waits at most 15 s for another turn's command, then snapshots anyway** (`CreatedWhileBusy`), rather than answering "no undo point" | An undo to that point can put back another command's half-done files. Switching to `Failed` is one branch. |
| 10 | **A restore ends whatever is running in the workspace at once**, and once started it finishes even if the core has given up | Someone's three-minute build in a shared room is killed by another person's undo (who must be allowed to undo, and is refused while a turn is still running there). |
| 11 | **A change whose undo record cannot be written is not made** (the tool call fails before the sandbox is called) | A database hiccup fails a command that would otherwise have run. |
| 12 | **An undo or redo is refused (409) while any turn at or after it in that workspace is still running or waiting for approval** | A turn parked on a card for a day blocks undoing anything at or before it in that workspace until the card is answered or lapses. |
| 13 | **A role change does not end a standing rule.** The use-time authority re-check is kept, but today only a tag rule can make it say no | A member demoted to guest keeps their rules (the workspace tools refuse guests anyway; list rules would still apply). Adding "and the owner is not a guest" is one line. |
| 14 | **Danger rules only in a person's own workspace** (coordinator's ruling, from the reviewer's Minor 12; Jeff delegated the call) | In a room workspace a dangerous command asks every time (once or this turn); a member who runs one often there clicks more. Allowing it is removing one condition where Task 10 sets the key. |
| 15 | M1c is three plans; `web_search` is in M1c-2 because the free default is an MCP endpoint | Re-ordering only. M1c-2 can run before or beside this plan: it shares three files with it (`ToolsServices.cs`, `LayoutTests.cs`, `WebFetchTool.cs`). |
| 16 | The sandbox service stays a Compose container and is handed the socket of a rootless Podman owned by a dedicated host user; it speaks Podman's Docker-compatible API with `Docker.DotNet.Enhanced` | Not tried against Podman here. If that API falls short for a call the runner needs, the fallback is Podman's own REST API behind `ISandboxRunner`: Tasks 3–5 change, nothing else. |
| 17 | The checkpoint helper runs as root inside the rootless user namespace with four capabilities (the review's fix) | It is the one container that is not uid 10001. It never runs agent-supplied text, and its flags are pinned by a seal test. |
| 18 | A failed checkpoint does not block the command; the result says there is no undo point | A turn can change files with nothing to undo, visibly. Blocking instead is one line in the runner. |
| 19 | The agent is not told when a person undoes or redoes its changes | Its next turn may be confused by files that changed. A note in the next tool result is a small task. |
| 20 | Guests can read a room's workspace but not write or run | One guard to remove. |
| 21 | The workspace follows the lists rule: alone → the person's, otherwise the room's. An agent can't reach a person's workspace from a group room | A later "use my workspace here" needs an approval path, like lists have. |
| 22 | After compaction an address that fell out of context asks | More cards in long threads. |
| 23 | A tool names what a wider approval would cover with two keys on `ApprovalNeed`; a rule is found by a deterministic id over owner, tool, target and key; an automatic approval is written as `ApprovalRequested` + `ApprovalDecided` with a `Mode`, not a new event type | Optional fields on stored events that stay forever. A key scheme that proves too narrow or wide is changed per tool; old rules stop matching and can be revoked. |
| 24 | Dangerous-command rules are keyed by pattern and workspace scope, so "always allow `git reset --hard`" in a person's workspace covers all that person's agents | Adding the agent to the key narrows it; existing rules stop matching. |
| 25 | Shared-list changes offer "always" per list | One line per tool. |
| 26 | Artifact text lives in Postgres, capped at 1,000,000 characters; no binary artifacts, uploads or downloads yet | A later move to files on the data volume is a migration of one document type. |
| 27 | Tool names follow Hermes (`terminal`, `execute_code`, `read_file`, `write_file`); `patch`, `search_files` and `process` are not built | Renames are cheap before any skill is ported (M3), awkward after. |
| 28 | The core reaches the sandbox over HTTP with a shared token, not Wolverine messages | Messages would add a broker or a shared database, which the seal forbids. Moving to mTLS later is configuration plus a handler. |
| 29 | Seal tests fail, rather than skip, on a machine without rootless Podman | A contributor sees red until Podman is installed; the failure message says how. |

## Not changed after review

Review of 2026-11-11 (`plan-review-1.md`: 4 Critical, 11 Important, 20 Minor): every Critical and Important was taken, with the coordinator's rulings on C1, C2, I8 and I9. Every Minor was taken; three were answered inside the options the review offered rather than by its first suggestion:

- **C1 / Minor 20 (`artifact_read` as a source)** — the review suggested storing the source tool on the artifact so that `artifact_read` of a fetched page counts. Instead `artifact_read` never counts, and `web_fetch` puts a page's links first so they are never spilled: one less field for a laundering path to hide behind.
- **Minor 8 (rootless Docker)** — the review asked for a decision; the decision is to refuse it (call 5).
- **Minor 19 (a startup warning about `deploy/.env`)** — the sandbox service runs in a container that cannot see that file, so it cannot check its mode. The README and the upgrade note carry the instruction instead.

Second review of 2026-11-11 (`plan-review-2.md`: 0 Critical, 9 Important, 17 Minor): N1–N9 were taken as proposed, with the coordinator's rulings (the guest half enforced in the tools; a second queue for long tools; a restore that pre-empts). All 17 Minors were taken. Two were answered inside the options offered:

- **N8 / the role-change question** — the test is rewritten on a tag rule, and "a role change" is dropped from the spec rather than added as a new condition (call 13).
- **Minor 12 (danger rules on room workspaces)** — ruled by the coordinator: person workspaces only (call 14, Task 19 test).

## Questions for Jeff

None block this plan. Four things he will meet:

1. **Podman on APPSVR2** (5.7.0, installed 2026-11-11, rootless verified) still needs the rest of the README setup before this version is deployed (README "The sandbox", steps 1–6), including a `meshstead-sandbox` host user and `chmod 600 deploy/.env`. The same install on his own machine is needed to run the seal suite.
2. **Calls 1 and 2 above narrow two things he said in his own words** ("visible tool results" count as seen; who may allow for a turn). Both are the protective reading; he may want either widened.
3. **Call 14 (ruled):** "always allow" for a dangerous command is offered only in a person's own workspace.
4. **Parallel's free tier:** fine for development (Jeff); its terms for a public default are checked before the first public release.

## Outline of the rest of M1c

**M1c-2 — the MCP client and `web_search`** (about 9 tasks; can run beside this plan).
- **Parallel's keyless free tier is the default for development (Jeff, 2026-11-11: "fine for at least local development").** Whether it may ship as the default for public installs is checked before the first public release; if not, the shipped default becomes SearXNG and only the default changes.
- The official C# MCP SDK in `Meshstead.Tools`; Streamable HTTP and SSE to external servers an admin adds (stdio servers run in the sandbox, so they wait for M1c-3).
- The tool registry stops being fixed at startup: a tool *source* contributes tools per circle, and later per scope. The array an agent is offered stays exact, ordered and pinned for a thread's session; new tools are appended between turns only.
- MCP tools are named `mcp__<server>__<tool>` (64 characters), built-ins win a clash, results are capped, spilled (Task 14) and wrapped as untrusted (already true of every tool). A tool is `Write` unless the server marks it read-only, and only read-only calls are replayed. A server that drops repeatedly is parked.
- Server credentials are stored encrypted like model keys (`ISecretProtector` moves to `Meshstead.Abstractions`), never returned, and join `IKnownSecrets` (Task 15), so `web_fetch` refuses an address carrying one.
- `ISearchProvider` in `Meshstead.Abstractions`, chosen per circle by an admin: Parallel over its keyless MCP endpoint as the default (key optional), SearXNG for searches kept on your own server, the keyed path through the same adapter. Queries carry no person's identity.
- Search results are tool results, so `web_search` sets `ProvidesAddresses` (Task 17), which is all it takes for its results to be "seen"; M1c-2 adds the test that pins it for the real tool. A read-only MCP tool gets the flag only when an admin marks its server as a source of addresses. Arguments of MCP tools that carry addresses get the same `SeenUrls` treatment as `web_fetch` where the server reaches the network.

**M1c-3 — skills, plugins and self-extension** (about 14 tasks; may split again into skills and plugins).
- Extension records: owner, scope (person, room, circle), version history (who, from which conversation, why), one-tap rollback; visible only where the visibility rule allows.
- Skills: SKILL.md with linked files, `skill_view`, `skill_manage`; the index in the stable head of the prompt, changing only between turns; a write-time check for personal content; a curator that archives and never deletes.
- Plugins: agent-written MCP servers that run in the workspace containers this plan built, with `process_manage` and background processes (which lifts this plan's "nothing may keep running", gives the idle reaper a keep-alive rule, and probably moves long tools to their own queue); each carries a check that runs in the sandbox before a change is accepted.
- Going live per §3a: read-only and owner-scoped switches on with a notice and undo; anything that writes, or is scoped to a room or the circle, asks first; anything beyond the sandbox (network past the fetch guard, a secret, another extension's data) needs an admin. Declared capabilities are what the sandbox grants; an update that widens them asks again.
- Network inside a workspace as an admin grant, with the `web_fetch` rules (Tasks 15–18) applied to what leaves.
- Per-person connections, with secrets minted per run as environment variables of that run only, and added to `IKnownSecrets`.
- The core change request to the circle's developer contact; background review that only proposes.
- The seal suite grows: no tool exposes the core's source or configuration; an agent turn cannot enable a tier-2 plugin.
