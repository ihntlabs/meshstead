import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import { nextTick } from 'vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import type { ChatMessage } from '@/features/chat/types'
import { renderMarkdown } from '@/shared/lib/markdown'

const msg = (text: string): ChatMessage => ({
  messageId: 'm1',
  threadId: 't1',
  authorKind: 'Agent',
  authorId: 'jules',
  authorName: 'Jules',
  text,
  at: '2026-11-11T20:15:00Z',
  turnId: null,
})

const remote = '![La Follette weather](https://x.example/p.png?d=secret)'

afterEach(() => {
  document.body.innerHTML = ''
})

describe('remote images in markdown', () => {
  it('a_remote_image_is_not_fetched_before_a_tap', () => {
    const html = renderMarkdown(remote)
    expect(html).not.toContain('<img')
    expect(html).not.toMatch(/\ssrc="https:\/\/x\.example/) // data-src is inert; a real src would be fetched
    expect(html).toContain('data-load-image')
  })

  it('the_card_names_the_host_and_the_alt_text', () => {
    const w = mount(MessageView, { props: { message: msg(remote) } })
    expect(w.find('img').exists()).toBe(false)
    expect(w.text()).toContain('Image from x.example')
    expect(w.text()).toContain('La Follette weather')
    expect(w.get('button[data-load-image]').text()).toBe('Tap to load')
  })

  it('the_image_loads_only_after_the_tap', async () => {
    const w = mount(MessageView, { props: { message: msg(remote) } })
    await w.get('button[data-load-image]').trigger('click')
    const img = w.get('img')
    expect(img.attributes('src')).toBe('https://x.example/p.png?d=secret')
    expect(img.attributes('alt')).toBe('La Follette weather')
    expect(w.find('button[data-load-image]').exists()).toBe(false)
  })

  it('tapping_a_loaded_image_opens_the_viewer', async () => {
    const w = mount(MessageView, { props: { message: msg(remote) }, attachTo: document.body })
    await w.get('button[data-load-image]').trigger('click')
    await w.get('button[data-view-image]').trigger('click')
    await nextTick()
    const dialog = document.querySelector('[role="dialog"]')
    expect(dialog).not.toBeNull()
    expect(dialog!.querySelector('img')?.getAttribute('src')).toBe('https://x.example/p.png?d=secret')
    expect(dialog!.querySelector('a[target="_blank"]')?.getAttribute('href')).toBe('https://x.example/p.png?d=secret')
    w.unmount()
  })

  it('other_schemes_never_render_as_an_image_or_a_load_button', () => {
    for (const src of ['javascript:alert(1)', 'vbscript:msgbox(1)', 'ftp://x.example/p.png', 'file:///etc/passwd']) {
      const html = renderMarkdown(`![x](${src})`)
      expect(html, src).not.toContain('<img')
      expect(html, src).not.toContain('data-load-image')
      expect(html, src).not.toMatch(/(?:src|href|data-src)="(?:javascript|vbscript|ftp|file):/)
    }
  })

  it('a_same_origin_image_renders_directly', () => {
    const html = renderMarkdown('![logo](/meshstead.svg)')
    expect(html).toMatch(/<img[^>]+src="\/meshstead\.svg"/)
  })
})
