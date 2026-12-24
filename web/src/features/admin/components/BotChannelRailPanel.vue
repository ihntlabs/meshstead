<script setup lang="ts">
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  deleteAdminAgentDiscordChannel,
  deleteAdminAgentSlackChannel,
  deleteAdminAgentTelegramChannel,
  deleteAdminDiscordChannel,
  deleteAdminSlackChannel,
  deleteAdminTelegramChannel,
  saveAdminAgentDiscordChannel,
  saveAdminAgentSlackChannel,
  saveAdminAgentTelegramChannel,
  saveAdminDiscordChannel,
  saveAdminSlackChannel,
  saveAdminTelegramChannel,
  type DiscordAdminView,
  type SlackAdminView,
  type TelegramAdminView,
} from '../api'
import AgentBotChannelDialog, { type AgentBotSlotView } from './AgentBotChannelDialog.vue'
import BotChannelCard, { type BotChannelKind, type BotChannelStatusView } from './BotChannelCard.vue'

const props = defineProps<{
  channel: BotChannelKind
  telegramRaw: TelegramAdminView | undefined
  discordRaw: DiscordAdminView | undefined
  slackRaw: SlackAdminView | undefined
  agentNameById: Map<string, string>
}>()

const emit = defineEmits<{
  error: [message: string | null]
}>()

const queryClient = useQueryClient()

const botToken = shallowRef('')
const discordBotToken = shallowRef('')
const slackBotToken = shallowRef('')
const slackAppToken = shallowRef('')
const agentTokens = reactive<Record<string, string>>({})
const discordAgentTokens = reactive<Record<string, string>>({})
const slackAgentBotTokens = reactive<Record<string, string>>({})
const slackAgentAppTokens = reactive<Record<string, string>>({})

const telegramStatus = computed<BotChannelStatusView | null>(() =>
  props.telegramRaw
    ? {
        enabled: props.telegramRaw.enabled,
        botHandle: props.telegramRaw.botHandle,
        linkedCount: props.telegramRaw.linkedCount,
        running: props.telegramRaw.running,
        hasPrimaryToken: props.telegramRaw.tokenSet,
        primaryTokenLast4: props.telegramRaw.tokenLast4,
        threadedMode: props.telegramRaw.threadedMode,
      }
    : null,
)

const discordStatus = computed<BotChannelStatusView | null>(() =>
  props.discordRaw
    ? {
        enabled: props.discordRaw.enabled,
        botHandle: props.discordRaw.botHandle,
        linkedCount: props.discordRaw.linkedCount,
        running: props.discordRaw.running,
        hasPrimaryToken: props.discordRaw.tokenSet,
        primaryTokenLast4: props.discordRaw.tokenLast4,
        inviteUrl: props.discordRaw.inviteUrl,
      }
    : null,
)

const slackStatus = computed<BotChannelStatusView | null>(() =>
  props.slackRaw
    ? {
        enabled: props.slackRaw.enabled,
        botHandle: props.slackRaw.botHandle,
        linkedCount: props.slackRaw.linkedCount,
        running: props.slackRaw.running,
        hasPrimaryToken: props.slackRaw.botTokenSet,
        primaryTokenLast4: props.slackRaw.botTokenLast4,
        hasSecondaryToken: props.slackRaw.appTokenSet,
        secondaryTokenLast4: props.slackRaw.appTokenLast4,
      }
    : null,
)

const telegramAgentSlots = computed<AgentBotSlotView[]>(() =>
  (props.telegramRaw?.agentBots ?? []).map((s) => ({
    agentId: s.agentId,
    enabled: s.enabled,
    botHandle: s.botHandle,
    hasPrimaryToken: s.tokenSet,
    primaryTokenLast4: s.tokenLast4,
  })),
)

const discordAgentSlots = computed<AgentBotSlotView[]>(() =>
  (props.discordRaw?.agentBots ?? []).map((s) => ({
    agentId: s.agentId,
    enabled: s.enabled,
    botHandle: s.botHandle,
    hasPrimaryToken: s.tokenSet,
    primaryTokenLast4: s.tokenLast4,
    inviteUrl: s.inviteUrl,
  })),
)

const slackAgentSlots = computed<AgentBotSlotView[]>(() =>
  (props.slackRaw?.agentBots ?? []).map((s) => ({
    agentId: s.agentId,
    enabled: s.enabled,
    botHandle: s.botHandle,
    hasPrimaryToken: s.botTokenSet,
    primaryTokenLast4: s.botTokenLast4,
    hasSecondaryToken: s.appTokenSet,
    secondaryTokenLast4: s.appTokenLast4,
  })),
)

const invalidateChannels = () => queryClient.invalidateQueries({ queryKey: keys.channels.root() })
const reportError = (fallback: string) => (e: unknown) => {
  emit('error', e instanceof ApiError ? e.message : fallback)
}
const labelForAgent = (agentId: string) => props.agentNameById.get(agentId) ?? agentId

const saveOrgMutation = useMutation({
  mutationFn: async ({ channel, enabled }: { channel: BotChannelKind; enabled: boolean }) => {
    emit('error', null)
    if (channel === 'telegram') {
      const token = botToken.value.trim()
      await saveAdminTelegramChannel({ enabled, botToken: token || null })
      botToken.value = ''
      toast.success(enabled ? 'Telegram bot saved and enabled.' : 'Telegram bot paused.')
    } else if (channel === 'discord') {
      const token = discordBotToken.value.trim()
      await saveAdminDiscordChannel({ enabled, botToken: token || null })
      discordBotToken.value = ''
      toast.success(enabled ? 'Discord bot saved and enabled.' : 'Discord bot paused.')
    } else {
      const bToken = slackBotToken.value.trim()
      const aToken = slackAppToken.value.trim()
      await saveAdminSlackChannel({ enabled, botToken: bToken || null, appToken: aToken || null })
      slackBotToken.value = ''
      slackAppToken.value = ''
      toast.success(enabled ? 'Slack bot saved and enabled.' : 'Slack bot paused.')
    }
  },
  onSuccess: invalidateChannels,
  onError: reportError('Could not save bot settings.'),
})

const removeOrgMutation = useMutation({
  mutationFn: async (channel: BotChannelKind) => {
    emit('error', null)
    if (channel === 'telegram') {
      await deleteAdminTelegramChannel()
      botToken.value = ''
      toast.success('Telegram bot configuration removed.')
    } else if (channel === 'discord') {
      await deleteAdminDiscordChannel()
      discordBotToken.value = ''
      toast.success('Discord bot configuration removed.')
    } else {
      await deleteAdminSlackChannel()
      slackBotToken.value = ''
      slackAppToken.value = ''
      toast.success('Slack bot configuration removed.')
    }
  },
  onSuccess: invalidateChannels,
  onError: reportError('Could not remove bot configuration.'),
})

const saveAgentMutation = useMutation({
  mutationFn: async ({ channel, agentId, enabled }: { channel: BotChannelKind; agentId: string; enabled: boolean }) => {
    emit('error', null)
    const label = labelForAgent(agentId)
    if (channel === 'telegram') {
      const token = (agentTokens[agentId] ?? '').trim()
      await saveAdminAgentTelegramChannel(agentId, { enabled, botToken: token || null })
      agentTokens[agentId] = ''
      toast.success(enabled ? `Telegram bot saved for ${label}.` : `Telegram bot paused for ${label}.`)
    } else if (channel === 'discord') {
      const token = (discordAgentTokens[agentId] ?? '').trim()
      await saveAdminAgentDiscordChannel(agentId, { enabled, botToken: token || null })
      discordAgentTokens[agentId] = ''
      toast.success(enabled ? `Discord bot saved for ${label}.` : `Discord bot paused for ${label}.`)
    } else {
      const bToken = (slackAgentBotTokens[agentId] ?? '').trim()
      const aToken = (slackAgentAppTokens[agentId] ?? '').trim()
      await saveAdminAgentSlackChannel(agentId, { enabled, botToken: bToken || null, appToken: aToken || null })
      slackAgentBotTokens[agentId] = ''
      slackAgentAppTokens[agentId] = ''
      toast.success(enabled ? `Slack bot saved for ${label}.` : `Slack bot paused for ${label}.`)
    }
  },
  onSuccess: invalidateChannels,
  onError: reportError('Could not save agent bot settings.'),
})

const removeAgentMutation = useMutation({
  mutationFn: async ({ channel, agentId }: { channel: BotChannelKind; agentId: string }) => {
    emit('error', null)
    if (channel === 'telegram') {
      await deleteAdminAgentTelegramChannel(agentId)
      agentTokens[agentId] = ''
      toast.success('Dedicated agent bot removed.')
    } else if (channel === 'discord') {
      await deleteAdminAgentDiscordChannel(agentId)
      discordAgentTokens[agentId] = ''
      toast.success('Dedicated Discord agent bot removed.')
    } else {
      await deleteAdminAgentSlackChannel(agentId)
      slackAgentBotTokens[agentId] = ''
      slackAgentAppTokens[agentId] = ''
      toast.success('Dedicated Slack agent bot removed.')
    }
  },
  onSuccess: invalidateChannels,
  onError: reportError('Could not remove agent bot.'),
})

const busy = computed(
  () => saveOrgMutation.isPending.value
    || removeOrgMutation.isPending.value
    || saveAgentMutation.isPending.value
    || removeAgentMutation.isPending.value,
)
</script>

<template>
  <div v-if="channel === 'telegram' && telegramStatus" class="flex flex-col gap-6">
    <BotChannelCard
      v-model:primary-token="botToken"
      channel="telegram"
      :status="telegramStatus"
      :busy="busy"
      @save="(enabled) => saveOrgMutation.mutate({ channel: 'telegram', enabled })"
      @remove="removeOrgMutation.mutate('telegram')"
    >
      <template #description>
        Create a bot with <span class="font-mono">@BotFather</span> on Telegram (<span class="font-mono">/newbot</span>), paste the bot token below, and people can link their own Telegram accounts under Connected Accounts → Channels.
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
      @save="(agentId, enabled) => saveAgentMutation.mutate({ channel: 'telegram', agentId, enabled })"
      @remove="(agentId) => removeAgentMutation.mutate({ channel: 'telegram', agentId })"
      @update-primary-token="(agentId, value) => { agentTokens[agentId] = value }"
    />
  </div>

  <div v-else-if="channel === 'discord' && discordStatus" class="flex flex-col gap-6">
    <BotChannelCard
      v-model:primary-token="discordBotToken"
      channel="discord"
      :status="discordStatus"
      :busy="busy"
      @save="(enabled) => saveOrgMutation.mutate({ channel: 'discord', enabled })"
      @remove="removeOrgMutation.mutate('discord')"
    >
      <template #description>
        Create an application in the Discord Developer Portal → Bot → Reset Token, paste the token below, and invite the bot to a shared server so people can DM it and link under Connected Accounts → Channels.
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
      @save="(agentId, enabled) => saveAgentMutation.mutate({ channel: 'discord', agentId, enabled })"
      @remove="(agentId) => removeAgentMutation.mutate({ channel: 'discord', agentId })"
      @update-primary-token="(agentId, value) => { discordAgentTokens[agentId] = value }"
    />
  </div>

  <div v-else-if="channel === 'slack' && slackStatus" class="flex flex-col gap-6">
    <BotChannelCard
      v-model:primary-token="slackBotToken"
      v-model:secondary-token="slackAppToken"
      channel="slack"
      :status="slackStatus"
      :busy="busy"
      @save="(enabled) => saveOrgMutation.mutate({ channel: 'slack', enabled })"
      @remove="removeOrgMutation.mutate('slack')"
    >
      <template #description>
        Create a Slack App with Socket Mode enabled, paste the Bot User OAuth Token (xoxb-) and App-Level Token (xapp-) below so people can DM it and link under Connected Accounts → Channels.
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
      @save="(agentId, enabled) => saveAgentMutation.mutate({ channel: 'slack', agentId, enabled })"
      @remove="(agentId) => removeAgentMutation.mutate({ channel: 'slack', agentId })"
      @update-primary-token="(agentId, value) => { slackAgentBotTokens[agentId] = value }"
      @update-secondary-token="(agentId, value) => { slackAgentAppTokens[agentId] = value }"
    />
  </div>
</template>
