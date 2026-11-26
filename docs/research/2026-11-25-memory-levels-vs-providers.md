**Verdict.** The levels don't conflict with external providers as long as Postgres stays the system of record and a provider only indexes it. They break if a provider owns the text: extraction and derived summaries don't carry your per-memory levels reliably. The bigger problem is in today's code. Level 3 is a declassification, and the visibility rule has no such concept. Agent and rooms are also two separate axes, so a linear scale omits "all my agents, rooms OK" (allergies). Keep all three choices, store two fields, and wait on `IMemoryProvider`.

*Fact = docs or code read; "Inference" is marked.*

**1. Overcomplicate?** Not as an index. Providers offer scoping, not your policy:
- **Hindsight:** strongest fit (below).
- **mem0:** default extraction stores `user_id` *or* `agent_id`, never both, so level 1 needs `infer=False`. Update and delete are by id.
- **Zep/Graphiti:** deleting an episode does *not* regenerate shared node names or summaries, so "forget" is incomplete. Graphiti says namespaces don't replace authorization.
- **Letta:** archival memory is agent-immutable; developers can change it by SDK.
- **Anthropic's memory tool:** client-side files; your handler does all enforcement.

**2a. Banks, tags or core.**
- All-banks costs two per person-agent pair, one per person and one per room (4×4: 36 + rooms).
- Tags filter facts, observations, mental models and reflect. Each observation scope consolidates separately; default `combined` keys on the full tag set.
- Traps: default `any` includes untagged memories; empty tags mean no filter (except `exact`); `shared` writes untagged observations, which non-strict recall returns; untagged directives always apply in reflect. Omitting one parameter fails open.
- Graph expansion can traverse other-tag memories, but results are tag-filtered afterwards (source). Entity endpoints accept tags; canonical entities are bank-wide.
- Inference: use banks for the privacy wall, tags for the agent: `person-x`, `person-x-rooms`, `room-y`. Put exactly one use tag on each memory and recall with `any_strict`. A room turn never queries `person-x`.

**2b. Change, edit, forget.**
- Retagging a document drops and requeues derived observations, including co-sources. Crossing the wall means delete, then re-retain elsewhere (inference; the core has the text).
- Fact edits re-embed and re-consolidate asynchronously. Observations can't be edited.
- `invalidated` retains the fact. The 1.3.0 OpenAPI has no single-memory hard delete, so use one document per memory; document deletion removes its facts and observations.
- Mental models need a refresh. LLM traces are on by default for one day.

**2c. Audience and provenance.** Recall targets one bank; scores aren't comparable between queries, so merge by rank (inference). Results carry tags and `document_id`; observations list `source_fact_ids`. Proof comes only from returning ids, loading core rows, applying the core predicate and showing *core* text. Derived text can't pass that check, so leave it off at first. Later, allow it in private chats only when every source passes.

**2d. Who writes text.** Hindsight extracts by default and can yield several or no facts. `chunks` plus `enable_observations:false` is a documented no-LLM mode. Transcript retention (what the local coding plugin does) makes level effectively per document, so one private line taints all (inference). Retain only your sentence.

**2e. Per-agent versus `person-jeff`.** Compatible: one bank, agent tag. Agent isolation isn't confidentiality between people, but matters if agents use different models or tools. It costs duplicates and stale facts. Migrate `hermes-jeff` to the alone bank, tagged Jules, never bulk to rooms. Its extracted facts aren't core rows: keep them as a separate archive or import individually. Transfer and retagging are document-level.

**3. Levels.**
- 1 and 2 are cheap. Level 2 is today's behaviour, so existing rows must stay level 2.
- Level 3 carries nearly all the risk. Naively, [`UsableFor`] rejects it in rooms. Bypass that and the private-read mark narrows replies and refuses room memory and skill saves, persisting through history and summaries (traced, not run).
- "Only when I'm speaking" limits first use; afterwards it's room history anyone's turn can use. It's relevance, not privacy.
- Simpler alternative: no level 3, just "copy to this room". It needs no exception, but copies outlive forgetting. I'd keep level 3: one revocable record.

**4. Likeliest failure (inference).** A sensitive memory is marked rooms-OK by the classifier, injection or hasty label, then volunteered and persists. "Make private" can't unsay it. Invert your LATER chip: save narrow, offer "OK in shared rooms". §4 also says promotion is explicit or offered, and classification errs narrow. Agents may suggest; only people widen.

## Recommended shape

- **Fields:** existing `Memory`, plus `ForAgent` (null = all mine) and `InRooms` (default false). New: `ForAgent=current`. Existing: null/false. Keep `Agent` as provenance.
- **Filter:** one predicate in `MemoryStore` for prompt, search, duplicates and forget.
  - Private chat: owner, and agent matches.
  - Room: room's own, or `InRooms` + agent matches + person is a member + `Initiators.BySpeaker` + not a listening turn.
  - An admitted memory gets `Visibility.Of(Room)` plus its tags; tag rules still win. Compute private-read from that, not `m.Scope`.
- **Writes:** widening only in Settings or on a card; refuse rule-tagged memories. Room turns can't change personal memories.
- **Provider later:** `Put(id,text,partition,tag)`, `Remove(id)`, `Search(query,partitions,tags)→ids`, via outbox. Core deletion hides a hit immediately. This amends §7's provider contract.

## Not verified

Owner's Hindsight version; its behaviour (nothing run); derived-result `document_id`; backup erasure; whether agent ids can be reused; Letta sharing; mem0 graph cleanup; self-hosted Graphiti deletion.

## Sources

Hindsight 1.3.0: [docs](https://hindsight.vectorize.io/llms-full.txt), [OpenAPI](https://hindsight.vectorize.io/openapi.json), [source @00c9d19](https://github.com/vectorize-io/hindsight/tree/00c9d19e2d9386a54d84a9a12b9fc385df7009e1) (`link_expansion.py:281-287`, `consolidator.py:3767`). [mem0 scope](https://docs.mem0.ai/platform/features/entity-scoped-memory.md), [update](https://docs.mem0.ai/core-concepts/memory-operations/update.md); [Zep](https://help.getzep.com/deleting-data-from-the-graph.mdx); [Graphiti](https://help.getzep.com/graphiti/core-concepts/graph-namespacing.mdx); [Letta](https://docs.letta.com/guides/core-concepts/memory/archival-memory/); [Anthropic](https://platform.claude.com/docs/en/agents-and-tools/tool-use/memory-tool).

Under `/home/jeff/source/porchlight-wt/agents-page/`: `src/Meshstead.Core/Memories/MemoryStore.cs:42,55,112-117`; `src/Meshstead.Core/Visibility/VisibilityPolicy.cs:52`; `src/Meshstead.Core/Visibility/TurnOutputs.cs:29`; `src/Meshstead.Agent/Turns/DecideNextHandler.cs:228,693-700`; `src/Meshstead.Core/Skills/SkillReach.cs:137`; `README.md:695-704`; spec `:165-180,312-333`. `/home/jeff/.claude/skills/hindsight-coding-agent/SKILL.md:26`.