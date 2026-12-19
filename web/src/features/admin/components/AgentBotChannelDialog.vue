<script setup lang="ts">
import { Bot, ExternalLink, Pencil, SlidersHorizontal } from '@lucide/vue'
import { computed, nextTick, ref, useId, watch } from 'vue'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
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
    configureAttr: string
    primaryTokenAttr: string
    primaryPlaceholder: string
    primaryLabel: string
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
    configureAttr: 'data-agent-configure',
    primaryTokenAttr: 'data-agent-token',
    primaryPlaceholder: '123456789:AAH...',
    primaryLabel: 'Telegram bot token',
    saveAttr: 'data-agent-save',
    pauseAttr: 'data-agent-pause',
    removeAttr: 'data-agent-remove',
  },
  discord: {
    label: 'Discord',
    cardAttr: 'data-discord-agent-bots',
    rowAttr: 'data-discord-agent-bot',
    statusAttr: 'data-discord-agent-bot-status',
    configureAttr: 'data-discord-agent-configure',
    primaryTokenAttr: 'data-discord-agent-token',
    primaryPlaceholder: 'MT...',
    primaryLabel: 'Discord bot token',
    saveAttr: 'data-discord-agent-save',
    pauseAttr: 'data-discord-agent-pause',
    removeAttr: 'data-discord-agent-remove',
  },
  slack: {
    label: 'Slack',
    cardAttr: 'data-slack-agent-bots',
    rowAttr: 'data-slack-agent-bot',
    statusAttr: 'data-slack-agent-bot-status',
    configureAttr: 'data-slack-agent-configure',
    primaryTokenAttr: 'data-slack-agent-bot-token',
    primaryPlaceholder: 'xoxb-...',
    primaryLabel: 'Slack bot token (xoxb-)',
    secondaryTokenAttr: 'data-slack-agent-app-token',
    saveAttr: 'data-slack-agent-save',
    pauseAttr: 'data-slack-agent-pause',
    removeAttr: 'data-slack-agent-remove',
  },
}

const idPrefix = useId()
const attrs = computed(() => CHANNEL_ATTRS[props.channel])
const isSlack = computed(() => props.channel === 'slack')

function isConfigured(slot: AgentBotSlotView) {
  return isSlack.value ? slot.hasPrimaryToken && Boolean(slot.hasSecondaryToken) : slot.hasPrimaryToken
}

function statusLabel(slot: AgentBotSlotView) {
  if (slot.enabled && slot.botHandle) return `Connected as @${slot.botHandle}`
  if (slot.enabled) return 'Connected'
  if (isConfigured(slot)) return 'Paused'
  return 'Not configured'
}

function statusVariant(slot: AgentBotSlotView): 'default' | 'secondary' | 'outline' {
  if (slot.enabled) return 'default'
  if (isConfigured(slot)) return 'secondary'
  return 'outline'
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

const editingAgentId = ref<string | null>(null)
const awaitingSave = ref(false)
const editingSlot = computed(() =>
  editingAgentId.value ? props.slots.find((s) => s.agentId === editingAgentId.value) ?? null : null,
)
const editingAgentName = computed(() => {
  const slot = editingSlot.value
  if (!slot) return ''
  return props.agentNameById.get(slot.agentId) ?? slot.agentId
})

const editorDialogOpen = computed({
  get: () => editingSlot.value !== null,
  set: (value: boolean) => {
    if (!value && !props.busy) {
      editingAgentId.value = null
      awaitingSave.value = false
    }
  },
})

async function submitEditor() {
  const slot = editingSlot.value
  if (!slot || isSaveDisabled(slot)) return
  awaitingSave.value = true
  emit('save', slot.agentId, true)
  await nextTick()
  if (awaitingSave.value && !props.busy) {
    awaitingSave.value = false
    editingAgentId.value = null
  }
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
    if (prev && !now) {
      if (awaitingRemove.value) {
        awaitingRemove.value = false
        pendingRemoveSlot.value = null
      }
      if (awaitingSave.value) {
        awaitingSave.value = false
        editingAgentId.value = null
      }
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
    <CardContent class="flex flex-col gap-2.5">
      <div
        v-for="slot in slots"
        :key="slot.agentId"
        v-bind="{ [attrs.rowAttr]: slot.agentId }"
        class="flex flex-wrap items-center justify-between gap-3 rounded-xl border px-3.5 py-3"
      >
        <div class="min-w-0">
          <div class="flex flex-wrap items-center gap-2">
            <p class="font-medium">{{ agentNameById.get(slot.agentId) ?? slot.agentId }}</p>
            <Badge v-bind="{ [attrs.statusAttr]: slot.agentId }" :variant="statusVariant(slot)">
              {{ statusLabel(slot) }}
            </Badge>
          </div>
          <p v-if="slot.hasPrimaryToken && slot.primaryTokenLast4" class="mt-0.5 font-mono text-xs text-muted-foreground">
            Token ••••{{ slot.primaryTokenLast4 }}
            <template v-if="isSlack && slot.hasSecondaryToken && slot.secondaryTokenLast4">
              · App ••••{{ slot.secondaryTokenLast4 }}
            </template>
          </p>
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
            class="pointer-coarse:min-h-11"
          >
            <ExternalLink class="size-3.5" />
            <span>Invite</span>
          </Button>

          <Button
            v-bind="{ [attrs.configureAttr]: slot.agentId }"
            data-agent-bot-configure
            type="button"
            size="sm"
            variant="outline"
            class="pointer-coarse:min-h-11"
            :disabled="busy"
            @click="editingAgentId = slot.agentId"
          >
            <Pencil v-if="isConfigured(slot)" class="size-3.5" />
            <SlidersHorizontal v-else class="size-3.5" />
            <span>{{ isConfigured(slot) ? 'Edit' : 'Configure' }}</span>
          </Button>

          <Button
            v-if="slot.enabled"
            v-bind="{ [attrs.pauseAttr]: slot.agentId }"
            type="button"
            variant="outline"
            size="sm"
            class="pointer-coarse:min-h-11"
            :disabled="busy"
            @click="emit('save', slot.agentId, false)"
          >
            Pause
          </Button>

          <Button
            v-else-if="isConfigured(slot)"
            type="button"
            variant="outline"
            size="sm"
            class="pointer-coarse:min-h-11"
            :disabled="busy"
            @click="emit('save', slot.agentId, true)"
          >
            Enable
          </Button>

          <Button
            v-if="slot.hasPrimaryToken || slot.hasSecondaryToken"
            v-bind="{ [attrs.removeAttr]: slot.agentId }"
            type="button"
            variant="outline"
            size="sm"
            class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
            :disabled="busy"
            @click="pendingRemoveSlot = slot"
          >
            Remove
          </Button>
        </div>
      </div>
    </CardContent>
  </Card>

  <Dialog v-model:open="editorDialogOpen">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" data-agent-bot-dialog>
      <DialogHeader>
        <DialogTitle>
          {{ editingSlot && isConfigured(editingSlot) ? `Edit ${editingAgentName}'s ${attrs.label} bot` : `Configure ${editingAgentName}'s ${attrs.label} bot` }}
        </DialogTitle>
        <DialogDescription>
          Enter dedicated {{ attrs.label }} credentials for {{ editingAgentName }}. Tokens are sealed at rest.
        </DialogDescription>
      </DialogHeader>

      <form v-if="editingSlot" class="flex flex-col gap-4" @submit.prevent="submitEditor">
        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-primary`">{{ attrs.primaryLabel }}</Label>
          <SecretInput
            :id="`${idPrefix}-primary`"
            :model-value="primaryTokens[editingSlot.agentId] ?? ''"
            v-bind="{ [attrs.primaryTokenAttr]: editingSlot.agentId }"
            autocomplete="off"
            autocorrect="off"
            autocapitalize="off"
            spellcheck="false"
            :placeholder="editingSlot.hasPrimaryToken ? `Saved (••••${editingSlot.primaryTokenLast4 ?? ''}) — enter to replace` : attrs.primaryPlaceholder"
            :disabled="busy"
            @update:model-value="(v) => emit('updatePrimaryToken', editingSlot!.agentId, String(v))"
          />
        </div>

        <div v-if="isSlack && secondaryTokens && attrs.secondaryTokenAttr" class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-secondary`">Slack app-level token (xapp-)</Label>
          <SecretInput
            :id="`${idPrefix}-secondary`"
            :model-value="secondaryTokens[editingSlot.agentId] ?? ''"
            v-bind="{ [attrs.secondaryTokenAttr]: editingSlot.agentId }"
            autocomplete="off"
            autocorrect="off"
            autocapitalize="off"
            spellcheck="false"
            :placeholder="editingSlot.hasSecondaryToken ? `Saved (••••${editingSlot.secondaryTokenLast4 ?? ''}) — enter to replace` : 'xapp-...'"
            :disabled="busy"
            @update:model-value="(v) => emit('updateSecondaryToken', editingSlot!.agentId, String(v))"
          />
        </div>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="busy" @click="editorDialogOpen = false">
            Cancel
          </Button>
          <Button
            v-bind="{ [attrs.saveAttr]: editingSlot.agentId }"
            type="submit"
            class="pointer-coarse:min-h-11"
            :disabled="isSaveDisabled(editingSlot)"
          >
            {{ busy ? 'Saving…' : editingSlot.enabled ? 'Save' : 'Enable' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>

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
