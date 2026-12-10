import { useEventListener, useLocalStorage } from '@vueuse/core'
import { computed, readonly, ref } from 'vue'

/** Every theme is a block of token values in main.css, picked by `data-theme` on <html>. */
export const THEMES = [
  { id: 'garden', label: 'Garden', hint: 'Fern and honey' },
  { id: 'dusk', label: 'Dusk', hint: 'Violet and ember' },
] as const
export type ThemeId = (typeof THEMES)[number]['id']

export const DEFAULT_THEME: ThemeId = 'garden'
export const THEME_STORAGE_KEY = 'meshstead.theme'

export const COLOR_MODES = [
  { id: 'system', label: 'System' },
  { id: 'light', label: 'Light' },
  { id: 'dark', label: 'Dark' },
] as const
export type ColorMode = (typeof COLOR_MODES)[number]['id']
export type ResolvedColorMode = 'light' | 'dark'

export const DEFAULT_COLOR_MODE: ColorMode = 'system'
export const COLOR_MODE_STORAGE_KEY = 'meshstead.colorMode'

const isTheme = (value: unknown): value is ThemeId => THEMES.some((t) => t.id === value)
const isColorMode = (value: unknown): value is ColorMode => COLOR_MODES.some((m) => m.id === value)

const current = useLocalStorage<ThemeId>(THEME_STORAGE_KEY, DEFAULT_THEME, {
  writeDefaults: false,
  flush: 'sync',
  serializer: {
    read: (value) => (isTheme(value) ? value : DEFAULT_THEME),
    write: (value) => value,
  },
})

const currentColorMode = ref<ColorMode>(DEFAULT_COLOR_MODE)

const systemDark = ref(typeof matchMedia === 'function' ? Boolean(matchMedia('(prefers-color-scheme: dark)')?.matches) : false)

export const resolvedColorMode = computed<ResolvedColorMode>(() =>
  currentColorMode.value === 'system' ? (systemDark.value ? 'dark' : 'light') : currentColorMode.value,
)

/** The theme this browser chose before, or the default. */
export function storedTheme(): ThemeId {
  try {
    const value = localStorage.getItem(THEME_STORAGE_KEY)
    return isTheme(value) ? value : DEFAULT_THEME
  } catch {
    return DEFAULT_THEME
  }
}

/** The appearance mode this browser chose before, or the default ('system'). */
export function storedColorMode(): ColorMode {
  try {
    const value = localStorage.getItem(COLOR_MODE_STORAGE_KEY)
    return isColorMode(value) ? value : DEFAULT_COLOR_MODE
  } catch {
    return DEFAULT_COLOR_MODE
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
  document.documentElement.dataset.colorMode = resolvedColorMode.value
  syncThemeColor()
}

let watchedMql: MediaQueryList | null = null
let stopWatchingScheme: (() => void) | null = null

/** Call once before the app mounts: applies the stored theme/color mode and keeps them synced when the device flips light/dark. */
export function initTheme() {
  if (typeof matchMedia === 'function') {
    const mql = matchMedia('(prefers-color-scheme: dark)')
    systemDark.value = Boolean(mql?.matches)
    if (mql && mql !== watchedMql) {
      stopWatchingScheme?.()
      watchedMql = mql
      stopWatchingScheme = useEventListener(mql, 'change', (event: MediaQueryListEvent) => {
        systemDark.value = event.matches
        apply(current.value)
      })
    }
  }
  current.value = storedTheme()
  currentColorMode.value = storedColorMode()
  apply(current.value)
}

export function setTheme(id: ThemeId) {
  if (!isTheme(id)) return
  current.value = id
  apply(id)
}

export function setColorMode(mode: ColorMode) {
  if (!isColorMode(mode)) return
  currentColorMode.value = mode
  try {
    localStorage.setItem(COLOR_MODE_STORAGE_KEY, mode)
  } catch {
    // ignore storage errors (e.g. private browsing quota)
  }
  apply(current.value)
}

export function useTheme() {
  return {
    theme: readonly(current),
    themes: THEMES,
    setTheme,
    colorMode: readonly(currentColorMode),
    colorModes: COLOR_MODES,
    resolvedColorMode,
    setColorMode,
  }
}
