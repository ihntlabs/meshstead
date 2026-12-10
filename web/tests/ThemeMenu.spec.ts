import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ThemeMenu from '@/app/ThemeMenu.vue'
import { initTheme, useTheme } from '@/shared/lib/theme'
import { DropdownMenu, DropdownMenuContent, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'
import { flush } from './helpers'

function mountThemeMenu() {
  return mount(
    {
      components: { DropdownMenu, DropdownMenuContent, DropdownMenuTrigger, ThemeMenu },
      template: `
        <DropdownMenu :open="true">
          <DropdownMenuTrigger>Open</DropdownMenuTrigger>
          <DropdownMenuContent>
            <ThemeMenu />
          </DropdownMenuContent>
        </DropdownMenu>
      `,
    },
    { attachTo: document.body },
  )
}

describe('ThemeMenu', () => {
  beforeEach(() => {
    localStorage.clear()
    delete document.documentElement.dataset.theme
    delete document.documentElement.dataset.colorMode
    initTheme()
  })

  afterEach(() => {
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  it('renders Appearance (System/Light/Dark) and Theme (Garden/Dusk) and updates theme state on selection', async () => {
    const wrapper = mountThemeMenu()
    try {
      await flush()

      const text = document.body.textContent ?? ''
      expect(text).toContain('Appearance')
      expect(text).toContain('System')
      expect(text).toContain('Light')
      expect(text).toContain('Dark')
      expect(text).toContain('Theme')
      expect(text).toContain('Garden')
      expect(text).toContain('Dusk')

      const items = Array.from(document.body.querySelectorAll('[role="menuitemradio"]')) as HTMLElement[]
      const darkItem = items.find((el) => el.textContent?.includes('Dark'))
      const lightItem = items.find((el) => el.textContent?.includes('Light'))
      const duskItem = items.find((el) => el.textContent?.includes('Dusk'))

      expect(darkItem).toBeDefined()
      expect(lightItem).toBeDefined()
      expect(duskItem).toBeDefined()

      darkItem!.click()
      await flush()
      expect(useTheme().colorMode.value).toBe('dark')
      expect(document.documentElement.dataset.colorMode).toBe('dark')

      lightItem!.click()
      await flush()
      expect(useTheme().colorMode.value).toBe('light')
      expect(document.documentElement.dataset.colorMode).toBe('light')

      duskItem!.click()
      await flush()
      expect(useTheme().theme.value).toBe('dusk')
      expect(document.documentElement.dataset.theme).toBe('dusk')
    } finally {
      wrapper.unmount()
    }
  })
})
