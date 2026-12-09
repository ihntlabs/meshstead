import { useEventListener, useLocalStorage } from '@vueuse/core'
import { readonly } from 'vue'

/** Every theme is a block of token values in main.css, picked by `data-theme` on <html>. */
export const THEMES = [
  { id: 'garden', label: 'Garden', hint: 'Fern and honey' },
  { id: 'dusk', label: 'Dusk', hint: 'Violet and ember' },
] as const
export type ThemeId = (typeof THEMES)[number]['id']

export const DEFAULT_THEME: ThemeId = 'garden'
export const THEME_STORAGE_KEY = 'meshstead.theme'

const isTheme = (value: unknown): value is ThemeId => THEMES.some((t) => t.id === value)

const current = useLocalStorage<ThemeId>(THEME_STORAGE_KEY, DEFAULT_THEME, {
  writeDefaults: false,
  flush: 'sync',
  serializer: {
    read: (value) => (isTheme(value) ? value : DEFAULT_THEME),
    write: (value) => value,
  },
})

/** The theme this browser chose before, or the default. */
export function storedTheme(): ThemeId {
  try {
    const value = localStorage.getItem(THEME_STORAGE_KEY)
    return isTheme(value) ? value : DEFAULT_THEME
  } catch {
    return DEFAULT_THEME
  }
}

/** The browser's own chrome (address bar, task switcher) takes the page background of the theme in use. */
export function syncThemeColor() {
  const background = getComputedStyle(document.documentElement).getPropertyValue('--background').trim()
  if (!background) return
  for (const meta of document.querySelectorAll('meta[name="theme-color"]')) meta.setAttribute('content', background)
}

function apply(id: ThemeId) {
  document.documentElement.dataset.theme = id
  syncThemeColor()
}

let watchingScheme = false

/** Call once before the app mounts: applies the stored theme and keeps theme-color right when the device flips light/dark. */
export function initTheme() {
  current.value = storedTheme()
  apply(current.value)
  if (!watchingScheme && typeof matchMedia === 'function') {
    watchingScheme = true
    useEventListener(matchMedia('(prefers-color-scheme: dark)'), 'change', syncThemeColor)
  }
}

export function setTheme(id: ThemeId) {
  if (!isTheme(id)) return
  current.value = id
  apply(id)
}

export function useTheme() {
  return { theme: readonly(current), themes: THEMES, setTheme }
}
