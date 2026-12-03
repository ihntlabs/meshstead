import { Activity, Bell, BookOpen, Box, Brain, Cable, CalendarClock, Globe, KeyRound, LogIn, Network, Plug, Send, Settings2, ShieldCheck, Sparkles, Users } from '@lucide/vue'
import type { Component } from 'vue'
import { nouns, sentenceCase } from '@/shared/nouns'

export type SettingsLink = { to: string; label: string; icon: Component }

/** Settings that belong to the signed-in person only. */
export const personalLinks: SettingsLink[] = [
  { to: '/settings/approvals', label: 'Always allowed', icon: ShieldCheck },
  { to: '/settings/channels', label: 'Channels', icon: Send },
  { to: '/settings/connections', label: 'Connections', icon: Cable },
  { to: '/settings/jobs', label: 'Jobs', icon: CalendarClock },
  { to: '/settings/memory', label: 'Memory', icon: Brain },
  { to: '/settings/network', label: 'Network activity', icon: Globe },
  { to: '/settings/notifications', label: 'Notifications', icon: Bell },
  { to: '/settings/secrets', label: 'Secrets', icon: KeyRound },
  { to: '/settings/sign-in', label: 'Sign-in', icon: LogIn },
  { to: '/settings/skills', label: 'Skills', icon: BookOpen },
]

/** Settings that belong to the whole org; only admins can see this section. */
export const orgLinks: SettingsLink[] = [
  { to: '/admin/people', label: 'People', icon: Users },
  { to: '/admin/agents', label: 'Agents', icon: Sparkles },
  { to: '/admin/channels', label: 'Channels', icon: Send },
  { to: '/admin/providers', label: 'Model keys', icon: KeyRound },
  { to: '/admin/rooms', label: sentenceCase(nouns.sharedRooms), icon: Settings2 },
  { to: '/admin/usage', label: 'Usage', icon: Activity },
  { to: '/admin/sandbox', label: 'Sandbox', icon: Box },
  { to: '/admin/integrations', label: 'Integrations', icon: Plug },
  { to: '/admin/network', label: 'Network', icon: Network },
  { to: '/admin/approvals', label: 'Always allowed (everyone)', icon: ShieldCheck },
]

/** The sidebar's middle area shows the settings menu on these pages instead of the rooms. */
export function isSettingsPath(path: string): boolean {
  return path === '/settings' || path.startsWith('/settings/') || path.startsWith('/admin/')
}
