import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import Conversation from '@/features/chat/components/Conversation.vue'
import { starterPrompts } from '@/features/chat/lib/starters'
import { useChat } from '@/features/chat/store'
import type { Room } from '@/features/chat/types'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

function seededQueryClient() {
  const qc = testQueryClient()
  qc.setQueryData(keys.voice.status(), { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
  qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
  qc.setQueryData(keys.gifs.status(), { enabled: false })
  return qc
}

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

const privateRoom: Room = { id: 'r1', kind: 'Private', name: 'Jules', agents: ['jules'], people: ['p1'], owner: null, canManage: false, archivedAt: null, archivedBy: null }
const sharedRoom: Room = { id: 'r2', kind: 'Shared', name: 'Family', agents: ['jules', 'sage'], people: ['p1', 'p2'], owner: null, canManage: false, archivedAt: null, archivedBy: null }

function open(room: Room) {
  const pinia = createPinia()
  setActivePinia(pinia)
  const chat = useChat()
  chat.rooms = [room]
  chat.agents = [{ id: 'jules', displayName: 'Jules' }, { id: 'sage', displayName: 'Sage' }]
  chat.currentRoomId = room.id
  const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
  return { wrapper, chat, box: () => wrapper.get('textarea').element as HTMLTextAreaElement }
}

describe('starterPrompts', () => {
  it('a_private_room_gets_plain_prompts', () => {
    const starters = starterPrompts(privateRoom)
    expect(starters.length).toBeGreaterThan(0)
    expect(starters.every((s) => !s.text.startsWith('@'))).toBe(true)
  })

  it('a_shared_room_mentions_its_first_agent_so_the_prompt_is_answered', () => {
    const starters = starterPrompts(sharedRoom)
    expect(starters.length).toBeGreaterThan(0)
    expect(starters.every((s) => s.text.startsWith('@jules '))).toBe(true)
  })

  it('no_room_or_a_shared_room_without_an_agent_has_none', () => {
    expect(starterPrompts(null)).toEqual([])
    expect(starterPrompts({ kind: 'Shared', agents: [] })).toEqual([])
  })
})

describe('an empty conversation, and one with messages', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('an_empty_conversation_offers_them', () => {
    const { wrapper } = open(privateRoom)
    expect(wrapper.findAll('[data-starter]').map((b) => b.text())).toEqual(starterPrompts(privateRoom).map((s) => s.label))
  })

  it('picking_one_fills_the_composer_and_does_not_send', async () => {
    const { calls } = stubApi({}) // any request would be recorded (and fail loudly)
    const { wrapper, chat, box } = open(privateRoom)
    const [first] = starterPrompts(privateRoom)

    await wrapper.get('[data-starter]').trigger('click')
    await flush()

    expect(box().value).toBe(first!.text)
    expect(document.activeElement).toBe(box())
    expect(wrapper.emitted('send')).toBeUndefined()
    expect(calls).toEqual([])
    expect(chat.messages).toEqual([])
  })

  it('the_filled_prompt_sends_only_when_the_person_sends_it', async () => {
    const { wrapper, box } = open(sharedRoom)
    await wrapper.findAll('[data-starter]')[1]!.trigger('click')
    await flush()
    const text = starterPrompts(sharedRoom)[1]!.text
    expect(box().value).toBe(text)
    expect(wrapper.emitted('send')).toBeUndefined()

    await wrapper.get('form').trigger('submit')
    expect(wrapper.emitted('send')).toEqual([[text]])
    expect(box().value).toBe('')
  })

  it('a_run_of_messages_shows_its_author_once_under_one_day_line', async () => {
    const { wrapper, chat } = open(sharedRoom)
    chat.currentThreadId = 't1'
    const at = new Date()
    at.setHours(12, 0, 0, 0)
    const from = (messageId: string, authorId: string, authorName: string, minutes: number) => ({
      messageId, threadId: 't1', authorKind: 'Person' as const, authorId, authorName, text: `from ${authorName}`, at: new Date(at.getTime() + minutes * 60_000).toISOString(), turnId: null,
    })
    chat.messages = [from('m1', 'p2', 'Amanda', 0), from('m2', 'p2', 'Amanda', 1), from('m3', 'p3', 'Theo', 2)]
    await flush()

    expect(wrapper.findAll('[role="separator"]').map((d) => d.text())).toEqual(['Today'])
    expect(wrapper.findAll('article')).toHaveLength(3)
    const headers = wrapper.findAll('article header').map((h) => h.text())
    expect(headers).toHaveLength(2) // Amanda's second message carries on her run
    expect(headers[0]).toContain('Amanda')
    expect(headers[1]).toContain('Theo')
  })

  it('a_conversation_with_messages_offers_none', async () => {
    const { wrapper, chat } = open(privateRoom)
    chat.currentThreadId = 't1'
    chat.messages = [{ messageId: 'm1', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'Jeff', text: 'hello', at: '2026-11-11T19:47:00Z', turnId: null }]
    await flush()
    expect(wrapper.findAll('[data-starter]')).toHaveLength(0)
    expect(wrapper.text()).toContain('hello')
  })
})
