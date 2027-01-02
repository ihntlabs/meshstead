import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderMarkdown } from '@/shared/lib/markdown'
import { queryPlugin, testQueryClient } from './helpers'
import Composer from '@/features/chat/components/Composer.vue'
import GifPicker from '@/features/chat/components/GifPicker.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import { useChat } from '@/features/chat/store'
import type { ChatMessage } from '@/features/chat/types'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    join: vi.fn().mockResolvedValue(undefined),
    leave: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
  }),
}))

const toastMock = vi.hoisted(() => Object.assign(vi.fn(), { info: vi.fn(), error: vi.fn(), success: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: toastMock }))

function makeMessage(overrides: Partial<ChatMessage> = {}): ChatMessage {
  return {
    messageId: 'm1',
    threadId: 't1',
    authorKind: 'Person',
    authorId: 'p1',
    authorName: 'Jeff',
    text: 'Original message',
    at: '2026-12-08T12:00:00Z',
    turnId: null,
    editedAt: null,
    ...overrides,
  }
}

describe('Message editing & KLIPY GIFs', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('renderMarkdown auto-loads only HTTPS klipy.com GIFs when allowKlipyGifs is true', () => {
    const klipyHtml = renderMarkdown('![Party](https://static.klipy.com/party.gif)', new Set(), [], true)
    expect(klipyHtml).toContain('<img src="https://static.klipy.com/party.gif"')
    expect(klipyHtml).not.toContain('data-load-image')

    const nonKlipyHtml = renderMarkdown('![Evil](https://evil.example/evil.gif)', new Set(), [], true)
    expect(nonKlipyHtml).toContain('data-load-image')
    expect(nonKlipyHtml).not.toContain('<img')

    const httpKlipyHtml = renderMarkdown('![Insecure](http://static.klipy.com/party.gif)', new Set(), [], true)
    expect(httpKlipyHtml).not.toContain('<img')

    const agentKlipyHtml = renderMarkdown('![Party](https://static.klipy.com/party.gif)', new Set(), [], false)
    expect(agentKlipyHtml).toContain('data-load-image')
    expect(agentKlipyHtml).not.toContain('<img')
  })

  it('MessageView supports inline editing and displays (edited) indicator', async () => {
    const msg = makeMessage({ editedAt: '2026-12-08T12:05:00Z' })
    const wrapper = mount(MessageView, {
      props: { message: msg, mine: true, canEdit: true },
    })

    expect(wrapper.find('[data-edited]').text()).toBe('(edited)')
    const editBtn = wrapper.find('[data-edit-message]')
    expect(editBtn.exists()).toBe(true)

    await editBtn.trigger('click')
    const textarea = wrapper.find('textarea')
    expect(textarea.exists()).toBe(true)
    await textarea.setValue('Edited message')
    await textarea.trigger('keydown', { key: 'Enter' })

    expect(wrapper.emitted('edit')).toEqual([['m1', 'Edited message']])
    expect(wrapper.find('textarea').exists()).toBe(false)

    // Grouped messages also show (edited).
    const grouped = mount(MessageView, {
      props: { message: msg, mine: true, grouped: true, canEdit: false },
    })
    expect(grouped.find('[data-edited]').text()).toBe('(edited)')
    expect(grouped.find('[data-edit-message]').exists()).toBe(false)
  })

  it('chat store onMessageEdited updates the message in place', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.messages = [makeMessage()]

    chat.onMessageEdited({
      messageId: 'm1',
      threadId: 't1',
      text: 'Updated via hub',
      editedAt: '2026-12-08T12:10:00Z',
    })

    expect(chat.messages[0]?.text).toBe('Updated via hub')
    expect(chat.messages[0]?.editedAt).toBe('2026-12-08T12:10:00Z')
  })

  it('GifPicker shows Powered by KLIPY, loads trending GIFs, and emits select on click', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.startsWith('/api/gifs/trending')) {
        return new Response(JSON.stringify({
          page: 1,
          hasNext: false,
          items: [
            {
              id: 'g1',
              title: 'Wave',
              url: 'https://static.klipy.com/wave.gif',
              previewUrl: 'https://static.klipy.com/wave-sm.gif',
              width: 300,
              height: 200,
              previewWidth: 150,
              previewHeight: 100,
            },
          ],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify({ page: 1, hasNext: false, items: [] }), { status: 200 })
    }))

    const wrapper = mount(GifPicker, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('Powered by KLIPY')
    const gifButton = wrapper.find('button[title="Wave"]')
    expect(gifButton.exists()).toBe(true)
    await gifButton.trigger('click')

    expect(wrapper.emitted('select')?.[0]?.[0]).toMatchObject({
      id: 'g1',
      url: 'https://static.klipy.com/wave.gif',
    })
  })

  it('MessageView delete confirmation emits delete only when confirmed and respects canDelete', async () => {
    const msg = makeMessage()
    const cannotDelete = mount(MessageView, {
      props: { message: msg, mine: false, canDelete: false },
    })
    expect(cannotDelete.find('[data-delete-message]').exists()).toBe(false)

    const wrapper = mount(MessageView, {
      props: { message: msg, mine: true, canDelete: true },
    })
    await wrapper.find('[data-more-actions]').trigger('click')
    await wrapper.find('[data-delete-message]').trigger('click')
    expect(wrapper.find('[data-confirm-delete]').exists()).toBe(true)

    await wrapper.find('[data-cancel-delete]').trigger('click')
    expect(wrapper.find('[data-confirm-delete]').exists()).toBe(false)
    expect(wrapper.emitted('delete')).toBeUndefined()

    await wrapper.find('[data-more-actions]').trigger('click')
    await wrapper.find('[data-delete-message]').trigger('click')
    await wrapper.find('[data-confirm-delete]').trigger('click')
    expect(wrapper.emitted('delete')).toEqual([['m1']])
  })

  it('chat store onMessageDeleted removes the message from the current thread', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.messages = [makeMessage({ messageId: 'm1' }), makeMessage({ messageId: 'm2', text: 'Keep me' })]

    chat.onMessageDeleted({ messageId: 'm1', threadId: 't1' })
    expect(chat.messages.map((m) => m.messageId)).toEqual(['m2'])
  })

  it('Composer renders full-width textarea above a separate compact toolbar', () => {
    const wrapper = mount(Composer, {
      props: { gifsEnabled: true, sttEnabled: true, voiceCallEnabled: true },
    })
    const textarea = wrapper.find('textarea')
    const toolbar = wrapper.find('[data-composer-toolbar]')
    expect(textarea.exists()).toBe(true)
    expect(toolbar.exists()).toBe(true)
    expect(toolbar.find('[aria-label="Insert GIF"]').exists()).toBe(true)
    expect(toolbar.find('[aria-label="Attach files"]').exists()).toBe(true)
    expect(toolbar.find('[data-voice-mic]').exists()).toBe(true)
    expect(toolbar.find('[data-voice-call-toggle]').exists()).toBe(true)
  })

  it('MessageView renders inline checkpoint footer only when checkpoint prop is provided', () => {
    const msg = makeMessage({ authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', turnId: 'turn-1' })
    const withoutCp = mount(MessageView, { props: { message: msg } })
    expect(withoutCp.find('[data-undo]').exists()).toBe(false)

    const withCp = mount(MessageView, {
      props: {
        message: msg,
        checkpoint: {
          turnId: 'turn-1',
          agent: 'jules',
          createdAt: '2026-12-08T12:00:00Z',
          undone: false,
          canUndo: true,
          canRedo: false,
          alsoUndoes: [],
          whyNot: null,
          changedFiles: true,
          changes: [{ path: 'notes.md', size: 12, kind: 'Added' }],
          changeCount: 1,
        },
      },
    })
    expect(withCp.find('[data-undo]').exists()).toBe(true)
    expect(withCp.find('[data-undo]').text()).toContain('changed 1 file: notes.md')
  })
})
