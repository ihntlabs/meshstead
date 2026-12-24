import type { AppIconName, AppScopeKind } from '../types'

export const APP_BUILDER_SCOPE_HINT =
  'Built for trackers, planners, calculators, and status dashboards with SQLite (50 MiB), photos and files (50 MiB), and Shared Lists access. Apps run offline in a sandbox with no custom backend server process, public website hosting, or external CDN calls.'

export interface AppStarterTemplate {
  id: string
  label: string
  icon: AppIconName
  description: string
  prompt: string
}

export const APP_STARTER_TEMPLATES: readonly AppStarterTemplate[] = [
  {
    id: 'garden-tracker',
    label: 'Garden Tracker',
    icon: 'sprout',
    description: 'SQLite planting logs, watering schedules, and bed photos.',
    prompt:
      'Build a Garden Tracker stored in SQLite (window.meshstead.db) where I can add beds and plants with planting date, watering interval, next due date, and harvest weight notes. Attach bed or crop photos using window.meshstead.files, and show what needs water today plus seasonal harvest totals.',
  },
  {
    id: 'household-budget',
    label: 'Household Budget',
    icon: 'wallet',
    description: 'Monthly SQLite ledger, category targets, and receipt uploads.',
    prompt:
      'Build a Household Budget tracker backed by SQLite (window.meshstead.db) with monthly spending categories, quick expense entry, category progress bars, and savings targets. Let me attach receipt photos or PDFs with window.meshstead.files and switch between prior months.',
  },
  {
    id: 'meal-planner',
    label: 'Weekly Meal Planner',
    icon: 'calendar',
    description: 'Seven-day meal grid that sends groceries to Shared Lists.',
    prompt:
      'Build a Weekly Meal Planner with a Monday to Sunday grid for breakfast, lunch, and dinner, favorite recipes stored in window.meshstead.db, and a button to send needed ingredients straight to a Meshstead Shared List via window.meshstead.lists.',
  },
  {
    id: 'homelab-status',
    label: 'Homelab Status',
    icon: 'gauge',
    description: 'Service checklist, backup dates, and maintenance log.',
    prompt:
      'Build a Homelab Status board to track self-hosted services (name, host, expected port, last checked date, status), backup verification dates, and a short maintenance changelog.',
  },
  {
    id: 'reading-habit-log',
    label: 'Reading & Habit Log',
    icon: 'book-open',
    description: 'Books in progress, daily habit streaks, and yearly count.',
    prompt:
      'Build a Reading & Habit Log with a shelf for books (want to read, reading, finished, rating, short note) plus a daily habit check-in grid that shows current streaks and yearly totals.',
  },
]

export interface BuildAppPromptInput {
  idea: string
  scopeKind: AppScopeKind
  groupIds?: readonly string[]
  groupNames?: readonly string[]
}

function formatTargetScope(
  scopeKind: AppScopeKind,
  groupIds: readonly string[],
  groupNames: readonly string[],
): string {
  if (scopeKind === 'Personal') return 'Personal (Just me)'
  if (scopeKind === 'Org') return 'Org (Everyone)'
  if (groupIds.length > 0) {
    const labels = groupIds.map((id, idx) => {
      const name = groupNames[idx]
      return name && name !== id ? `${name} (groupId: ${id})` : `groupId: ${id}`
    })
    return `Group (${labels.join(', ')})`
  }
  if (groupNames.length > 0) return `Group (${groupNames.join(', ')})`
  return 'Group'
}

/**
 * Generates the seeded chat prompt for building and publishing a persistent Meshstead App.
 * Explicitly states sandbox, storage, and bundling limits so agents stay inside supported scope.
 */
export function buildAppBuilderPrompt({ idea, scopeKind, groupIds = [], groupNames = [] }: BuildAppPromptInput): string {
  const trimmedIdea = idea.trim()
  const targetScope = formatTargetScope(scopeKind, groupIds, groupNames)

  return [
    'Build and publish a Meshstead App for me.',
    '',
    `Goal: ${trimmedIdea}`,
    `Sharing scope: ${targetScope}`,
    '',
    'Environment and built-in APIs:',
    '- Single self-contained HTML file or multi-file workspace project (e.g. my-app/index.html with relative CSS, JS, and PNG/JPEG/GIF/WebP assets). app_publish inlines local assets up to a 5 MiB final bundle (max 32 assets).',
    '- Offline sandbox (connect-src \'none\'): no external CDNs, external fonts, or network fetch() calls.',
    '- Per-app SQLite database via window.meshstead.db: query(sql, params?) and exec(sql, params?), up to 50 MiB, parameterized queries only. Use this for structured records, filters, and logs.',
    '- Per-app file and photo storage via window.meshstead.files: list(), upload(fileOrObj), getDataUrl(fileId), delete(fileId). Up to 5 MiB per file, 50 files and 50 MiB per app (PNG, JPEG, GIF, WebP, PDF, plain text, CSV, JSON; SVG is blocked).',
    '- Meshstead Shared Lists bridge via window.meshstead.lists: list(), addItem(listId, text), addItems(listId, texts) up to 25 items per call (30 writes/min).',
    '- Key-value settings store via window.meshstead.storage: get, set, delete, list (up to 200 keys x 64 KiB each).',
    '- Use Meshstead theme CSS variables (--color-background-primary, --color-background-secondary, --color-text-primary, --color-text-secondary, --color-border-primary, --color-background-inverse, --font-sans, --font-mono, --border-radius-md) and listen to window.meshstead.onThemeChange for light/dark updates.',
    '',
    'Scope check:',
    'Meshstead Apps run inside an offline iframe (connect-src \'none\'). They have no custom backend server process, no public unauthenticated websites, and are not enterprise CRMs or ERPs. If this request crosses those limits, tell me before writing code and propose a focused mini-app subset or a standalone project.',
    '',
    'Workflow:',
    '1. Call tool_search("app") to load the Meshstead App tools.',
    '2. Build a clean, mobile-friendly single-file or multi-file workspace app using window.meshstead.db, .files, .lists, or .storage as needed, with clear empty and error states.',
    '3. Publish the finished app with app_publish using the requested sharing scope above, then share the app link.',
  ].join('\n')
}

export function buildAppEditPrompt(app: {
  name: string
  slug: string
  id: string
  currentVersion: number
  sourceWorkspacePath?: string | null
}): string {
  const sourceLine = app.sourceWorkspacePath?.trim()
    ? `Source workspace: ${app.sourceWorkspacePath.trim()} (edit these files in place and pass this path to app_publish).`
    : 'No source workspace path is recorded for this app. Check app_list or recreate it in a workspace folder before republishing.'

  return [
    `Update my Meshstead App "${app.name}" (slug: ${app.slug}, current version: v${app.currentVersion}).`,
    sourceLine,
    '',
    'Environment limits: single HTML file or multi-file workspace project bundled by app_publish (<= 5 MiB final bundle, max 32 local assets), offline connect-src \'none\' iframe with no external CDNs or fetch() calls.',
    'Available APIs: window.meshstead.db (SQLite, 50 MiB), window.meshstead.files (photos/files, 5 MiB each / 50 MiB total, no SVG), window.meshstead.lists (Shared Lists bridge), and window.meshstead.storage (JSON KV, 200 keys x 64 KiB).',
    'Hard boundaries: no custom backend server process, no public unauthenticated websites, and no enterprise CRMs or ERPs.',
    '',
    'Call tool_search("app") to load the app tools, inspect the current app, and ask what changes I want before publishing the next version.',
  ].join('\n')
}
