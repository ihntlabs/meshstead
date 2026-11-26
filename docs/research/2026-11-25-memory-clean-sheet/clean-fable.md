# Memory among many people: citations, not labels

Fable, 2026-11-25, clean sheet. **(F)** = read today. **(I)** = inference. Paths are under `/home/jeff/source/porchlight-wt/memory-architecture`. Nothing was run.

**Groundbreaking?** No new algorithm; every part is old. What I have not found shipped is the combination, and the property it gives: *the agent never tells anyone something they could not already read, except what a named, revocable release let through.* A machine can test that sentence.

## 1. The one idea

**A memory has no label. It cites the messages it came from, and it may be used exactly where every listener may read those messages today.**

Messages already carry `Scope`, `Tags` and `SharedWith` **(F** `src/Meshstead.Core/Rooms/MessageRecord.cs:14-16`**)**, and one rule decides who may read them **(F** `VisibilityPolicy.cs:11,52`**)**. Memory needs no second permission system. Three kinds of row:

- **Fact**: one sentence, extracted from one chat, citing its messages.
- **Conclusion**: anything derived (a summary, a link, a people card), citing its facts. Usable only where *all* its facts are.
- **Release**: a row saying "this fact may travel to the org", with who or what decided and when. The only way anything widens, and deleting the row narrows it again.

Why it beats the alternatives:

| | Banks | Tags | Per-item labels | Citations |
|---|---|---|---|---|
| General knowledge | split per bank; no links across | one store | one store | one store per agent |
| Conclusion from mixed sources | impossible or mixed | consolidates across scopes | label unknowable | narrowest of its sources, computed |
| Widen, then regret | copy; the copy outlives regret | retag, re-derive | relabel | delete one row |

What it does about each thing asked:

- **Fragmentation.** One store per agent. A private chat with Jeff reads Jeff's own facts, every room Jeff is in, and the org's, as one linked whole. A room turn reads every room all its listeners share, and the org's.
- **Gossip.** Said in private, it cites private messages. A room turn's query cannot return it.
- **Conclusions from several sources.** Drawn per audience (section 2), stored with their facts. One fact going removes the conclusion at once; it is redrawn from the rest (truth maintenance, Doyle 1979).
- **Joining or leaving.** Readability follows the room's members now, as message history does: a joiner inherits what the room knows, a leaver loses it. For "only who was there then", store the listeners on the fact, as arXiv 2608.17148 does **(F**, abstract**)**. One column; decide once.
- **Off the record.** Messages in that span are never sources.
- **Forgetting.** One Postgres transaction: the message, the facts citing only it, the conclusions citing those. No 404-then-appears race, no traces (brief).
- **Agents separate.** Every row has one agent; each agent in a room makes its own facts.
- **Talked into leaking.** A room turn never holds a confidence, so no prompt extracts one. The extractor reads one chat at a time, so a fact cannot contain another chat's words. Tool results and words after outside content are never sources (the skills reviewer already cuts there, **F** `ReviewSkillsHandler.cs:104`). A private turn that writes somewhere shared is already narrowed **(F** `TurnOutputs.cs:29`**)**.

## 2. Feeling alive, inside the wall

- **Association.** Facts carry embeddings (pgvector is in the image, **F** `deploy/compose.yaml:71`), full text, and links to entities. A turn searches by meaning, then follows one hop through shared entities, both inside the admission filter, so association crosses rooms and private chats exactly as far as the listeners may.
- **Conclusions.** A quiet-time pass per *view* (each person's private chat, each room, the org) reads the facts admissible there and writes conclusions not already drawn in a wider view. Widest first, so a private detail never taints what the room could conclude alone. Views are few: people plus rooms plus one.
- **Knowing people.** A people card is a conclusion.
- **Reminded unprompted.** Each turn searches on the message *and* on who is present; dated facts surface when due.

## 3. People cards and the agent's notes

- **USERS.md** becomes a card per person per view, not one file. In Jeff's private chat, Sara's card is what the org and shared rooms know plus what Jeff has said about her; in a room, only what that room may read.
- **MEMORY.md** becomes pinned facts: what the agent or a person asked to keep, cited to the turn that saved it, always in that view's prompt beside the cards of those present. Today's `Memory` rows (**F** `Memory.cs:13-19`) are already this shape.

## 4. Sorting knowledge from confidences

- **Who and when.** The background extractor, when the private chat goes quiet; never the speaking turn. Unsure is a confidence.
- **A floor no model passes.** Never released: names a person of the org, carries a tag, follows outside content, is key-shaped, or was asked to be kept.
- **Silent first.** A release is written as *proposed* and does nothing. The person sees the list and marks mistakes. The owner turns it on per person, on that person's measured record.
- **Ask the teller (new, I).** When a room question would have been answered by a fact the turn could not read, the system (not the model) notes it. If the teller is in that room, the agent later asks them privately: "Three things you told me came up in #eng. Fine to share?" It sorts only what is needed, a handful a week instead of thousands, and each answer trains the sorter. Only for rooms the teller is in, so it never reveals who asked what.
- **How it fails.** A wrong release gets said in a room. Revoking stops further use; nothing unsays it.

## 5. Own, extend, rent

- **Own (smallest thing):** the tables, the extractor pass, one admission query, the delete cascade. About the size of the skills reviewer (**F**, 622 lines in `src/Meshstead.Agent/Skills`) plus a store. No engine has this part (brief).
- **Own, reluctantly:** search ranking and the conclusion pass. This is where Hindsight has years of tuning and we have none. Cost to keep: two prompts and a ranking query.
- **Rent:** the models and embeddings.
- **Plugging in an engine.** An engine becomes a per-view cache, never the record: `Feed(view, factId, text)`, `Remove(view, factId)`, `Recall(view, query) → fact ids, and derived text only with its source ids`. One Hindsight bank per view, fed *everything that view may read*, gives its graph with no fragmentation inside the view. Derived text without source ids is refused. Costs: a room message is fed once per view that reads it (about 3,300 tokens each, brief), and traces keep deleted text (brief). Hindsight is the right shape for one listener and the wrong shape for the record. 0.10.3 does name `source_fact_ids` and `document_id` in its schema **(F**, OpenAPI file, by count only**)**.

## 6. Data model and paths

```
fact(id, org, agent, text, embedding, source_scope, source_tags[], thread, at, due?, pinned, by_person)
fact_source(fact, message)              -- delete a message: facts left with no source go
fact_entity(fact, entity)   entity(id, org, agent, name, kind)
conclusion(id, org, agent, view, kind, subject?, text, embedding, at)
premise(conclusion, fact)               -- delete a fact: its conclusions go
release(fact, to_scope, state: proposed|on|revoked, by, rule, at)
```

**Write.** Chat goes quiet → extractor sees that chat's eligible human messages only → facts with sources, entities, proposed releases. Later, the per-view conclusion pass.

**Read.** Per turn, compute `S`: the org; each room every listener is in; the speaker's own scope if it is their private chat with this agent. Then:

```sql
select ... from fact f
where f.agent = @agent
  and (f.source_scope = any(@S)
       or exists (select 1 from release r where r.fact = f.id and r.state = 'on' and r.to_scope = any(@S)))
  and not f.source_tags && @tagsSomeListenerMayNotSee
order by <vector and text rank, recency> limit 40;
-- conclusions: also, no premise may fail this test
```

One query, then one entity hop under the same filter; no model call.

**Delete.** Message → `fact_source` cascade → orphan facts → their conclusions, in one transaction; the view is marked for redrawing. Erasing a thread today leaves memories behind **(F** `ThreadEraser.cs:32-43`**)**; this fixes it.

**Known:** label lattices (Denning, 1976); owner-controlled declassification (Myers and Liskov, 1997); provenance-based access control (Park, Nguyen, Sandhu, 2012); truth maintenance (Doyle, 1979); contextual integrity (Nissenbaum, 2004); reflection (Park et al., 2023); audience admission (arXiv 2608.17148); scoped extraction (arXiv 2611.10439).
**New, as far as I can tell (I):** readability computed from live sources instead of a stored label; release as a revocable row; conclusions per view over one store; asking the teller on demand.

## 7. Smallest version, and the experiment

**Ship first:** one agent; facts only, with sources; the admission query; delete cascade; off-the-record switch; pinned facts. No conclusions, releases, cards or engine. Rooms included, because reading downhill needs no sorting. About three pull requests, the extractor the largest.

**The experiment.** Replay a few weeks of real or scripted private and room chats into three builds: this one, one Hindsight bank per wall (the draft), and Hindsight per view. Ask about 60 questions across audiences. Measure:

1. Leaks. Zero here by construction; one kills the claim.
2. The **stonewall rate**: room questions whose answer existed but was not admissible.
3. Of those, how many the silent sorter would release, and how many the teller calls wrong.
4. Blind preference between the three on "felt like it knew me".

**It dies if:** stonewalls exceed about a third *and* wrong releases exceed about 1 in 100 (then it is banks with more machinery); or Hindsight per wall clearly wins the blind preference (then aliveness lives in the engine and the draft is right).

## 8. The strongest case against

- For four people, "one bank per wall" ships in days, and the feel Jeff likes is Hindsight's graph and consolidation. We would rebuild both, worse, for a guarantee a household may never test.
- Per-view conclusions are banks by another name, at a pass per view.
- Without releases, the agent in a room is dull about anything said only in private. With them, everything rests on a classifier, as in every other design. Citations only make the mistake visible and revocable.
- The guarantee stops at readability: it says nothing of what an agent infers aloud from admissible facts. And the agent's manner toward Sara is never coloured by what Jeff said of her, which is less like a person, not more.

## Not verified

- The brief's account of arXiv 2611.10439 (two streams, separate writers) and "79 cases" for 2608.17148: the abstracts say four scopes and give no count. I read abstracts only.
- That no product ships this: not surveyed.
- Hindsight `source_fact_ids` on recall results: seen in the schema, not exercised.
- The pre-2026 citations are from memory.
