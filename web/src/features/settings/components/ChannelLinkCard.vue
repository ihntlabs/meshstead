<script setup lang="ts">
import { Check, Copy, ExternalLink, Hash, MessageCircle, Send } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, useId } from 'vue'
import { toast } from 'vue-sonner'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { LinkCodeView, MyChannelView } from '../channelsApi'

const props = defineProps<{
  channelId: 'telegram' | 'discord' | 'slack'
  channel: MyChannelView | null
  linkCode: LinkCodeView | null
  agents: { id: string; displayName: string }[]
  busy: boolean
}>()

const emit = defineEmits<{
  link: [channelId: string]
  toggleDelivery: [channelId: string, enabled: boolean]
  changeDefaultAgent: [channelId: string, agentId: string]
  sendTest: [channelId: string]
  unlink: [channelId: string]
}>()

const selectId = useId()
const { copy: copyLinkCodeText, copied: linkCodeCopied } = useClipboard({ copiedDuring: 2000, legacy: true })

async function copyLinkCode() {
  if (!props.linkCode) return
  try {
    await copyLinkCodeText(props.linkCode.code)
    toast.success('Copied link code to clipboard.')
  } catch {
    toast.error('Could not copy link code to clipboard.')
  }
}

const meta = computed(() => {
  if (props.channelId === 'telegram') {
    return {
      title: 'Telegram',
      description: 'Chat with Meshstead agents and approve tool actions directly from Telegram.',
      icon: Send,
      deepLinkLabel: 'Open in Telegram',
      sectionAttr: { 'data-telegram-section': '' },
      cardAttr: {},
      linkedBadgeAttr: { 'data-telegram-linked-badge': '' },
      unconfiguredAttr: { 'data-telegram-unconfigured': '' },
      linkedInfoAttr: { 'data-telegram-linked-info': '' },
      activeContextAttr: { 'data-telegram-active-context': '' },
      defaultAgentAttr: { 'data-telegram-default-agent': '' },
      agentBotsAttr: { 'data-telegram-agent-bots': '' },
      agentBotAttrName: 'data-telegram-agent-bot',
      deliveryToggleAttr: { 'data-telegram-delivery-toggle': '' },
      testAttr: { 'data-telegram-test': '' },
      unlinkAttr: { 'data-telegram-unlink': '' },
      linkCodeAttr: { 'data-telegram-link-code': '' },
      deepLinkAttr: { 'data-telegram-deep-link': '' },
      linkButtonAttr: { 'data-telegram-link-button': '' },
    }
  }
  if (props.channelId === 'discord') {
    return {
      title: 'Discord',
      description: 'Chat with Meshstead agents and approve tool actions directly from Discord DMs.',
      icon: MessageCircle,
      deepLinkLabel: 'Open bot in Discord',
      sectionAttr: { 'data-channel-panel': 'discord' },
      cardAttr: {},
      linkedBadgeAttr: { 'data-discord-linked-badge': '' },
      unconfiguredAttr: { 'data-discord-unconfigured': '' },
      linkedInfoAttr: { 'data-discord-linked-info': '' },
      activeContextAttr: { 'data-discord-active-context': '' },
      defaultAgentAttr: { 'data-discord-default-agent': '' },
      agentBotsAttr: { 'data-discord-agent-bots': '' },
      agentBotAttrName: 'data-discord-agent-bot',
      deliveryToggleAttr: { 'data-discord-delivery-toggle': '' },
      testAttr: { 'data-discord-test': '' },
      unlinkAttr: { 'data-discord-unlink': '' },
      linkCodeAttr: { 'data-discord-link-code': '' },
      deepLinkAttr: { 'data-discord-deep-link': '' },
      linkButtonAttr: { 'data-discord-link-button': '' },
    }
  }
  return {
    title: 'Slack',
    description: 'Chat with Meshstead agents and approve tool actions directly from Slack DMs.',
    icon: Hash,
    deepLinkLabel: 'Open in Slack',
    sectionAttr: { 'data-channel-panel': 'slack' },
    cardAttr: { 'data-slack-card': '' },
    linkedBadgeAttr: { 'data-slack-linked-badge': '' },
    unconfiguredAttr: { 'data-slack-unconfigured': '' },
    linkedInfoAttr: { 'data-slack-linked-info': '' },
    activeContextAttr: { 'data-slack-active-context': '' },
    defaultAgentAttr: { 'data-slack-default-agent': '' },
    agentBotsAttr: { 'data-slack-agent-bots': '' },
    agentBotAttrName: 'data-slack-agent-bot',
    deliveryToggleAttr: { 'data-slack-delivery-toggle': '' },
    testAttr: { 'data-slack-test': '' },
    unlinkAttr: { 'data-slack-unlink': '' },
    linkCodeAttr: { 'data-slack-link-code': '' },
    deepLinkAttr: { 'data-slack-deep-link': '' },
    linkButtonAttr: { 'data-slack-link-button': '' },
  }
})

const activeAgentDisplay = computed(() => {
  const agentId = props.channel?.activeAgentId
  if (!agentId) return null
  return props.agents.find((a) => a.id === agentId)?.displayName ?? agentId
})

function formatDate(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
}

function onDefaultAgentChange(value: unknown) {
  const agentId = typeof value === 'string' ? value : ''
  if (agentId) emit('changeDefaultAgent', props.channelId, agentId)
}
</script>

<template>
  <section class="flex flex-col gap-3" :aria-label="`${meta.title} channel`" v-bind="meta.sectionAttr">
    <Card v-bind="meta.cardAttr">
      <CardHeader>
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle class="flex items-center gap-2">
            <component :is="meta.icon" class="size-4" />
            <span>{{ meta.title }}</span>
          </CardTitle>
          <div class="flex flex-wrap items-center gap-2">
            <Badge v-if="channelId === 'telegram' && channel?.threadedMode" data-telegram-threaded-badge variant="secondary">Threaded Mode</Badge>
            <Badge v-if="channel?.linked" v-bind="meta.linkedBadgeAttr" variant="secondary">Linked</Badge>
          </div>
        </div>
        <CardDescription>{{ meta.description }}</CardDescription>
      </CardHeader>
      <CardContent class="flex flex-col gap-4">
        <p v-if="!channel || !channel.configured" v-bind="meta.unconfiguredAttr" class="text-sm text-muted-foreground">
          {{ meta.title }} is not configured for this organization yet. An admin can connect a bot under Account &amp; Channels → Organization bots.
        </p>

        <template v-else-if="channel.linked">
          <div class="flex flex-col gap-1 text-sm" v-bind="meta.linkedInfoAttr">
            <p class="font-medium">
              {{ channel.externalDisplay ?? `Linked ${meta.title} account` }}
              <span v-if="channel.botHandle" class="text-muted-foreground"> · via @{{ channel.botHandle }}</span>
            </p>
            <p class="text-xs text-muted-foreground" v-bind="meta.activeContextAttr">
              <template v-if="channel.activeRoomName">
                Active: {{ channel.activeRoomName }}<span v-if="channel.activeThreadTitle"> · {{ channel.activeThreadTitle }}</span>
              </template>
              <template v-else-if="activeAgentDisplay">
                Talking to: {{ activeAgentDisplay }}<span v-if="channel.activeThreadTitle"> · {{ channel.activeThreadTitle }}</span>
              </template>
              <template v-else>
                No default agent selected yet — choose one below or run /agents in {{ meta.title }}.
              </template>
            </p>
            <p class="text-xs text-muted-foreground">
              Linked {{ formatDate(channel.linkedAt) }} · Last notified {{ formatDate(channel.lastDeliveredAt) }}
            </p>
          </div>

          <div v-if="agents.length > 0" class="flex flex-wrap items-center gap-2">
            <Label :for="selectId" class="text-sm font-medium">Default agent</Label>
            <Select
              :model-value="channel.activeAgentId || undefined"
              :disabled="busy"
              @update:model-value="onDefaultAgentChange"
            >
              <SelectTrigger
                :id="selectId"
                v-bind="meta.defaultAgentAttr"
                class="w-48"
              >
                <SelectValue placeholder="Select an agent…" />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="agent in agents" :key="agent.id" :value="agent.id">{{ agent.displayName }}</SelectItem>
              </SelectContent>
            </Select>
          </div>

          <div v-if="channel.agentBots?.length" v-bind="meta.agentBotsAttr" class="flex flex-col gap-2 rounded-xl border bg-muted/30 p-3">
            <p class="text-xs font-semibold text-muted-foreground">Dedicated agent bots</p>
            <ul class="flex flex-col gap-2">
              <li
                v-for="bot in channel.agentBots"
                :key="bot.agentId"
                :[meta.agentBotAttrName]="bot.agentId"
                class="flex flex-wrap items-center justify-between gap-2 text-sm"
              >
                <div class="flex flex-wrap items-center gap-2">
                  <span class="font-medium">{{ bot.agentDisplayName }}</span>
                  <span v-if="bot.botHandle" class="font-mono text-xs text-muted-foreground">@{{ bot.botHandle }}</span>
                  <Badge v-if="bot.activated" variant="secondary">Active</Badge>
                  <span v-else-if="channelId === 'slack'" class="text-xs text-muted-foreground">Send /start in its DM</span>
                </div>
                <Button v-if="bot.openUrl" as="a" :href="bot.openUrl" target="_blank" rel="noopener noreferrer" size="sm" variant="outline">
                  <ExternalLink class="size-3.5" />
                  <span>Open</span>
                </Button>
              </li>
            </ul>
          </div>

          <p class="text-xs text-muted-foreground">
            Commands in {{ meta.title }}: <span class="font-mono">/agents</span>, <span class="font-mono">/rooms</span>, <span class="font-mono">/new</span>, <span class="font-mono">/status</span>, <span class="font-mono">/stop</span> — or start any DM with <span class="font-mono">@agent</span>.
          </p>

          <div class="flex flex-wrap gap-2">
            <Button
              v-bind="meta.deliveryToggleAttr"
              variant="outline"
              :disabled="busy"
              @click="emit('toggleDelivery', channelId, !channel.deliveryEnabled)"
            >
              {{ channel.deliveryEnabled ? `Notifications in ${meta.title}: On` : `Notifications in ${meta.title}: Off` }}
            </Button>

            <Button
              v-bind="meta.testAttr"
              variant="outline"
              :disabled="busy"
              @click="emit('sendTest', channelId)"
            >
              Send a test
            </Button>

            <Button
              v-bind="meta.unlinkAttr"
              variant="outline"
              :disabled="busy"
              @click="emit('unlink', channelId)"
            >
              Unlink
            </Button>
          </div>
          <p class="text-xs text-muted-foreground">
            Direct messages here always reply in {{ meta.title }} without triggering Meshstead push notifications. Turn notifications off to stop forwarding web threads and scheduled jobs here.
          </p>
        </template>

        <template v-else>
          <p v-if="channel.botHandle" class="text-sm text-muted-foreground">
            Link your {{ meta.title }} account to <span class="font-mono">@{{ channel.botHandle }}</span>.
          </p>

          <div v-if="linkCode" v-bind="meta.linkCodeAttr" class="flex flex-col gap-2 rounded-xl border bg-muted/40 p-3.5 text-sm">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-mono text-base font-semibold tracking-wider">{{ linkCode.code }}</span>
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  data-copy-link-code
                  class="min-h-8 pointer-coarse:min-h-11"
                  @click="copyLinkCode"
                >
                  <Check v-if="linkCodeCopied" class="size-3.5" aria-hidden="true" />
                  <Copy v-else class="size-3.5" aria-hidden="true" />
                  <span>{{ linkCodeCopied ? 'Copied' : 'Copy code' }}</span>
                </Button>
              </div>
              <span class="text-xs text-muted-foreground">Expires {{ formatDate(linkCode.expiresAt) }}</span>
            </div>
            <p class="text-xs text-muted-foreground">
              <template v-if="channelId === 'telegram'">
                Or send <span class="font-mono">/link {{ linkCode.code }}</span> to <span v-if="channel.botHandle" class="font-mono">@{{ channel.botHandle }}</span><span v-else>the bot</span> in Telegram.
              </template>
              <template v-else>
                Send <span class="font-mono">{{ linkCode.code }}</span> or <span class="font-mono">/link {{ linkCode.code }}</span> in a DM to <span v-if="channel.botHandle" class="font-mono">@{{ channel.botHandle }}</span><span v-else>the bot</span> in {{ meta.title }}.
              </template>
            </p>
            <div v-if="linkCode.deepLinkUrl || (channelId === 'discord' && channel.botInviteUrl)" class="flex flex-wrap gap-2 pt-1">
              <Button v-if="linkCode.deepLinkUrl" as="a" :href="linkCode.deepLinkUrl" target="_blank" rel="noopener noreferrer" size="sm" v-bind="meta.deepLinkAttr">
                <ExternalLink class="size-3.5" />
                <span>{{ meta.deepLinkLabel }}</span>
              </Button>
              <Button v-if="channelId === 'discord' && channel.botInviteUrl" as="a" :href="channel.botInviteUrl" target="_blank" rel="noopener noreferrer" size="sm" variant="outline" data-discord-invite-link>
                <ExternalLink class="size-3.5" />
                <span>Add bot to a server</span>
              </Button>
            </div>
          </div>

          <div class="flex flex-wrap gap-2">
            <Button
              v-bind="meta.linkButtonAttr"
              :disabled="busy"
              @click="emit('link', channelId)"
            >
              {{ linkCode ? 'Generate new code' : `Link ${meta.title}` }}
            </Button>
          </div>
        </template>
      </CardContent>
    </Card>
  </section>
</template>
