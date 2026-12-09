import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import AppShell from '@/app/AppShell.vue'
import ListeningChips from '@/features/chat/components/ListeningChips.vue'
import Composer from '@/features/chat/components/Composer.vue'
import { useChat } from '@/features/chat/store'
import { APP_HEIGHT_VAR, useVisualViewportHeight } from '@/shared/lib/useVisualViewportHeight'

const root = document.documentElement
const appHeight = () => root.style.getPropertyValue(APP_HEIGHT_VAR)

/** A stand-in for `window.visualViewport`: a height, and the events a phone fires as the keyboard comes and goes. */
function fakeVisualViewport(height: number) {
  const target = new EventTarget()
  const vv = Object.assign(target, { height, scale: 1 })
  vi.spyOn(target, 'removeEventListener')
  Object.defineProperty(window, 'visualViewport', { value: vv, configurable: true })
  return vv
}

const Host = defineComponent({
  setup() {
    useVisualViewportHeight()
    return () => h('div')
  },
})

describe('useVisualViewportHeight', () => {
  const realScrollTo = window.scrollTo
  beforeEach(() => {
    vi.stubGlobal('innerHeight', 800)
    window.scrollTo = vi.fn() as unknown as typeof window.scrollTo
  })
  afterEach(() => {
    window.scrollTo = realScrollTo
    vi.unstubAllGlobals()
    Reflect.deleteProperty(window, 'visualViewport')
    root.style.removeProperty(APP_HEIGHT_VAR)
  })

  it('sets_the_variable_and_follows_resize', () => {
    const vv = fakeVisualViewport(800)
    const wrapper = mount(Host)
    expect(appHeight()).toBe('800px')

    vv.height = 480 // the keyboard comes up
    vv.dispatchEvent(new Event('resize'))
    expect(appHeight()).toBe('480px')
    wrapper.unmount()
  })

  it('follows_scroll_too', () => {
    const vv = fakeVisualViewport(800)
    const wrapper = mount(Host)
    vv.height = 500
    vv.dispatchEvent(new Event('scroll'))
    expect(appHeight()).toBe('500px')
    wrapper.unmount()
  })

  it('keeps_the_page_at_the_top_only_while_the_keyboard_is_open', () => {
    const vv = fakeVisualViewport(800)
    const wrapper = mount(Host)
    vv.height = 770 // browser toolbars moving: not the keyboard
    vv.dispatchEvent(new Event('resize'))
    expect(window.scrollTo).not.toHaveBeenCalled()

    vv.height = 480
    vv.dispatchEvent(new Event('resize'))
    expect(window.scrollTo).toHaveBeenCalledWith(0, 0)
    wrapper.unmount()
  })

  it('leaves_the_shell_alone_while_pinch_zoomed', () => {
    const vv = fakeVisualViewport(800)
    const wrapper = mount(Host)
    expect(appHeight()).toBe('800px')

    // Zoomed to 2x the visual viewport is half as tall, but nothing about the keyboard has changed.
    vv.scale = 2
    vv.height = 400
    vv.dispatchEvent(new Event('resize'))
    vv.dispatchEvent(new Event('scroll')) // panning around while zoomed
    expect(appHeight()).toBe('800px')
    expect(window.scrollTo).not.toHaveBeenCalled()

    // Control: back at 1x, a shorter viewport is the keyboard and is followed.
    vv.scale = 1
    vv.height = 480
    vv.dispatchEvent(new Event('resize'))
    expect(appHeight()).toBe('480px')
    expect(window.scrollTo).toHaveBeenCalledWith(0, 0)
    wrapper.unmount()
  })

  it('does_nothing_without_a_visual_viewport', () => {
    Reflect.deleteProperty(window, 'visualViewport')
    expect(window.visualViewport).toBeFalsy()
    expect(() => mount(Host).unmount()).not.toThrow()
    expect(appHeight()).toBe('')
  })

  it('removes_its_listeners_and_the_variable_on_unmount', () => {
    const vv = fakeVisualViewport(800)
    mount(Host).unmount()
    expect(vv.removeEventListener).toHaveBeenCalledWith('resize', expect.any(Function), undefined)
    expect(vv.removeEventListener).toHaveBeenCalledWith('scroll', expect.any(Function), undefined)
    expect(appHeight()).toBe('')
    vv.height = 300
    vv.dispatchEvent(new Event('resize')) // nobody is listening any more
    expect(appHeight()).toBe('')
  })
})

describe('the page is sized by the visual viewport', () => {
  it('app_shell_height_is_the_variable_falling_back_to_100dvh', () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    useChat().rooms = [{ id: 'r' }] as never // the shell only reads the directory when it has none
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { render: () => null } }] })
    const wrapper = mount(AppShell, { global: { plugins: [pinia, router], stubs: { AppSidebar: { template: '<div />' } } } })
    expect(wrapper.classes()).toContain('h-[var(--app-height,100dvh)]')
    expect(wrapper.classes()).not.toContain('h-dvh')
    wrapper.unmount()
  })

  it('the_viewport_meta_lets_the_keyboard_resize_the_content', () => {
    const html = readFileSync(resolve(process.cwd(), 'index.html'), 'utf8') // vitest runs from web/
    const viewport = /<meta name="viewport" content="([^"]*)"/.exec(html)?.[1]
    expect(viewport).toContain('interactive-widget=resizes-content')
  })
})

describe('Composer focus', () => {
  let scrollIntoView: ReturnType<typeof vi.fn>
  const realScrollIntoView = Element.prototype.scrollIntoView
  beforeEach(() => {
    scrollIntoView = vi.fn()
    Element.prototype.scrollIntoView = scrollIntoView as unknown as typeof Element.prototype.scrollIntoView
    vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => (cb(0), 0))
  })
  afterEach(() => {
    Element.prototype.scrollIntoView = realScrollIntoView
    vi.unstubAllGlobals()
  })

  const screen = (small: boolean) =>
    vi.stubGlobal('matchMedia', vi.fn((query: string) => ({ matches: small && query === '(max-width: 1023px)', media: query })))

  it('scrolls_the_box_into_view_on_a_small_screen', async () => {
    screen(true)
    const wrapper = mount(Composer, { attachTo: document.body })
    await wrapper.get('textarea').trigger('focus')
    expect(scrollIntoView).toHaveBeenCalledWith({ block: 'end' })
    wrapper.unmount()
  })

  it('leaves_the_page_alone_on_a_large_screen', async () => {
    screen(false)
    const wrapper = mount(Composer, { attachTo: document.body })
    await wrapper.get('textarea').trigger('focus')
    expect(scrollIntoView).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})

describe('ListeningChips layout', () => {
  it('chips_stay_on_one_line_below_lg_and_wrap_normally_from_lg', () => {
    setActivePinia(createPinia())
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onListeningChanged({ threadId: 't1', listening: [{ agent: 'carlos', expiresAt: new Date(Date.now() + 60_000).toISOString() }] })
    const wrapper = mount(ListeningChips)

    const row = wrapper.get('[aria-live]').classes()
    expect(row).toEqual(expect.arrayContaining(['overflow-x-auto', 'lg:flex-wrap', 'lg:overflow-visible']))
    expect(row).not.toContain('flex-wrap')
    const chip = wrapper.get('[aria-live] > div').classes()
    expect(chip).toEqual(expect.arrayContaining(['shrink-0', 'whitespace-nowrap', 'lg:shrink', 'lg:whitespace-normal']))
    wrapper.unmount()
  })
})
