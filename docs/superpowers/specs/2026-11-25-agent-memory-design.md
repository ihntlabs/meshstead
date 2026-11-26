# Agent memory: a trustworthy person

Owner's decision, 2026-11-25 (evening): own it. Amended 2026-11-26 (owner): learning also runs after an hour in a busy chat; notes only when asked; one memory page; a person's basic facts follow them into their rooms. Replaces section 7 of `2026-11-09-porchlight-design.md` where they differ, and this file's earlier "bank per wall" draft. Reasoning and reviews: `docs/research/2026-11-25-memory-clean-sheet/` (Fable, Codex and Gemini, independently; a test of Hindsight 0.10.3).

## The owner's words

"I want the agent to feel like a person. A trustworthy person. I talk to Andy at work, mostly about work stuff. Sometimes I complain about my life or even 'gossip' about co-workers (this is all hypothetical btw). I would expect that the agent would have all the general work knowledge but understand some things shouldn't be said...publicly. Now, things said in a shared space? Fair game. Just like talking in a populated room in real life."

Also: clicking through memories one by one is "a real flaw"; the graph and meaning-based search are what make an agent "seem... alive"; a per-chat off-the-record switch; a notebook "more userS.md. WHo's here and basic facts about them"; agents' memories separate by default; no import of existing memories; "If a custom memory is needed because of the multi-user aspect, let's own it."

## The one rule

**A memory has no label of its own. It cites the messages it came from, and a turn may use it only when everyone the turn speaks to may read every one of those messages now.** One exception, below under "Basic facts follow a person": a basic fact about a person, from that person's own words in their private chat, may be used wherever that person is among the listeners.

- "Read" is the existing message rule (`VisibilityPolicy`, read through `IConversationReader.ReadByIdsAsync`): the chat is open, every listener is in the message's room now, and every tag rule passes. Someone who joins a room can read its history, so its memories; someone who leaves loses both. Memory never disagrees with what is on the screen.
- The promise, and the permanent automated check: **change only a source a listener may not read, and nothing that listener's turn is given changes** (which memories, their order, the cards), unless the source is a basic fact's and its person is also listening.
- Consequences: a memory's ranking score depends only on itself and the query (no corpus statistics, nothing normalised across memories); a memory hidden from this audience never pushes a visible one out; a newer memory replaces an older one only for audiences that may read the newer one.

## What is kept

- **Learned memories** (new): one short sentence each, by one agent, from one chat, citing the people's messages it came from. One row per telling; two chats that say the same thing make two rows.
- **Notes** (today's `memory_save` notebook): beside them, the pinned MEMORY.md, always in the prompt. For an agent that learns from chats, an agent saves one only when someone asks it to remember something; everything else said is learned.
- **People cards** are not stored: a person's card is the learned memories that are about that person and come from that person's own words, as this audience may read them. So "what others said about them never goes on their card" holds by construction.

## Learning

- After a turn of an agent ends (not a job's), its chat is looked at again when it has been quiet for **10 minutes**, or once the oldest message it has not yet read is **an hour** old, whichever comes first (so a chat that never goes quiet still learns; never while a turn of it is still running): the agent's own provider and model read the people's new messages and write short facts. It runs once per chat and agent at a time, from where it last stopped.
- It is shown **people's messages only**, numbered, with their names, oldest first from where it last stopped: never an agent's reply, a tool result, a file, a job's message, a message said off the record, or (in this release) a tagged message or one shared with particular people. In a shared room, nothing after the chat first read outside content (as the skills reviewer cuts). Secrets are scrubbed first; text that still holds something key-shaped is left out. So every source of a learned memory is a plain message of its home room, and whether a listener may read it changes only when they join or leave the room or the chat is deleted.
- It writes facts that are worth knowing later (lasting facts, preferences, decisions, plans with dates), not small talk. Each cites the numbers it came from; a fact citing nothing shown is dropped. A fact whose every source is one person's message and which is about that person is marked as about them.
- It is also shown what it already learned **from this same chat** (up to 60, newest) and may say a new fact **replaces** one of them; a new fact that only repeats one is dropped. Never another chat's memories, so nothing can be copied across a wall. A replaced fact is kept, hidden where the new one may be read, and comes back if the new one goes. Across chats, the prompt shows dates and the reply model is told that newer wins.
- Before anything is kept, under the chat's lock (the one deleting the chat and forgetting take), every cited message is read again as the room's people (a private chat: its person) may now; a fact with a source gone, forgotten, or no longer readable is dropped. A chat deleted mid-run keeps nothing.
- On by default for every agent that has memory (`memory_search`); an admin can turn it off per agent ("Learns from chats"), as skill review is.

## Basic facts follow a person

- When it learns from a private chat, the learner also marks a fact **basic** when it is about the person who said it, comes only from that person's own messages, and is the kind of thing they would say to anyone: family and the people in their life, their work, where they live, likes and dislikes, plans they have stated. Never basic: anything about someone else, opinions of others, complaints, health, money, legal or intimate matters, or anything said as a secret.
- A basic fact may be used in any chat where its person is among the listeners (their rooms; never someone else's private chat), on their card and among recalled memories, still only by the agent that learned it, and only while every source still reads back for that person alone. It does not make the turn private.
- Settings shows such a fact as "Known in your rooms", with "Keep private" (and "Share in my rooms" on a fact of theirs that is not basic). Only its person sees or changes it. A fact learned in a room never follows anyone elsewhere.

## Recall

- At every step, as notes are read today. Which learned memories a turn may consider:
  - in a private chat with the agent: that person's own with this agent, and those of every shared room they are in now;
  - in a shared room: that room's, and those of every other shared room whose people include all of this room's people now, and when this room's only person is P, P's own (a reply here stays in this room's history for a later member who was not in the other room, as anything said here does; one built from P's own is narrowed to P);
  - always only this agent's.
- Then the exact rule above, per memory, on what will be shown.
- Ranked by meaning (when an embedding model is set), by words (Postgres full text, English), and by recency. The 12 best go in the prompt, at most 2,000 characters, with dates; plus a card of up to 5 lines for each person the turn speaks to, at most 1,200 characters in all.
- They enter the prompt inside the untrusted wrapper, after the notes: what people said, to use naturally; never where it was heard. A turn that used one from narrower than its room is marked as having read something private, as notes do.
- `memory_search` finds notes and learned memories, the same way; `memory_forget` forgets either.

## Meaning-based search

- An admin may set an embedding model: `Meshstead:Memory:Embeddings:Provider` (an OpenAI-compatible provider already listed, `/v1/embeddings`) and `:Model`. Each memory stores which model embedded it; recall compares only memories embedded by the current model. Without one, or when it fails or takes more than 3 seconds, recall uses words and recency.
- Changing the model later re-embeds in the background (a later plan); until then older memories are found by words.

## Off the record

- Per chat, by anyone who may post in it, from the chat's menu: "Go off the record" and "Back on the record". A banner says so to everyone in the chat. Messages posted meanwhile are stamped; the stamp never changes.
- A stamped message is never a source of a learned memory, and a skill review leaves out the people's stamped messages and every agent message and call from the first stamped message on (as after outside content). `memory_save` refuses while the chat is off the record, and the chat itself is stored and replied to as always.

## Forgetting

- Settings, Memory, is one list of what agents know that the caller may read: their own notes (marked Pinned; edit, share between agents, forget; a note records no chat, so it has no link) and learned facts (marked Learned; forget) from their private chats and from rooms they are in, newest first, 50 at a time, with a search box and filters by agent and by where it came from; each with its date and a link to the chat it came from. Anyone to whom a memory is usable may forget it.
- Forgetting deletes the memory and records each of its sources as never to be learned from again by that agent, so a run already reading them keeps nothing from them.
- Deleting a chat or a room keeps what agents learned from it, frozen to the people who could read it at that moment: usable only where every listener is one of them, never widened. "Also forget what agents learned here" deletes them instead, in the same transaction.
- Replies already given, and backups, are not changed. Nor is what a chat already holds: an earlier reply, a tool result or a summary that used a memory stays in that chat, as anything else read there does today. The rule governs what memory gives a turn, not what a chat remembers of itself; tracking that is a later decision.

## Memory reach

- An admin setting for the installation: **Where it was said** (default; everything above) or **Everyone here**: anything people tell an agent can be used by that agent in any chat with anyone in the installation, while its source still exists. Each agent's memory stays its own. Off the record, tags and secret scrubbing still hold.
- Ranking stays a per-memory score so that a later SQLite store can compute it in code (SQLite's full-text ranking weighs words across all rows, which would break the hidden-source promise).

## Not in this release

Sharing anything beyond its sources other than a person's basic facts (release, the daily digest of work facts for a room), stored conclusions, a background pass that links facts, reminding unprompted, other memory engines, re-embedding. Decide before sharing ships: what the agent does when it knows something it may not say and a room is about to act against it (it must not hint; it may tell privately the person who told it).

## Steps

1. Off the record (stands alone).
2. Learned memories: store, the rule, learning, recall, cards, forgetting, the Settings page, meaning-based search when set.
3. Sharing, when the replay says the rule leaves rooms too dull.

The replay that decides whether this lives: the same scripted conversations (several people, private chats and rooms, a join, a leave, a tagged message, a delete mid-learning) through this, plain chat search, and Hindsight; blind-scored for useful recall, "felt like it knew me", and correction burden. If it does not clearly beat chat search, stop.
