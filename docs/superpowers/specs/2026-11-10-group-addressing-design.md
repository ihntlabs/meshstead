# Porchlight — when agents speak in group rooms

> **Renamed 2026-11-12:** circle → org; group rooms → shared rooms; "group" is reserved for a planned nestable
> subdivision with flat membership. The text below keeps the old words.

Date: 2026-11-10. Owner: Jeff Johnson. Amends the main design
(`2026-11-09-porchlight-design.md` §10, "Agent group rooms"). Evidence:
`reports/Agents in family group chats.md` (not committed; research notes beside it).

## 1. Why

M1a gives a group room one "default responder" that answers **every** message. Jeff's group room
is mostly idle family chat — the day, the kids — so Carlos replies to everything. The failure to
avoid is an agent butting in; missing a question is cheaper, because re-asking costs one word.

The research says the decision "should I speak?" is the weak point: models judging unaddressed
turns score near chance and lean towards speaking (false-interruption rates up to 0.9). So the
design limits *how often the model is asked*, makes silence the default, and lets engagement end.

**Goals:** agents are quiet unless called; once called into a thread they can follow it; the state
("Carlos is listening") is visible and easy to end; every decision is recorded so the thresholds
can be tuned from real use. **Non-goals:** proactive chiming-in, reactions, reply-to in the UI,
agent-to-agent conversation (M4), compaction and memory (M1b; constraints recorded in §8).
**Anti-goals:** an agent that posts into idle chat; a "typing…" bubble that ends in nothing; any
change to who may see what.

## 2. The rules

Applied when a **person** posts in a thread. Agent messages never trigger a turn.

**Private room:** the room's agent always answers (unchanged behaviour). Mode *Required*.

**Group room**, for each agent in the room's `Agents` list:

| Situation | Effect |
|---|---|
| Message contains `@<agent id>` (whole token, case-insensitive) | Turn in mode *Required*: the agent must answer. Engages the thread. |
| Message contains the agent's display name as a whole word (case-insensitive), no `@` | Turn in mode *Optional*, with a prompt note that it may be talked about rather than to. Engages the thread. |
| Thread engaged with the agent, message names nobody | Turn in mode *Optional*, after the debounce. |
| Thread engaged with the agent, message names another person in the room or another agent, and not this agent | No turn for this agent. Engagement unchanged. |
| The speaker is the only person in the room, message names no agent | Turn for every agent in the room, mode *Optional* (a lone agent: *Required*). Each agent not already listening starts listening (an Optional turn runs only for a listener). |
| Otherwise | Nothing. |

"Names" means `@id` or a whole-word display-name match. Several agents named → one turn each, in
the order their names first appear. A name inside another word doesn't count ("Carloss" is not
Carlos); a possessive does ("Carlos's" is Carlos). A person is named the same way, and also as
`@Name` (the whole display name, or its first word when no other person or agent in the room shares
that word; not inside an email address or a path): `@claude` for a person named Claude keeps the
listening agents out. A mention of a person never starts a turn.

**Modes.** *Required*: the existing streamed reply (typing bubble, reply posted). *Optional*: the
model receives two tools, `send_message(text)` and `stay_quiet()`. Silence is explicit and text is
speech: `send_message` posts its text; failing that, plain text in the response is posted; a
`stay_quiet` call (or nothing at all) is silence, recorded as `TurnPassed`. If `stay_quiet` and text
come together, the agent stays quiet and the text is kept, for admins' eyes only, on the step event's
`UnpostedText`; so is text written beside read-only tool calls ("let me check"), which is never a reply.
On the step past the tool-step limit calls are ignored and plain text is the reply. Optional turns show **no** typing bubble — nobody sees anything unless the agent
speaks. (Revised 2026-11-11: plain text used to be discarded as a pass, which dropped real answers.)
When the speaker is the only person in a group room and names no agent, every agent in the room is
given a turn (Optional, in agent-id order) and starts listening in the thread, if it is not already: nobody else is there for the message to be meant for, and
the agents settle between themselves, by the roster and the quiet rule, who answers ("Hey guys" is
answered by each; a question for one role by the best fit). When exactly one agent is due a turn,
that turn is Required and, like an `@mention`, is not debounced: it runs at once. A
provider error or timeout in an Optional turn is `TurnFailed` and reaches **admins only** (with the
provider detail); others see nothing, since nobody asked.

**Debounce** (per thread and agent; *Claude's call*): an Optional turn waits 3 s. When it runs,
if a later message from any person (the same speaker included — people split one thought across
two messages) has arrived in the thread **and that later message gives this agent a turn**, the
earlier turn is skipped and recorded as `TurnSkipped(superseded)`; the later turn reads both
messages. A later message that gives this agent no turn (it names someone else) doesn't cancel
anything. Required turns run immediately.

**Several agents named in one message** (*Claude's call*): Required turns first, then Optional
ones, each group in the order the names first appear. They run one after another on the thread's
queue, and each reads the history when it runs, so a later agent sees an earlier agent's reply.

**Providers without tool calling** (*Claude's call*): no capability flag. DeepSeek and the other
OpenAI-compatible providers in use support tools; if a provider rejects the tool, the Optional turn
fails like any provider error (admins see the reason). The echo provider passes on Optional turns.

## 3. Engagement

Per (thread, agent). Starts on a naming message (either kind), or, when the speaker is the only person in
the room, on a message that names nobody (the agent is then restarted if its listening just ended). It is the
visible "Carlos is listening" state.

**Ends when**, whichever first:
- **Dismissed:** anyone in the room presses "Send away" on the indicator.
- **Idle:** 60 minutes pass with nobody naming the agent and the agent not posting.
- **Drift:** 15 messages from people in a row with neither a naming of the agent nor a post by it in
  between (*Claude's call*: the agent's own reply resets the count, since an agent that keeps
  answering is still part of the conversation — drift means people talking past it).

Ending posts nothing into the thread; the indicator disappears. Naming the agent again re-engages. An
agent that was sent away stays away: a sole person's untagged messages do not bring it back (the thread
remembers who was dismissed); naming it does. Idle and drift endings are not remembered this way, so a
sole person's next untagged message restarts those agents.
Idle/drift are evaluated lazily (when the next message arrives, and by clients from an
`expiresAt` the server returns), so no timer job is needed. An idle ending is written when the
next person's message arrives, dated with the moment the 60 minutes ran out; if nobody posts
again, it's never written, and readers compute the expiry from the snapshot (*Claude's call*). Thresholds are configuration
(`Porchlight:Engagement:IdleMinutes`, `:DriftMessages`, `:DebounceSeconds`), defaults 60 / 15 / 3.

## 4. Records

All decisions are thread-stream events, so the event log *is* the tuning log:
`AgentEngaged(agent, by person, trigger message)`, `AgentDisengaged(agent, reason: dismissed |
idle | drift, by person?, at)`, `TurnPassed(turnId)`, `TurnSkipped(turnId, agent, trigger,
reason)`, plus the existing `TurnStarted` (now carrying the
mode) / `TurnCompleted` / `TurnFailed`. The thread snapshot holds the current engagements
(agent → engaged at, last activity, people-messages since the agent was last named or posted).
"No turn because the message named someone else" is not recorded; it's derivable from the
messages.

## 5. Removing the default responder

`Room.DefaultAgent` and the "Who answers" field go. A private room's agent is its single entry in
`Agents`. Group rooms' `Agents` list is who *can* be named there. Existing documents with a
`DefaultAgent` value load fine (unknown JSON is ignored); nothing is migrated.

## 6. Turn identity

A turn is now (trigger message, agent). `TurnIds.ForTrigger` takes both, so two agents named in
one message get two distinct, still-deterministic turn ids, and retries stay idempotent. `RunTurn`
carries the agent and mode.

## 7. Web app

- Thread header: one chip per engaged agent — "Carlos is listening" with a "Send away" button.
  Hidden locally once `expiresAt` passes; updated live by a hub event to room members.
- Composer: typing `@` offers the room's agents.
- A one-line hint in an unengaged group thread: "Mention Carlos to ask." (names from the room).
- The rooms admin page loses "Who answers".

## 8. Constraints carried forward (not built here)

- **Compaction (M1b):** when a thread passes the 50-message window, the overflow is summarized
  into a plain-text summary Porchlight writes and stores (not an opaque provider item). A summary's
  visibility is the intersection of its sources'; one summary per distinct audience, built only
  from what that audience may see. Prompt order: cached head (system + persona), summary, tail.
- **Memory (Hindsight):** a memory carries the visibility of the messages it came from; a turn
  reads only banks whose visibility covers its whole audience; bank ids come from the server's
  audience computation, never the model; consolidation never crosses banks; "forget" deletes.
- **Agent-to-agent (M4):** only by explicit `@mention`, at most 3 agent turns in a row.
- **Later, if the logs call for it:** a per-room proactivity setting (default low), backoff when
  unprompted replies are ignored, thumbs-down to dismiss, reply-to as addressing.

## 9. Left to the builder

Name-matching implementation details, prompt wording for Optional mode, hub event shape, the
exact UI of the chip and the `@` menu, and test structure. The speaker, leak and authority suites
keep their rule: every test must fail if its protection is removed; the existing turn tests move
from "default agent" to "named agent".
