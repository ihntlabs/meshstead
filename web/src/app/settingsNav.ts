import { Blocks, Brain, Building2, CalendarClock, KeyRound, Laptop, Plug, ShieldCheck, Sparkles, UserCog, Users } from '@lucide/vue'
import type { Component } from 'vue'

export type SettingsLink = { to: string; label: string; icon: Component }

/** Personal settings belonging solely to the signed-in person (zero organization admin tabs). */
export const personalLinks: SettingsLink[] = [
  { to: '/settings/account', label: 'Account & Security', icon: UserCog },
  { to: '/settings/integrations', label: 'Connected Accounts', icon: Plug },
  { to: '/settings/credentials', label: 'Secrets & API Keys', icon: KeyRound },
  { to: '/settings/devices', label: 'Devices', icon: Laptop },
  { to: '/settings/memory', label: 'Memory & Skills', icon: Brain },
  { to: '/settings/jobs', label: 'Jobs & Safety', icon: CalendarClock },
]

/** Organization-wide administration; only admins see this section. */
export const orgLinks: SettingsLink[] = [
  { to: '/admin/org', label: 'Organization & Access', icon: Building2 },
  { to: '/admin/people', label: 'Members & Rooms', icon: Users },
  { to: '/admin/agents', label: 'Agents & Models', icon: Sparkles },
  { to: '/admin/integrations', label: 'Integrations & Bots', icon: Blocks },
  { to: '/admin/infrastructure', label: 'Infrastructure & Safety', icon: ShieldCheck },
]

/** The sidebar's middle area shows the settings menu on these pages instead of the rooms. */
export function isSettingsPath(path: string): boolean {
  return path === '/settings' || path.startsWith('/settings/') || path.startsWith('/admin/')
}
