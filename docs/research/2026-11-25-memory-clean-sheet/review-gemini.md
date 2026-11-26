# Gemini 4 Hydrogen (XHigh) via Antigravity, on general-plan.md, 2026-11-25

Checked by Claude: Hindsight v1.3.0 released 2026-11-24 and LLM_TRACE_DELETE_WITH_DOCUMENT (since 1.2.0) are real. Not checked: the other product facts.

**Evidence labels:** `[Fact]` = directly observed in your prompt or the cited product docs; `[Inference]` = architectural judgment or extrapolation.

### 1. Verdict
Change the plan: own a thin Postgres+pgvector memory layer inside your `.NET` app instead of bolting on a second product, **but** replace the unmerged "facts only, private chats only" Release 1 with private chats plus one shared room backed by fact supersession and a citation-gated `userS.md` dossier `[Inference]`. Without supersession, room testing from day one, and batched work-knowledge promotion, Release 1 builds a safe but amnesiac search box that fails "feels like a person" and forces a rewrite for Release 2 `[Inference]`.

### 2. Is the citation-intersection primitive right?
It is the right **privacy floor**, not the right **sole** primitive `[Inference]`.

- **Strongest break (agent made dull/useless):** Suppose Alice spends weeks in DM sharing routine work context (`"deploy freeze is Thursdays at 4pm"`, `"Acme renews March 15"`, `"I prefer minimal TypeScript"`) alongside personal venting `[Fact]`/`[Inference]`. When Alice and Bob talk in `#team`, every DM fact is blocked because Bob cannot read Alice's DM `[Fact]`. Worse, any insight linking `#ops`, `#sales`, and DM collapses to an audience of nobody, and one restricted newcomer blanks shared room memory `[Inference]`. Because claims never merge and silent sorting is deferred, the agent turns amnesiac in every room unless Alice manually releases thousands of mundane facts—violating the owner's rule against per-item clicking `[Fact]`/`[Inference]`.
- **Fatal?** **Yes**, to the goal ("general work knowledge transfers", "feels like a person"), unless paired with a safe promotion lane for non-confidential knowledge `[Inference]`.

### 3. Own it vs. alternatives
**Own a thin Postgres+pgvector memory module inside `.NET`.** `[Inference]` External engines mean operating a second product (Python/graph runtimes, separate schemas) while solving bucket isolation rather than dynamic multi-listener intersections over live memberships, tag-hiding rules, shares, and revocations `[Inference]`.

- **Hindsight** ([GitHub](https://github.com/vectorize-io/hindsight)): MIT, latest `v1.3.0` `[Fact]`. Later versions add `OperationValidatorExtension` / `resolve_tag_scope` ([extensions](https://hindsight.vectorize.io/developer/extensions)), `tags_match` (`all_strict`/`exact`) ([tagging](https://hindsight.vectorize.io/guides/tagging)), `observation_scopes`, cascade document deletes, observation resets, and `HINDSIGHT_API_LLM_TRACE_DELETE_WITH_DOCUMENT` ([API](https://hindsight.vectorize.io/api-reference/http-api)) `[Fact]`. *Not verified:* whether `v1.3.0` closes the `0.10.3` delete-while-retaining `404` race `[Fact]` or scales to per-message tag arrays. Even with extensions, bank-per-audience multiplies cost (`~3s / 3,300 tokens` per message `[Fact]`) across $2^N$ audience subsets, while static tags cannot express live room membership, hidden tags, and revocations cleanly across two runtimes `[Inference]`.
- **Honcho** ([docs](https://honcho.dev/docs/v3/documentation/introduction/overview), [GitHub](https://github.com/plastic-labs/honcho)): AGPL-3.0, Postgres+pgvector, Redis, FastAPI + Dreamer/Dialectic, peer modeling (`observe_me`/`observe_others`) `[Fact]`. Closest conceptually, yet lacks per-message `DELETE` routes (repo issues cite raw SQL cleanup for peers) `[Fact]` and source-citation listener intersections `[Inference]`. *Not verified:* recent deletion updates.
- **Mem0** ([docs](https://docs.mem0.ai), [GitHub](https://github.com/mem0ai/mem0)): Apache 2.0, `pgvector` with flat `user_id`/`agent_id`/`app_id`/`run_id` and JSON filters `[Fact]`; no multi-source ACL intersection `[Inference]`. *Not verified:* native `.NET` parity.
- **Zep / Graphiti** ([docs](https://help.getzep.com), [GitHub](https://github.com/getzep/graphiti)): Zep Community Edition is deprecated and ABAC is Enterprise/BYOC; Graphiti requires Neo4j/FalkorDB/Neptune (not Postgres) and its reference servers lack built-in auth `[Fact]`.
- **Letta** ([docs](https://docs.letta.com), [GitHub](https://github.com/letta-ai/letta)): Postgres-backed OSS server, but shared `MemFS` repositories target Letta Cloud and OSS lacks built-in multi-user RBAC `[Fact]`.
- **Cognee** ([docs](https://docs.cognee.ai), [GitHub](https://github.com/topoteretes/cognee)): supports "Just Postgres"/`pgvector` and `ENABLE_BACKEND_ACCESS_CONTROL=true`, `[Fact]` but ACLs are dataset-scoped (not per-citation), with per-dataset pooling overhead and graph-backend limits `[Fact]`/`[Inference]`. *Not verified:* license terms.
- **Newer (2025–2026):** **EverOS** ([GitHub](https://github.com/EverMind-AI/EverOS), Apache 2.0), **LightMem** ([GitHub](https://github.com/zjunlp/LightMem), MIT), **Supermemory** ([GitHub](https://github.com/supermemoryai/supermemory), MIT/open-core, 10k-doc lite limit), **Memori** ([GitHub](https://github.com/MemoriLabs/Memori), Apache 2.0) `[Fact]`. *Not verified:* full Postgres+pgvector parity; none address dynamic message-citation intersections `[Inference]`.

### 4. Rulings on the four disagreements
1. **First release — A (private chats + one room, cutting jobs, summaries, and write-tools).** `[Inference]` Under private-only R1, the multi-listener rule passes trivially on every turn—testing nothing hard while letting coding agents cement single-user assumptions that break in R2 `[Inference]`.
2. **"People in that room" — A (whoever may read it now).** `[Inference]` Room visibility already grants joiners full scrollback `[Fact]`; hiding memories of messages sitting on screen makes the agent seem dishonest or broken. If the owner wants presence-at-the-time privacy, change room message history itself—never split memory from visible chat `[Inference]`.
3. **Asking the teller — B (drop it).** `[Inference]` Pinging an absent teller leaks what the room is discussing to them `[Fact]`/`[Inference]`, while pausing in-room leaks to listeners that a secret exists and adds nagging ceremony `[Inference]`.
4. **Conclusions — Reject both pure B and per-audience A; keep single-scope/citation-linked entity state (`userS.md` + supersession).** `[Inference]` Per-audience conclusions multiply cost and staleness; unmerged raw facts flood reply prompts with contradictions `[Inference]`.

### 5. Does Release 1 feel alive? Smallest change
**No.** `[Inference]` One private chat with unmerged facts, ignoring replies, and zero `userS.md` or conclusions `[Fact]` is automated note-taking plus vector RAG; it tests neither social judgment nor settled continuity `[Inference]`.

**Smallest change:** Add **fact supersession** plus **one auto-maintained `userS.md` card per scope** (and capture confirmed decisions from discussions, not just user-only monologues), where **every line cites its source `msg_id`s** `[Inference]`. Deleting, hiding, or revoking a message strips or rebuilds only affected bullets—preserving the zero-leak promise while giving the agent a live sense of who is here and what changed `[Inference]`.

### 6. Five things everyone missed (most serious first)
1. **Secondary-echo & history laundering:** Alice releases a DM fact (`"Series B is $12M"`) into `#leadership` with Bob; the agent writes it in reply `R1`, and Bob responds `M2` (`"Wait, $12M?"`). Later Alice revokes her release or Carol joins: `R1`/`M2` stay in history, and extraction learns `"Series B is $12M"` citing `[M2]`—permanently bypassing Alice's revocation `[Inference]`.
2. **Blinded-agent false reassurance & behavior snaps:** Alice writes in DM `"Vendor X failed security audit."` Later in `#procurement` with Bob, blinded memory makes the agent cheerfully say `"Vendor X looks ready to sign!"`—causing real harm while revealing hidden knowledge whenever DM and room advice contradict `[Inference]`.
3. **Speaker-authority & rumor blindness:** Without separating speaker, subject, and certainty, Bob joking or gossiping `"Carol is interviewing elsewhere"` extracts as a flat fact `"Carol is interviewing elsewhere"`—poisoning shared rooms and inviting memory-level prompt injection from pasted room text `[Inference]`.
4. **The tombstone paradox:** Exact-string tombstones miss paraphrases (`"hates Dave"` vs. `"clashes with Dave"`); semantic tombstones suppress Bob's legitimate public remarks; and traces, queues, or unvacuumed `pgvector` pages keep deleted text `[Fact]`/`[Inference]`.
5. **Multi-year flooding & time blindness:** "Never merge" means 15 old `"Postgres 16"` tellings or transient states (`"out sick"`) crowd out the single `"upgraded to Postgres 17"` update in top-K retrieval `[Inference]`.

### 7. A better idea nobody proposed
**Yes: Batched General-Knowledge Digest Promotion + Postgres Row-Level Security (RLS) citation gating.** `[Inference]`

No LLM classifier can silently promote mixed gossip/work DMs with zero leaks, and no user will approve 1,000 facts one by one `[Fact]`/`[Inference]`. Keep DMs strictly private by default, `[Inference]` but let a background pass bundle non-personal work candidates into **one daily/session 4-bullet digest** (`"Share these work facts with #team? [Approve all / Edit / Keep private]"`). That eliminates per-memory click fatigue without silent leaks, while Postgres RLS enforces citation intersections across every query and tool read `[Inference]`.

### 8. First experiment & what changes my mind
**First experiment:** Before building R1, run a 2-day scripted replay (150–200 messages, 3–4 people, mixed gossip/work DMs, 2 rooms with late joiners and hidden tags, 20 recall and leak probes) across: (1) plain Postgres hybrid chat search + 300 notes, (2) the unmerged reply-time proposal, (3) proposal + supersession + `userS.md` + batched digest, and (4) Hindsight `v1.3` as benchmark. Blind-score leaks, "felt like a person," and click burden `[Inference]`.

**What changes my mind:** If (2) scores within ~10% of Hindsight on aliveness without stale-duplicate bloat, drop `userS.md`; if Hindsight passes leak/deletion probes cleanly and crushes (3) on recall, embed Hindsight strictly as a disposable Postgres-gated index `[Inference]`.

