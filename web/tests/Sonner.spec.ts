/// <reference types="node" />
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { COLOR_MODE_STORAGE_KEY, initTheme, setColorMode } from '@/shared/lib/theme'

let lastToasterProps: Record<string, unknown> | null = null

vi.mock('vue-sonner', () => ({
  Toaster: defineComponent({
    name: 'MockSonnerToaster',
    inheritAttrs: false,
    props: {
      theme: String,
      style: [Object, String],
    },
    setup(props, { attrs }) {
      lastToasterProps = { ...attrs, ...props }
      return () => h('div', { 'data-sonner-mock': '', 'data-sonner-theme': props.theme })
    },
  }),
}))

import Sonner from '@/shared/ui/sonner/Sonner.vue'

describe('Sonner', () => {
  afterEach(() => {
    lastToasterProps = null
    localStorage.removeItem(COLOR_MODE_STORAGE_KEY)
    initTheme()
  })

  it('tracks_resolvedColorMode_for_light_and_dark_and_sets_semantic_description_var', async () => {
    setColorMode('dark')
    const wrapper = mount(Sonner)

    expect(wrapper.attributes('data-sonner-theme')).toBe('dark')
    expect((lastToasterProps?.style as Record<string, string>)['--gray11']).toBe('var(--muted-foreground)')

    setColorMode('light')
    await wrapper.vm.$nextTick()
    expect(wrapper.attributes('data-sonner-theme')).toBe('light')
  })

  it('honors_explicit_theme_prop_when_provided', () => {
    setColorMode('dark')
    const wrapper = mount(Sonner, { props: { theme: 'light' } })
    expect(wrapper.attributes('data-sonner-theme')).toBe('light')
  })

  it('styles_toast_descriptions_with_muted_foreground_outside_layer_components', () => {
    const css = readFileSync(resolve(process.cwd(), 'src/shared/styles/main.css'), 'utf8')
    const componentsIdx = css.indexOf('@layer components {')
    const unlayeredToastIdx = css.indexOf('.meshstead-toast[data-sonner-toast][data-styled=\'true\']')
    expect(componentsIdx).toBeGreaterThan(-1)
    expect(unlayeredToastIdx).toBeGreaterThan(componentsIdx)

    const descBlockStart = css.indexOf('[data-sonner-toaster] .meshstead-toast[data-sonner-toast][data-styled=\'true\'] [data-description]')
    expect(descBlockStart).toBeGreaterThan(unlayeredToastIdx)
    const descBlockEnd = css.indexOf('}', descBlockStart)
    const descBlock = css.slice(descBlockStart, descBlockEnd)
    expect(descBlock).toContain('color: var(--muted-foreground);')
  })
})
