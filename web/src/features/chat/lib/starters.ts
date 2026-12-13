import type { OnboardingChecklistView } from '@/features/admin/api'
import type { Room } from '../types'

export type Starter = { label: string; text: string }

export type AdminStarterKey = 'channel' | 'mcp' | 'search' | 'device' | 'board'
export type AdminStarter = Starter & { key: AdminStarterKey }

export type OnboardingCapabilities = Pick<
  OnboardingChecklistView,
  'dismissed' | 'hasChannel' | 'hasSearch' | 'hasMcpServer' | 'hasPairedDevice' | 'hasBoard'
>

/** Things worth asking first. A trailing space means "carry on typing": the prompt needs the reader's own detail. */
const STARTERS: Starter[] = [
  { label: 'What can you help me with?', text: 'What can you help me with?' },
  { label: 'Summarize a page', text: 'Summarize this page for me: ' },
  { label: 'Draft a checklist', text: 'Draft a checklist for ' },
  { label: 'Check the weather', text: "What's the weather forecast for this weekend?" },
]

const ADMIN_DAY0_STARTERS: (AdminStarter & { isDone: (c: OnboardingCapabilities) => boolean })[] = [
  {
    key: 'channel',
    label: 'Connect Telegram or Discord',
    text: 'Help me connect Telegram or Discord to Meshstead.',
    isDone: (c) => Boolean(c.hasChannel),
  },
  {
    key: 'mcp',
    label: 'Install an MCP server',
    text: 'Help me find and install an MCP server.',
    isDone: (c) => Boolean(c.hasMcpServer),
  },
  {
    key: 'search',
    label: 'Set up web search',
    text: 'Help me set up web search for my agents.',
    isDone: (c) => Boolean(c.hasSearch),
  },
  {
    key: 'device',
    label: 'Pair my laptop',
    text: 'How do I pair my laptop with Meshstead so you can help on my machine?',
    isDone: (c) => Boolean(c.hasPairedDevice),
  },
  {
    key: 'board',
    label: 'Create a board',
    text: 'Help me create a Kanban board for my projects.',
    isDone: (c) => Boolean(c.hasBoard),
  },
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

/**
 * Context-aware Day-0 Admin starter chips shown only in private 1:1 agent chats for active org admins
 * while capabilities remain unconfigured and onboarding has not been dismissed.
 */
export function adminStarterPrompts(
  room: Pick<Room, 'kind' | 'agents'> | null,
  checklist: OnboardingCapabilities | null | undefined,
  isAdmin: boolean,
): AdminStarter[] {
  if (!isAdmin || !room || room.kind !== 'Private' || !checklist || checklist.dismissed) return []
  return ADMIN_DAY0_STARTERS.filter((item) => !item.isDone(checklist)).map(({ key, label, text }) => ({
    key,
    label,
    text,
  }))
}
