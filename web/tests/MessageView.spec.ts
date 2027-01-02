import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import MessageView from '@/features/chat/components/MessageView.vue'
import type { ChatMessage } from '@/features/chat/types'
import { flush } from './helpers'

const msg = (text: string, authorKind: 'Person' | 'Agent' = 'Person'): ChatMessage => ({
  messageId: 'm1',
  threadId: 't1',
  authorKind,
  authorId: 'p1',
  authorName: 'Amanda',
  text,
  at: '2026-11-09T20:15:00Z',
  turnId: null,
})

describe('MessageView', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    vi.useRealTimers()
  })
  it('message_html_is_not_executed', () => {
    const w = mount(MessageView, { props: { message: msg('<img src=x onerror=alert(1)><script>alert(2)</script>') } })
    expect(w.find('img').exists()).toBe(false)
    expect(w.find('script').exists()).toBe(false)
    expect(w.find('[onerror]').exists()).toBe(false)
    expect(w.text()).toContain('<img src=x onerror=alert(1)>')
    expect(w.text()).toContain('<script>alert(2)</script>')
  })

  it('markdown_code_block_renders', () => {
    const w = mount(MessageView, { props: { message: msg('Here you go:\n\n```ts\nconst x = 1\n```', 'Agent') } })
    const code = w.find('pre code')
    expect(code.exists()).toBe(true)
    expect(code.text()).toContain('const x = 1')
  })

  it('links_open_safely_in_a_new_tab', () => {
    const w = mount(MessageView, { props: { message: msg('see https://example.com and [docs](https://example.org)') } })
    const links = w.findAll('a')
    expect(links.length).toBe(2)
    for (const a of links) {
      expect(a.attributes('target')).toBe('_blank')
      expect(a.attributes('rel')).toBe('noopener noreferrer nofollow')
    }
  })

  it('javascript_links_are_removed', () => {
    const w = mount(MessageView, { props: { message: msg('[click](javascript:alert(1))') } })
    expect(w.find('a[href^="javascript"]').exists()).toBe(false)
  })

  it('shows_the_author_name', () => {
    const w = mount(MessageView, { props: { message: msg('hi') } })
    expect(w.text()).toContain('Amanda')
  })

  it('an_agent_is_marked_as_an_agent_and_a_person_is_not', () => {
    expect(mount(MessageView, { props: { message: msg('hi', 'Agent') } }).find('header').text()).toContain('Agent')
    expect(mount(MessageView, { props: { message: msg('hi') } }).find('header').text()).not.toContain('Agent')
  })

  it('a_job_message_shows_its_scheduled_chip', () => {
    const job: ChatMessage = {
      ...msg('The page changed.'),
      authorKind: 'Job',
      authorId: 'j1',
      authorName: 'Scheduled · Page check',
      job: { part: 'Output', name: 'Page check' },
    }
    const w = mount(MessageView, { props: { message: job } })
    const chip = w.get('[data-scheduled]')
    expect(chip.text()).toBe('Scheduled · Page check')
    // No avatar: a job is neither a person nor an agent. Not marked as an agent either.
    expect(w.find('[aria-hidden="true"].relative').exists()).toBe(false)
    expect(w.get('header').text()).not.toContain('agent')
    expect(w.get('article').attributes('aria-label')).toBe('Scheduled · Page check said')
    // Control: a person's message has an avatar and no chip.
    const person = mount(MessageView, { props: { message: msg('hi') } })
    expect(person.find('[data-scheduled]').exists()).toBe(false)
    expect(person.find('[aria-hidden="true"].relative').exists()).toBe(true)
  })

  it('a_grouped_message_drops_its_header_but_still_says_who_and_when', () => {
    const w = mount(MessageView, { props: { message: msg('and another thing'), grouped: true } })
    expect(w.find('header').exists()).toBe(false)
    expect(w.text()).not.toContain('Amanda')
    expect(w.get('article').attributes('aria-label')).toBe('Amanda said')
    expect(w.get('time').attributes('datetime')).toBe('2026-11-09T20:15:00Z')
  })

  it("shows the fallback line under an agent's reply", () => {
    const line = 'Answered with b: a hit its usage limit.'
    const w = mount(MessageView, { props: { message: { ...msg('done', 'Agent'), fallback: line } } })
    expect(w.get('[data-fallback]').text()).toBe(line)
    const plain = mount(MessageView, { props: { message: { ...msg('done', 'Agent'), fallback: null } } })
    expect(plain.find('[data-fallback]').exists()).toBe(false)
  })

  it('image_attachment_button_preserves_auto_height_on_coarse_touch_pointers', () => {
    const w = mount(MessageView, {
      props: {
        message: {
          ...msg('pic'),
          attachments: [{ attachmentId: 'att1', fileName: 'photo.png', mediaType: 'image/png', size: 1024, kind: 'Image' }],
        },
      },
    })
    const btnClasses = w.get('[data-message-attachments] button').classes()
    expect(btnClasses).toContain('pointer-coarse:h-auto')
    expect(btnClasses).not.toContain('pointer-coarse:h-11')
  })

  it('sets data-message-id and copies message text from action bar', async () => {
    const execCommand = vi.fn(() => true)
    Object.defineProperty(document, 'execCommand', { value: execCommand, configurable: true })

    const w = mount(MessageView, { props: { message: msg('Hello world') } })
    expect(w.get('article').attributes('data-message-id')).toBe('m1')

    await w.get('[data-copy-message]').trigger('click')
    await flush()
    expect(w.get('[data-copy-message]').text()).toContain('Copied')
  })

  it('wraps code blocks with copy button and copies code on click', async () => {
    vi.useFakeTimers()
    const execCommand = vi.fn(() => true)
    Object.defineProperty(document, 'execCommand', { value: execCommand, configurable: true })

    const w = mount(MessageView, { props: { message: msg('```ts\nconst x = 1\n```', 'Agent') } })
    expect(w.find('.md-code-wrap .md-code-lang').text()).toBe('ts')
    const copyBtn = w.get('[data-copy-code]')
    expect(copyBtn.text()).toBe('Copy')

    await copyBtn.trigger('click')
    expect(copyBtn.text()).toBe('Copied')

    vi.advanceTimersByTime(1500)
    expect(copyBtn.text()).toBe('Copy')
  })

  it('shows routingNote quietly alongside fallback line', () => {
    const w = mount(MessageView, {
      props: {
        message: {
          ...msg('Here is the answer.', 'Agent'),
          fallback: 'Answered with backup: rate limit.',
          routingNote: 'Reasoning effort: high (auto).',
        },
      },
    })
    expect(w.get('[data-fallback]').text()).toBe('Answered with backup: rate limit.')
    expect(w.get('[data-routing-note]').text()).toBe('Reasoning effort: high (auto).')
  })

  it('renders Retry with stronger model action and emits escalate with turnId', async () => {
    const w = mount(MessageView, {
      props: {
        message: { ...msg('Draft answer', 'Agent'), turnId: 'turn-42' },
        canEscalate: true,
        escalationLabel: 'claude-sonnet-4-6',
      },
    })
    await w.get('[data-more-actions]').trigger('click')
    const btn = w.get('[data-escalate-turn]')
    expect(btn.text()).toContain('Retry with claude-sonnet-4-6')
    await btn.trigger('click')
    expect(w.emitted('escalate')).toEqual([['turn-42']])

    const generic = mount(MessageView, {
      props: {
        message: { ...msg('Draft answer', 'Agent'), turnId: 'turn-42' },
        canEscalate: true,
        escalating: true,
      },
    })
    await generic.get('[data-more-actions]').trigger('click')
    expect(generic.get('[data-escalate-turn]').attributes('disabled')).toBeDefined()
    expect(generic.get('[data-escalate-turn]').text()).toContain('Retrying…')
  })

  it('navigates allowlisted internal SPA links with router.push on unmodified left click only', async () => {
    const appUuid = '12345678-1234-4123-8123-123456789abc'
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', component: { template: '<div />' } },
        { path: '/apps/:id', component: { template: '<div />' } },
      ],
    })
    await router.push('/')
    await router.isReady()
    const pushSpy = vi.spyOn(router, 'push')

    const w = mount(MessageView, {
      props: { message: msg(`Published [Garden Tracker](/apps/${appUuid}) and also /apps/${appUuid}`, 'Agent') },
      global: { plugins: [router] },
    })

    const links = w.findAll('a[data-internal-href]')
    expect(links).toHaveLength(2)
    expect(links[0]!.attributes('target')).toBeUndefined()
    expect(links[1]!.attributes('target')).toBeUndefined()

    await links[0]!.trigger('click', { button: 0, ctrlKey: true })
    expect(pushSpy).not.toHaveBeenCalled()

    await links[0]!.trigger('click', { button: 0 })
    expect(pushSpy).toHaveBeenCalledWith(`/apps/${appUuid}`)
  })
})
