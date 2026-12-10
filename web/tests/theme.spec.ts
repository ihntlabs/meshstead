import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  COLOR_MODE_STORAGE_KEY,
  DEFAULT_COLOR_MODE,
  DEFAULT_THEME,
  initTheme,
  resolvedColorMode,
  setColorMode,
  setTheme,
  storedColorMode,
  storedTheme,
  THEME_STORAGE_KEY,
  useTheme,
} from '@/shared/lib/theme'

const root = document.documentElement
const themeColor = () => Array.from(document.querySelectorAll('meta[name="theme-color"]')).map((m) => m.getAttribute('content'))

function mockMatchMedia(initialMatches = false) {
  let matches = initialMatches
  const listeners = new Set<(event: MediaQueryListEvent) => void>()
  const mql = {
    get matches() {
      return matches
    },
    media: '(prefers-color-scheme: dark)',
    onchange: null,
    addEventListener: vi.fn((type: string, listener: EventListenerOrEventListenerObject) => {
      if (type === 'change' && typeof listener === 'function') {
        listeners.add(listener as (event: MediaQueryListEvent) => void)
      }
    }),
    removeEventListener: vi.fn((type: string, listener: EventListenerOrEventListenerObject) => {
      if (type === 'change' && typeof listener === 'function') {
        listeners.delete(listener as (event: MediaQueryListEvent) => void)
      }
    }),
    addListener: vi.fn(),
    removeListener: vi.fn(),
    dispatchEvent: vi.fn(),
  } as unknown as MediaQueryList

  vi.stubGlobal('matchMedia', vi.fn(() => mql))

  return {
    mql,
    triggerChange(nextMatches: boolean) {
      matches = nextMatches
      const event = { matches: nextMatches, media: '(prefers-color-scheme: dark)' } as MediaQueryListEvent
      for (const listener of listeners) listener(event)
    },
  }
}

describe('theme', () => {
  beforeEach(() => {
    localStorage.clear()
    delete root.dataset.theme
    delete root.dataset.colorMode
    document.head.innerHTML =
      '<meta name="theme-color" content="#f5f6f0" media="(prefers-color-scheme: light)"><meta name="theme-color" content="#181c17" media="(prefers-color-scheme: dark)">'
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    root.style.removeProperty('--background')
  })

  it('garden_is_the_default_when_nothing_is_stored', () => {
    initTheme()
    expect(DEFAULT_THEME).toBe('garden')
    expect(useTheme().theme.value).toBe('garden')
    expect(root.dataset.theme).toBe('garden')
  })

  it('choosing_a_theme_applies_it_and_stores_it', () => {
    initTheme()
    setTheme('dusk')
    expect(root.dataset.theme).toBe('dusk')
    expect(useTheme().theme.value).toBe('dusk')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('dusk')
  })

  it('the_stored_theme_comes_back_on_the_next_visit', () => {
    localStorage.setItem(THEME_STORAGE_KEY, 'dusk')
    initTheme()
    expect(useTheme().theme.value).toBe('dusk')
    expect(root.dataset.theme).toBe('dusk')
  })

  it('a_stored_value_that_is_not_a_theme_falls_back_to_the_default', () => {
    localStorage.setItem(THEME_STORAGE_KEY, 'neon')
    expect(storedTheme()).toBe('garden')
    initTheme()
    expect(root.dataset.theme).toBe('garden')
  })

  it('a_name_that_is_not_a_theme_is_never_applied_or_stored', () => {
    initTheme()
    setTheme('neon' as never)
    expect(root.dataset.theme).toBe('garden')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBeNull()
  })

  it('blocked_storage_does_not_break_reading_or_choosing', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new DOMException('blocked', 'SecurityError')
    })
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('full', 'QuotaExceededError')
    })
    expect(storedTheme()).toBe('garden')
    expect(storedColorMode()).toBe('system')
    expect(() => initTheme()).not.toThrow()
    expect(() => setTheme('dusk')).not.toThrow()
    expect(() => setColorMode('dark')).not.toThrow()
    expect(root.dataset.theme).toBe('dusk')
    expect(root.dataset.colorMode).toBe('dark')
  })

  it('theme_color_follows_the_page_background', () => {
    initTheme()
    root.style.setProperty('--background', '#17141f')
    setTheme('dusk')
    expect(themeColor()).toEqual(['#17141f', '#17141f'])
  })

  it('system_color_mode_is_default_and_follows_light_dark_overrides', () => {
    mockMatchMedia(false)
    initTheme()
    expect(DEFAULT_COLOR_MODE).toBe('system')
    expect(useTheme().colorMode.value).toBe('system')
    expect(resolvedColorMode.value).toBe('light')
    expect(root.dataset.colorMode).toBe('light')

    setColorMode('dark')
    expect(useTheme().colorMode.value).toBe('dark')
    expect(resolvedColorMode.value).toBe('dark')
    expect(root.dataset.colorMode).toBe('dark')
    expect(localStorage.getItem(COLOR_MODE_STORAGE_KEY)).toBe('dark')

    setColorMode('light')
    expect(useTheme().colorMode.value).toBe('light')
    expect(resolvedColorMode.value).toBe('light')
    expect(root.dataset.colorMode).toBe('light')
    expect(localStorage.getItem(COLOR_MODE_STORAGE_KEY)).toBe('light')
  })

  it('invalid_color_mode_falls_back_to_system_and_is_never_stored', () => {
    localStorage.setItem(COLOR_MODE_STORAGE_KEY, 'sepia')
    expect(storedColorMode()).toBe('system')
    initTheme()
    expect(useTheme().colorMode.value).toBe('system')

    setColorMode('sepia' as never)
    expect(useTheme().colorMode.value).toBe('system')
    expect(localStorage.getItem(COLOR_MODE_STORAGE_KEY)).toBe('sepia')
  })

  it('live_matchMedia_listener_tracks_os_changes_only_in_system_mode_without_duplicate_listeners', () => {
    const mm = mockMatchMedia(false)
    initTheme()
    initTheme()
    expect(mm.mql.addEventListener).toHaveBeenCalledTimes(1)

    root.style.setProperty('--background', '#181c17')
    mm.triggerChange(true)
    expect(resolvedColorMode.value).toBe('dark')
    expect(root.dataset.colorMode).toBe('dark')
    expect(themeColor()).toEqual(['#181c17', '#181c17'])

    // Explicit light mode ignores OS dark changes.
    setColorMode('light')
    mm.triggerChange(false)
    mm.triggerChange(true)
    expect(resolvedColorMode.value).toBe('light')
    expect(root.dataset.colorMode).toBe('light')

    // Switching back to system picks up the latest OS preference.
    setColorMode('system')
    expect(resolvedColorMode.value).toBe('dark')
    expect(root.dataset.colorMode).toBe('dark')
  })
})
