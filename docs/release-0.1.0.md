# Meshstead 0.1.0 — developer preview

0.1.0 is the first public release. It is a preview for developers who want to run a multi-person agent
harness themselves and are comfortable with Docker. It is deliberately small: everything listed under
"In" works and is tested; everything under "Later" is planned and named, not promised for this release.

## In

**People and agents together**
- Private chats (one person, one agent) and shared rooms (any mix of people and agents).
- Deleting a chat or a room: its creator owns its lifecycle; the workspace goes with it, and a backup keeps it
  only for the backup retention period.
- Addressing in shared rooms: `@agent` engages an agent; engaged agents listen and answer when a message is for
  them, or stay quiet, and can do the work an untagged follow-up asks for (their approval cards go to its author).
  Send away stops work an untagged or bare-name message started, from the agent's chip, its working bubble or its approval
  card, and naming the agent afterwards does not bring that job back. A job you named the agent for with `@` finishes, and
  Send away only ends its listening; so does an untagged message when you are alone in a shared room with one agent (that is
  a named turn). While a listening agent works, later messages from other people do not steer it.
- Identity from authentication only (passkeys); an agent always knows who is speaking.
- The visibility rule: a conversation uses only what its whole audience may see, enforced by the system.

**Agents that do things, safely**
- Tool calls with approvals: dangerous actions raise a card naming every danger and showing the whole
  action; the right person approves once, for the turn, or always.
- A sealed workspace per person per agent (and one per shared room): `terminal`, `execute_code`,
  `read_file`, `write_file`, `list_files`, run in a rootless container with no network, a read-only
  system, dropped capabilities and resource limits.
- Undo and redo of a turn's file changes, from checkpoints the workspace itself cannot touch.
- Private workspace output stays private: what a turn reads from a person's own workspace goes only to the people
  that turn spoke to. A known gap: a shared-room turn that read something private can still write it into the room's
  workspace.
- Long commands (up to ten minutes) keep their turn alive; a stopped command ends with its children, except a child
  that left its process group (one that calls `setsid`, say), which runs until the workspace's idle stop.

**Skills and scheduled jobs**
- Skills (`SKILL.md`, an index in the prompt): an agent saves what it learned as a skill, used in the
  conversation it was written in until a person shares it.
- Scheduled jobs: an agent runs work on a schedule it was asked for in chat, owned by the person who asked.

**Running it**
- Docker Compose: core, Postgres, and the optional sandbox service. Without the sandbox, the app runs and
  the workspace tools are simply not offered.
- Any OpenAI-compatible model provider; keys stored encrypted.
- Nightly backups (database dump and key ring) with an optional off-box copy.
- A fresh look, in light and dark.

## Exit checklist

Every item is required before tagging `v0.1.0`.

- [ ] M1c-1 complete: all tasks reviewed and merged, the full gate green (core, web, sandbox seal suite on
      at least two hosts), including workspace visibility (Task 12).
- [ ] A workspace size limit, so one workspace cannot fill the host's disk.
- [ ] README rewritten as an open-source README: what it is, a screenshot, a five-minute quick start on a
      laptop (sandbox optional), configuration, the sandbox setup, upgrading, contributing, licence. It
      links to the docs site for everything else.
- [ ] A docs site at `meshstead.ihnt.dev` (VitePress, in the repo, built in CI), with three sections:
      **Using it** (private chats and rooms, what an agent can see, archive and delete, skills, handing over
      a credential), **Running it** (install, backups and restore, the sandbox, upgrades, retention), and
      **Building on it** (the visibility rule, the module walls, writing a plugin). Pages are drafted from the
      specs and checked against the code; once it is live, the platform prompt gains one line pointing agents
      to it for questions about Meshstead itself.
- [ ] Docs contain no personal details or one deployment's specifics; design history that does is moved
      out of the public tree.
- [ ] Git history scanned for personal data and secrets.
- [ ] Tests run on the dev host before every merge: build, core and web tests, front-end tests; the seal suite
      where a host with rootless Podman is available. CI is not used for now (the repo has no workflows).
- [ ] Licence and project name confirmed; a `CONTRIBUTING.md` and a security policy (how to report).
- [ ] Event store: archived-stream partitioning switched on while stores are small (a flag and a migration
      that is cheap only on a near-empty table).
- [ ] Clean-VM test: clone to first chat following only the README, timed and written down.

## Later

**0.2 — easier to run, more reach**
- An installer (`meshstead install`) and `meshstead doctor` for the host steps.
- Bundled skills that ship with Meshstead, weather first (Open-Meteo, no key; the person's place from their
  profile), so common asks get current data instead of improvised scripts.
- Result cards: a tool may return structured data with a declared type (weather first), and the chat draws
  it as a proper card instead of text; later calendar days, tracking, charts.
- Images agents make are shared through Meshstead (served by the core), never hotlinked.
- Agents on your own machine over SSH, as their own unprivileged user, with background jobs.
  This also gives a basic browser: the agent can run Playwright and headless Chromium on its machine.
- Per-turn event streams.

**0.3 — extending it**
- MCP client and `web_search`. (`web_search` is being split out and planned earlier than the MCP client.)
- A browser tool (over MCP, e.g. Playwright's server): navigate, read, fill forms, with screenshots in the
  chat; anything that submits (a form, a purchase, a message) asks first; per-person browser profiles, so
  logged-in sessions are used only where their owner may see the result, and saved logins never enter a
  prompt.
  MFA: the agent hands off in chat (a card for the code or a push approval), remembered-device cookies keep
  prompts rare, and a live view lets the person log in themselves (passkeys, CAPTCHAs) and hand back.
  Stored TOTP secrets are an opt-in, admin-granted capability per account, never the default.
- The .NET plugin SDK: a published `Meshstead.Abstractions` package, plugin loading, a template and a
  sample plugin.
- A secrets-provider contract and a Bitwarden/Vaultwarden plugin: the agent has its own vault identity and
  sees only items shared with it; a tool resolves a reference at the moment of use (a browser field, a
  command's environment) so values never enter a prompt, the model's context or stored events; output
  that echoes one is redacted; an item shared by a person is usable only where that person is the whole
  audience.
- The out-of-process channel protocol, with a reference adapter and a conformance suite; a first chat
  channel (Telegram).
- Delivery to people; themes.

**1.0 and after**
- Self-update: an agent proposes a change to itself; an admin approves; a separate updater builds, tests
  and swaps, with rollback.
- Agent teams and a work board; issue-tracker and coding-agent plugins.
- Memory, voice, vision, more channels, a hosted option.
