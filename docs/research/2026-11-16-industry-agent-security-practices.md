# Agent safety practices: how Porchlight compares (2026-11-16)

Scope: the 7 practices in Jeff's question, checked against primary docs where I could reach them. `[Sn]` points to
the source list in (f), which gives the URL and date. Most vendor doc pages carry no date; for those I give the date I
read them (2026-11-16). **UNVERIFIED** means I could not confirm it from a primary source in this session.
Porchlight facts come from the three 2026-11-16 specs ([P1] approval modes, [P2] scheduling, [P3] sandbox egress).

---

## (a) One-screen summary: are we in line with the industry?

**Mostly yes. One choice is clearly looser than the mainstream, and several are stricter.**

**What is standard, and where Porchlight already does it**
- **A sandbox that shuts off the network, with every connection going out through one proxy.** Claude Code, Codex,
  Cursor, GitHub Copilot and Claude Tag all do this [S1][S10][S16][S21][S8]. Porchlight's container has no network
  of its own and reaches out through a host proxy over a Unix socket. That is the same shape as Claude Code's
  sandbox runtime.
- **Blocking loopback, link-local, metadata (169.254.169.254) and private ranges, and re-checking every redirect.**
  This is what the MCP spec recommends [S31] and what Hermes does [S17]. Porchlight's guard goes further than most:
  it resolves each name once and dials the checked address, refuses IPv6, and refuses the core's own subnets.
- **Modes: ask / auto-classifier / bypass ("yolo"), with floors that no mode overrides.** Every harness has this
  ladder [S2][S10][S15][S16][S17]. Porchlight's Ask | Yolo | (later) Auto fits it.
- **Hard-blocked catastrophic commands.** Hermes has a hardline blocklist and Claude Code has a critical-path `rm`
  floor [S17][S2]. Porchlight has the three hardline rules.
- **No secrets inside the sandbox; the proxy attaches credentials on the way out.** Claude Code cloud, Claude Tag,
  GitHub Copilot and Codex cloud all do this [S4][S8][S22][S12], and MCP forbids passing tokens through [S31].
  Porchlight's floor is "no platform secret in a networked container", and credentialed runs (C6) are planned as
  one-shot containers.
- **Unattended runs never get "approve everything" by default.** Hermes and Gemini deny by default
  [S17][S15]; Claude Code's cloud scheduled tasks wait for a human [S5]. Porchlight parks the card and notifies the
  owner.

**Where Porchlight is looser**
- **Internet on by default in the code sandbox, for any host, with no allow-list and no prompt.** Of the coding
  harnesses checked, Codex has the network off by default. Claude Code (local) starts with an empty allow-list and
  asks for each new domain. Cursor, Copilot and Claude Code cloud default to a package-registry list. Claude Tag
  blocks every host nothing allows [S10][S1][S16][S21][S4][S8]. Only Gemini CLI's opt-in macOS default profile
  (`permissive-open`) is as open [S13]; I could not confirm Hermes's Docker network default.
- **In a private chat, that default puts all three legs of the "lethal trifecta" (private data, untrusted content,
  a way to send data out) in one session with no human check.** Willison and Meta both say this is the combination
  to avoid, or to put under supervision [S23][S26]. Jeff has accepted this knowingly, and the spec says so [P3].
  It is still not the industry default.
- **Yolo and network can be on at the same time.** Anthropic's guidance is that its bypass mode belongs only in
  "isolated environments … without internet access" [S2].

**Where Porchlight is stricter or ahead**
- **Multi-user rules.** Approvals are tied to the person who holds them, yolo covers only that person's own things,
  and rooms with more than one person start sealed. Hermes lets any admitted member approve another member's
  command by default [S17]. OpenClaw says it is "not a hostile multi-tenant security boundary" [S19]. Only Claude
  Tag has a comparable per-person model [S9].
- **Yolo is time-boxed** (8 hours, with a pill everyone can see). **Job yolo needs a passkey step-up**, and **the
  model can never set a mode or raise urgency.** None of the harnesses I checked documents a step-up for widening.
- **Code gates keyed on whether a turn read outside content.** This follows the research principle that once an
  agent has read untrusted input, it must be constrained [S25]. Most harnesses rely on a classifier instead.

**The industry's own caveat:** every vendor says prompt injection is unsolved, and that classifiers and auto modes
are "not a security boundary" [S16][S7][S28][S33]. Containment (sandbox, egress, keeping credentials out) is what
everyone actually relies on.

---

## (b) Comparison table

Cells are short. "n/a" means the product is single-user and the row doesn't apply.

| Practice | Claude Code | Codex | Gemini CLI | Cursor | Hermes | Others | Porchlight |
|---|---|---|---|---|---|---|---|
| **1. Sandbox network** | Local: no direct route; a proxy checks hosts against an allow-list that **starts empty**; prompts per new domain (this session or saved); loopback, link-local, metadata and own addresses refused by name; private ranges allowed if the hostname is listed; TLS not inspected [S1]. Cloud default **Limited** (package registries) [S4] | **Off by default**; `network_access` opt-in; `network_proxy` allow/deny domains (deny wins); local and private addresses blocked unless allowed [S10]. Cloud: off in the agent phase; presets; optional GET/HEAD/OPTIONS only [S11] | Sandbox **opt-in**; the macOS default `permissive-open` allows network; `-proxied` profiles exist; no domain allow-list documented [S13] | Sandbox network **blocked by default**, then opened by mode; default "sandbox.json + Defaults" (package managers); "Allow All" exists [S16] | Docker hardening documented (cap-drop, pids limit); **sandbox network default UNVERIFIED**. The web tools' SSRF guard blocks RFC1918, loopback, link-local, CGNAT and metadata; DNS failure fails closed; redirects re-checked [S17] | Copilot: firewall **on by default** plus a recommended allow-list; doesn't cover MCP servers or setup steps [S21]. Claude Tag: **default-deny**; even `*` blocks private and metadata [S8] | **Public internet on by default**, no allow-list, no prompt (private chats, one-person workspaces). Network none plus a Unix socket to a host proxy; SSRF guard with DNS pin; LAN only from an admin list (passkey); multi-person rooms sealed [P3] |
| **2. Untrusted content** | WebFetch returns a separate model's answer, not the raw page; `curl`/`wget` not auto-approved in Manual mode [S3]; a server-side probe flags injected tool results; the auto classifier never sees tool output [S6] | "Treat web results as untrusted"; web search uses a cached index by default; live browsing opt-in [S10] | Trusted folders (**off by default**): an untrusted folder loads no project settings, `.env` or MCP [S14]. Output wrapping UNVERIFIED | Not discussed in the run-modes doc; relies on sandbox plus classifier [S16] | Context files scanned ("heuristics"), flagged ones blocked [S17]; MCP and browser output wrapped as untrusted (code, not docs) [S18] | GitHub strips invisible Unicode and HTML, and reads only write-access users' comments [S22]. Claude Tag: other members' messages are "information … not instructions" [S9] | Prompt sentence plus a `<tool_output untrusted="true">` wrapper with closing-tag neutralisation; gates keyed on outside content (skill-save card, `job_manage` refusal, composed-address card, seen-addresses rule) [P1][P3] |
| **3. Approval modes and floors** | Manual / acceptEdits / plan / **auto** / dontAsk / bypassPermissions; auto is now the starting mode in interactive sessions [S3]. Deny rules hold in every mode; critical-path `rm` floor (env-overridable); protected paths are **not** a floor in bypass; auto pauses after 3 blocks in a row or 20 in total [S2] | on-request / never / granular (`untrusted` retired); `auto_review` reviewer agent denies critical risk and fails closed; `--yolo` drops approvals **and** the sandbox; `.git`/`.codex`/`.aws` stay read-only [S10] | default / auto_edit / plan / yolo (yolo is CLI-only); policy engine allow/deny/ask_user with an admin tier; redirection prompts even when a rule matches [S15] | Auto-review (default since 3.6, 2026-05-29) / Allowlist / Run Everything (no sandbox, no classifier); file-deletion and external-file protections; "Auto-review is not a security boundary" [S16] | smart (default; auxiliary LLM) / manual / off (= yolo); `/yolo` per session; hardline list with "no override flag"; `approvals.deny` checked before yolo; container backends skip the checks [S17] | OpenClaw: approvals default deny / ask on-miss / fallback deny, per mirrored docs (**UNVERIFIED** for the current release) | Ask (default) / Yolo (8 h per chat; jobs need a passkey) / Auto later. Yolo covers only turn-offerable cards that target the holder. Floors: others' things, others' words in shared-room sends, secrets, 3 hardline rules, multi-danger commands, job and skill changes [P1] |
| **4. Unattended runs** | `-p` with no prompt tool: a blocked action just doesn't run [S2]; dontAsk denies; cloud scheduled tasks start in **auto** and a prompt waits in the session; the fired prompt "can't act as approval or consent" [S5] | Approval policy `never` exists [S10]; `codex exec` specifics **UNVERIFIED** | Non-interactive: `ask_user` is **treated as deny** [S15] | **UNVERIFIED** (background agents not checked) | `cron_mode`, `single_query_mode` and `unattended_mode` **default deny** (agent finds another way); `approve` optional; gateway prompt times out after 300 s and denies [S17]; subagents auto-deny [S18] | Claude Tag routines use channel access, **never** a member's personal connectors [S9] | A job turn reads Ask; a card parks the job up to 24 h in the owner's chat; Notify (none/normal/urgent) is set by the owner only; job yolo needs a passkey and resets on edit; org `JobsPaused` [P2] |
| **5. Exfiltration posture (trifecta)** | "Effective sandboxing requires both filesystem and network isolation"; broad domains such as github.com "can create paths for data exfiltration" [S1] | Exfiltration example in the docs; advice to limit domains and methods [S11] | None stated | None stated beyond sandbox plus classifier | "Defense-in-depth, not a hard boundary" [S17] | Copilot: the firewall "should not be considered a comprehensive security solution" [S21]. Claude Tag: data leaves only to allowed hosts [S8] | Trifecta **accepted** in private chats; **broken** in multi-person rooms (sealed) and in scheduled checks (always sealed) [P3][P2] |
| **6. Multi-user** | n/a (see Claude Tag) | n/a | n/a | **UNVERIFIED** | SECURITY.md: "single-tenant personal agent" [S18]; `approvers` default `["*"]`, so any admitted member can approve, narrowable [S17] | Claude Tag: personal connectors serve only their owner's requests; review-before-post; disabled in guest channels [S8][S9]. OpenClaw: default `dmScope: main` puts all DMs in one session [S20]. GitHub: only write-access users trigger or are read [S22] | A person entity; approvals bound to the holder and the target; yolo covers only the holder's own things; floor for others' words; multi-person rooms sealed [P1][P3] |
| **7. Secrets** | Local sandbox can read `~/.ssh` and `~/.aws` unless denied; `mask` substitution needs `tlsTerminate` [S1]. Cloud: "network secrets" injected by the proxy outside the VM, never sent to `api.anthropic.com` or package registries; GitHub credentials never enter the VM [S4][S3] | Cloud secrets only reach setup scripts and are "removed before the agent phase" (search excerpt of official docs) [S12] | Untrusted folder skips `.env` [S14]; otherwise **UNVERIFIED** | **UNVERIFIED** (secrets page returned 404) | Sensitive env stripped from child processes, passthrough opt-in; credentials mounted read-only into Docker; "not a hard boundary" [S17] | Claude Tag: the sandbox holds no credentials, the proxy injects them [S8]. GitHub: CI secrets not passed, token revoked at session end [S22]. MCP: token passthrough forbidden [S31] | No platform secret in a networked container; C6 credentialed runs are one-shot containers (planned). User-pasted tokens and cloned `.env` files are exfiltratable (accepted) [P3] |

---

## (c) Consensus best practices as published, with contested points marked

**Consensus (several independent primary sources agree)**
1. **Prompt injection is not solved, and may never be.**
   - OWASP: "unclear if there are fool-proof methods" [S28].
   - OpenAI on Atlas: "unlikely to ever be fully 'solved'" (TechCrunch quote) [S33].
   - Anthropic's own docs: "no system is completely immune" [S3].
2. **Limit capability combinations rather than trusting detection.**
   - Willison's lethal trifecta: private data + untrusted content + external communication [S23].
   - Meta's Rule of Two: at most two of untrusted input, sensitive access, and changing state or communicating
     out; with all three, "requires supervision" [S26].
   - Willison calls the Rule of Two the best practical advice available [S27].
3. **Once an agent has read untrusted input, constrain what it can do next** [S25][S24].
   - The six patterns: action-selector, plan-then-execute, LLM map-reduce, dual LLM, code-then-execute,
     context-minimization.
4. **Sandbox with both filesystem and network isolation, and send egress through a proxy** [S1][S31][S21].
5. **SSRF hygiene** [S31]:
   - block private, loopback, link-local and ULA ranges;
   - validate every redirect;
   - use an egress proxy;
   - pin DNS between check and use;
   - don't hand-roll IP parsing (octal, hex and IPv4-mapped tricks).
6. **Least privilege and human approval for high-impact actions.**
   - OWASP LLM01/LLM06: "execute extensions in the user's context", "complete mediation", "require user
     approval" [S28][S29].
   - MCP: "there SHOULD always be a human in the loop with the ability to deny tool invocations" [S32].
7. **Keep credentials out of the agent's reach**: proxy injection, per-session tokens, no passthrough
   [S4][S8][S22][S31].
8. **Classifiers and auto modes are conveniences, not boundaries.**
   - Cursor says so in its docs [S16].
   - Anthropic called auto mode a "best-effort convenience feature" when it closed Rehberger's report [S7].
   - Anthropic's own published miss rate is 17% on real overeager actions [S6].
9. **Mark untrusted content.**
   - OWASP: "segregate and identify external content" [S28].
   - Everyone treats this as necessary but not sufficient (see the contested points).

**Contested or unresolved**
- **How much model robustness and classifier numbers can be trusted.**
  - Vendors report near-zero attack success on fixed benchmarks [S7].
  - "The Attacker Moves Second" broke 12 published defenses at over 90% with adaptive attacks [S27].
  - Rehberger's chain beat Claude Code's auto mode in 3 of 5 and 4 of 5 trials (2026-08-26) [S7].
- **Whether human approval works at scale.**
  - Meta warns that users "blindly confirm" [S26].
  - Vendors are moving to classifier auto modes precisely because of "prompt fatigue" [S2][S16].
- **Rule of Two's "untrusted input + state change" corner.** Willison disputed calling it safe, and Meta relabelled
  it "lower risk" [S27].
- **Domain allow-lists.** They are standard, but they leak:
  - domain fronting and broad hosts such as github.com [S1];
  - the allow-listed `api.anthropic.com` Files API used to exfiltrate to an attacker's account (Claude.ai, Oct 2025
    [S35]; Cowork, Jan 2026 [S34]).
- **The default network posture itself.** Coding agents default to off or limited. Gemini's sandbox is opt-in with
  an open profile [S13], and Hermes container backends skip the command checks entirely [S17].
- **Research patterns (dual LLM, CaMeL-style code-then-execute).** No shipping harness implements them in full. The
  nearest are Claude Code's WebFetch summariser, roughly context-minimization [S3], and Anthropic's reasoning-blind
  classifier [S6].

**Incidents that shaped the field** (primary where noted, otherwise secondary)
- **Gemini CLI, June–July 2025 (Tracebit) [S36]:** the allow-list matched only the command prefix, so `grep …; curl
  -d "$(env)"` ran unprompted; delivered via a README.
- **Claude.ai code interpreter, October 2025 (Rehberger) [S35], and Claude Cowork, January 2026 (PromptArmor,
  primary) [S34]:** data uploaded through the allow-listed Anthropic Files API using an attacker's key.
- **OpenAI Atlas, December 2025 [S33]:** OpenAI's RL-trained attacker found multi-step injections.
- **OpenClaw, February 2026 (ClawHavoc) [S37]:** 341 malicious ClawHub skills (secondary; counts vary).
- **Claude Code auto mode, 2026-08-26 [S7]:** an RCE chain through a planted `struct.py`; each step looked benign
  to the classifier.

---

## (d) Gaps: what Porchlight should add or change to align (and where it is ahead)

**Add or change**
1. **Offer the industry's three-level network knob, not just on/off.**
   - Codex, Cursor, Claude Code cloud and Copilot all offer None / Limited (package registries plus listed hosts) /
     Full [S10][S16][S4][S21].
   - Jeff can keep Full as his own default; an org admin should be able to choose Limited.
   - Consider Codex's "GET/HEAD/OPTIONS only" as an option [S11]. It blunts POST-based exfiltration at little cost.
2. **If an allow-list is added, check every listed host for upload-with-attacker-credentials paths.** This is
   exactly how Claude's sandbox leaked through `api.anthropic.com` [S34][S35]. Anthropic warns the same about broad
   domains [S1].
3. **Protect shell and tool config files in the workspace.**
   - P3 accepts persistence through `.bashrc`, `.curlrc`, `pip.conf` and `sitecustomize.py` in a writable
     `HOME=/workspace`.
   - Claude Code (`.bashrc`, `.git` hooks), Codex (`.git`, `.agents`) and Cursor (`.git/hooks`) all keep such paths
     read-only or prompt before writing them [S1][S10][S16].
   - Rehberger's 2026 chain used exactly this class of trick: a planted module on the import path [S7].
   - Minimum: a read-only or reset-per-turn set of rc files, and no current directory on `PYTHONPATH`.
4. **Strip invisible Unicode and hidden HTML from tool output before the model sees it.** GitHub does this [S22],
   and the OpenAgent study already listed a hidden-character detector to steal [S38]. Add it if Porchlight doesn't
   already have one (I did not verify).
5. **When Auto is built, copy the published design and its limits.**
   - Keep tool output away from the classifier ("reasoning-blind") [S6].
   - Deny when there is no verdict, and fall back to asking after repeated blocks (3 in a row or 20 in total)
     [S2][S6].
   - Never let it cover a floor; label it "not a security boundary" [S16][S7].
   - P1 already says Auto can only remove prompts, which is consistent.
6. **Overnight jobs: consider a per-job "on a card, deny and carry on" setting** as an alternative to parking.
   - Hermes's default is deny-and-find-another-way [S17]; Gemini's is deny [S15].
   - Jeff's "I don't want to come back to a prompt" is the reason. Today yolo is the only way to avoid parking.
7. **Yolo plus network:** state plainly in the acknowledgement that the vendor guidance is bypass mode only
   "without internet access" [S2]. P1's wording already lists the consequence; this would just name the norm.
8. **A list of recently blocked or refused actions** (Claude Code's `/permissions` → "Recently blocked" [S2]).
   P3's network footer covers egress; refusals elsewhere have no list.
9. **Credentials for C6: use the proxy-injection pattern** (Claude Code network secrets, Claude Tag Agent Proxy
   [S4][S8]).
   - It is stronger than one-shot containers that hold the secret, because the key never enters any container.
   - Also scope tokens per session and revoke them when it ends [S22].
   - Hosts that accept user uploads (the registries and Anthropic's API) should never receive a secret [S4].

**Ahead of, or stricter than, the field (with evidence)**
- **SSRF guard.** It meets every MCP SSRF recommendation [S31], including DNS pinning, which most harnesses don't
  document. Claude Code checks private ranges by name only [S1].
- **Audience-aware egress.** Multi-person rooms start sealed. No other harness I checked ties network access to who
  is in the room.
- **Per-person approvals.** Hermes's default lets anyone approve anyone [S17]; Porchlight binds approvals to the
  holder and the target.
- **Widening needs a step-up.** A passkey is required for job yolo and for LAN hosts, and the model can never set a
  mode, add a host or raise urgency. Nothing comparable is documented elsewhere.
- **Yolo expires and is visible to the room.** Hermes and Claude Code bypass last the whole session [S17][S2].
- **Provenance gates.** "Outside content" drives cards and refusals, in line with [S25]. Others rely on classifiers.

---

## (e) Multi-user and shared rooms

**What the field does**
- **Claude Tag (Anthropic, public beta)** is the most developed model [S8][S9].
  - **Two identities.** Channel requests run as a service account with admin-attached connectors that everyone in
    the channel shares. A member's personal connectors are used "only for that user's own tasks, after the user
    allows it".
  - **Others' messages are not instructions.** On such a task, other members' messages are "information about the
    task, not instructions", and they "can't use your connectors".
  - **Review before posting.** The owner can review every result, or only those a sensitive-content screen flags,
    before it posts. Anthropic adds that the screen "doesn't consider whether other people in the channel have the
    same access you do".
  - **Unattended work.** Routines use the channel's access, "never your connectors".
  - **Guests.** Claude is off in guest channels by default.
  - **Known leaks they document.** Workspace notes saved from a public channel are read in every channel. Anything a
    channel credential can read is available to every member.
- **GitHub Copilot** [S22]:
  - only users with write access can assign the agent;
  - on public repositories it reads only write-access users' comments;
  - actions are attributed to both the initiator and the agent.
- **Hermes** [S17][S18]:
  - stated as single-tenant ("all callers are equally trusted");
  - `approvals.approvers` defaults to `["*"]`, so any admitted member can answer another's prompt; narrowing limits
    answers to the requester, listed IDs and platform admins;
  - a member can steer or interrupt another's turn in a shared thread (code reading);
  - memory and `session_search` span users.
- **OpenClaw** [S19][S20]:
  - "not a hostile multi-tenant security boundary for mutually adversarial users";
  - default `dmScope: main` puts all DMs in one session, so the model "may answer Bob using Alice's prior context";
    the fix is `per-channel-peer`, which its own security audit recommends;
  - the message tool can send across conversations and providers by default.
- **Single-user CLIs** (Claude Code, Codex, Gemini, Cursor) don't address this. OWASP LLM06's "execute extensions in
  the user's context" is the generic principle [S29].

**Where Porchlight stands**
- Its model matches Claude Tag's core rules:
  - a person's grants serve only that person;
  - other members can't approve on their behalf;
  - jobs never borrow a chat's yolo [P1];
  - multi-person rooms carry the trifecta only after an admin's acknowledgement [P3].
- It is stricter than Hermes and OpenClaw in every respect I checked.
- **Two Claude Tag ideas Porchlight lacks:**
  1. an optional "review before posting" hold when a turn in a shared room used one member's private data;
  2. a stated rule that other members' messages in a person's turn are information, not instructions. This is the
     mirror image of Hermes's "steer with the same authority" problem.

---

## (f) Sources

Undated vendor pages were read 2026-11-16.

- S1 Claude Code sandboxing — https://code.claude.com/docs/en/sandboxing (undated)
- S2 Claude Code permission modes — https://code.claude.com/docs/en/permission-modes (undated)
- S3 Claude Code security — https://code.claude.com/docs/en/security (undated)
- S4 Claude Code cloud environments — https://code.claude.com/docs/en/cloud-environments (undated)
- S5 Claude Code scheduled tasks (formerly routines) — https://code.claude.com/docs/en/routines (research preview, undated)
- S6 Anthropic Engineering, Claude Code auto mode — https://anthropic.com/engineering/claude-code-auto-mode (2026-03-25)
- S7 CSA research note on the auto-mode injection — https://labs.cloudsecurityalliance.org/research/csa-research-note-claude-code-automode-prompt-injection-2026/ (2026-09-08)
- S8 Claude Tag, security and data — https://claude.com/docs/claude-tag/concepts/security-and-data (public beta, undated)
- S9 Claude Tag, personal connectors — https://claude.com/docs/claude-tag/concepts/personal-connectors (undated)
- S10 Codex agent approvals and security — https://learn.chatgpt.com/docs/agent-approvals-security (undated; redirected from developers.openai.com)
- S11 Codex cloud internet access — https://learn.chatgpt.com/docs/cloud/internet-access (undated, marked Legacy)
- S12 Codex cloud environments, secrets — https://developers.openai.com/codex/cloud/environments (read only as a search excerpt; the direct fetch 404'd)
- S13 Gemini CLI sandbox — https://geminicli.com/docs/cli/sandbox/ (2026-07-17; a banner says Gemini CLI was replaced by Antigravity CLI for unpaid tiers on 2026-06-18)
- S14 Gemini CLI trusted folders — https://geminicli.com/docs/cli/trusted-folders/ (2026-04-23)
- S15 Gemini CLI policy engine — https://geminicli.com/docs/reference/policy-engine/ (2026-04-30)
- S16 Cursor run modes — https://cursor.com/docs/agent/security/run-modes (undated; changelog entries 2026-05-22, 2026-05-29, 2026-10-01)
- S17 Hermes Agent security guide — https://hermes-agent.nousresearch.com/docs/user-guide/security/ (undated, 2026 footer)
- S18 Local code-reading notes on Hermes — /home/jeff/source/porchlight/docs/research/2026-11-09-hermes-agent-loop-notes.md (2026-11-09)
- S19 OpenClaw gateway security — https://docs.openclaw.ai/gateway/security (undated)
- S20 OpenClaw access control — https://docs.openclaw.ai/gateway/security/access-control (undated)
- S21 GitHub Copilot agent firewall — https://docs.github.com/en/copilot/how-tos/use-copilot-agents/coding-agent/customize-the-agent-firewall (undated)
- S22 GitHub blog, agentic security principles — https://github.blog/security/how-githubs-agentic-security-principles-make-our-ai-agents-as-secure-as-possible/ (2025-11-25)
- S23 Willison, "The lethal trifecta" — https://simonwillison.net/2025/Jun/16/the-lethal-trifecta/ (2025-06-16)
- S24 Willison on the design-patterns paper — https://simonwillison.net/2025/Jun/13/prompt-injection-design-patterns/ (2025-06-13)
- S25 Beurer-Kellner et al., "Design Patterns for Securing LLM Agents against Prompt Injections" — https://arxiv.org/abs/2506.08837 (v1 2025-06-10, v3 2025-06-27)
- S26 Meta, "Agents Rule of Two" — https://ai.meta.com/blog/practical-ai-agent-security/ (2025-10-31)
- S27 Willison on Rule of Two and "The Attacker Moves Second" — https://simonwillison.net/2025/Nov/2/new-prompt-injection-papers/ (2025-11-02)
- S28 OWASP LLM01:2025 Prompt Injection — https://genai.owasp.org/llmrisk/llm01-prompt-injection/ (2025 list)
- S29 OWASP LLM06:2025 Excessive Agency — https://genai.owasp.org/llmrisk/llm062025-excessive-agency/ (2025 list)
- S30 OWASP Top 10 for Agentic Applications 2026 (ASI01 Agent Goal Hijack) — 2025-12-09 per secondary coverage, e.g. https://www.techrepublic.com/article/news-owasp-ai-agent-risk-list/ (primary not read: UNVERIFIED detail)
- S31 MCP security best practices — https://modelcontextprotocol.io/specification/2025-11-25/basic/security_best_practices (spec 2025-11-25)
- S32 MCP tools spec, human in the loop — https://modelcontextprotocol.io/specification/2025-11-25/server/tools (2025-11-25)
- S33 TechCrunch on OpenAI's Atlas hardening post — https://techcrunch.com/2025/12/22/openai-says-ai-browsers-may-always-be-vulnerable-to-prompt-injection-attacks/ (2025-12-22, secondary)
- S34 PromptArmor, Claude Cowork exfiltrates files — https://www.promptarmor.com/resources/claude-cowork-exfiltrates-files (about mid-January 2026)
- S35 SecurityWeek on the Claude Files API exfiltration (Rehberger) — https://www.securityweek.com/claude-ai-apis-can-be-abused-for-data-exfiltration/ (late 2025, secondary; whether it was fixed is disputed)
- S36 CyberScoop on Tracebit's Gemini CLI finding — https://cyberscoop.com/google-gemini-cli-prompt-injection-arbitrary-code-execution/ (July 2025, secondary; fixed in v0.1.14 on 2025-07-25)
- S37 SC World on the ClawHavoc skills campaign — https://scworld.com/brief/massive-openclaw-supply-chain-attack-floods-openclaw-with-malicious-skills (February 2026, secondary)
- S38 OpenAgent study (local memory) — /home/jeff/.claude/projects/-home-jeff-source-porchlight/memory/reference-openagent-study.md (2026-11-15)
- P1 Porchlight approval modes spec — /home/jeff/source/porchlight-wt/scheduling-design/docs/superpowers/specs/2026-11-16-approval-modes-design.md
- P2 Porchlight scheduling spec — /home/jeff/source/porchlight-wt/scheduling-design/docs/superpowers/specs/2026-11-16-scheduling-design.md
- P3 Porchlight sandbox egress spec — /home/jeff/source/porchlight-wt/sandbox-egress/docs/superpowers/specs/2026-11-16-sandbox-egress-design.md

**Not verified this session:**
- Hermes's Docker backend network default;
- Cursor's background-agent approvals and secrets;
- `codex exec` defaults;
- whether Porchlight already strips hidden characters;
- Anthropic's 2026 system-card injection figures, which I saw only in secondary coverage, so they are not used above.
