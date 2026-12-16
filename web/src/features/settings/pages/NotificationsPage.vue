<script setup lang="ts">
import { Bell, BellOff, Mail, Smartphone, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onMounted, ref, shallowRef } from 'vue'
import { RouterLink } from 'vue-router'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { detectPushSupport, disableBrowserPush, enableBrowserPush, getCurrentPushSubscription, type PushSupport } from '@/shared/push/pushClient'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { deletePushDevice, getPushStatus, sendTestPush, syncPushDevice } from '../pushApi'
import { getMyEmailDigest, updateMyEmailDigest } from '../profileApi'

const queryClient = useQueryClient()
const statusQuery = useQuery({ queryKey: keys.notifications.status(), queryFn: getPushStatus })
const status = computed(() => statusQuery.data.value)
const digestQuery = useQuery({ queryKey: keys.profile.emailDigest(), queryFn: getMyEmailDigest })
const digest = computed(() => digestQuery.data.value)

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

const confirmingRemoveDevice = shallowRef<{ id: string; label: string } | null>(null)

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
    confirmingRemoveDevice.value = null
    toast.success('Device removed.')
    return queryClient.invalidateQueries({ queryKey: keys.notifications.root() })
  },
  onError: (e) => {
    confirmingRemoveDevice.value = null
    error.value = e instanceof ApiError ? e.message : 'Could not remove that device.'
  },
})

const digestMutation = useMutation({
  mutationFn: (enabled: boolean) => updateMyEmailDigest(enabled),
  onSuccess: (saved) => {
    queryClient.setQueryData(keys.profile.emailDigest(), saved)
    toast.success(saved.enabled ? 'Offline email digest turned on.' : 'Offline email digest turned off.')
  },
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not update offline email digest.'
  },
})

const busy = computed(() => toggleMutation.isPending.value || testMutation.isPending.value || removeMutation.isPending.value || digestMutation.isPending.value)

const loadError = computed(() => {
  const e = statusQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your notification settings could not be loaded.'
})

function formatDate(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString('en-US', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
}
</script>

<template>
  <AdminPage
    title="Notifications"
    description="Get notified about direct messages, @mentions, agent replies, approval requests, and scheduled jobs while you are away."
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
            <EmptyTitle class="font-serif text-base font-semibold text-foreground">No devices yet</EmptyTitle>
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
              @click="confirmingRemoveDevice = { id: device.id, label: device.label }"
            >
              <Trash2 class="size-3.5" />
              <span>Remove</span>
            </Button>
          </li>
        </ul>
      </section>

      <Card v-if="digest" data-email-digest>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Mail class="size-4" />
            <span>Offline email digest</span>
          </CardTitle>
          <CardDescription>
            Receive a summary email of unread messages and mentions when you are away.
          </CardDescription>
        </CardHeader>
        <CardContent class="flex flex-col gap-3">
          <p v-if="!digest.systemEmailConfigured" data-digest-smtp-hint class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm text-muted-foreground">
            System email (SMTP) is not configured by an administrator yet.
          </p>
          <p v-else-if="!digest.emailSet" data-digest-email-hint class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm text-muted-foreground">
            Add an email address in
            <RouterLink to="/settings/account?tab=profile" class="underline underline-offset-4 hover:text-foreground">Profile settings</RouterLink>
            to receive offline email digests.
          </p>
          <div class="flex flex-wrap items-center gap-2">
            <Button
              type="button"
              data-toggle-digest
              :variant="digest.enabled ? 'outline' : 'default'"
              :disabled="busy || !digest.systemEmailConfigured || !digest.emailSet"
              @click="digestMutation.mutate(!digest.enabled)"
            >
              {{ digest.enabled ? 'Turn off email digest' : 'Turn on email digest' }}
            </Button>
          </div>
        </CardContent>
      </Card>

      <p class="text-xs text-muted-foreground">
        Telegram, Discord, and other messaging app updates are managed under <RouterLink to="/settings/integrations?tab=channels" data-channels-link class="underline underline-offset-4 hover:text-foreground">Connected Accounts → Channels</RouterLink>.
      </p>
    </template>

    <ConfirmDialog
      :open="confirmingRemoveDevice !== null"
      :title="`Remove ${confirmingRemoveDevice?.label ?? 'device'}?`"
      description="This browser or device will stop receiving push notifications until you turn them back on from it."
      confirm-label="Remove device"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-push-device"
      :busy="removeMutation.isPending.value"
      @update:open="(open) => { if (!open) confirmingRemoveDevice = null }"
      @confirm="confirmingRemoveDevice && removeMutation.mutate(confirmingRemoveDevice.id)"
    />
  </AdminPage>
</template>
