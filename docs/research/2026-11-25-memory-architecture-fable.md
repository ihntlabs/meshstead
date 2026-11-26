# Meshstead memory: how to build it for the use case

Fable, 2026-11-25. For Jeff; Codex reviews this next. **(F)** = read today in code, a spec file or a public page. **(I)** = my inference. Code paths are under `/home/jeff/source/porchlight-wt/deploy-26`. Nothing was run.

## 1. Verdict

Keep Postgres as the only record of what is remembered. Let a background pass write memories so nobody saves by hand. Make "sensitivity" the memory's existing **scope** (`person:`, `room:`, `org:`), enforced by the one read rule, never by a model at read time. A model may suggest a scope when a memory is saved; whether it may *apply* the wider one unasked is Jeff's decision and the riskiest part. External providers fit only as a search index over the core's rows. Their extracted facts and summaries stay out, except later inside a partition where everything has the same visibility.

## 2. What the use case demands

- A few people, years of memories. Jeff's Hermes bank holds 18,521 entries from 2,235 documents, written with no clicking: Hermes retains every turn and recalls before every turn by default **(F** `hermes/hindsight_plugin.py:685-699`**)**.
- Today's build is a small notebook: 300 a person, the newest 30 in the prompt, search by literal words, and every memory of the scope loaded to filter in process **(F** `MemoryStore.cs:34,36,78,116-118`**)**. It replaces MEMORY.md, not Hindsight.
- People in one install do not all see the same things, and a private thing said in a room cannot be unsaid.
- One compose stack. Postgres with pgvector is in the image **(F** `deploy/compose.yaml:71`**)**; no embedding code exists and the only model client is OpenAI-compatible **(F**, grep**)**.

Assumptions: (a) people will not curate; (b) one bad leak in a family costs more than many missed recalls; (c) at this size Postgres search is good enough; (d) open-source adopters are less trusting than Jeff's family.

## 3. Three architectures

| | A. Notebook, grown | B. Provider owns memory | C. Core owns, provider indexes |
|---|---|---|---|
| What it is | Today's tools, bigger caps, better search | Spec §7 and Hermes: retain turns to one bank per scope, recall each turn | Core extracts and stores rows; search is built in; a provider may index rows by id |
| Saving by hand | Agent must choose to save | None | None (background pass) |
| Boundary | Core rule | Bank chosen at retain; fixed after | Core rule on every row, applied after retrieval |
| Per-fact label and correction | Yes | No: facts live in the provider | Yes |
| Recall quality | Weak | Best (graph, time, consolidation) | Good at this size (I) |
| Forget, edit, backup | Exact, one dump | Provider-specific, two systems | Exact, one dump; index is rebuildable |
| No extra service | Yes | Needs a second, different built-in path | Yes |
| New code | Small | Small in core, plus a built-in provider anyway | An extractor (the skills reviewer's shape) |

**Recommend C.** A does not meet the use case: Hermes shows a curated notebook alone is too thin. B fails three requirements at once: a label that a person can correct per fact, one behaviour for people with and without an extra service, and tag rules inside a provider's own consolidation.

## 4. Kinds of memory (Q1)

1. **Facts**, the main kind: one sentence each, written by a background pass after a chat goes quiet and by `memory_save` when a person says "remember". Thousands a person.
2. **A profile card**: about 1,500 characters per person and agent, rebuilt by the same pass from facts of one visibility only. Fixed for a thread, as Hermes freezes its files **(F** `hermes/memory_tool.py:11-14`**)**.
3. **Past chats, searchable**: a tool over messages the audience may already read. The chat store already carries visibility and deletion, so this adds no new boundary (I).

A person saves nothing by hand. They correct: "forget that", "keep that private", or a chip.

## 5. Where the boundary lives (Q2)

- **In the row's scope and tags, checked by the core after any retrieval.** Of three mitigations tested in MemLeak, only hard ownership gating after retrieval restored the clean baseline **(F**, NeurIPS 2026 PALM workshop poster, abstract only**)**. GateMem found no method strong on utility, access control and forgetting together, and that mem0, A-MEM and ReMem did not beat simpler baselines **(F**, arXiv 2606.18829**)**.
- **A provider cannot widen** because it returns ids only. The core loads its own rows, applies `VisibilityPolicy.UsableFor` (`VisibilityPolicy.cs:52`) and shows its own text.
- **Derived text cannot cross** because none is accepted. Every provider's derived layer mixes sources: Honcho's derived conclusions outlive their sessions and single messages cannot be deleted; Zep does not regenerate shared node summaries when an episode is deleted **(F**, their deletion pages**)**. Hindsight's own post offers a "mission" telling a shared scope to leave out names **(F**, blog 2026-09-30**)**: an instruction to a model, not a boundary.
- **When a provider may own derived text:** only inside a partition whose rows all have one visibility (one person and agent, private; one room; the household), used only in turns where that whole partition is usable, holding no tagged row, and only if deleting a row provably removes what was derived from it.

| Choice | Relevance | Deletion | Backup | Editing |
|---|---|---|---|---|
| Postgres record, index only | Good; no consolidation | Exact | One dump | In Settings |
| Provider-derived, per partition | Better in private chats | As good as the provider's cascade | Two systems | Provider's rules |
| Provider owns everything | Best | Unprovable in general | Two systems | Provider's rules |

## 6. Classification without clicking (Q3)

**The label is the scope.** `person:` is private; `org:` means anyone in this household may know. A room turn already treats `org:` as not private **(F** `TurnOutputs.cs:19-20`**)**, so "non-confidential" needs no new exception. `VisibilityPreset` exists on the organization and is used nowhere **(F** `Organization.cs:3,10`, `Setup.cs:45`**)**: it can pick the mode.

- **Who and when:** at save, a small separate model call that sees only the sentence and who said it. Never at recall or before a reply is posted: that puts a judgment call on every reply, invisibly, and PiSAs found results "bottlenecked by incorrect LLM judgment calls" even with privacy prompts **(F**, arXiv 2607.05318**)**.
- **Granularity:** one sentence. **Unsure:** private.
- **A floor no model can pass:** stays private if the saving turn carried tags, read outside content (the card exists, `MemoryToolset.cs:32`), names another person of the organization, or matches a secret shape (`SecretForms`). Rule in one line: *the model may share only what a person says about themselves.*
- **Correction:** a chip in the chat, `Saved: x · household · make private · forget`, and the Settings page. No model widens later.
- **The failure:** a mislabelled sentence is said in a room. "Make private" stops later use only. The floor, the narrow default and the preset reduce it; nothing removes it.
- **Evidence:** AIM reports 96.0% visibility accuracy, on its authors' synthetic two-label benchmark, with no error direction I could find **(F**, arXiv 2609.12320**)**. At 5,000 facts 4% is 200 wrong labels. Not good enough to trust unmeasured (I).

| Case | Rule |
|---|---|
| Tags | A memory keeps its turn's tags (today). Tagged: never household, never sent to a provider. |
| Listening turns | Read room and household memories; never save. The room's background pass covers them. |
| Agents' own words | Never a source. A fact must cite a person's message, as the skills reviewer cites (`SkillReviewPrompt.cs`). |
| Injection | Tool results are never a source; chats that read outside content are cut as the skills reviewer cuts them (`ReviewSkillsHandler.cs`, `OutsideFrom`). |
| Secrets | Scrubbed and refused. |
| About someone else | Belongs to whoever said it; the subject cannot read it; widens only by that person's tap. |
| Children with no login | The same: a parent's words are the parent's. |

Cost of the floor: "Emma has practice on Tuesdays", said privately, reaches the family room only after one tap or by being said there.

## 7. Provider interface (Q4)

```
UpsertAsync(partition, id, text, at)
DeleteAsync(partition, id)
DeletePartitionAsync(partition)
SearchAsync(partitions, query, limit) -> ids
```

| Provider | Fits as index | Why |
|---|---|---|
| Built-in Postgres | Yes | Full-text now; pgvector when an embedding model is set |
| Hindsight 0.10.3 | Yes | Bank per partition, `document_id` = id, `verbatim`/`chunks` mode, observations off, document delete cascades, results carry `document_id` (F, OpenAPI file). Use banks: recall without `tags` returns everything (F). |
| mem0 (self-hosted) | Probably | Scoped by user id, delete by id; raw storage not re-checked today |
| Supermemory local | Partly | Namespaces and delete by own id, but closed source, 10,000 documents, one key (F) |
| Graphiti/Zep, Honcho | No | They are the derived layer; deletion leaves derived text (F) |
| Letta | No | An agent runtime, not a memory service (F, its docs index) |

**Admission:** a check a person runs against their own instance, with canary strings: no hit across partitions, including with filters omitted; ids round-trip; a deleted id is gone; a deleted partition is gone; upsert twice is one row; the adapter states where text is kept, traces included (Hindsight has `llm_trace` and `store_document_text` flags, F).

**Worth it?** As an index, cheap and of little value at this size. As owner of memory, not worth it. What people want from Hindsight is its derived layer, which is admissible only under section 5's condition. Design the seam; build one adapter only when measured recall demands it.

## 8. Scale and cost (Q5)

- **Per reply:** one Postgres query; one embedding call if vectors are on; no extra model call. The memory block already sits after the history and before the tail **(F** `PromptBuilder.cs:186`**)**, so the cached prefix survives; pin it once a turn so steps stay identical.
- **Per save:** one small call. **Background:** at most one review a chat, agent and day, the skills limits **(F** `SkillLimits.cs:22-27`**)**.
- **Storage:** 20,000 facts a person is about 10 MB of text and 30 to 120 MB of vectors (I).
- **Provider down:** writes wait in the outbox, search falls back to Postgres under a short deadline, no reply waits.

## 9. Forgetting (Q6)

| Event | What goes |
|---|---|
| A memory | The row; the index entry by outbox; the card is rebuilt. Replies that quoted it stay (documented today). |
| A chat | Today nothing (`ThreadEraser.cs` leaves memories). Proposed: facts whose only source was that chat go; hand-saved ones stay. Needs source ids, which `Memory.cs` lacks. |
| A room | Its memories (today, `DeleteRoomHandler.cs:78`) and its partition. |
| A person leaving | I found no person removal in the code. Proposed: their private and household memories and partitions go; what they said in rooms stays with the room. |
| Backups, provider traces, model provider logs | Hold deleted text until they rotate. Say so; it cannot be fixed in code. |

## 10. Separate agents, one person (Q7)

- **One agent is one person:** it reads everything its whole audience may see. In a private chat: that person's private memories, the household's, and those of rooms the person is in. In a room: the room's and the household's. This is spec §3; today's single scope a turn (`MemoryStore.cs:43`) is narrower. The downhill half needs no classifier.
- **Uphill** (private to room) is the household label of section 6.
- **Agents stay separate** for private and household memories; a room's belong to every agent in it (today).
- **Without clicking:** one setting a person: new memories are for this agent, or for all my agents. The per-memory switch stays as the exception.

## 11. Today's build and the path (Q8)

Stays: the document, the store as the one read path, the three tools, the untrusted wrapper, the outside-content card, per-agent ownership, the Settings page. Changes: caps, search in SQL, what a turn reads, `org:` scope, source ids. Goes: nothing; ticking per memory becomes rare.

| # | Step | Size |
|---|---|---|
| 1 | **First.** Scale the store: thousands a scope, ranked full-text search in SQL, the prompt holds what matches the message, a turn reads downhill | S–M |
| 2 | Label and chip: `org:` scope, classifier, floor, preset, per-person agent default | M |
| 3 | Memory reviewer: the skills reviewer's shape; add, update, remove; source ids; "learned lately" in Settings | M–L |
| 4 | Profile card | S–M |
| 5 | Chat search tool | M |
| 6 | Index seam, Hindsight adapter, the admission check | M |
| 7 | Derived text in one-visibility partitions | L, maybe never |

**Riskiest assumption:** a model can label "fine for the household" with few enough wrong ones to apply it unasked. **Spike** (no product code): about 300 real private statements of Jeff's, extracted and labelled by the model he would use and by a cheap one; Jeff labels blind. Measure wrongly-household labels, the share labelled household, and how many extracted facts he would keep. Above about 1 wrong in 100, or any about health, money, work or another person: ship "offer" only. Under 70% worth keeping: step 3 waits, and steps 1 and 5 carry memory.

## 12. Feasibility (Q9)

| Part | Verdict |
|---|---|
| Thousands of memories in Postgres | Easy |
| A boundary no provider can widen | Easy (it is the scope) |
| Saving without clicking | Doable |
| Label offered with one tap | Doable |
| Label applied unasked | Hard, unproven |
| One person across chats and rooms | Doable; about others needs a tap |
| Providers as an index | Easy, low value |
| Providers owning memory, labels kept | Not worth it |
| Provider-derived text, partitioned | Hard; Hindsight only |
| Forgetting in the core | Easy |
| Forgetting in providers | Doable with the check |
| Forgetting in backups | Not possible |
| Classifying at recall or at posting | Not worth it |

## 13. The strongest case against

Jeff runs Hindsight and it works at 18,521 entries. Design C rebuilds its extraction, worse, to protect a label his "no secrets" family may hardly need. One bank per person and agent, plus room banks, as Hermes does, is far less code and recalls better; private stays private, with no classifier and no leak. Two answers: adopters without Hindsight then get a different product, and "one person" stays broken, because a private fact can never be relabelled when the provider holds it. If Jeff values recall above both, B is the honest choice.

A second: any unasked widening is wrong, because one teenager's confidence repeated in the family room ends trust. That argues for "offer" as the only mode, which this design supports.

## 14. Only Jeff can decide

1. Private to household: never, offered with one tap, or applied when clearly about oneself. Per install (the preset)?
2. May the background pass label household, or only a save the person sees?
3. Does deleting a chat forget what was learned only there?
4. What stays when a person leaves.
5. Is Hindsight's derived layer worth step 7, or is an index enough?

## 15. What would change my mind

- The spike shows too many wrong labels: no unasked widening.
- Full-text search misses paraphrases and the model provider has no embeddings: the index adapter, or a bundled embedding model, moves up.
- Meshstead is only for households with full trust: B becomes reasonable.
- Hindsight proves delete cascades through observations and mental models: step 7 moves up.

## 16. Not verified

- Hindsight's numbering: the docs site says 1.3, the 2026-09-30 post says 0.10.2, the file says 0.10.3. I relied on the file. Its document delete names memory units and links, not observations or mental models.
- The "bank-strategy-agent-memory" post: not found at the address tried.
- mem0's raw storage and filters; Supermemory's search results; Letta's present memory API.
- MemLeak: abstract only; a different NeurIPS 2026 paper has the same name.
- AIM's error direction. PiSAs and GateMem figures are from their text, not reproduced.
- Latency and storage figures are estimates. Whether person removal exists (grep only).
- The earlier research's Hindsight source lines (`link_expansion.py`, `consolidator.py`).

## Sources

arXiv [2607.05318](https://arxiv.org/abs/2607.05318), [2606.18829](https://arxiv.org/abs/2606.18829), [2609.12320](https://arxiv.org/abs/2609.12320); [MemLeak](https://neurips.cc/virtual/2026/169601); [Hindsight per-scope post](https://hindsight.vectorize.io/blog/2026/09/30/per-scope-consolidation-strategies); [Honcho deleting data](https://honcho.dev/docs/v3/documentation/features/advanced/deleting-data.md) and [scopes](https://honcho.dev/docs/v3/documentation/features/advanced/scopes.md); [Zep deleting data](https://help.getzep.com/deleting-data-from-the-graph.mdx); [Graphiti namespacing](https://help.getzep.com/graphiti/core-concepts/graph-namespacing.mdx); [Supermemory local vs. enterprise](https://supermemory.ai/docs/self-hosting/local-vs-enterprise.md) and [document operations](https://supermemory.ai/docs/ingestion/document-operations.md); [mem0 index](https://docs.mem0.ai/llms.txt); [Letta index](https://docs.letta.com/llms.txt). Local: `hindsight-openapi-0.10.3.json`, `hermes/`, `earlier-research.md`.
