<script setup lang="ts">
import { Bot, ExternalLink } from '@lucide/vue'
import { computed, nextTick, ref, watch } from 'vue'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import type { BotChannelKind } from './BotChannelCard.vue'

export interface AgentBotSlotView {
  agentId: string
  enabled: boolean
  botHandle?: string | null
  hasPrimaryToken: boolean
  primaryTokenLast4?: string | null
  hasSecondaryToken?: boolean
  secondaryTokenLast4?: string | null
  inviteUrl?: string | null
}

const props = defineProps<{
  channel: BotChannelKind
  description: string
  slots: AgentBotSlotView[]
  agentNameById: Map<string, string>
  primaryTokens: Record<string, string>
  secondaryTokens?: Record<string, string>
  busy: boolean
}>()

const emit = defineEmits<{
  save: [agentId: string, enabled: boolean]
  remove: [agentId: string]
  updatePrimaryToken: [agentId: string, value: string]
  updateSecondaryToken: [agentId: string, value: string]
}>()

const CHANNEL_ATTRS: Record<
  BotChannelKind,
  {
    label: string
    cardAttr: string
    rowAttr: string
    statusAttr: string
    primaryInputIdPrefix: string
    primaryTokenAttr: string
    primaryPlaceholder: string
    primarySrLabel: string
    secondaryInputIdPrefix?: string
    secondaryTokenAttr?: string
    saveAttr: string
    pauseAttr: string
    removeAttr: string
  }
> = {
  telegram: {
    label: 'Telegram',
    cardAttr: 'data-agent-bots',
    rowAttr: 'data-agent-bot',
    statusAttr: 'data-agent-bot-status',
    primaryInputIdPrefix: 'agent-bot-',
    primaryTokenAttr: 'data-agent-token',
    primaryPlaceholder: '123456789:AAH...',
    primarySrLabel: 'Bot token',
    saveAttr: 'data-agent-save',
    pauseAttr: 'data-agent-pause',
    removeAttr: 'data-agent-remove',
  },
  discord: {
    label: 'Discord',
    cardAttr: 'data-discord-agent-bots',
    rowAttr: 'data-discord-agent-bot',
    statusAttr: 'data-discord-agent-bot-status',
    primaryInputIdPrefix: 'discord-agent-bot-',
    primaryTokenAttr: 'data-discord-agent-token',
    primaryPlaceholder: 'MT...',
    primarySrLabel: 'Discord bot token',
    saveAttr: 'data-discord-agent-save',
    pauseAttr: 'data-discord-agent-pause',
    removeAttr: 'data-discord-agent-remove',
  },
  slack: {
    label: 'Slack',
    cardAttr: 'data-slack-agent-bots',
    rowAttr: 'data-slack-agent-bot',
    statusAttr: 'data-slack-agent-bot-status',
    primaryInputIdPrefix: 'slack-agent-bot-',
    primaryTokenAttr: 'data-slack-agent-bot-token',
    primaryPlaceholder: 'xoxb-...',
    primarySrLabel: 'Slack bot token',
    secondaryInputIdPrefix: 'slack-agent-app-',
    secondaryTokenAttr: 'data-slack-agent-app-token',
    saveAttr: 'data-slack-agent-save',
    pauseAttr: 'data-slack-agent-pause',
    removeAttr: 'data-slack-agent-remove',
  },
}

const attrs = computed(() => CHANNEL_ATTRS[props.channel])
const isSlack = computed(() => props.channel === 'slack')

function isConfigured(slot: AgentBotSlotView) {
  return isSlack.value ? slot.hasPrimaryToken && Boolean(slot.hasSecondaryToken) : slot.hasPrimaryToken
}

function isSaveDisabled(slot: AgentBotSlotView) {
  if (props.busy) return true
  const missingPrimary = !slot.hasPrimaryToken && !(props.primaryTokens[slot.agentId] ?? '').trim()
  if (isSlack.value) {
    const missingSecondary = !slot.hasSecondaryToken && !(props.secondaryTokens?.[slot.agentId] ?? '').trim()
    return missingPrimary || missingSecondary
  }
  return missingPrimary
}

const pendingRemoveSlot = ref<AgentBotSlotView | null>(null)
const awaitingRemove = ref(false)

const confirmRemoveOpen = computed({
  get: () => pendingRemoveSlot.value !== null,
  set: (value: boolean) => {
    if (!value) {
      pendingRemoveSlot.value = null
      awaitingRemove.value = false
    }
  },
})

const pendingAgentName = computed(() => {
  const slot = pendingRemoveSlot.value
  if (!slot) return ''
  return props.agentNameById.get(slot.agentId) ?? slot.agentId
})

const removeDescription = computed(() => {
  const slot = pendingRemoveSlot.value
  if (!slot) return ''
  const handle = slot.botHandle ? ` (@${slot.botHandle})` : ''
  return `Removing the dedicated ${attrs.value.label} bot${handle} for ${pendingAgentName.value} deletes its saved tokens and disconnects direct messages to this bot.`
})

async function confirmRemove() {
  const slot = pendingRemoveSlot.value
  if (!slot || props.busy) return
  awaitingRemove.value = true
  emit('remove', slot.agentId)
  await nextTick()
  if (awaitingRemove.value && !props.busy) {
    awaitingRemove.value = false
    pendingRemoveSlot.value = null
  }
}

watch(
  () => props.busy,
  (now, prev) => {
    if (prev && !now && awaitingRemove.value) {
      awaitingRemove.value = false
      pendingRemoveSlot.value = null
    }
  },
)
</script>

<template>
  <Card v-if="slots.length > 0" v-bind="{ [attrs.cardAttr]: '' }">
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <Bot class="size-4" />
        <span>Dedicated agent bots (Optional)</span>
      </CardTitle>
      <CardDescription>{{ description }}</CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <div
        v-for="slot in slots"
        :key="slot.agentId"
        v-bind="{ [attrs.rowAttr]: slot.agentId }"
        class="flex flex-col gap-3 rounded-xl border p-3.5"
      >
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div>
            <p class="font-medium">{{ agentNameById.get(slot.agentId) ?? slot.agentId }}</p>
            <p v-if="slot.botHandle" class="text-xs text-muted-foreground">@{{ slot.botHandle }}</p>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button
              v-if="channel === 'discord' && slot.inviteUrl"
              as="a"
              :href="slot.inviteUrl"
              target="_blank"
              rel="noopener noreferrer"
              size="sm"
              variant="outline"
            >
              <ExternalLink class="size-3.5" />
              <span>Invite</span>
            </Button>
            <Badge v-bind="{ [attrs.statusAttr]: slot.agentId }" :variant="slot.enabled ? 'default' : 'secondary'">
              {{ slot.enabled && slot.botHandle ? `Connected · @${slot.botHandle}` : isConfigured(slot) ? 'Paused' : 'Optional' }}
            </Badge>
          </div>
        </div>

        <form class="flex flex-wrap items-end gap-2" @submit.prevent="emit('save', slot.agentId, true)">
          <div :class="isSlack ? 'min-w-44 flex-1' : 'min-w-52 flex-1'">
            <Label :for="`${attrs.primaryInputIdPrefix}${slot.agentId}`" class="sr-only">
              {{ attrs.primarySrLabel }} for {{ agentNameById.get(slot.agentId) ?? slot.agentId }}
            </Label>
            <Input
              :id="`${attrs.primaryInputIdPrefix}${slot.agentId}`"
              :model-value="primaryTokens[slot.agentId] ?? ''"
              v-bind="{ [attrs.primaryTokenAttr]: slot.agentId }"
              type="password"
              autocomplete="off"
              :placeholder="slot.hasPrimaryToken ? (isSlack ? `Bot (••••${slot.primaryTokenLast4 ?? ''})` : `Saved (••••${slot.primaryTokenLast4 ?? ''}) — enter token to replace`) : attrs.primaryPlaceholder"
              :disabled="busy"
              @update:model-value="(v) => emit('updatePrimaryToken', slot.agentId, String(v))"
            />
          </div>

          <div v-if="isSlack && secondaryTokens && attrs.secondaryInputIdPrefix && attrs.secondaryTokenAttr" class="min-w-44 flex-1">
            <Label :for="`${attrs.secondaryInputIdPrefix}${slot.agentId}`" class="sr-only">
              Slack app token for {{ agentNameById.get(slot.agentId) ?? slot.agentId }}
            </Label>
            <Input
              :id="`${attrs.secondaryInputIdPrefix}${slot.agentId}`"
              :model-value="secondaryTokens[slot.agentId] ?? ''"
              v-bind="{ [attrs.secondaryTokenAttr]: slot.agentId }"
              type="password"
              autocomplete="off"
              :placeholder="slot.hasSecondaryToken ? `App (••••${slot.secondaryTokenLast4 ?? ''})` : 'xapp-...'"
              :disabled="busy"
              @update:model-value="(v) => emit('updateSecondaryToken', slot.agentId, String(v))"
            />
          </div>

          <Button
            v-bind="{ [attrs.saveAttr]: slot.agentId }"
            type="submit"
            size="sm"
            :disabled="isSaveDisabled(slot)"
          >
            {{ slot.enabled ? 'Save' : 'Enable' }}
          </Button>

          <Button
            v-if="slot.enabled"
            v-bind="{ [attrs.pauseAttr]: slot.agentId }"
            type="button"
            variant="outline"
            size="sm"
            :disabled="busy"
            @click="emit('save', slot.agentId, false)"
          >
            Pause
          </Button>

          <Button
            v-if="slot.hasPrimaryToken || slot.hasSecondaryToken"
            v-bind="{ [attrs.removeAttr]: slot.agentId }"
            type="button"
            variant="outline"
            size="sm"
            class="text-destructive hover:bg-destructive/10"
            :disabled="busy"
            @click="pendingRemoveSlot = slot"
          >
            Remove
          </Button>
        </form>
      </div>
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="confirmRemoveOpen"
    :title="pendingAgentName ? `Remove ${pendingAgentName}'s ${attrs.label} bot?` : `Remove ${attrs.label} agent bot?`"
    :description="removeDescription"
    confirm-label="Remove bot"
    confirming-label="Removing…"
    variant="destructive"
    :busy="busy"
    :confirm-test-id="`confirm-remove-${channel}-agent-bot`"
    @confirm="confirmRemove"
  />
</template>
