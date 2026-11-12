# Skills: minimal skills, agent-written skills, background review — design

Status: design, approved by Jeff 2026-11-12. Owner decisions are marked **Jeff**; everything else is
Claude's call and says so. Refines the roadmap's "M1c design: self-extension"
(`docs/superpowers/specs/2026-11-10-hermes-parity-roadmap-design.md`, ~line 141). Plugins over MCP are a
later plan (after M1c-2) and are not designed here.

## Why

An agent that learns a procedure once should not need it explained again. Hermes does this well: on its VM
(read 2026-11-12, files only) Jules has **112 skills**, **2,330 changes in 7 weeks** (median ~28 a day, 39
of them new skills, the rest patches), and **83% of the changes come from a background curator** that
reviews past sessions, not from Jules mid-turn. **Jeff:** "I actually have not needed to interfere. She
patches her skills pretty well." The one thing Hermes gets wrong is that Jules sometimes edits her own core;
that is structurally impossible here.

Success: an agent here keeps its own skills as well as Jules does, with nobody stepping in in the normal
case, and without a skill ever carrying one person's private material or access into someone else's
conversation. Meshstead is a product for many orgs, not only Jeff's household (**Jeff:** "this product is
not just going to be for me").

**Anti-goals.** A skill that grants access. A scoping rule so strict that every skill ends up private (54
of Jules's 68 own skills contain a home path, a name, an email, an internal IP or a hostname). A notice
for every one of ~28 daily changes. A second visibility system beside the one Meshstead already enforces.

## 1. What a skill is

- A folder: `SKILL.md` with front matter `name` and `description` (one line), then the instructions;
  optionally `references/`, `scripts/`, `templates/`. The shape is the common one (Hermes, Claude, the open
  agent-skills format), so an import stays possible later. *Claude's call.*
- A skill **adds no capability.** It tells the agent how to use tools it already has. Scripts in a skill run
  only through the agent's existing workspace tools, in its workspace. Because of this, writing a skill
  never needs an approval card; the going-live rules of the roadmap (§3a) apply to plugins, which add tools.
  *Claude's call, consistent with the roadmap: "the agent switches it on, then tells the owner" when nothing
  new can write.*
- Skills are stored by the core as records (content plus files), versioned: every change keeps who made it
  (the agent in a turn, the reviewer, a person), from which conversation, and the previous version.
  *Claude's call:* records, not files in a workspace, so they obey the visibility rule and survive a
  workspace being cleared.
- Limits: `SKILL.md` up to 100 KB, a skill's files up to 2 MB in all, 200 skills per agent; over a limit
  the write is refused with the reason. *Claude's call,* sized from Jules's largest (100 KB).

## 2. How an agent uses skills

- **Index in the stable head.** The prompt build's head gets a skills block after the tool-results rule
  (the slot the prompt design reserved): one line per skill the agent may use in this conversation,
  `name — description`, ordered by name. It changes only when a skill is added, removed or renamed, or
  its description changes, never per turn. Patching a skill's body leaves the head byte-identical.
- **`skill_view(name, path?)`** reads a skill in full, or one of its files. It answers only for a skill
  usable in this conversation (§4); anything else reads as not found.
- **`skill_manage`** lets the agent create, patch (find/replace or whole body), add or remove a file, and
  delete its own skills. Every write is versioned and gets a one-line notice in the turn ("Saved the skill
  *deploy-checklist*", with Undo).
- **Fresh start, with a hand-picked import (Jeff).** Agents start with no skills and learn their own, to test
  the harness; nothing is bulk-imported from Hermes. **Jeff, later the same evening:** "I may want to bring
  over select skills", e.g. the Taiga board skill used for Atlas. So:
  - **Import a skill** (agent page): one skill at a time, as a `SKILL.md` folder or a zip of one. No
    "import all".
  - An imported skill takes the **importer's private visibility**: it came from their own install. They may
    promote it to the agent's own after the content is shown (§4). The specifics check runs as on any write,
    so the reviewer can split it later.
  - **Credentials never come across.** Front-matter fields such as `required_credential_files`, and any
    file that looks like a secret (`.env*`, `auth.json`, tokens, keys), are dropped on import and listed on
    the skill as "needs a connection". Scripts come across as files and run only through the workspace tools.
  - The roadmap's M3 line "Jules's skills sorted and ported" becomes "selected skills imported by hand".
  - *Note:* a skill like the Taiga one is usable only once the agent can reach Taiga, through the Taiga plugin
    or the dev workspace's network allowlist; until then it imports and reads but can't act.

## 3. The background reviewer

**Jeff (reverses the roadmap's "Background review proposes, never edits"):** it **applies** its
improvements, with notice and undo.

- Runs after a conversation goes quiet (*Claude's call:* 30 minutes after the last turn, at most once per
  conversation per day), as a background job owned by the agent, reading only that conversation under its
  own audience.
- Can create, patch, split and merge skills, and propose nothing it couldn't do itself.
- Writes under the same rules as `skill_manage`, so its changes are versioned and undoable.
- **Notices come as a digest** (*Claude's call*): one message per skill owner per day listing every change,
  each line with Undo and a link to the diff. Changes by the agent mid-turn are noticed in the turn, as above.
- The reviewer's prompt states the split rule (§5) and the never-access rule (§6).

## 4. Where a skill can be used: by what it was built from

The rule reuses Meshstead's visibility, not a new scoping system. *Claude's proposal, Jeff: "All good."*

- A skill carries the **visibility of what it was built from**: the source tags of the conversation reads
  that produced it, as every other record does.
  - Built from a private chat → usable only in that person's conversations with that agent.
  - Built from a shared room → usable only in that room.
  - Built from nothing private (public docs, the agent's own work in a workspace no private source has
    touched) → **the agent's own**: usable everywhere the agent is, background jobs included.
- A patch can only narrow a skill, never widen it: a skill patched from a private source takes that
  source's visibility from then on. Undo restores the version and its visibility together.
- **Background jobs** see the agent's own skills and their owner's, never a room's unless the job belongs
  to that room (**Jeff**, earlier the same day).
- **Promotion** to the agent's own is an explicit act by the skill's owner (or an admin for a room's),
  which shows the content first (**Jeff**, earlier).
- **Household setting (Claude's call; Jeff: "All good"):** an org option, **off by default**, lets
  agent-written skills from members' private chats be used in every member's conversations with that
  agent. Never by guests. The specifics notes of §5 keep their own visibility even then.

## 5. Splitting know-how from specifics

- At every write, a check looks for specifics: home paths, people's names, email addresses, internal IPs,
  hostnames, ids, and anything quoted from a source the turn read privately.
- Found specifics don't block the write. The skill takes its source's visibility (§4), and the check's
  findings are recorded on the version.
- **The reviewer splits.** When a skill has findings, the reviewer rewrites it as a generic procedure (which
  can then be the agent's own) plus a small **note** holding the specifics, which keeps the source's
  visibility. A note is part of the skill and is shown by `skill_view` only where its own visibility allows.
  The split appears in the digest with Undo.

## 6. A skill is instructions, never access (Jeff: "That answers it.")

- No tool picks a person's account, connection or credential from a skill, a note, a message or a tool
  result. Every tool that acts on someone's account (mail, calendar, files, any connection) resolves it from
  the **signed-in speaker** of the turn, as the speaker's name already comes from sign-in. A background job
  acts only on its owner's connections.
- This is a requirement on every future account tool (M3 mail and calendar first), pinned by a test there:
  `a_skill_learned_in_jeffs_inbox_used_in_amandas_turn_reaches_only_her_connection_or_none`.
- In this plan, where no account tool exists yet, it is pinned on the skills side: no skill field names a
  connection, and `skill_view` of a note never returns another person's note.

## 7. What people see

*Claude's call:* on each agent's page (people see their own and their rooms' skills; admins see all), a
Skills list with name, description, where it can be used, where it came from, last change; a skill's page
with its content, files, history (diffs) and Undo; Promote; Delete. The daily digest links here.

## 8. Tests that matter (each with a control)

- `the_index_lists_only_skills_usable_in_this_conversation` (control: the same agent in the source chat sees it).
- `patching_a_skill_body_leaves_the_head_byte_identical` (control: renaming changes it).
- `a_skill_built_from_a_private_chat_never_reaches_another_persons_turn` (control: the same person's next chat).
- `a_patch_from_a_private_source_narrows_the_skill_and_undo_restores_both`.
- `a_room_skill_is_unseen_by_a_background_job_of_another_room`.
- `skill_view_of_an_unusable_skill_reads_as_not_found`.
- `the_household_setting_widens_member_skills_and_never_reaches_a_guest`.
- `a_split_note_keeps_its_source_visibility_after_promotion`.
- `the_reviewer_applies_and_the_digest_undo_reverts`.
- `skill_manage_cannot_touch_anything_but_skills` (the seal suite's spirit: no core path, no other agent's skills).
- `a_skill_over_the_limits_is_refused_with_the_reason`.
- `an_imported_skill_is_the_importers_and_carries_no_credential_file`.

## 9. Out of scope

Plugins (code that adds tools) and MCP; bulk import of Hermes skills; a skill marketplace or shared library
across orgs (**Jeff:** a catalog browser is wanted as the first follow-on after skills ships: a second source for the
one-skill import, with provenance, a content hash, diffs on update and a required preview); starter skills shipped with Meshstead (a later pull-request-friendly folder like
`templates/souls`, if wanted); skills for minors (the roadmap's minors design decides).

## 10. Builder-check corrections and rulings (Claude's calls unless marked)

### 10.1 Corrections to §4 (how the code really works)
- Meshstead's `Tags` are org tag-rule labels, not provenance, and `ScopeKind.Agent` is the fail-closed
  "nobody" scope. Provenance is per turn (`ReadPrivate`, the room's scope). So §4 is built as:
  - A skill gets a **reach**, a new type of its own (not a `Scope`): `Room(roomId)` or `Agent`.
  - Written in a turn → `Room(the turn's room)`. A private room is one per person and agent, so that already
    means "that person's conversations with that agent"; a shared room means that room.
  - `Agent` reach is reached only by a person's Promote (§10.7).
  - A turn that read something scoped narrower than its room (`ReadPrivate`) writes nothing above that: its
    skill writes are refused with the reason, as its outputs already are.
- Visibility checks for skills go through one `SkillReach.Usable(reach, ctx)` and fail closed.

### 10.2 Patches from a narrower audience fork
- A patch whose turn has a narrower reach than the skill (a room or agent's-own skill patched in a private
  chat) **does not change the shared skill**: it creates a private variant for the patching room, which
  shadows the shared one there. Others keep the shared version. Undo of the variant deletes it.
- Names are unique per (agent, reach). Lookup prefers the narrowest usable reach. The 200 limit counts per
  (agent, reach), and a refusal never states another reach's count.

### 10.3 The reviewer
- No job runner exists yet (that is M2). The reviewer is a durable scheduled Wolverine message,
  `ReviewSkills(threadId)`, debounced to 30 minutes after the last turn, at most once a day per thread. It
  runs a short model loop that is not a turn: no speaker, no posting, only the skill tools, reading the
  thread under its current audience. It uses the agent's own provider and model, and its tokens are
  recorded as the agent's usage with kind "skill review".
- An org setting and a per-agent setting can turn it off; **on by default**.
- The §4 rule for background jobs (M2) is recorded as a requirement on the scheduling design; its test moves
  there.

### 10.4 Notices, digest and undo
- No inbox exists. The **in-turn** notice rides on the turn's parts (`TurnPartAdded`). The **digest** is the
  Skills page's "Recent changes" list with an unread count on the agent's page and in the sidebar. No chat
  message is posted (it would enter prompts and reset the quiet timer).
- Who may undo: a room skill, any person in the room; an agent's-own skill, admins and the person whose turn
  caused the change.

### 10.5 Files and scripts
- Skill files are text only (2 MB in all). `skill_manage` takes file content inline, never a workspace path,
  so no workspace taint flows into a skill. To run a script the agent reads it with `skill_view` and writes
  it into its workspace with `write_file`. No sandbox change.
- The roadmap's per-extension sandbox check applies to plugins, not skills.

### 10.6 Bundled skills and the prompt
- Read-only skills shipped in the image (`skills/bundled/`) are a third source: reach `Agent`, no owner, no
  versions, not patchable (a patch forks a variant, §10.2). Today none ship except the rich-output design's
  weather skill, when that lands.
- The skills index makes the head vary per room (the cache prefix up to the tool-results rule still holds
  across rooms). `PromptBuilder`'s head rule, its test and the core's "Plugins, skills and scheduled tasks
  don't exist yet" sentence change with this plan; the admin view shows "Skills available here vary by
  conversation".

### 10.7 Widening always takes a person (Jeff, 2026-11-12: "Good. yes")
- Undo can revert every change except widening: once a skill has been usable in others' conversations, what it
  held may already have been read. So **no automatic step ever widens a skill's reach.** The reviewer splits
  and checks, then puts a line in the owner's digest: "*{name}* looks safe to share with everyone. [View]
  [Share]". Share shows the content and promotes in one tap. Flagged skills stay where they are, and the
  digest says why.
- The household setting (§4) is unaffected: it widens by policy, set by an admin, not per skill.
- Test: `the_reviewer_never_widens_a_skill` (control: Share by the owner does).

## Open questions

None.
