import type { AppIconName, AppScopeKind } from '../types'

export const APP_BUILDER_SCOPE_HINT =
  'Built for focused trackers, planners, calculators, and status dashboards saved in a small shared data store (no external backend or CDN calls).'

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
    description: 'Planting dates, watering cadence, and harvest logs.',
    prompt:
      'Build a Garden Tracker where I can add beds or plants with planting date, watering interval, next due date, and quick harvest weight notes. Show what needs water today and a simple seasonal harvest total.',
  },
  {
    id: 'household-budget',
    label: 'Household Budget',
    icon: 'wallet',
    description: 'Monthly categories, expenses, and savings targets.',
    prompt:
      'Build a Household Budget tracker with monthly spending categories, quick expense entry, category progress bars, and a savings target summary. Include a month selector so prior months stay saved.',
  },
  {
    id: 'meal-planner',
    label: 'Weekly Meal Planner',
    icon: 'calendar',
    description: 'Seven-day meal grid with an auto-compiled grocery list.',
    prompt:
      'Build a Weekly Meal Planner with a Monday to Sunday grid for breakfast, lunch, and dinner, a list of favorite recipes with ingredients, and a button to build a checkable grocery list from the week.',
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
 * Explicitly states sandbox and storage limits so agents stay inside supported scope.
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
    'Environment and scope limits:',
    '- Single self-contained HTML file (<= 2 MiB) with inline CSS and JavaScript only.',
    '- No external CDNs, external fonts, or network fetch() calls (connect-src \'none\').',
    '- Shared JSON key-value persistence only via window.meshstead.storage (get, set, delete, list), up to 200 keys x 64 KiB each. No SQL database, server routes, or custom backend.',
    '- Use Meshstead theme CSS variables (--color-background-primary, --color-background-secondary, --color-text-primary, --color-text-secondary, --color-border-primary, --color-background-inverse, --font-sans, --font-mono, --border-radius-md) and listen to window.meshstead.onThemeChange for light/dark updates.',
    '',
    'Scope check:',
    'Meshstead Apps are built for focused trackers, planners, calculators, and status dashboards. They are not CRMs, ERPs, multi-table relational business apps, or public websites. If this idea goes beyond those limits, tell me upfront before writing code and propose either a focused mini-app subset or a standalone project.',
    '',
    'Workflow:',
    '1. Call tool_search("app") to load the Meshstead App tools.',
    '2. Build clean, mobile-friendly HTML/CSS/JS that saves all state in window.meshstead.storage and handles empty/error states.',
    '3. Publish the finished app with app_publish using the requested sharing scope above, then share the link.',
  ].join('\n')
}

export function buildAppEditPrompt(app: { name: string; slug: string; id: string; currentVersion: number }): string {
  return [
    `Update my Meshstead App "${app.name}" (slug: ${app.slug}, current version: v${app.currentVersion}).`,
    '',
    'Remember the environment limits: single self-contained HTML file (<= 2 MiB), inline CSS/JS only, no external CDNs or fetch() calls (connect-src \'none\'), and window.meshstead.storage JSON key-value persistence (up to 200 keys x 64 KiB; no SQL or custom backend).',
    'Meshstead Apps are for focused trackers, planners, calculators, and status dashboards, not CRMs, ERPs, or multi-table business backends.',
    '',
    'Call tool_search("app") to load the app tools, inspect the current app, and ask what changes I want before publishing the next version.',
  ].join('\n')
}
