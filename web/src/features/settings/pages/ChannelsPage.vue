<script setup lang="ts">
import { ExternalLink, Hash, MessageCircle, MessageSquare, Send } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import ChannelRailLayout, { type ChannelRailItem } from '../components/ChannelRailLayout.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Skeleton } from '@/shared/ui/skeleton'
import { createChannelLinkCode, listMyChannels, sendChannelTest, setChannelDefaultAgent, setChannelDelivery, unlinkChannel, type LinkCodeView } from '../channelsApi'

const route = useRoute()
const router = useRouter()
const queryClient = useQueryClient()
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agents = computed(() => agentsQuery.data.value ?? [])

const linkCodes = reactive<Record<string, LinkCodeView | null>>({})
const channelError = ref<string | null>(null)

const channelsQuery = useQuery({
  queryKey: keys.channels.mine(),
  queryFn: listMyChannels,
  refetchInterval: (query) => {
    const waiting = Object.entries(linkCodes).filter(([, code]) => code !== null)
    if (waiting.length === 0) return false
    const stillUnlinked = waiting.some(([id]) => {
      const ch = query.state.data?.find((c) => c.channelId === id)
      return ch && !ch.linked
    })
    return stillUnlinked ? 3000 : false
  },
})

const telegram = computed(() => channelsQuery.data.value?.find((c) => c.channelId === 'telegram') ?? null)
const discord = computed(() => channelsQuery.data.value?.find((c) => c.channelId === 'discord') ?? null)
const slack = computed(() => channelsQuery.data.value?.find((c) => c.channelId === 'slack') ?? null)

const railItems = computed<ChannelRailItem[]>(() => {
  const list = channelsQuery.data.value ?? []
  if (list.length === 0) {
    return [{ id: 'telegram', label: 'Telegram', statusLabel: 'Not set up', tone: 'muted', priority: 0 }]
  }
  return list
    .map((c) => ({
      id: c.channelId,
      label: c.displayName,
      statusLabel: c.linked ? 'Linked' : c.configured ? 'Available' : 'Not set up',
      tone: (c.linked ? 'active' : c.configured ? 'paused' : 'muted') as ChannelRailItem['tone'],
      priority: c.linked ? 2 : c.configured ? 1 : 0,
    }))
    .sort((a, b) => (b.priority - a.priority) || a.label.localeCompare(b.label))
})

const selectedChannelId = computed({
  get() {
    const q = typeof route.query.channel === 'string' ? route.query.channel : ''
    if (q && railItems.value.some((i) => i.id === q)) return q
    return railItems.value[0]?.id ?? 'telegram'
  },
  set(id: string) {
    void router.replace({ query: { ...route.query, channel: id } })
  },
})

const selectedChannel = computed(() => channelsQuery.data.value?.find((c) => c.channelId === selectedChannelId.value) ?? null)

const activeAgentDisplayFor = (agentId: string | null | undefined) => {
  if (!agentId) return null
  return agents.value.find((a) => a.id === agentId)?.displayName ?? agentId
}

const activeAgentDisplay = computed(() => activeAgentDisplayFor(telegram.value?.activeAgentId))
const discordActiveAgentDisplay = computed(() => activeAgentDisplayFor(discord.value?.activeAgentId))
const slackActiveAgentDisplay = computed(() => activeAgentDisplayFor(slack.value?.activeAgentId))

const loadError = computed(() => {
  const e = channelsQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your channel settings could not be loaded.'
})

function labelFor(channelId: string) {
  return channelsQuery.data.value?.find((c) => c.channelId === channelId)?.displayName ?? channelId
}

watch(
  () => (channelsQuery.data.value ?? []).map((c) => `${c.channelId}:${c.linked}`).join(','),
  () => {
    for (const ch of channelsQuery.data.value ?? []) {
      if (ch.linked && linkCodes[ch.channelId]) {
        linkCodes[ch.channelId] = null
        toast.success(`${ch.displayName} account linked.`)
      }
    }
  },
)

const linkMutation = useMutation({
  mutationFn: async (channelId: string) => {
    channelError.value = null
    linkCodes[channelId] = await createChannelLinkCode(channelId)
  },
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not create a link code.'
  },
})

const deliveryToggleMutation = useMutation({
  mutationFn: async ({ channelId, enabled }: { channelId: string; enabled: boolean }) => {
    channelError.value = null
    await setChannelDelivery(channelId, enabled)
    const name = labelFor(channelId)
    toast.success(enabled ? `${name} notifications turned on.` : `${name} notifications turned off.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not update channel notifications.'
  },
})

const defaultAgentMutation = useMutation({
  mutationFn: async ({ channelId, agentId }: { channelId: string; agentId: string }) => {
    channelError.value = null
    await setChannelDefaultAgent(channelId, agentId)
    const name = agents.value.find((a) => a.id === agentId)?.displayName ?? agentId
    toast.success(`${labelFor(channelId)} DMs now default to ${name}.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not switch default agent.'
  },
})

const channelTestMutation = useMutation({
  mutationFn: async (channelId: string) => {
    channelError.value = null
    const res = await sendChannelTest(channelId)
    const name = labelFor(channelId)
    if (res.sent) {
      toast.success(`Test message sent to ${name}.`)
    } else {
      toast.error(res.error ?? `Could not send test message to ${name}.`)
    }
    return res
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not send a channel test.'
  },
})

const unlinkMutation = useMutation({
  mutationFn: async (channelId: string) => {
    channelError.value = null
    await unlinkChannel(channelId)
    linkCodes[channelId] = null
    toast.success(`${labelFor(channelId)} account unlinked.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not unlink channel.'
  },
})

const channelBusy = computed(
  () => linkMutation.isPending.value
    || deliveryToggleMutation.isPending.value
    || defaultAgentMutation.isPending.value
    || channelTestMutation.isPending.value
    || unlinkMutation.isPending.value,
)

function formatDate(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
}

function onDefaultAgentChange(channelId: string, event: Event) {
  const value = (event.target as HTMLSelectElement).value
  if (value) defaultAgentMutation.mutate({ channelId, agentId: value })
}
</script>

<template>
  <AdminPage
    wide
    title="Channels"
    description="Connect messaging apps to chat with agents, approve tool actions, and receive updates."
  >
    <p v-if="channelError || loadError" data-telegram-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ channelError ?? loadError }}
    </p>

    <div v-if="channelsQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading channel settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 18}%` }" />
    </div>

    <ChannelRailLayout v-else v-model="selectedChannelId" :items="railItems">
      <section v-if="selectedChannelId === 'telegram'" class="flex flex-col gap-3" aria-label="Telegram channel" data-telegram-section>
        <Card>
          <CardHeader>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <CardTitle class="flex items-center gap-2">
                <Send class="size-4" />
                <span>Telegram</span>
              </CardTitle>
              <div class="flex flex-wrap items-center gap-2">
                <Badge v-if="telegram?.threadedMode" data-telegram-threaded-badge variant="secondary">Threaded Mode</Badge>
                <Badge v-if="telegram?.linked" data-telegram-linked-badge variant="secondary">Linked</Badge>
              </div>
            </div>
            <CardDescription>
              Chat with Meshstead agents and approve tool actions directly from Telegram.
            </CardDescription>
          </CardHeader>
          <CardContent class="flex flex-col gap-4">
            <p v-if="!telegram || !telegram.configured" data-telegram-unconfigured class="text-sm text-muted-foreground">
              Telegram is not configured for this organization yet. An admin can connect a bot under Account &amp; Channels → Organization bots.
            </p>

            <template v-else-if="telegram.linked">
              <div class="flex flex-col gap-1 text-sm" data-telegram-linked-info>
                <p class="font-medium">
                  {{ telegram.externalDisplay ?? 'Linked Telegram account' }}
                  <span v-if="telegram.botHandle" class="text-muted-foreground"> · via @{{ telegram.botHandle }}</span>
                </p>
                <p class="text-xs text-muted-foreground" data-telegram-active-context>
                  <template v-if="telegram.activeRoomName">
                    Active: {{ telegram.activeRoomName }}<span v-if="telegram.activeThreadTitle"> · {{ telegram.activeThreadTitle }}</span>
                  </template>
                  <template v-else-if="activeAgentDisplay">
                    Talking to: {{ activeAgentDisplay }}<span v-if="telegram.activeThreadTitle"> · {{ telegram.activeThreadTitle }}</span>
                  </template>
                  <template v-else>
                    No default agent selected yet — choose one below or run /agents in Telegram.
                  </template>
                </p>
                <p class="text-xs text-muted-foreground">
                  Linked {{ formatDate(telegram.linkedAt) }} · Last notified {{ formatDate(telegram.lastDeliveredAt) }}
                </p>
              </div>

              <div v-if="agents.length > 0" class="flex flex-wrap items-center gap-2">
                <label for="telegram-default-agent" class="text-sm font-medium">Default agent</label>
                <select
                  id="telegram-default-agent"
                  data-telegram-default-agent
                  class="rounded-md border bg-background px-3 py-1.5 text-sm"
                  :value="telegram.activeAgentId ?? ''"
                  :disabled="channelBusy"
                  @change="onDefaultAgentChange('telegram', $event)"
                >
                  <option value="" disabled>Select an agent…</option>
                  <option v-for="agent in agents" :key="agent.id" :value="agent.id">{{ agent.displayName }}</option>
                </select>
              </div>

              <div v-if="telegram.agentBots?.length" data-telegram-agent-bots class="flex flex-col gap-2 rounded-xl border bg-muted/30 p-3">
                <p class="text-xs font-semibold text-muted-foreground">Dedicated agent bots</p>
                <ul class="flex flex-col gap-2">
                  <li
                    v-for="bot in telegram.agentBots"
                    :key="bot.agentId"
                    :data-telegram-agent-bot="bot.agentId"
                    class="flex flex-wrap items-center justify-between gap-2 text-sm"
                  >
                    <div class="flex flex-wrap items-center gap-2">
                      <span class="font-medium">{{ bot.agentDisplayName }}</span>
                      <span v-if="bot.botHandle" class="font-mono text-xs text-muted-foreground">@{{ bot.botHandle }}</span>
                      <Badge v-if="bot.activated" variant="secondary">Active</Badge>
                    </div>
                    <Button v-if="bot.openUrl" as="a" :href="bot.openUrl" target="_blank" rel="noopener noreferrer" size="sm" variant="outline">
                      <ExternalLink class="size-3.5" />
                      <span>Open</span>
                    </Button>
                  </li>
                </ul>
              </div>

              <p class="text-xs text-muted-foreground">
                Commands in Telegram: <span class="font-mono">/agents</span>, <span class="font-mono">/rooms</span>, <span class="font-mono">/new</span>, <span class="font-mono">/status</span>, <span class="font-mono">/stop</span> — or start any DM with <span class="font-mono">@agent</span>.
              </p>

              <div class="flex flex-wrap gap-2">
                <Button
                  data-telegram-delivery-toggle
                  variant="outline"
                  :disabled="channelBusy"
                  @click="deliveryToggleMutation.mutate({ channelId: 'telegram', enabled: !telegram.deliveryEnabled })"
                >
                  {{ telegram.deliveryEnabled ? 'Notifications in Telegram: On' : 'Notifications in Telegram: Off' }}
                </Button>

                <Button
                  data-telegram-test
                  variant="outline"
                  :disabled="channelBusy"
                  @click="channelTestMutation.mutate('telegram')"
                >
                  Send a test
                </Button>

                <Button
                  data-telegram-unlink
                  variant="outline"
                  :disabled="channelBusy"
                  @click="unlinkMutation.mutate('telegram')"
                >
                  Unlink
                </Button>
              </div>
              <p class="text-xs text-muted-foreground">
                Direct messages here always reply in Telegram without triggering Meshstead push notifications. Turn notifications off to stop forwarding web threads and scheduled jobs here.
              </p>
            </template>

            <template v-else>
              <p v-if="telegram.botHandle" class="text-sm text-muted-foreground">
                Link your Telegram account to <span class="font-mono">@{{ telegram.botHandle }}</span>.
              </p>

              <div v-if="linkCodes.telegram" data-telegram-link-code class="flex flex-col gap-2 rounded-xl border bg-muted/40 p-3.5 text-sm">
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <span class="font-mono text-base font-semibold tracking-wider">{{ linkCodes.telegram.code }}</span>
                  <span class="text-xs text-muted-foreground">Expires {{ formatDate(linkCodes.telegram.expiresAt) }}</span>
                </div>
                <p class="text-xs text-muted-foreground">
                  Or send <span class="font-mono">/link {{ linkCodes.telegram.code }}</span> to <span v-if="telegram.botHandle" class="font-mono">@{{ telegram.botHandle }}</span><span v-else>the bot</span> in Telegram.
                </p>
                <div v-if="linkCodes.telegram.deepLinkUrl" class="pt-1">
                  <Button as="a" :href="linkCodes.telegram.deepLinkUrl" target="_blank" rel="noopener noreferrer" size="sm" data-telegram-deep-link>
                    <ExternalLink class="size-3.5" />
                    <span>Open in Telegram</span>
                  </Button>
                </div>
              </div>

              <div class="flex flex-wrap gap-2">
                <Button
                  data-telegram-link-button
                  :disabled="channelBusy"
                  @click="linkMutation.mutate('telegram')"
                >
                  {{ linkCodes.telegram ? 'Generate new code' : 'Link Telegram' }}
                </Button>
              </div>
            </template>
          </CardContent>
        </Card>
      </section>

      <section v-else-if="selectedChannelId === 'discord'" class="flex flex-col gap-3" aria-label="Discord channel" data-channel-panel="discord">
        <Card>
          <CardHeader>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <CardTitle class="flex items-center gap-2">
                <MessageCircle class="size-4" />
                <span>Discord</span>
              </CardTitle>
              <Badge v-if="discord?.linked" data-discord-linked-badge variant="secondary">Linked</Badge>
            </div>
            <CardDescription>
              Chat with Meshstead agents and approve tool actions directly from Discord DMs.
            </CardDescription>
          </CardHeader>
          <CardContent class="flex flex-col gap-4">
            <p v-if="!discord || !discord.configured" data-discord-unconfigured class="text-sm text-muted-foreground">
              Discord is not configured for this organization yet. An admin can connect a bot under Account &amp; Channels → Organization bots.
            </p>

            <template v-else-if="discord.linked">
              <div class="flex flex-col gap-1 text-sm" data-discord-linked-info>
                <p class="font-medium">
                  {{ discord.externalDisplay ?? 'Linked Discord account' }}
                  <span v-if="discord.botHandle" class="text-muted-foreground"> · via @{{ discord.botHandle }}</span>
                </p>
                <p class="text-xs text-muted-foreground" data-discord-active-context>
                  <template v-if="discord.activeRoomName">
                    Active: {{ discord.activeRoomName }}<span v-if="discord.activeThreadTitle"> · {{ discord.activeThreadTitle }}</span>
                  </template>
                  <template v-else-if="discordActiveAgentDisplay">
                    Talking to: {{ discordActiveAgentDisplay }}<span v-if="discord.activeThreadTitle"> · {{ discord.activeThreadTitle }}</span>
                  </template>
                  <template v-else>
                    No default agent selected yet — choose one below or run /agents in Discord.
                  </template>
                </p>
                <p class="text-xs text-muted-foreground">
                  Linked {{ formatDate(discord.linkedAt) }} · Last notified {{ formatDate(discord.lastDeliveredAt) }}
                </p>
              </div>

              <div v-if="agents.length > 0" class="flex flex-wrap items-center gap-2">
                <label for="discord-default-agent" class="text-sm font-medium">Default agent</label>
                <select
                  id="discord-default-agent"
                  data-discord-default-agent
                  class="rounded-md border bg-background px-3 py-1.5 text-sm"
                  :value="discord.activeAgentId ?? ''"
                  :disabled="channelBusy"
                  @change="onDefaultAgentChange('discord', $event)"
                >
                  <option value="" disabled>Select an agent…</option>
                  <option v-for="agent in agents" :key="agent.id" :value="agent.id">{{ agent.displayName }}</option>
                </select>
              </div>

              <div v-if="discord.agentBots?.length" data-discord-agent-bots class="flex flex-col gap-2 rounded-xl border bg-muted/30 p-3">
                <p class="text-xs font-semibold text-muted-foreground">Dedicated agent bots</p>
                <ul class="flex flex-col gap-2">
                  <li
                    v-for="bot in discord.agentBots"
                    :key="bot.agentId"
                    :data-discord-agent-bot="bot.agentId"
                    class="flex flex-wrap items-center justify-between gap-2 text-sm"
                  >
                    <div class="flex flex-wrap items-center gap-2">
                      <span class="font-medium">{{ bot.agentDisplayName }}</span>
                      <span v-if="bot.botHandle" class="font-mono text-xs text-muted-foreground">@{{ bot.botHandle }}</span>
                      <Badge v-if="bot.activated" variant="secondary">Active</Badge>
                    </div>
                    <Button v-if="bot.openUrl" as="a" :href="bot.openUrl" target="_blank" rel="noopener noreferrer" size="sm" variant="outline">
                      <ExternalLink class="size-3.5" />
                      <span>Open</span>
                    </Button>
                  </li>
                </ul>
              </div>

              <p class="text-xs text-muted-foreground">
                Commands in Discord: <span class="font-mono">/agents</span>, <span class="font-mono">/rooms</span>, <span class="font-mono">/new</span>, <span class="font-mono">/status</span>, <span class="font-mono">/stop</span> — or start any DM with <span class="font-mono">@agent</span>.
              </p>

              <div class="flex flex-wrap gap-2">
                <Button
                  data-discord-delivery-toggle
                  variant="outline"
                  :disabled="channelBusy"
                  @click="deliveryToggleMutation.mutate({ channelId: 'discord', enabled: !discord.deliveryEnabled })"
                >
                  {{ discord.deliveryEnabled ? 'Notifications in Discord: On' : 'Notifications in Discord: Off' }}
                </Button>

                <Button
                  data-discord-test
                  variant="outline"
                  :disabled="channelBusy"
                  @click="channelTestMutation.mutate('discord')"
                >
                  Send a test
                </Button>

                <Button
                  data-discord-unlink
                  variant="outline"
                  :disabled="channelBusy"
                  @click="unlinkMutation.mutate('discord')"
                >
                  Unlink
                </Button>
              </div>
              <p class="text-xs text-muted-foreground">
                Direct messages here always reply in Discord without triggering Meshstead push notifications. Turn notifications off to stop forwarding web threads and scheduled jobs here.
              </p>
            </template>

            <template v-else>
              <p v-if="discord.botHandle" class="text-sm text-muted-foreground">
                Link your Discord account to <span class="font-mono">@{{ discord.botHandle }}</span>.
              </p>

              <div v-if="linkCodes.discord" data-discord-link-code class="flex flex-col gap-2 rounded-xl border bg-muted/40 p-3.5 text-sm">
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <span class="font-mono text-base font-semibold tracking-wider">{{ linkCodes.discord.code }}</span>
                  <span class="text-xs text-muted-foreground">Expires {{ formatDate(linkCodes.discord.expiresAt) }}</span>
                </div>
                <p class="text-xs text-muted-foreground">
                  Send <span class="font-mono">{{ linkCodes.discord.code }}</span> or <span class="font-mono">/link {{ linkCodes.discord.code }}</span> in a DM to <span v-if="discord.botHandle" class="font-mono">@{{ discord.botHandle }}</span><span v-else>the bot</span> in Discord.
                </p>
                <div class="flex flex-wrap gap-2 pt-1">
                  <Button v-if="linkCodes.discord.deepLinkUrl" as="a" :href="linkCodes.discord.deepLinkUrl" target="_blank" rel="noopener noreferrer" size="sm" data-discord-deep-link>
                    <ExternalLink class="size-3.5" />
                    <span>Open bot in Discord</span>
                  </Button>
                  <Button v-if="discord.botInviteUrl" as="a" :href="discord.botInviteUrl" target="_blank" rel="noopener noreferrer" size="sm" variant="outline" data-discord-invite-link>
                    <ExternalLink class="size-3.5" />
                    <span>Add bot to a server</span>
                  </Button>
                </div>
              </div>

              <div class="flex flex-wrap gap-2">
                <Button
                  data-discord-link-button
                  :disabled="channelBusy"
                  @click="linkMutation.mutate('discord')"
                >
                  {{ linkCodes.discord ? 'Generate new code' : 'Link Discord' }}
                </Button>
              </div>
            </template>
          </CardContent>
        </Card>
      </section>

      <section v-else-if="selectedChannelId === 'slack'" class="flex flex-col gap-3" aria-label="Slack channel" data-channel-panel="slack">
        <Card data-slack-card>
          <CardHeader>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <CardTitle class="flex items-center gap-2">
                <Hash class="size-4" />
                <span>Slack</span>
              </CardTitle>
              <Badge v-if="slack?.linked" data-slack-linked-badge variant="secondary">Linked</Badge>
            </div>
            <CardDescription>
              Chat with Meshstead agents and approve tool actions directly from Slack DMs.
            </CardDescription>
          </CardHeader>
          <CardContent class="flex flex-col gap-4">
            <p v-if="!slack || !slack.configured" data-slack-unconfigured class="text-sm text-muted-foreground">
              Slack is not configured for this organization yet. An admin can connect a bot under Account &amp; Channels → Organization bots.
            </p>

            <template v-else-if="slack.linked">
              <div class="flex flex-col gap-1 text-sm" data-slack-linked-info>
                <p class="font-medium">
                  {{ slack.externalDisplay ?? 'Linked Slack account' }}
                  <span v-if="slack.botHandle" class="text-muted-foreground"> · via @{{ slack.botHandle }}</span>
                </p>
                <p class="text-xs text-muted-foreground" data-slack-active-context>
                  <template v-if="slack.activeRoomName">
                    Active: {{ slack.activeRoomName }}<span v-if="slack.activeThreadTitle"> · {{ slack.activeThreadTitle }}</span>
                  </template>
                  <template v-else-if="slackActiveAgentDisplay">
                    Talking to: {{ slackActiveAgentDisplay }}<span v-if="slack.activeThreadTitle"> · {{ slack.activeThreadTitle }}</span>
                  </template>
                  <template v-else>
                    No default agent selected yet — choose one below or run /agents in Slack.
                  </template>
                </p>
                <p class="text-xs text-muted-foreground">
                  Linked {{ formatDate(slack.linkedAt) }} · Last notified {{ formatDate(slack.lastDeliveredAt) }}
                </p>
              </div>

              <div v-if="agents.length > 0" class="flex flex-col gap-1.5">
                <label for="slack-default-agent" class="text-sm font-medium">Default agent</label>
                <select
                  id="slack-default-agent"
                  data-slack-default-agent
                  class="h-9 rounded-md border bg-background px-3 text-sm"
                  :value="slack.activeAgentId ?? ''"
                  :disabled="channelBusy"
                  @change="onDefaultAgentChange('slack', $event)"
                >
                  <option value="" disabled>Select an agent…</option>
                  <option v-for="agent in agents" :key="agent.id" :value="agent.id">{{ agent.displayName }}</option>
                </select>
              </div>

              <div v-if="slack.agentBots?.length" data-slack-agent-bots class="flex flex-col gap-2 rounded-xl border bg-muted/30 p-3">
                <p class="text-xs font-medium text-muted-foreground">Dedicated agent bots</p>
                <div
                  v-for="bot in slack.agentBots"
                  :key="bot.agentId"
                  :data-slack-agent-bot="bot.agentId"
                  class="flex flex-wrap items-center justify-between gap-2 text-sm"
                >
                  <div>
                    <span class="font-medium">{{ bot.agentDisplayName }}</span>
                    <span v-if="bot.botHandle" class="ml-1.5 font-mono text-xs text-muted-foreground">@{{ bot.botHandle }}</span>
                  </div>
                  <div class="flex items-center gap-2">
                    <Badge v-if="bot.activated" variant="secondary" class="text-[11px]">Active</Badge>
                    <span v-else class="text-xs text-muted-foreground">Send /start in its DM</span>
                  </div>
                </div>
              </div>

              <p class="text-xs text-muted-foreground">
                Commands in Slack: <span class="font-mono">/agents</span>, <span class="font-mono">/rooms</span>, <span class="font-mono">/new</span>, <span class="font-mono">/status</span>, <span class="font-mono">/stop</span> — or start any DM with <span class="font-mono">@agent</span>.
              </p>

              <div class="flex flex-wrap items-center gap-2">
                <Button
                  data-slack-delivery-toggle
                  :variant="slack.deliveryEnabled ? 'default' : 'outline'"
                  :disabled="channelBusy"
                  @click="deliveryToggleMutation.mutate({ channelId: 'slack', enabled: !slack.deliveryEnabled })"
                >
                  {{ slack.deliveryEnabled ? 'Notifications in Slack: On' : 'Notifications in Slack: Off' }}
                </Button>

                <Button
                  data-slack-test
                  variant="outline"
                  :disabled="channelBusy"
                  @click="channelTestMutation.mutate('slack')"
                >
                  Send a test
                </Button>

                <Button
                  data-slack-unlink
                  variant="outline"
                  :disabled="channelBusy"
                  @click="unlinkMutation.mutate('slack')"
                >
                  Unlink
                </Button>
              </div>
              <p class="text-xs text-muted-foreground">
                Direct messages here always reply in Slack without triggering Meshstead push notifications. Turn notifications off to stop forwarding web threads and scheduled jobs here.
              </p>
            </template>

            <template v-else>
              <p v-if="slack.botHandle" class="text-sm text-muted-foreground">
                Link your Slack account to <span class="font-mono">@{{ slack.botHandle }}</span>.
              </p>

              <div v-if="linkCodes.slack" data-slack-link-code class="flex flex-col gap-2 rounded-xl border bg-muted/40 p-3.5 text-sm">
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <span class="font-mono text-base font-semibold tracking-wider">{{ linkCodes.slack.code }}</span>
                  <span class="text-xs text-muted-foreground">Expires {{ formatDate(linkCodes.slack.expiresAt) }}</span>
                </div>
                <p class="text-xs text-muted-foreground">
                  Send <span class="font-mono">{{ linkCodes.slack.code }}</span> or <span class="font-mono">/link {{ linkCodes.slack.code }}</span> in a DM to <span v-if="slack.botHandle" class="font-mono">@{{ slack.botHandle }}</span><span v-else>the bot</span> in Slack.
                </p>
              </div>

              <div class="flex flex-wrap gap-2">
                <Button
                  data-slack-link-button
                  :disabled="channelBusy"
                  @click="linkMutation.mutate('slack')"
                >
                  {{ linkCodes.slack ? 'Generate new code' : 'Link Slack' }}
                </Button>
              </div>
            </template>
          </CardContent>
        </Card>
      </section>

      <section v-else-if="selectedChannel" class="flex flex-col gap-3" :data-channel-panel="selectedChannel.channelId">
        <Card>
          <CardHeader>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <CardTitle class="flex items-center gap-2">
                <MessageSquare class="size-4" />
                <span>{{ selectedChannel.displayName }}</span>
              </CardTitle>
              <Badge v-if="selectedChannel.linked" variant="secondary">Linked</Badge>
            </div>
            <CardDescription>
              Connect {{ selectedChannel.displayName }} to chat with agents and receive updates.
            </CardDescription>
          </CardHeader>
          <CardContent class="text-sm text-muted-foreground">
            <p v-if="!selectedChannel.configured">
              {{ selectedChannel.displayName }} is not configured for this organization yet. An admin can enable it under Account &amp; Channels → Organization bots.
            </p>
            <p v-else-if="selectedChannel.linked">
              Connected as {{ selectedChannel.externalDisplay ?? selectedChannel.displayName }}.
            </p>
            <p v-else>
              Ready to link with {{ selectedChannel.displayName }}.
            </p>
          </CardContent>
        </Card>
      </section>
    </ChannelRailLayout>
  </AdminPage>
</template>
