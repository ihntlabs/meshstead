import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import { useSession } from '@/features/auth/store'
import { prepareSpokenText } from '@/features/voice/spokenText'
import { renderMarkdown } from '@/shared/lib/markdown'
import Composer from '@/features/chat/components/Composer.vue'
import MessageReactions from '@/features/chat/components/MessageReactions.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import { isJumboEmojiOnly } from '@/features/chat/lib/emojiData'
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
    text: 'Hello world',
    at: '2026-12-08T12:00:00Z',
    turnId: null,
    editedAt: null,
    reactions: [],
    ...overrides,
  }
}

describe('Emojis and Message Reactions', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    localStorage.clear()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('isJumboEmojiOnly returns true only for 1-3 emoji graphemes', () => {
    expect(isJumboEmojiOnly('👍')).toBe(true)
    expect(isJumboEmojiOnly('👩🏽‍💻 🤷🏽‍♀️ 👨‍👩‍👧‍👦')).toBe(true)
    expect(isJumboEmojiOnly('🇺🇸❤️🎉')).toBe(true)

    expect(isJumboEmojiOnly('')).toBe(false)
    expect(isJumboEmojiOnly('   ')).toBe(false)
    expect(isJumboEmojiOnly('👍😂🎉🔥')).toBe(false)
    expect(isJumboEmojiOnly('👍 nice')).toBe(false)
    expect(isJumboEmojiOnly('hello')).toBe(false)
  })

  it('renderMarkdown does not flag skin-toned ZWJ emojis as invisible U+200D', () => {
    const html = renderMarkdown('👩🏽‍💻 🤷🏽‍♀️ 👨‍👩‍👧‍👦')
    expect(html).not.toContain('md-invisible')
    expect(html).not.toContain('U+200D')

    const hiddenHtml = renderMarkdown('hello\u200Bworld')
    expect(hiddenHtml).toContain('md-invisible')
    expect(hiddenHtml).toContain('U+200B')
  })

  it('prepareSpokenText strips skin-toned ZWJ emojis and flags', () => {
    expect(prepareSpokenText('Great job 👩🏽‍💻 🤷🏽‍♀️ 🇺🇸!')).toBe('Great job !')
  })

  it('Composer emoji picker inserts emoji without submitting and :shortcode: autocomplete picks emoji', async () => {
    const wrapper = mount(Composer, {
      props: { gifsEnabled: true },
    })

    // Open emoji picker
    await wrapper.find('[data-emoji-button]').trigger('click')
    await vi.waitFor(() => {
      expect(wrapper.find('[data-emoji-picker]').exists()).toBe(true)
    }, { timeout: 5000 })

    // Pick first emoji from grid (wait for dynamic import of emojibase-data)
    await vi.waitFor(() => {
      expect(wrapper.find('[data-emoji-picker] .grid button').exists()).toBe(true)
    }, { timeout: 5000 })
    const firstEmojiBtn = wrapper.find('[data-emoji-picker] .grid button')
    const pickedUnicode = firstEmojiBtn.text()
    await firstEmojiBtn.trigger('click')

    expect(wrapper.emitted('send')).toBeUndefined()
    const textarea = wrapper.find('textarea')
    expect((textarea.element as HTMLTextAreaElement).value).toBe(pickedUnicode)

    // :shortcode: autocomplete
    await textarea.setValue('Hi :thumbs')
    ;(textarea.element as HTMLTextAreaElement).selectionStart = 10
    await textarea.trigger('input')

    await vi.waitFor(() => {
      expect(wrapper.find('[role="listbox"][aria-label="Emoji suggestions"]').exists()).toBe(true)
    })
    const listbox = wrapper.find('[role="listbox"][aria-label="Emoji suggestions"]')
    const firstOption = listbox.find('[role="option"]')
    expect(firstOption.exists()).toBe(true)
    await firstOption.trigger('mousedown')
    expect(wrapper.emitted('send')).toBeUndefined()
    expect((textarea.element as HTMLTextAreaElement).value.startsWith('Hi ')).toBe(true)
    expect((textarea.element as HTMLTextAreaElement).value).not.toContain(':thumbs')
  })

  it('MessageView renders jumbo emoji, MessageReactions pills, and quick-react bar', async () => {
    const jumboMsg = makeMessage({
      text: '🎉🔥',
      reactions: [
        {
          emoji: '👍',
          reactors: [
            { kind: 'Person', id: 'p1', name: 'Jeff' },
            { kind: 'Agent', id: 'a1', name: 'Bob' },
          ],
        },
      ],
    })
    const wrapper = mount(MessageView, {
      props: { message: jumboMsg, canReact: true, myPersonId: 'p1' },
    })

    const jumbo = wrapper.find('[data-jumbo-emoji]')
    expect(jumbo.exists()).toBe(true)
    expect(jumbo.classes()).toContain('text-4xl')

    // Reaction pill
    const pill = wrapper.find('[data-reaction-pill]')
    expect(pill.exists()).toBe(true)
    expect(pill.attributes('aria-pressed')).toBe('true')
    expect(pill.attributes('title')).toContain('Jeff, Bob')
    expect(pill.text()).toContain('👍')
    expect(pill.text()).toContain('2')

    await pill.trigger('click')
    expect(wrapper.emitted('toggleReaction')?.[0]).toEqual(['m1', '👍'])

    // Quick-react bar
    await wrapper.find('[data-react-button]').trigger('click')
    const quickBar = wrapper.find('[data-quick-react-bar]')
    expect(quickBar.exists()).toBe(true)
    await quickBar.find('button[aria-label="React with ❤️"]').trigger('click')
    expect(wrapper.emitted('toggleReaction')?.[1]).toEqual(['m1', '❤️'])
  })

  it('MessageReactions hides when empty and disables buttons when canReact is false', () => {
    const empty = mount(MessageReactions, { props: { reactions: [], canReact: true } })
    expect(empty.find('[data-message-reactions]').exists()).toBe(false)

    const readonly = mount(MessageReactions, {
      props: {
        reactions: [{ emoji: '👀', reactors: [{ kind: 'Person', id: 'p2', name: 'Ada' }] }],
        canReact: false,
        myPersonId: 'p1',
      },
    })
    expect(readonly.find('[data-reaction-pill]').attributes('aria-pressed')).toBe('false')
    expect(readonly.find('[data-reaction-add]').exists()).toBe(false)
  })

  it('useChat toggleReaction applies optimistic update, reconciles, rolls back on error, and handles onMessageReactionsChanged', async () => {
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Member' } as never
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.messages = [makeMessage({ reactions: [] })]

    let resolveFetch!: (res: Response) => void
    vi.stubGlobal(
      'fetch',
      vi.fn(
        () =>
          new Promise<Response>((resolve) => {
            resolveFetch = resolve
          }),
      ),
    )

    const addPromise = chat.toggleReaction('t1', 'm1', '👍')
    // Optimistic add is visible immediately
    expect(chat.messages[0]?.reactions).toEqual([
      { emoji: '👍', reactors: [{ kind: 'Person', id: 'p1', name: 'Jeff' }] },
    ])

    resolveFetch(
      new Response(
        JSON.stringify({
          messageId: 'm1',
          threadId: 't1',
          reactions: [
            { emoji: '👍', reactors: [{ kind: 'Person', id: 'p1', name: 'Jeff' }] },
          ],
        }),
        { status: 200, headers: { 'Content-Type': 'application/json' } },
      ),
    )
    await addPromise
    expect(chat.messages[0]?.reactions?.length).toBe(1)

    // Rollback on failure when toggling off
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ detail: 'Server error' }), { status: 500 })),
    )
    await expect(chat.toggleReaction('t1', 'm1', '👍')).rejects.toThrow()
    // Rolled back to previous reaction state
    expect(chat.messages[0]?.reactions).toEqual([
      { emoji: '👍', reactors: [{ kind: 'Person', id: 'p1', name: 'Jeff' }] },
    ])

    // SignalR event updates reactions in place
    chat.onMessageReactionsChanged({
      messageId: 'm1',
      threadId: 't1',
      reactions: [{ emoji: '🔥', reactors: [{ kind: 'Agent', id: 'a1', name: 'Bob' }] }],
    })
    expect(chat.messages[0]?.reactions).toEqual([
      { emoji: '🔥', reactors: [{ kind: 'Agent', id: 'a1', name: 'Bob' }] },
    ])
  })

  it('MessageView keeps action row visible on touch, right-aligns mine quick-react bar, and opens on long-press', async () => {
    vi.useFakeTimers()
    try {
      const wrapper = mount(MessageView, {
        props: {
          message: {
            messageId: 'm-touch',
            threadId: 't1',
            authorKind: 'Person',
            authorId: 'p1',
            authorName: 'Jeff',
            text: 'Mobile test message',
            at: '2026-12-09T07:00:00Z',
            turnId: null,
          },
          mine: true,
          canReact: true,
          myPersonId: 'p1',
        },
      })

      const reactBtn = wrapper.find('[data-react-button]')
      expect(reactBtn.exists()).toBe(true)
      expect(reactBtn.element.parentElement?.className).toContain('pointer-coarse:opacity-100')

      // Touch move >10px cancels long-press
      const dispatchTouch = (el: Element, type: string, x: number, y: number) => {
        const ev = new Event(type, { bubbles: true })
        Object.defineProperties(ev, {
          pointerType: { value: 'touch' },
          clientX: { value: x },
          clientY: { value: y },
        })
        el.dispatchEvent(ev)
      }
      const bubble = wrapper.find('.message-prose').element
      dispatchTouch(bubble, 'pointerdown', 10, 10)
      dispatchTouch(bubble, 'pointermove', 30, 10)
      vi.advanceTimersByTime(500)
      await nextTick()
      expect(wrapper.find('[data-quick-react-bar]').exists()).toBe(false)

      // Hold >=450ms opens quick-react bar anchored to right-0 for mine: true
      dispatchTouch(bubble, 'pointerdown', 10, 10)
      vi.advanceTimersByTime(460)
      await nextTick()
      const quickBar = wrapper.find('[data-quick-react-bar]')
      expect(quickBar.exists()).toBe(true)
      expect(quickBar.classes()).toContain('right-0')
      expect(quickBar.classes()).not.toContain('left-0')
    } finally {
      vi.useRealTimers()
    }
  })
})
