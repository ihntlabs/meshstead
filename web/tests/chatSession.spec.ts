import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import { useSession } from '@/features/auth/store'
import { useChat } from '@/features/chat/store'
import { flush, stubApi } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const admin = { personId: 'p1', displayName: 'The admin', role: 'Admin' as const, orgName: 'Home' }
const member = { personId: 'p2', displayName: 'The member', role: 'Member' as const, orgName: 'Home' }

async function adminMidConversation() {
  stubApi({ 'GET /api/threads/t1/messages': { status: 200, body: [] } })
  const session = useSession()
  session.me = admin
  await nextTick()
  const chat = useChat()
  chat.rooms = [{ id: 'r1', kind: 'Private', name: 'Jules', agents: ['jules'], people: ['p1'], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
  chat.currentRoomId = 'r1'
  await chat.openThread('t1')
  chat.onMessagePosted({ messageId: 'm1', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'The admin', text: 'my secret', at: '2026-11-10T01:00:00Z', turnId: null })
  return { session, chat }
}

describe('chat state follows the signed-in person', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.clearAllMocks()
  })
  afterEach(() => vi.unstubAllGlobals())

  it('sign_out_clears_the_previous_persons_chat_and_connection', async () => {
    const { session, chat } = await adminMidConversation()
    expect(chat.timeline).toHaveLength(1)

    session.me = null
    await nextTick()
    await flush()

    expect(fakeHub.stop).toHaveBeenCalled()
    expect(chat.rooms).toHaveLength(0)
    expect(chat.timeline).toHaveLength(0)
    expect(chat.currentRoomId).toBeNull()
    expect(chat.currentThreadId).toBeNull()
  })

  it('a_different_person_signing_in_starts_clean', async () => {
    const { session, chat } = await adminMidConversation()

    session.me = member
    await nextTick()
    await flush()

    expect(fakeHub.stop).toHaveBeenCalled()
    expect(chat.rooms).toHaveLength(0)
    expect(chat.timeline.some((i) => i.kind === 'message' && i.message.text === 'my secret')).toBe(false)
  })
})
