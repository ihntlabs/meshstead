export type HostThemeMode = 'light' | 'dark'

/** Reads the active Meshstead color mode from `<html data-color-mode>` or `.dark`. */
export function readHostTheme(): HostThemeMode {
  if (typeof document === 'undefined') return 'light'
  const root = document.documentElement
  if (root.dataset.colorMode === 'dark' || root.classList.contains('dark')) return 'dark'
  return 'light'
}

const TOKEN_MAP: ReadonlyArray<readonly [sepVar: string, hostVar: string]> = [
  ['--color-background-primary', '--card'],
  ['--color-background-secondary', '--muted'],
  ['--color-background-tertiary', '--background'],
  ['--color-background-inverse', '--primary'],
  ['--color-text-primary', '--card-foreground'],
  ['--color-text-secondary', '--muted-foreground'],
  ['--color-text-tertiary', '--foreground'],
  ['--color-text-inverse', '--primary-foreground'],
  ['--color-text-info', '--status-info'],
  ['--color-text-success', '--status-success'],
  ['--color-text-warning', '--status-warning'],
  ['--color-text-danger', '--destructive'],
  ['--color-border-primary', '--border'],
  ['--color-border-secondary', '--input'],
  ['--color-border-danger', '--destructive'],
  ['--color-ring-primary', '--ring'],
  ['--color-ring-danger', '--destructive'],
  ['--font-sans', '--font-body'],
  ['--font-mono', '--font-code'],
  ['--border-radius-md', '--radius'],
]

/** Computes SEP-1865 `hostContext.styles.variables` from Meshstead's live CSS custom properties. */
export function readHostStyleVariables(): Record<string, string> {
  if (typeof document === 'undefined' || typeof getComputedStyle !== 'function') return {}
  const style = getComputedStyle(document.documentElement)
  const variables: Record<string, string> = {}
  for (const [sepVar, hostVar] of TOKEN_MAP) {
    const value = style.getPropertyValue(hostVar).trim()
    if (value) variables[sepVar] = value
  }
  return variables
}
