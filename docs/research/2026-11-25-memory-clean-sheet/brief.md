# Brief: memory for a trustworthy agent among many people

You and another model answer this independently. Be ambitious and honest: the owner believes "there's a design waiting to be groundbreaking". If there is not, say so. Reason from the use case. Mark fact (file:line, URL) versus inference. Say what would falsify your design.

## The owner (Jeff), verbatim, 2026-11-25
- "I want the agent to feel like a person. A trustworthy person. I talk to Andy at work, mostly about work stuff. Sometimes I complain about my life or even 'gossip' about co-workers (this is all hypothetical btw). I would expect that the agent would have all the general work knowledge but understand some things shouldn't be said...publicly. Now, things said in a shared space? Fair game. Just like talking in a populated room in real life."
- He agreed: room talk is fair game with people who were in that room (there, or in their own chats with that agent); others get only its general knowledge. Agents never cite the private source. Unsure = confidence. Sorting is tried silently first, before anything crosses.
- "The knowledge graph and meaning-based search.. some of that is what makes Hindsight help an agent seem... alive."
- "In that scenario each 'audience' becomes a separate bank? So we'd potentially have fragmented knowledge on general things."
- "Manual clicking through and sharing memories" is "a real flaw". Thousands of memories. Existing Hermes memories need not be imported.
- "I don't want to own two products", then: "If the nature of this multi user multi agent harness requires we have our own memory system, I can accept that. It is a unique use case", and "If hindsight is simply the wrong shape for this, tell me. If a custom memory is needed because of the multi-user aspect, let's own it. Don't implement hindsight because I like it today." "Don't take writing an 'extension' of hindsight off the table ... or any other memory provider worth looking at."
- "Multiple memory adapters/providers, keeping the security/sensitivity classification": wanted, if feasible.
- A per-chat off-the-record switch. The notebook replaces MEMORY.md and USER.md, "except it's more userS.md. WHo's here and basic facts about them", and "probably needs to be more anyway".
- Agents' memories are separate by default. He dislikes over-engineering and ceremony.

## The product
Meshstead: self-hosted, open-source-to-be, multi-person chat with several agents; private chats, shared rooms, jobs, listening turns, tags with rules hiding content; Postgres with pgvector in one compose stack; .NET (Wolverine, Marten), Vue. Few people, years of memory. Code (read-only): /home/jeff/source/porchlight-wt/memory-architecture. Look at src/Meshstead.Core/Visibility, src/Meshstead.Core/Memories, src/Meshstead.Agent/Skills (a background review pass), src/Meshstead.Agent/Turns, and docs/superpowers/specs/2026-11-25-agent-memory-design.md (the current draft: one bank per wall; NOT settled). Prior research: docs/research/2026-11-25-memory-*.md there, and earlier-research.md beside this file. All of it may be wrong.

## Evidence from a test on the owner's Hindsight 0.10.3 (throwaway banks, invented facts, small)
- Isolation between banks held. A deleted message's facts went at once; a conclusion merged from 3 messages was rewritten from the remaining 2 after one was deleted (the deleted detail gone, entities too).
- Deleting a message while it is still being stored answers 404 and the text then appears; a cancelled queued one once appeared, once did not. Deleting again after the send finishes removes it. Server traces (llm_trace, on) keep deleted text until the bank is deleted (then not readable by the API).
- Storing one message: about 3 s; about 3,300 tokens in all per message including conclusions. Recall 0.4 s in a tiny bank, 1.0 s at 137 entries; 10 at once 2.4 s median.
- Recall relevance, 8 facts among 40 to 80 fillers, paraphrased questions: right fact in the top 7 of 44 for all eight among raw facts, first for three; with conclusions preferred, two were missed because the fallback model had written those conclusions in Russian or Spanish (the main model's login had expired; half of all calls errored).
- No provider found models who was listening. Hindsight 1.1+ extensions can enforce tag scopes on reads; 1.3+ can drop or retag facts as stored. Honcho builds an agent's view from chosen sessions; single messages cannot be deleted; derived conclusions can outlive them. arXiv 2608.17148: admit a memory only if every listener was in its audience (79 synthetic cases). arXiv 2611.10439: split what is heard into reusable and protected streams with separate writers.

## Answer
1. The one idea: what is the right primitive for memory among many people, and why is it better than banks, tags or per-item labels? What exactly does it do about fragmentation, gossip, conclusions drawn from several sources, someone joining or leaving a room, off the record, forgetting, agents being separate, and being talked into leaking?
2. How does it feel alive: association, conclusions, knowing people over time, being reminded unprompted, without crossing a wall?
3. People cards (USERS.md) and the agent's own notes (MEMORY.md) in that design.
4. Sorting knowledge from confidences: who, when, how it fails, how trust is earned.
5. Own, extend or rent each part, with the smallest thing we must own, what it costs to keep, and how another engine could plug in.
6. The data model and the read and write paths concretely enough to build (tables, keys, the query a turn makes, what happens on delete), and what is genuinely new versus known (cite).
7. The smallest version worth shipping first, its size, and the one experiment that would prove or kill the idea.
8. The strongest case against it.

At most 1,800 words, plain language. Read only: change nothing, run no tests, post nothing, call no Hindsight server; public web reading is fine.
