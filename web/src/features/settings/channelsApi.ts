import { api } from '@/shared/api/client'

export type MyAgentBotView = {
  agentId: string
  agentDisplayName: string
  botHandle: string | null
  activated: boolean
  openUrl: string | null
}

export type MyChannelView = {
  channelId: string
  displayName: string
  configured: boolean
  botHandle: string | null
  threadedMode: boolean
  linked: boolean
  deliveryEnabled: boolean
  externalDisplay: string | null
  linkedAt: string | null
  lastDeliveredAt: string | null
  activeAgentId: string | null
  activeRoomName: string | null
  activeThreadTitle: string | null
  agentBots: MyAgentBotView[]
  botInviteUrl?: string | null
}

export type LinkCodeView = {
  code: string
  deepLinkUrl: string
  expiresAt: string
}

export type TestChannelResult = {
  sent: boolean
  error: string | null
}

export const listMyChannels = () => api<MyChannelView[]>('/api/me/channels')

export const createChannelLinkCode = (channelId: string, agentId?: string) =>
  api<LinkCodeView>(
    `/api/me/channels/${encodeURIComponent(channelId)}/link-code${agentId ? `?agentId=${encodeURIComponent(agentId)}` : ''}`,
    { method: 'POST' },
  )

export const setChannelDelivery = (channelId: string, enabled: boolean) =>
  api(`/api/me/channels/${encodeURIComponent(channelId)}/delivery`, { method: 'PUT', body: { enabled } })

export const setChannelDefaultAgent = (channelId: string, agentId: string) =>
  api(`/api/me/channels/${encodeURIComponent(channelId)}/default-agent`, { method: 'PUT', body: { agentId } })

export const sendChannelTest = (channelId: string) =>
  api<TestChannelResult>(`/api/me/channels/${encodeURIComponent(channelId)}/test`, { method: 'POST' })

export const unlinkChannel = (channelId: string) =>
  api(`/api/me/channels/${encodeURIComponent(channelId)}`, { method: 'DELETE' })
