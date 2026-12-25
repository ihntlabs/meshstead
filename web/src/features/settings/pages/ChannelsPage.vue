<script setup lang="ts">
import { Check, Copy, ExternalLink, MessageSquare } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, reactive, ref, shallowRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { createChannelLinkCode, listMyChannels, sendChannelTest, setChannelDefaultAgent, setChannelDelivery, unlinkChannel, type LinkCodeView } from '../channelsApi'
import ChannelLinkCard from '../components/ChannelLinkCard.vue'
import ChannelRailLayout, { type ChannelRailItem } from '../components/ChannelRailLayout.vue'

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

const confirmingUnlinkChannel = shallowRef<string | null>(null)

const unlinkMutation = useMutation({
  mutationFn: async (channelId: string) => {
    channelError.value = null
    await unlinkChannel(channelId)
    linkCodes[channelId] = null
    toast.success(`${labelFor(channelId)} account unlinked.`)
  },
  onSuccess: () => {
    confirmingUnlinkChannel.value = null
    return queryClient.invalidateQueries({ queryKey: keys.channels.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not unlink channel.'
    channelError.value = message
    toast.error(message)
  },
})

const channelBusy = computed(
  () => linkMutation.isPending.value
    || deliveryToggleMutation.isPending.value
    || defaultAgentMutation.isPending.value
    || channelTestMutation.isPending.value
    || unlinkMutation.isPending.value,
)

const { copy: copyGenericCode, copied: genericCodeCopied, text: genericCopiedText } = useClipboard({ copiedDuring: 2000, legacy: true })

async function copyLinkCodeValue(code: string) {
  try {
    await copyGenericCode(code)
    toast.success('Copied link code to clipboard.')
  } catch {
    toast.error('Could not copy link code to clipboard.')
  }
}

function formatDate(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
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
      <ChannelLinkCard
        v-if="selectedChannelId === 'telegram' || selectedChannelId === 'discord' || selectedChannelId === 'slack'"
        :channel-id="selectedChannelId"
        :channel="selectedChannelId === 'telegram' ? telegram : selectedChannelId === 'discord' ? discord : slack"
        :link-code="linkCodes[selectedChannelId] ?? null"
        :agents="agents"
        :busy="channelBusy"
        @link="(id) => linkMutation.mutate(id)"
        @toggle-delivery="(id, enabled) => deliveryToggleMutation.mutate({ channelId: id, enabled })"
        @change-default-agent="(id, agentId) => defaultAgentMutation.mutate({ channelId: id, agentId })"
        @send-test="(id) => channelTestMutation.mutate(id)"
        @unlink="(id) => { confirmingUnlinkChannel = id }"
      />

      <section v-else-if="selectedChannel" class="flex flex-col gap-3" :data-channel-panel="selectedChannel.channelId">
        <Card>
          <CardHeader>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <CardTitle class="flex items-center gap-2">
                <MessageSquare class="size-4" />
                <span>{{ selectedChannel.displayName }}</span>
              </CardTitle>
              <div class="flex flex-wrap items-center gap-2">
                <Badge v-if="selectedChannel.channelId.startsWith('bridge:')" variant="outline" data-generic-channel-bridge-badge>
                  Custom bridge
                </Badge>
                <Badge v-if="selectedChannel.linked" variant="secondary">Linked</Badge>
              </div>
            </div>
            <CardDescription>
              Connect {{ selectedChannel.displayName }} to chat with agents and receive updates.
            </CardDescription>
          </CardHeader>
          <CardContent class="flex flex-col gap-4 text-sm text-muted-foreground">
            <p v-if="!selectedChannel.configured">
              {{ selectedChannel.displayName }} is not configured for this organization yet. An admin can enable it under Integrations &amp; Bots → Messaging bots.
            </p>
            <template v-else-if="selectedChannel.linked">
              <p class="font-medium text-foreground">
                Connected as {{ selectedChannel.externalDisplay ?? selectedChannel.displayName }}<span v-if="selectedChannel.botHandle" class="font-normal text-muted-foreground"> · via {{ selectedChannel.botHandle.startsWith('@') ? selectedChannel.botHandle : `@${selectedChannel.botHandle}` }}</span>.
              </p>
              <div class="flex flex-wrap gap-2">
                <Button
                  type="button"
                  variant="outline"
                  class="pointer-coarse:min-h-11"
                  data-generic-channel-delivery-toggle
                  :disabled="channelBusy"
                  @click="deliveryToggleMutation.mutate({ channelId: selectedChannel.channelId, enabled: !selectedChannel.deliveryEnabled })"
                >
                  {{ selectedChannel.deliveryEnabled ? `Notifications in ${selectedChannel.displayName}: On` : `Notifications in ${selectedChannel.displayName}: Off` }}
                </Button>
                <Button
                  type="button"
                  variant="outline"
                  class="pointer-coarse:min-h-11"
                  data-generic-channel-test
                  :disabled="channelBusy"
                  @click="channelTestMutation.mutate(selectedChannel.channelId)"
                >
                  Send a test
                </Button>
                <Button
                  type="button"
                  variant="outline"
                  class="pointer-coarse:min-h-11"
                  data-generic-channel-unlink
                  :disabled="channelBusy"
                  @click="confirmingUnlinkChannel = selectedChannel.channelId"
                >
                  Unlink
                </Button>
              </div>
            </template>
            <template v-else>
              <p>
                Generate a one-time link code and send it to
                <span v-if="selectedChannel.botHandle" class="font-mono text-foreground">{{ selectedChannel.botHandle.startsWith('@') ? selectedChannel.botHandle : `@${selectedChannel.botHandle}` }}</span>
                <span v-else>the {{ selectedChannel.displayName }} bot</span>
                to connect your account.
              </p>
              <div
                v-if="linkCodes[selectedChannel.channelId]"
                data-generic-channel-link-code
                class="flex flex-col gap-2 rounded-xl border bg-muted/40 p-3.5 text-sm text-foreground"
              >
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <div class="flex flex-wrap items-center gap-2">
                    <span class="font-mono text-base font-semibold tracking-wider">{{ linkCodes[selectedChannel.channelId]!.code }}</span>
                    <Button
                      type="button"
                      variant="outline"
                      size="sm"
                      class="pointer-coarse:min-h-11"
                      data-generic-copy-link-code
                      @click="copyLinkCodeValue(linkCodes[selectedChannel.channelId]!.code)"
                    >
                      <Check v-if="genericCodeCopied && genericCopiedText === linkCodes[selectedChannel.channelId]!.code" class="size-3.5" aria-hidden="true" />
                      <Copy v-else class="size-3.5" aria-hidden="true" />
                      <span>{{ genericCodeCopied && genericCopiedText === linkCodes[selectedChannel.channelId]!.code ? 'Copied' : 'Copy code' }}</span>
                    </Button>
                  </div>
                  <span class="text-xs text-muted-foreground">Expires {{ formatDate(linkCodes[selectedChannel.channelId]!.expiresAt) }}</span>
                </div>
                <p class="text-xs text-muted-foreground">
                  Send <span class="font-mono">/link {{ linkCodes[selectedChannel.channelId]!.code }}</span> to
                  <span v-if="selectedChannel.botHandle" class="font-mono">{{ selectedChannel.botHandle.startsWith('@') ? selectedChannel.botHandle : `@${selectedChannel.botHandle}` }}</span><span v-else>the bot</span>
                  in {{ selectedChannel.displayName }}.
                </p>
                <div v-if="linkCodes[selectedChannel.channelId]!.deepLinkUrl" class="flex flex-wrap gap-2 pt-1">
                  <Button
                    as="a"
                    :href="linkCodes[selectedChannel.channelId]!.deepLinkUrl"
                    target="_blank"
                    rel="noopener noreferrer"
                    size="sm"
                    class="pointer-coarse:min-h-11"
                    data-generic-channel-deep-link
                  >
                    <ExternalLink class="size-3.5" />
                    <span>Open in {{ selectedChannel.displayName }}</span>
                  </Button>
                </div>
              </div>
              <div class="flex flex-wrap gap-2">
                <Button
                  type="button"
                  class="pointer-coarse:min-h-11"
                  data-generic-channel-link-button
                  :disabled="channelBusy"
                  @click="linkMutation.mutate(selectedChannel.channelId)"
                >
                  {{ linkCodes[selectedChannel.channelId] ? 'Generate new code' : `Link ${selectedChannel.displayName}` }}
                </Button>
              </div>
            </template>
          </CardContent>
        </Card>
      </section>
    </ChannelRailLayout>

    <ConfirmDialog
      :open="confirmingUnlinkChannel !== null"
      :title="`Unlink ${confirmingUnlinkChannel ? labelFor(confirmingUnlinkChannel) : 'channel'}?`"
      description="Agents will stop receiving or sending messages on this channel until you link an account again."
      confirm-label="Unlink channel"
      confirming-label="Unlinking…"
      confirm-test-id="confirm-unlink-channel"
      :busy="unlinkMutation.isPending.value"
      @update:open="(open) => { if (!open) confirmingUnlinkChannel = null }"
      @confirm="confirmingUnlinkChannel && unlinkMutation.mutate(confirmingUnlinkChannel)"
    />
  </AdminPage>
</template>
