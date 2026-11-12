import { Activity, Box, KeyRound, Settings2, ShieldCheck, Sparkles, Users } from '@lucide/vue'
import type { Component } from 'vue'

export type SettingsLink = { to: string; label: string; icon: Component }

/** Settings that belong to the signed-in person only. */
export const personalLinks: SettingsLink[] = [
  { to: '/settings/approvals', label: 'Always allowed', icon: ShieldCheck },
]

/** Settings that belong to the whole circle; only admins can see this group. */
export const circleLinks: SettingsLink[] = [
  { to: '/admin/people', label: 'People', icon: Users },
  { to: '/admin/agents', label: 'Agents', icon: Sparkles },
  { to: '/admin/providers', label: 'Model keys', icon: KeyRound },
  { to: '/admin/rooms', label: 'Shared rooms', icon: Settings2 },
  { to: '/admin/usage', label: 'Usage', icon: Activity },
  { to: '/admin/sandbox', label: 'Sandbox', icon: Box },
  { to: '/admin/approvals', label: 'Always allowed (everyone)', icon: ShieldCheck },
]

/** The sidebar's middle area shows the settings menu on these pages instead of the rooms. */
export function isSettingsPath(path: string): boolean {
  return path === '/settings' || path.startsWith('/settings/') || path.startsWith('/admin/')
}
