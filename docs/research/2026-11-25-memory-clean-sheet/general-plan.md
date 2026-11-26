# General plan: memory for a trustworthy agent among many people

## The product
Self-hosted multi-person chat with several AI agents. People have private chats with an agent, shared rooms with several people and agents, scheduled jobs (an agent acting for one person), and "listening" turns (an agent in a room reads along and may stay silent). Messages carry a scope (person, room, org), tags with rules hiding tagged content from some people, and optional shares. One visibility rule decides who may read a message; a record is usable in an agent's turn only if EVERYONE listening may read it. Room visibility is present membership: someone who joins reads the whole history, someone who leaves loses it. A turn's audience is every member of the room, not just who typed. Postgres with pgvector in one compose stack; .NET; Vue. Few people per install, years of memory. Built largely by AI coding agents under review, so judge size by risk and surface touched, not human typing time.

Memory today: hand-saved notes, up to 300 per person, newest 30 in the prompt, word search. Agents do not share private notes unless asked to. A reply that used private material is marked and its visibility narrowed.

## What the owner wants (own words)
- "I want the agent to feel like a person. A trustworthy person. I talk to Andy at work, mostly about work stuff. Sometimes I complain about my life or even 'gossip' about co-workers (this is all hypothetical btw). I would expect that the agent would have all the general work knowledge but understand some things shouldn't be said...publicly. Now, things said in a shared space? Fair game. Just like talking in a populated room in real life."
- Agreed since: room talk is fair game with people who were in that room; others get only general knowledge. Never cite the private source. Unsure = confidence. Sorting knowledge from confidences is tried silently before anything crosses.
- Clicking through memories one by one to share them is "a real flaw"; there will be thousands.
- "The knowledge graph and meaning-based search.. some of that is what makes Hindsight help an agent seem... alive."
- "I don't want to own two products" but "If the nature of this multi user multi agent harness requires we have our own memory system, I can accept that." "If hindsight is simply the wrong shape for this, tell me."
- A per-chat off-the-record switch. A short notebook replacing MEMORY.md and USER.md, "except it's more userS.md. WHo's here and basic facts about them".
- Dislikes over-engineering and ceremony.

## The proposal
**Primitive.** One memory store per agent. A memory has no label of its own: it cites the messages it came from, and may be used only where everyone who could hear the answer may read all of those messages. A conclusion needs all of its evidence. The only widening is a revocable release by the person who said it. Promise to be tested: *the agent never tells anyone something they could not already read, except what a person chose to release.*

**Own:** facts with sources, the admission rule, forgetting (with tombstones so a fact cannot be relearned from retained chat or committed late), off the record, search by meaning and words in Postgres.
**Not now:** stored background conclusions (the agent connects the dots at reply time, from admitted facts only), people cards, provider adapters, automatic release from private chats, claim deduplication (one row per telling, never merged).
**Hindsight:** the benchmark; later perhaps a search index fed only what a view may read, never the record.

**Release 1:** one agent, private chats only. A quiet background pass extracts short self-contained statements from that person's own messages (never replies, tool results, files, or anything after outside content or tagged), with source links. Meaning and word search before a reply. Show where each memory came from. Forget. Off the record. Pinned notes.
**Release 2:** shared rooms. The same rule must reach history, summaries, streamed and stored replies, tool reads and destinations, jobs, erasure.
**Later:** releases and silent sorting; people cards; a background conclusion pass if the replay shows the gap.

**Permanent automated check:** change only a hidden source; nothing an audience without access gets (ranking, prompt, reply, refusal, notice, tool effect) may change.
**Kill test:** replay the same multi-person timeline through this, plain chat search, and one Hindsight bank per audience; blind-score useful recall, "felt like it knew me", and correction burden. If ours does not clearly beat chat search, stop. If banks match it with less work, use banks.

## Evidence from a small test of Hindsight 0.10.3 (throwaway data)
- Isolation between banks held. Deleting a message removed its facts; a merged conclusion was rewritten from what remained.
- Deleting while a message is still being stored answers 404 and the text then appears; deleting again later removes it. Server traces keep deleted text until the bank is deleted.
- About 3 s and 3,300 tokens per stored message including conclusions. Recall 0.4 to 1.0 s; 2.4 s median at 10 at once.
- 8 facts among 40 to 80 fillers: right fact in the top 7 for all eight, first for three (raw facts). Its main model login had expired, so half its calls used a fallback; with conclusions preferred two were missed for that reason.
- It has no notion of who was listening. Later versions have extensions that can enforce tag scopes.

## Where the two earlier reviewers (different AI labs) disagree
1. **First release.** A: private chats plus one room. B: private chats only, rooms after.
2. **"People who were in that room."** A: whoever may read it now, because memory must follow the message rule or the agent contradicts what is on screen. B: those there when it was said and still there, closer to the owner's words, which would mean changing room history, summaries and replies too.
3. **Asking the teller.** A: when something a room asked about was known only from a private chat, privately ask the teller whether it is fine to share. B: that question itself leaks what the room discussed; drop it.
4. **Conclusions.** A: a background pass per audience may be what makes it feel alive. B: at reply time only.
Current leaning: B, A, B, B-first.
