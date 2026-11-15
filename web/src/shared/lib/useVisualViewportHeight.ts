import { onScopeDispose } from 'vue'

/** The CSS variable the app shell sizes itself by. */
export const APP_HEIGHT_VAR = '--app-height'

/** Losing more height than this means the on-screen keyboard is up; smaller losses are overlays such as the iPad shortcut bar. (Toolbar moves change the layout and visual heights together, so they lose nothing.) */
const KEYBOARD_THRESHOLD = 120

/**
 * Keeps `--app-height` equal to the visual viewport, which (unlike `dvh`) shrinks for the on-screen keyboard,
 * so the composer at the bottom of the page is never left underneath it. Does nothing where there is no
 * `visualViewport`; the shell then falls back to `100dvh`. While the user is pinch-zoomed the visual viewport is
 * smaller only because of the zoom, so it is left alone (the variable keeps its last value).
 */
export function useVisualViewportHeight() {
  const vv = typeof window === 'undefined' ? undefined : window.visualViewport
  if (!vv) return
  const root = document.documentElement

  function update() {
    if (!vv || Math.abs(vv.scale - 1) > 0.01) return
    root.style.setProperty(APP_HEIGHT_VAR, `${vv.height}px`)
    // iOS scrolls the page up to make room for the keyboard and leaves it offset: put it back.
    if (window.innerHeight - vv.height > KEYBOARD_THRESHOLD) window.scrollTo(0, 0)
  }

  update()
  vv.addEventListener('resize', update)
  vv.addEventListener('scroll', update)
  onScopeDispose(() => {
    vv.removeEventListener('resize', update)
    vv.removeEventListener('scroll', update)
    root.style.removeProperty(APP_HEIGHT_VAR)
  })
}
