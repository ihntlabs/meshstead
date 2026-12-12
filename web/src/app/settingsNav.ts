import { Brain, CalendarClock, Globe, Laptop, Plug, ShieldCheck, Sparkles, UserCog, Users } from '@lucide/vue'
import type { Component } from 'vue'

export type SettingsLink = { to: string; label: string; icon: Component }

/** Settings that belong to the signed-in person (with admin tabs unlocked on the same coherent screens when signed in as Admin). */
export const personalLinks: SettingsLink[] = [
  { to: '/settings/account', label: 'Account & Channels', icon: UserCog },
  { to: '/settings/devices', label: 'Devices', icon: Laptop },
  { to: '/settings/jobs', label: 'Jobs', icon: CalendarClock },
  { to: '/settings/memory', label: 'Knowledge, Memory & Skills', icon: Brain },
  { to: '/settings/integrations', label: 'Integrations & Credentials', icon: Plug },
  { to: '/settings/workspace', label: 'Workspace & Network', icon: Globe },
  { to: '/settings/safety', label: 'Safety & Approvals', icon: ShieldCheck },
]

/** Organization-wide directory and agent configuration; only admins see this section. */
export const orgLinks: SettingsLink[] = [
  { to: '/admin/people', label: 'Members & Rooms', icon: Users },
  { to: '/admin/agents', label: 'Agents, Models & Usage', icon: Sparkles },
]

/** The sidebar's middle area shows the settings menu on these pages instead of the rooms. */
export function isSettingsPath(path: string): boolean {
  return path === '/settings' || path.startsWith('/settings/') || path.startsWith('/admin/')
}
