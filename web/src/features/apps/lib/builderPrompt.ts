import type { AppIconName, AppScopeKind, AppStorageLimitsView } from '../types'

export const DEFAULT_APP_STORAGE_LIMITS: AppStorageLimitsView = {
  maxDatabaseBytes: 256 * 1024 * 1024,
  maxFileBytes: 15 * 1024 * 1024,
  maxFilesPerApp: 250,
  maxTotalFileBytesPerApp: 500 * 1024 * 1024,
}

export function formatStorageBytes(bytes: number): string {
  const gib = 1024 * 1024 * 1024
  const mib = 1024 * 1024
  const kib = 1024
  const fmt = (unit: number, suffix: string) => {
    const val = bytes / unit
    return bytes % unit === 0 ? `${val} ${suffix}` : `${Number(val.toFixed(1))} ${suffix}`
  }
  if (bytes >= gib) return fmt(gib, 'GiB')
  if (bytes >= mib) return fmt(mib, 'MiB')
  if (bytes >= kib) return fmt(kib, 'KiB')
  return `${bytes} B`
}

export function formatAppBuilderScopeHint(limits?: AppStorageLimitsView | null): string {
  const active = limits ?? DEFAULT_APP_STORAGE_LIMITS
  const db = formatStorageBytes(active.maxDatabaseBytes)
  const files = formatStorageBytes(active.maxTotalFileBytesPerApp)
  return `Built for trackers, planners, calculators, and status dashboards with SQLite (${db}), photos and files (${files}), and Shared Lists access. Apps run offline in a sandbox with no custom backend server process, public website hosting, or external CDN calls.`
}

export const APP_BUILDER_SCOPE_HINT = formatAppBuilderScopeHint(DEFAULT_APP_STORAGE_LIMITS)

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

export const APP_EDIT_QUICK_CHIPS: readonly string[] = [
  'Fix a mobile layout issue',
  'Add a filter or summary view',
  'Move saved data to SQLite',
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
 * Generates a concise chat draft for building a Meshstead App.
 * Agents load full runtime limits and API contracts from tool_search("app").
 */
export function buildAppBuilderPrompt({ idea, scopeKind, groupIds = [], groupNames = [] }: BuildAppPromptInput): string {
  const trimmedIdea = idea.trim()
  const targetScope = formatTargetScope(scopeKind, groupIds, groupNames)

  return [
    `Build a Meshstead App for me (share with: ${targetScope}): ${trimmedIdea}`,
    'Use tool_search("app") to load the Meshstead App tools and check the runtime limits before starting.',
  ].join('\n')
}

/**
 * Generates a concise chat draft for updating an existing Meshstead App.
 * Agents discover source workspace paths and limits via tool_search("app") / app_list.
 */
export function buildAppEditPrompt(
  app: { name: string; slug: string; id: string; currentVersion: number; sourceWorkspacePath?: string | null },
  changeNote?: string,
): string {
  const note = changeNote?.trim()
  if (note) {
    return `Update my Meshstead App "${app.name}" (slug: ${app.slug}): ${note}. Use tool_search("app") to inspect and republish it.`
  }
  return `I want to update my Meshstead App "${app.name}" (slug: ${app.slug}). Use tool_search("app") to inspect it first.`
}
