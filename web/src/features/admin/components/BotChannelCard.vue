<script setup lang="ts">
import { ExternalLink, Hash, MessageCircle, Send, Trash2 } from '@lucide/vue'
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'

export type BotChannelKind = 'telegram' | 'discord' | 'slack'

export interface BotChannelStatusView {
  enabled: boolean
  botHandle?: string | null
  linkedCount: number
  running: boolean
  hasPrimaryToken: boolean
  primaryTokenLast4?: string | null
  hasSecondaryToken?: boolean
  secondaryTokenLast4?: string | null
  threadedMode?: boolean
  inviteUrl?: string | null
}

const props = defineProps<{
  channel: BotChannelKind
  status: BotChannelStatusView
  busy: boolean
}>()

const emit = defineEmits<{
  save: [enabled: boolean]
  remove: []
}>()

const primaryToken = defineModel<string>('primaryToken', { required: true })
const secondaryToken = defineModel<string>('secondaryToken', { default: '' })

const CHANNEL_META: Record<
  BotChannelKind,
  {
    title: string
    primaryLabel: string
    primaryId: string
    primaryPlaceholder: string
    secondaryLabel?: string
    secondaryId?: string
    secondaryPlaceholder?: string
    runningLabel: string
    startingLabel: string
    adminAttr: string
    statusAttr: string
    linkedAttr: string
    enableAttr: string
    pauseAttr: string
    removeAttr: string
  }
> = {
  telegram: {
    title: 'Telegram bot (Organization)',
    primaryLabel: 'Bot token',
    primaryId: 'telegram-bot-token',
    primaryPlaceholder: '123456789:AAH...',
    runningLabel: 'Polling active',
    startingLabel: 'Polling starting',
    adminAttr: 'data-telegram-admin',
    statusAttr: 'data-telegram-status',
    linkedAttr: 'data-linked-count',
    enableAttr: 'data-telegram-enable',
    pauseAttr: 'data-telegram-pause',
    removeAttr: 'data-telegram-remove',
  },
  discord: {
    title: 'Discord bot (Organization)',
    primaryLabel: 'Bot token',
    primaryId: 'discord-bot-token',
    primaryPlaceholder: 'MT...',
    runningLabel: 'Gateway connected',
    startingLabel: 'Gateway connecting',
    adminAttr: 'data-discord-admin',
    statusAttr: 'data-discord-status',
    linkedAttr: 'data-discord-linked-count',
    enableAttr: 'data-discord-enable',
    pauseAttr: 'data-discord-pause',
    removeAttr: 'data-discord-remove',
  },
  slack: {
    title: 'Slack bot (Organization)',
    primaryLabel: 'Bot token (xoxb-)',
    primaryId: 'slack-bot-token',
    primaryPlaceholder: 'xoxb-...',
    secondaryLabel: 'App-level token (xapp-)',
    secondaryId: 'slack-app-token',
    secondaryPlaceholder: 'xapp-...',
    runningLabel: 'Socket Mode connected',
    startingLabel: 'Socket Mode connecting',
    adminAttr: 'data-slack-admin',
    statusAttr: 'data-slack-status',
    linkedAttr: 'data-slack-linked-count',
    enableAttr: 'data-slack-enable',
    pauseAttr: 'data-slack-pause',
    removeAttr: 'data-slack-remove',
  },
}

const meta = computed(() => CHANNEL_META[props.channel])
const isSlack = computed(() => props.channel === 'slack')

const allTokensConfigured = computed(() => {
  if (isSlack.value) {
    return props.status.hasPrimaryToken && Boolean(props.status.hasSecondaryToken)
  }
  return props.status.hasPrimaryToken
})

const statusBadge = computed(() => {
  if (props.status.enabled && props.status.botHandle) return `Connected · @${props.status.botHandle}`
  if (props.status.enabled) return 'Enabled'
  if (allTokensConfigured.value) return 'Paused'
  return 'Not set up'
})

const submitDisabled = computed(() => {
  if (props.busy) return true
  const missingPrimary = !props.status.hasPrimaryToken && !primaryToken.value.trim()
  if (isSlack.value) {
    const missingSecondary = !props.status.hasSecondaryToken && !secondaryToken.value.trim()
    return missingPrimary || missingSecondary
  }
  return missingPrimary
})
</script>

<template>
  <Card v-bind="{ [meta.adminAttr]: '' }">
    <CardHeader>
      <div class="flex flex-wrap items-center justify-between gap-2">
        <CardTitle class="flex items-center gap-2">
          <Send v-if="channel === 'telegram'" class="size-4" />
          <MessageCircle v-else-if="channel === 'discord'" class="size-4" />
          <Hash v-else class="size-4" />
          <span>{{ meta.title }}</span>
        </CardTitle>
        <div class="flex flex-wrap items-center gap-2">
          <Badge v-if="channel === 'telegram' && status.threadedMode" data-telegram-threaded variant="secondary">
            Threaded Mode
          </Badge>
          <Badge v-bind="{ [meta.statusAttr]: '' }" :variant="status.enabled ? 'default' : 'secondary'">
            {{ statusBadge }}
          </Badge>
        </div>
      </div>
      <CardDescription>
        <slot name="description" />
      </CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <form class="flex flex-col gap-3" @submit.prevent="emit('save', true)">
        <div class="flex flex-col gap-1.5">
          <Label :for="meta.primaryId">{{ meta.primaryLabel }}</Label>
          <Input
            :id="meta.primaryId"
            v-model="primaryToken"
            v-bind="isSlack ? { 'data-slack-bot-token': '' } : {}"
            type="password"
            autocomplete="off"
            :placeholder="status.hasPrimaryToken ? `Saved (••••${status.primaryTokenLast4 ?? ''}) — enter a new token to replace` : meta.primaryPlaceholder"
            :disabled="busy"
          />
        </div>

        <div v-if="isSlack && meta.secondaryId" class="flex flex-col gap-1.5">
          <Label :for="meta.secondaryId">{{ meta.secondaryLabel }}</Label>
          <Input
            :id="meta.secondaryId"
            v-model="secondaryToken"
            data-slack-app-token
            type="password"
            autocomplete="off"
            :placeholder="status.hasSecondaryToken ? `Saved (••••${status.secondaryTokenLast4 ?? ''}) — enter a new token to replace` : meta.secondaryPlaceholder"
            :disabled="busy"
          />
        </div>

        <p class="text-xs text-muted-foreground" v-bind="{ [meta.linkedAttr]: '' }">
          Linked people: {{ status.linkedCount }}
          <span v-if="status.enabled"> · {{ status.running ? meta.runningLabel : meta.startingLabel }}</span>
        </p>

        <slot name="hint" />

        <div class="flex flex-wrap gap-2">
          <Button
            v-bind="{ [meta.enableAttr]: '' }"
            type="submit"
            :disabled="submitDisabled"
          >
            {{ status.enabled ? 'Save changes' : 'Enable & Save' }}
          </Button>

          <Button
            v-if="channel === 'discord' && status.inviteUrl"
            as="a"
            :href="status.inviteUrl"
            target="_blank"
            rel="noopener noreferrer"
            variant="outline"
            data-discord-invite-url
          >
            <ExternalLink class="size-3.5" />
            <span>Add bot to a Discord server</span>
          </Button>

          <Button
            v-if="status.enabled"
            v-bind="{ [meta.pauseAttr]: '' }"
            type="button"
            variant="outline"
            :disabled="busy"
            @click="emit('save', false)"
          >
            Pause
          </Button>

          <Button
            v-if="status.hasPrimaryToken || status.hasSecondaryToken"
            v-bind="{ [meta.removeAttr]: '' }"
            type="button"
            variant="outline"
            :disabled="busy"
            @click="emit('remove')"
          >
            <Trash2 class="size-3.5" />
            <span>Remove</span>
          </Button>
        </div>
      </form>
    </CardContent>
  </Card>
</template>
