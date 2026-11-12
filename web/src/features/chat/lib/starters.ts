import type { Room } from '../types'

export type Starter = { label: string; text: string }

/** Things worth asking first. A trailing space means "carry on typing": the prompt needs the reader's own detail. */
const STARTERS: Starter[] = [
  { label: 'What can you help me with?', text: 'What can you help me with here?' },
  { label: 'Plan dinners for the week', text: 'Plan five easy dinners for this week and make a shopping list.' },
  { label: 'Check the weekend weather', text: "What's the weather looking like this weekend?" },
  { label: 'Summarise a page', text: 'Summarise this page for me: ' },
]

/**
 * Starter prompts for an empty conversation. In a shared room an agent only answers when it is
 * mentioned, so each prompt opens with the room's first agent; a room with no agent has none.
 */
export function starterPrompts(room: Pick<Room, 'kind' | 'agents'> | null): Starter[] {
  if (!room) return []
  if (room.kind === 'Private') return STARTERS
  const agent = room.agents[0]
  return agent ? STARTERS.map((s) => ({ label: s.label, text: `@${agent} ${s.text}` })) : []
}
