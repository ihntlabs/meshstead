<script setup lang="ts">
import { Bell, BellOff, ExternalLink, Send, Smartphone, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onMounted, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { detectPushSupport, disableBrowserPush, enableBrowserPush, getCurrentPushSubscription, type PushSupport } from '@/shared/push/pushClient'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { createChannelLinkCode, listMyChannels, sendChannelTest, setChannelDefaultAgent, setChannelDelivery, unlinkChannel, type LinkCodeView } from '../channelsApi'
import { deletePushDevice, getPushStatus, sendTestPush, syncPushDevice } from '../pushApi'

const queryClient = useQueryClient()
const statusQuery = useQuery({ queryKey: keys.notifications.status(), queryFn: getPushStatus })
const status = computed(() => statusQuery.data.value)
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agents = computed(() => agentsQuery.data.value ?? [])

const support = ref<PushSupport>(detectPushSupport())
const currentEndpoint = ref<string | null>(null)
const currentDeviceId = ref<string | null>(null)
const error = ref<string | null>(null)

async function refreshBrowserState() {
  support.value = detectPushSupport()
  const sub = await getCurrentPushSubscription().catch(() => null)
  currentEndpoint.value = sub?.endpoint ?? null
  if (sub?.endpoint) {
    try {
      const res = await syncPushDevice(sub.endpoint)
      if (res.status === 'active') {
        currentDeviceId.value = res.deviceId
      } else {
        currentDeviceId.value = null
        if (res.status === 'other-person') {
          await sub.unsubscribe().catch(() => {})
          currentEndpoint.value = null
        }
      }
    } catch {
      currentDeviceId.value = null
    }
  } else {
    currentDeviceId.value = null
  }
}

onMounted(() => {
  void refreshBrowserState()
})

const thisDeviceEnabled = computed(() => {
  if (!currentEndpoint.value || !currentDeviceId.value) return false
  return status.value?.devices.some((d) => d.id === currentDeviceId.value) ?? false
})

const toggleMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    if (thisDeviceEnabled.value) {
      await disableBrowserPush()
      currentEndpoint.value = null
      currentDeviceId.value = null
      toast.success('Notifications turned off for this device.')
    } else {
      const vapidKey = status.value?.vapidPublicKey
      if (!vapidKey) throw new Error('Server push key is not loaded yet.')
      const created = await enableBrowserPush(vapidKey)
      const sub = await getCurrentPushSubscription().catch(() => null)
      currentEndpoint.value = sub?.endpoint ?? null
      currentDeviceId.value = created.id
      toast.success('Notifications turned on for this device.')
    }
  },
  onSuccess: async () => {
    support.value = detectPushSupport()
    await queryClient.invalidateQueries({ queryKey: keys.notifications.root() })
  },
  onError: (e) => {
    support.value = detectPushSupport()
    error.value = e instanceof ApiError ? e.message : e instanceof Error ? e.message : 'Could not update notifications for this device.'
  },
})

const testMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    const target = currentDeviceId.value ?? undefined
    const res = await sendTestPush(target)
    if (res.sent > 0) {
      toast.success('Test notification sent.')
    } else if (res.removed > 0) {
      currentDeviceId.value = null
      toast.error('This device subscription expired. Turn notifications on again.')
    } else {
      toast.error('The test notification could not be delivered.')
    }
    return res
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.notifications.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not send a test notification.'
  },
})

const removeMutation = useMutation({
  mutationFn: async (deviceId: string) => {
    error.value = null
    if (deviceId === currentDeviceId.value) {
      await disableBrowserPush()
      currentEndpoint.value = null
      currentDeviceId.value = null
    } else {
      await deletePushDevice(deviceId)
    }
  },
  onSuccess: () => {
    toast.success('Device removed.')
    return queryClient.invalidateQueries({ queryKey: keys.notifications.root() })
  },
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not remove that device.'
  },
})

const busy = computed(() => toggleMutation.isPending.value || testMutation.isPending.value || removeMutation.isPending.value)

const loadError = computed(() => {
  const e = statusQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your notification settings could not be loaded.'
})

function formatDate(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
}

const linkCode = ref<LinkCodeView | null>(null)
const channelError = ref<string | null>(null)

const channelsQuery = useQuery({
  queryKey: keys.channels.mine(),
  queryFn: listMyChannels,
  refetchInterval: (query) => {
    if (!linkCode.value) return false
    const tg = query.state.data?.find((c) => c.channelId === 'telegram')
    return tg?.linked ? false : 3000
  },
})

const telegram = computed(() => channelsQuery.data.value?.find((c) => c.channelId === 'telegram') ?? null)
const activeAgentDisplay = computed(() => {
  const id = telegram.value?.activeAgentId
  if (!id) return null
  return agents.value.find((a) => a.id === id)?.displayName ?? id
})

watch(
  () => telegram.value?.linked,
  (isLinked) => {
    if (isLinked && linkCode.value) {
      linkCode.value = null
      toast.success('Telegram account linked.')
    }
  },
)

const linkMutation = useMutation({
  mutationFn: async () => {
    channelError.value = null
    linkCode.value = await createChannelLinkCode('telegram')
  },
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not create a Telegram link code.'
  },
})

const deliveryToggleMutation = useMutation({
  mutationFn: async (enabled: boolean) => {
    channelError.value = null
    await setChannelDelivery('telegram', enabled)
    toast.success(enabled ? 'Telegram notifications turned on.' : 'Telegram notifications turned off.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not update Telegram notifications.'
  },
})

const defaultAgentMutation = useMutation({
  mutationFn: async (agentId: string) => {
    channelError.value = null
    await setChannelDefaultAgent('telegram', agentId)
    const name = agents.value.find((a) => a.id === agentId)?.displayName ?? agentId
    toast.success(`Telegram DMs now default to ${name}.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not switch default agent.'
  },
})

const channelTestMutation = useMutation({
  mutationFn: async () => {
    channelError.value = null
    const res = await sendChannelTest('telegram')
    if (res.sent) {
      toast.success('Test message sent to Telegram.')
    } else {
      toast.error(res.error ?? 'Could not send test message to Telegram.')
    }
    return res
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not send a Telegram test.'
  },
})

const unlinkMutation = useMutation({
  mutationFn: async () => {
    channelError.value = null
    await unlinkChannel('telegram')
    linkCode.value = null
    toast.success('Telegram account unlinked.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    channelError.value = e instanceof ApiError ? e.message : 'Could not unlink Telegram.'
  },
})

const channelBusy = computed(
  () => linkMutation.isPending.value
    || deliveryToggleMutation.isPending.value
    || defaultAgentMutation.isPending.value
    || channelTestMutation.isPending.value
    || unlinkMutation.isPending.value,
)

function onDefaultAgentChange(event: Event) {
  const value = (event.target as HTMLSelectElement).value
  if (value) defaultAgentMutation.mutate(value)
}
</script>

<template>
  <AdminPage
    title="Notifications"
    description="Get notified when scheduled jobs post, an agent needs approval, or an agent replies while you are away."
  >
    <p v-if="loadError || error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ error ?? loadError }}
    </p>

    <div v-if="statusQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading notification settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 18}%` }" />
    </div>

    <template v-else-if="status">
      <Card data-this-device>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Bell class="size-4" />
            <span>This device</span>
          </CardTitle>
          <CardDescription>
            Notifications arrive through this browser using end-to-end encryption.
          </CardDescription>
        </CardHeader>
        <CardContent class="flex flex-col gap-3">
          <p v-if="support.reason === 'ios-home-screen'" data-ios-hint class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm">
            On iPhone or iPad, tap <span class="font-semibold">Share</span>, then <span class="font-semibold">Add to Home Screen</span>, open Meshstead from there, and turn notifications on here.
          </p>
          <p v-else-if="support.reason === 'denied'" data-blocked-hint class="rounded-xl border border-destructive/30 bg-destructive/5 px-3.5 py-2.5 text-sm">
            Notifications are blocked in this browser. Allow notifications for this site in your browser settings and reload.
          </p>
          <p v-else-if="support.reason === 'insecure'" data-insecure-hint class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm">
            Web notifications require HTTPS.
          </p>
          <p v-else-if="support.reason === 'unsupported'" data-unsupported-hint class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm">
            This browser does not support Web Push notifications.
          </p>

          <div class="flex flex-wrap gap-2">
            <Button
              v-if="support.supported || thisDeviceEnabled"
              data-toggle-device
              :variant="thisDeviceEnabled ? 'outline' : 'default'"
              :disabled="busy"
              @click="toggleMutation.mutate()"
            >
              <BellOff v-if="thisDeviceEnabled" class="size-4" />
              <Bell v-else class="size-4" />
              <span>{{ thisDeviceEnabled ? 'Turn off for this device' : 'Turn on for this device' }}</span>
            </Button>

            <Button
              v-if="thisDeviceEnabled"
              data-send-test
              variant="outline"
              :disabled="busy"
              @click="testMutation.mutate()"
            >
              Send a test
            </Button>
          </div>
        </CardContent>
      </Card>

      <section class="flex flex-col gap-3" aria-label="Registered devices">
        <h2 class="text-sm font-semibold text-muted-foreground">Devices receiving notifications</h2>

        <Empty v-if="!status.devices.length" data-empty class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
          <EmptyHeader>
            <EmptyMedia variant="icon" class="size-10 rounded-xl bg-secondary text-secondary-foreground">
              <Smartphone class="size-5" />
            </EmptyMedia>
            <EmptyTitle class="font-serif text-base font-semibold text-foreground">No devices yet.</EmptyTitle>
            <EmptyDescription class="text-muted-foreground">Turn notifications on above from the browsers or phones you want to reach.</EmptyDescription>
          </EmptyHeader>
        </Empty>

        <ul v-else class="flex flex-col gap-3">
          <li
            v-for="device in status.devices"
            :key="device.id"
            :data-device="device.id"
            class="flex flex-wrap items-center justify-between gap-3 rounded-2xl border bg-card p-4 shadow-soft"
          >
            <div class="min-w-0 flex-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-medium break-words">{{ device.label }}</span>
                <Badge v-if="device.id === currentDeviceId" variant="secondary">This device</Badge>
              </div>
              <p class="mt-1 text-xs text-muted-foreground">
                Added {{ formatDate(device.addedAt) }} · Last notified {{ formatDate(device.lastPushedAt) }}
              </p>
            </div>
            <Button
              variant="outline"
              size="sm"
              :disabled="busy"
              :aria-label="`Remove ${device.label}`"
              @click="removeMutation.mutate(device.id)"
            >
              <Trash2 class="size-3.5" />
              <span>Remove</span>
            </Button>
          </li>
        </ul>
      </section>

      <section class="flex flex-col gap-3" aria-label="Messaging channels" data-telegram-section>
        <h2 class="text-sm font-semibold text-muted-foreground">Telegram</h2>

        <p v-if="channelError" data-telegram-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
          {{ channelError }}
        </p>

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
              Telegram is not configured for this organization yet. An admin can connect a bot under Admin → Channels.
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
                  @change="onDefaultAgentChange"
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
                  @click="deliveryToggleMutation.mutate(!telegram.deliveryEnabled)"
                >
                  {{ telegram.deliveryEnabled ? 'Notifications in Telegram: On' : 'Notifications in Telegram: Off' }}
                </Button>

                <Button
                  data-telegram-test
                  variant="outline"
                  :disabled="channelBusy"
                  @click="channelTestMutation.mutate()"
                >
                  Send a test
                </Button>

                <Button
                  data-telegram-unlink
                  variant="outline"
                  :disabled="channelBusy"
                  @click="unlinkMutation.mutate()"
                >
                  Unlink
                </Button>
              </div>
            </template>

            <template v-else>
              <p v-if="telegram.botHandle" class="text-sm text-muted-foreground">
                Link your Telegram account to <span class="font-mono">@{{ telegram.botHandle }}</span>.
              </p>

              <div v-if="linkCode" data-telegram-link-code class="flex flex-col gap-2 rounded-xl border bg-muted/40 p-3.5 text-sm">
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <span class="font-mono text-base font-semibold tracking-wider">{{ linkCode.code }}</span>
                  <span class="text-xs text-muted-foreground">Expires {{ formatDate(linkCode.expiresAt) }}</span>
                </div>
                <p class="text-xs text-muted-foreground">
                  Or send <span class="font-mono">/link {{ linkCode.code }}</span> to <span v-if="telegram.botHandle" class="font-mono">@{{ telegram.botHandle }}</span><span v-else>the bot</span> in Telegram.
                </p>
                <div v-if="linkCode.deepLinkUrl" class="pt-1">
                  <Button as="a" :href="linkCode.deepLinkUrl" target="_blank" rel="noopener noreferrer" size="sm" data-telegram-deep-link>
                    <ExternalLink class="size-3.5" />
                    <span>Open in Telegram</span>
                  </Button>
                </div>
              </div>

              <div class="flex flex-wrap gap-2">
                <Button
                  data-telegram-link-button
                  :disabled="channelBusy"
                  @click="linkMutation.mutate()"
                >
                  {{ linkCode ? 'Generate new code' : 'Link Telegram' }}
                </Button>
              </div>
            </template>
          </CardContent>
        </Card>
      </section>
    </template>
  </AdminPage>
</template>
