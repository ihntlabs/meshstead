<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, shallowRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import ChannelRailLayout, { type ChannelRailItem } from '@/features/settings/components/ChannelRailLayout.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  deleteAdminAgentDiscordChannel,
  deleteAdminAgentSlackChannel,
  deleteAdminAgentTelegramChannel,
  deleteAdminDiscordChannel,
  deleteAdminSlackChannel,
  deleteAdminTelegramChannel,
  getAdminDiscordChannel,
  getAdminSlackChannel,
  getAdminTelegramChannel,
  listAgents,
  saveAdminAgentDiscordChannel,
  saveAdminAgentSlackChannel,
  saveAdminAgentTelegramChannel,
  saveAdminDiscordChannel,
  saveAdminSlackChannel,
  saveAdminTelegramChannel,
} from '../api'
import AdminPage from '../components/AdminPage.vue'
import AgentBotChannelDialog, { type AgentBotSlotView } from '../components/AgentBotChannelDialog.vue'
import BotChannelCard, { type BotChannelStatusView } from '../components/BotChannelCard.vue'

const route = useRoute()
const router = useRouter()
const queryClient = useQueryClient()

const telegramQuery = useQuery({ queryKey: keys.channels.adminTelegram(), queryFn: getAdminTelegramChannel })
const discordQuery = useQuery({ queryKey: keys.channels.adminDiscord(), queryFn: getAdminDiscordChannel })
const slackQuery = useQuery({ queryKey: keys.channels.adminSlack(), queryFn: getAdminSlackChannel })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })

const telegramRaw = computed(() => telegramQuery.data.value)
const discordRaw = computed(() => discordQuery.data.value)
const slackRaw = computed(() => slackQuery.data.value)

const railItems = computed<ChannelRailItem[]>(() => {
  const tg = telegramRaw.value
  const dc = discordRaw.value
  const sl = slackRaw.value
  const slHasTokens = Boolean(sl?.botTokenSet && sl?.appTokenSet)
  return [
    {
      id: 'telegram',
      label: 'Telegram',
      statusLabel: tg?.enabled ? 'Connected' : tg?.tokenSet ? 'Paused' : 'Not set up',
      tone: tg?.enabled ? 'active' : tg?.tokenSet ? 'paused' : 'muted',
      priority: tg?.enabled ? 6 : tg?.tokenSet ? 3 : 2,
    },
    {
      id: 'discord',
      label: 'Discord',
      statusLabel: dc?.enabled ? 'Connected' : dc?.tokenSet ? 'Paused' : 'Not set up',
      tone: dc?.enabled ? 'active' : dc?.tokenSet ? 'paused' : 'muted',
      priority: dc?.enabled ? 5 : dc?.tokenSet ? 2 : 1,
    },
    {
      id: 'slack',
      label: 'Slack',
      statusLabel: sl?.enabled ? 'Connected' : slHasTokens ? 'Paused' : 'Not set up',
      tone: sl?.enabled ? 'active' : slHasTokens ? 'paused' : 'muted',
      priority: sl?.enabled ? 4 : slHasTokens ? 2 : 0,
    },
  ]
})

const selectedChannelId = computed({
  get() {
    const q = typeof route.query.channel === 'string' ? route.query.channel : ''
    if (q && railItems.value.some((i) => i.id === q)) return q
    const sorted = [...railItems.value].sort((a, b) => (b.priority ?? 0) - (a.priority ?? 0))
    return sorted[0]?.id ?? 'telegram'
  },
  set(id: string) {
    void router.replace({ query: { ...route.query, channel: id } })
  },
})

const botToken = shallowRef('')
const discordBotToken = shallowRef('')
const slackBotToken = shallowRef('')
const slackAppToken = shallowRef('')
const agentTokens = reactive<Record<string, string>>({})
const discordAgentTokens = reactive<Record<string, string>>({})
const slackAgentBotTokens = reactive<Record<string, string>>({})
const slackAgentAppTokens = reactive<Record<string, string>>({})
const error = shallowRef<string | null>(null)

const agentNameById = computed(() => {
  const map = new Map<string, string>()
  for (const agent of agentsQuery.data.value ?? [])
    map.set(agent.id, agent.displayName)
  return map
})

const telegramStatus = computed<BotChannelStatusView | null>(() =>
  telegramRaw.value
    ? {
        enabled: telegramRaw.value.enabled,
        botHandle: telegramRaw.value.botHandle,
        linkedCount: telegramRaw.value.linkedCount,
        running: telegramRaw.value.running,
        hasPrimaryToken: telegramRaw.value.tokenSet,
        primaryTokenLast4: telegramRaw.value.tokenLast4,
        threadedMode: telegramRaw.value.threadedMode,
      }
    : null,
)

const discordStatus = computed<BotChannelStatusView | null>(() =>
  discordRaw.value
    ? {
        enabled: discordRaw.value.enabled,
        botHandle: discordRaw.value.botHandle,
        linkedCount: discordRaw.value.linkedCount,
        running: discordRaw.value.running,
        hasPrimaryToken: discordRaw.value.tokenSet,
        primaryTokenLast4: discordRaw.value.tokenLast4,
        inviteUrl: discordRaw.value.inviteUrl,
      }
    : null,
)

const slackStatus = computed<BotChannelStatusView | null>(() =>
  slackRaw.value
    ? {
        enabled: slackRaw.value.enabled,
        botHandle: slackRaw.value.botHandle,
        linkedCount: slackRaw.value.linkedCount,
        running: slackRaw.value.running,
        hasPrimaryToken: slackRaw.value.botTokenSet,
        primaryTokenLast4: slackRaw.value.botTokenLast4,
        hasSecondaryToken: slackRaw.value.appTokenSet,
        secondaryTokenLast4: slackRaw.value.appTokenLast4,
      }
    : null,
)

const telegramAgentSlots = computed<AgentBotSlotView[]>(() =>
  (telegramRaw.value?.agentBots ?? []).map((s) => ({
    agentId: s.agentId,
    enabled: s.enabled,
    botHandle: s.botHandle,
    hasPrimaryToken: s.tokenSet,
    primaryTokenLast4: s.tokenLast4,
  })),
)

const discordAgentSlots = computed<AgentBotSlotView[]>(() =>
  (discordRaw.value?.agentBots ?? []).map((s) => ({
    agentId: s.agentId,
    enabled: s.enabled,
    botHandle: s.botHandle,
    hasPrimaryToken: s.tokenSet,
    primaryTokenLast4: s.tokenLast4,
    inviteUrl: s.inviteUrl,
  })),
)

const slackAgentSlots = computed<AgentBotSlotView[]>(() =>
  (slackRaw.value?.agentBots ?? []).map((s) => ({
    agentId: s.agentId,
    enabled: s.enabled,
    botHandle: s.botHandle,
    hasPrimaryToken: s.botTokenSet,
    primaryTokenLast4: s.botTokenLast4,
    hasSecondaryToken: s.appTokenSet,
    secondaryTokenLast4: s.appTokenLast4,
  })),
)

const saveMutation = useMutation({
  mutationFn: async (enabled: boolean) => {
    error.value = null
    const trimmed = botToken.value.trim()
    await saveAdminTelegramChannel({ enabled, botToken: trimmed.length > 0 ? trimmed : null })
    botToken.value = ''
    toast.success(enabled ? 'Telegram bot saved and enabled.' : 'Telegram bot paused.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not save Telegram bot settings.' },
})

const removeMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    await deleteAdminTelegramChannel()
    botToken.value = ''
    toast.success('Telegram bot configuration removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not remove Telegram bot configuration.' },
})

const saveAgentBotMutation = useMutation({
  mutationFn: async ({ agentId, enabled }: { agentId: string; enabled: boolean }) => {
    error.value = null
    const trimmed = (agentTokens[agentId] ?? '').trim()
    await saveAdminAgentTelegramChannel(agentId, { enabled, botToken: trimmed.length > 0 ? trimmed : null })
    agentTokens[agentId] = ''
    const label = agentNameById.value.get(agentId) ?? agentId
    toast.success(enabled ? `Telegram bot saved for ${label}.` : `Telegram bot paused for ${label}.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not save agent bot settings.' },
})

const removeAgentBotMutation = useMutation({
  mutationFn: async (agentId: string) => {
    error.value = null
    await deleteAdminAgentTelegramChannel(agentId)
    agentTokens[agentId] = ''
    toast.success('Dedicated agent bot removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not remove agent bot.' },
})

const saveDiscordMutation = useMutation({
  mutationFn: async (enabled: boolean) => {
    error.value = null
    const trimmed = discordBotToken.value.trim()
    await saveAdminDiscordChannel({ enabled, botToken: trimmed.length > 0 ? trimmed : null })
    discordBotToken.value = ''
    toast.success(enabled ? 'Discord bot saved and enabled.' : 'Discord bot paused.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not save Discord bot settings.' },
})

const removeDiscordMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    await deleteAdminDiscordChannel()
    discordBotToken.value = ''
    toast.success('Discord bot configuration removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not remove Discord bot configuration.' },
})

const saveDiscordAgentBotMutation = useMutation({
  mutationFn: async ({ agentId, enabled }: { agentId: string; enabled: boolean }) => {
    error.value = null
    const trimmed = (discordAgentTokens[agentId] ?? '').trim()
    await saveAdminAgentDiscordChannel(agentId, { enabled, botToken: trimmed.length > 0 ? trimmed : null })
    discordAgentTokens[agentId] = ''
    const label = agentNameById.value.get(agentId) ?? agentId
    toast.success(enabled ? `Discord bot saved for ${label}.` : `Discord bot paused for ${label}.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not save Discord agent bot settings.' },
})

const removeDiscordAgentBotMutation = useMutation({
  mutationFn: async (agentId: string) => {
    error.value = null
    await deleteAdminAgentDiscordChannel(agentId)
    discordAgentTokens[agentId] = ''
    toast.success('Dedicated Discord agent bot removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not remove Discord agent bot.' },
})

const saveSlackMutation = useMutation({
  mutationFn: async (enabled: boolean) => {
    error.value = null
    const trimmedBot = slackBotToken.value.trim()
    const trimmedApp = slackAppToken.value.trim()
    await saveAdminSlackChannel({
      enabled,
      botToken: trimmedBot.length > 0 ? trimmedBot : null,
      appToken: trimmedApp.length > 0 ? trimmedApp : null,
    })
    slackBotToken.value = ''
    slackAppToken.value = ''
    toast.success(enabled ? 'Slack bot saved and enabled.' : 'Slack bot paused.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not save Slack bot settings.' },
})

const removeSlackMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    await deleteAdminSlackChannel()
    slackBotToken.value = ''
    slackAppToken.value = ''
    toast.success('Slack bot configuration removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not remove Slack bot configuration.' },
})

const saveSlackAgentBotMutation = useMutation({
  mutationFn: async ({ agentId, enabled }: { agentId: string; enabled: boolean }) => {
    error.value = null
    const trimmedBot = (slackAgentBotTokens[agentId] ?? '').trim()
    const trimmedApp = (slackAgentAppTokens[agentId] ?? '').trim()
    await saveAdminAgentSlackChannel(agentId, {
      enabled,
      botToken: trimmedBot.length > 0 ? trimmedBot : null,
      appToken: trimmedApp.length > 0 ? trimmedApp : null,
    })
    slackAgentBotTokens[agentId] = ''
    slackAgentAppTokens[agentId] = ''
    const label = agentNameById.value.get(agentId) ?? agentId
    toast.success(enabled ? `Slack bot saved for ${label}.` : `Slack bot paused for ${label}.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not save Slack agent bot settings.' },
})

const removeSlackAgentBotMutation = useMutation({
  mutationFn: async (agentId: string) => {
    error.value = null
    await deleteAdminAgentSlackChannel(agentId)
    slackAgentBotTokens[agentId] = ''
    slackAgentAppTokens[agentId] = ''
    toast.success('Dedicated Slack agent bot removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => { error.value = e instanceof ApiError ? e.message : 'Could not remove Slack agent bot.' },
})

const busy = computed(
  () => saveMutation.isPending.value
    || removeMutation.isPending.value
    || saveAgentBotMutation.isPending.value
    || removeAgentBotMutation.isPending.value
    || saveDiscordMutation.isPending.value
    || removeDiscordMutation.isPending.value
    || saveDiscordAgentBotMutation.isPending.value
    || removeDiscordAgentBotMutation.isPending.value
    || saveSlackMutation.isPending.value
    || removeSlackMutation.isPending.value
    || saveSlackAgentBotMutation.isPending.value
    || removeSlackAgentBotMutation.isPending.value,
)

const loadError = computed(() => {
  const e = telegramQuery.error.value ?? discordQuery.error.value ?? slackQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Channel settings could not be loaded.'
})
</script>

<template>
  <AdminPage
    wide
    title="Channels"
    description="Connect messaging channels so people in your organization can chat with agents and handle notifications outside the browser."
  >
    <p v-if="loadError || error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ error ?? loadError }}
    </p>

    <div v-if="telegramQuery.isPending.value && discordQuery.isPending.value && slackQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading channel settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 18}%` }" />
    </div>

    <ChannelRailLayout v-else-if="telegramStatus || discordStatus || slackStatus" v-model="selectedChannelId" :items="railItems">
      <div v-if="selectedChannelId === 'telegram' && telegramStatus" class="flex flex-col gap-6">
        <BotChannelCard
          v-model:primary-token="botToken"
          channel="telegram"
          :status="telegramStatus"
          :busy="busy"
          @save="(enabled) => saveMutation.mutate(enabled)"
          @remove="removeMutation.mutate()"
        >
          <template #description>
            Create a bot with <span class="font-mono">@BotFather</span> on Telegram (<span class="font-mono">/newbot</span>), paste the bot token below, and people can link their own Telegram accounts under Account & Channels → Channels.
          </template>
          <template #hint>
            <p v-if="telegramStatus.hasPrimaryToken && !telegramStatus.threadedMode" class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground">
              Tip: Enable <span class="font-semibold">Threaded Mode</span> in <span class="font-mono">@BotFather</span> (<span class="font-mono">Bot Settings → Threaded Mode</span>) and re-save so Telegram opens each agent and shared room in its own tab automatically.
            </p>
          </template>
        </BotChannelCard>

        <AgentBotChannelDialog
          channel="telegram"
          description="Give individual agents their own standalone Telegram bot handle. Linked members can click Open and message that agent immediately without re-linking."
          :slots="telegramAgentSlots"
          :agent-name-by-id="agentNameById"
          :primary-tokens="agentTokens"
          :busy="busy"
          @save="(agentId, enabled) => saveAgentBotMutation.mutate({ agentId, enabled })"
          @remove="(agentId) => removeAgentBotMutation.mutate(agentId)"
          @update-primary-token="(agentId, value) => { agentTokens[agentId] = value }"
        />
      </div>

      <div v-else-if="selectedChannelId === 'discord' && discordStatus" class="flex flex-col gap-6">
        <BotChannelCard
          v-model:primary-token="discordBotToken"
          channel="discord"
          :status="discordStatus"
          :busy="busy"
          @save="(enabled) => saveDiscordMutation.mutate(enabled)"
          @remove="removeDiscordMutation.mutate()"
        >
          <template #description>
            Create an application in the Discord Developer Portal → Bot → Reset Token, paste the token below, and invite the bot to a shared server so people can DM it and link under Account & Channels → Channels.
          </template>
          <template #hint>
            <p class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground">
              Note: No Privileged Gateway Intents are required; Meshstead uses direct messages and native slash commands. Make sure each Discord member shares at least one server with the bot so Discord allows DMs.
            </p>
          </template>
        </BotChannelCard>

        <AgentBotChannelDialog
          channel="discord"
          description="Give individual agents their own standalone Discord bot handle so people can DM that agent directly."
          :slots="discordAgentSlots"
          :agent-name-by-id="agentNameById"
          :primary-tokens="discordAgentTokens"
          :busy="busy"
          @save="(agentId, enabled) => saveDiscordAgentBotMutation.mutate({ agentId, enabled })"
          @remove="(agentId) => removeDiscordAgentBotMutation.mutate(agentId)"
          @update-primary-token="(agentId, value) => { discordAgentTokens[agentId] = value }"
        />
      </div>

      <div v-else-if="selectedChannelId === 'slack' && slackStatus" class="flex flex-col gap-6">
        <BotChannelCard
          v-model:primary-token="slackBotToken"
          v-model:secondary-token="slackAppToken"
          channel="slack"
          :status="slackStatus"
          :busy="busy"
          @save="(enabled) => saveSlackMutation.mutate(enabled)"
          @remove="removeSlackMutation.mutate()"
        >
          <template #description>
            Create a Slack App with Socket Mode enabled, paste the Bot User OAuth Token (xoxb-) and App-Level Token (xapp-) below so people can DM it and link under Account & Channels → Channels.
          </template>
          <template #hint>
            <p class="text-xs text-muted-foreground">
              Required scopes: Bot token (<span class="font-mono">im:history</span>, <span class="font-mono">im:read</span>, <span class="font-mono">im:write</span>, <span class="font-mono">chat:write</span>, <span class="font-mono">users:read</span>, <span class="font-mono">files:read</span>, <span class="font-mono">commands</span>) and App-level token (<span class="font-mono">connections:write</span>).
            </p>
          </template>
        </BotChannelCard>

        <AgentBotChannelDialog
          channel="slack"
          description="Give individual agents their own standalone Slack bot so people can DM that agent directly."
          :slots="slackAgentSlots"
          :agent-name-by-id="agentNameById"
          :primary-tokens="slackAgentBotTokens"
          :secondary-tokens="slackAgentAppTokens"
          :busy="busy"
          @save="(agentId, enabled) => saveSlackAgentBotMutation.mutate({ agentId, enabled })"
          @remove="(agentId) => removeSlackAgentBotMutation.mutate(agentId)"
          @update-primary-token="(agentId, value) => { slackAgentBotTokens[agentId] = value }"
          @update-secondary-token="(agentId, value) => { slackAgentAppTokens[agentId] = value }"
        />
      </div>
    </ChannelRailLayout>
  </AdminPage>
</template>
