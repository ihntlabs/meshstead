import {
  BarChart3,
  BookOpen,
  Calendar,
  CheckSquare,
  Gauge,
  Heart,
  Home,
  LayoutGrid,
  Sparkles,
  Sprout,
  Wallet,
  Wrench,
} from '@lucide/vue'
import type { Component } from 'vue'
import type { AppIconName, AppScopeKind } from '../types'

const ICON_MAP: Record<AppIconName, Component> = {
  'layout-grid': LayoutGrid,
  sprout: Sprout,
  wallet: Wallet,
  calendar: Calendar,
  gauge: Gauge,
  'check-square': CheckSquare,
  'bar-chart': BarChart3,
  wrench: Wrench,
  sparkles: Sparkles,
  home: Home,
  'book-open': BookOpen,
  heart: Heart,
}

export const APP_ICON_LABELS: Record<AppIconName, string> = {
  'layout-grid': 'Grid',
  sprout: 'Garden',
  wallet: 'Budget',
  calendar: 'Calendar',
  gauge: 'Status',
  'check-square': 'Checklist',
  'bar-chart': 'Chart',
  wrench: 'Tools',
  sparkles: 'Spark',
  home: 'Home',
  'book-open': 'Reading',
  heart: 'Health',
}

export function resolveAppIcon(name: string | null | undefined): Component {
  if (name && name in ICON_MAP) return ICON_MAP[name as AppIconName]
  return LayoutGrid
}

export function scopeLabel(scopeKind: AppScopeKind, groupNames: readonly string[] = []): string {
  if (scopeKind === 'Personal') return 'Just me'
  if (scopeKind === 'Org') return 'Everyone'
  if (groupNames.length === 1) return groupNames[0]!
  if (groupNames.length > 1) return `${groupNames[0]} +${groupNames.length - 1}`
  return 'Group'
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 1024) return `${Math.max(0, Math.round(bytes || 0))} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(bytes < 10 * 1024 ? 1 : 0)} KiB`
  return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`
}
