import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DEFAULT_THEME, initTheme, setTheme, storedTheme, THEME_STORAGE_KEY, useTheme } from '@/shared/lib/theme'

const root = document.documentElement
const themeColor = () => Array.from(document.querySelectorAll('meta[name="theme-color"]')).map((m) => m.getAttribute('content'))

describe('theme', () => {
  beforeEach(() => {
    localStorage.clear()
    delete root.dataset.theme
    document.head.innerHTML =
      '<meta name="theme-color" content="#f5f6f0" media="(prefers-color-scheme: light)"><meta name="theme-color" content="#181c17" media="(prefers-color-scheme: dark)">'
  })
  afterEach(() => {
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
    expect(() => initTheme()).not.toThrow()
    expect(() => setTheme('dusk')).not.toThrow()
    expect(root.dataset.theme).toBe('dusk') // still applied for this visit
  })

  it('theme_color_follows_the_page_background', () => {
    initTheme()
    root.style.setProperty('--background', '#17141f')
    setTheme('dusk')
    expect(themeColor()).toEqual(['#17141f', '#17141f'])
  })
})
