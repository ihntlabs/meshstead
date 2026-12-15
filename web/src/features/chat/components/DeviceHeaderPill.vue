<script setup lang="ts">
import { Laptop, Pause, Play, Settings2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useMediaQuery } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { listMyDevices, setDevicePaused, type UserDeviceView } from '@/features/settings/devicesApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Popover, PopoverContent, PopoverTrigger } from '@/shared/ui/popover'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/shared/ui/sheet'

const props = defineProps<{
  /** Strictly true ONLY in private 1-on-1 rooms (never shared or direct rooms). */
  isPrivateRoom: boolean
}>()

const router = useRouter()
const queryClient = useQueryClient()
const open = shallowRef(false)
const isDesktop = useMediaQuery('(min-width: 640px)')

const devicesQuery = useQuery({
  queryKey: keys.devices.mine(),
  queryFn: listMyDevices,
  enabled: computed(() => props.isPrivateRoom),
  staleTime: 30_000,
})

const allowPersonalDevices = computed(() => devicesQuery.data.value?.allowPersonalDevices ?? true)
const activeDevices = computed<UserDeviceView[]>(() => {
  if (!props.isPrivateRoom || !allowPersonalDevices.value) return []
  return (devicesQuery.data.value?.devices ?? []).filter((d) => d.online || d.inGraceWindow)
})

const primary = computed(() => activeDevices.value[0] ?? null)
const allPaused = computed(() => activeDevices.value.length > 0 && activeDevices.value.every((d) => d.paused))
const anyReconnecting = computed(() => activeDevices.value.some((d) => !d.online && d.inGraceWindow))

const statusWord = computed(() => {
  if (allPaused.value) return 'Paused'
  if (anyReconnecting.value && activeDevices.value.every((d) => !d.online)) return 'Reconnecting'
  return 'Connected'
})

const pillLabel = computed(() => {
  if (!primary.value) return ''
  if (activeDevices.value.length === 1) return `${primary.value.name} · ${statusWord.value}`
  return `${activeDevices.value.length} devices · ${statusWord.value}`
})

const dotClass = computed(() => (allPaused.value || anyReconnecting.value ? 'bg-status-warning' : 'bg-status-success'))

const togglingIds = shallowRef<ReadonlySet<string>>(new Set())
const pauseMutation = useMutation({
  mutationFn: ({ id, paused }: { id: string; paused: boolean }) => setDevicePaused(id, paused),
  onMutate: ({ id }) => {
    togglingIds.value = new Set([...togglingIds.value, id])
  },
  onSuccess: async (res) => {
    toast.success(res.paused ? 'Local device paused.' : 'Local device resumed.')
    await queryClient.invalidateQueries({ queryKey: keys.devices.root() })
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not update device state.')
  },
  onSettled: (_data, _err, { id }) => {
    const next = new Set(togglingIds.value)
    next.delete(id)
    togglingIds.value = next
  },
})

function toggleDevicePause(device: UserDeviceView) {
  pauseMutation.mutate({ id: device.id, paused: !device.paused })
}

function openSettings() {
  open.value = false
  void router.push('/settings/devices')
}

function deviceStatusText(device: UserDeviceView): string {
  if (device.paused) return 'Paused'
  if (device.online) return 'Connected'
  return 'Reconnecting'
}

function postureSummary(device: UserDeviceView): string {
  const files = device.filesPosture === 'AllowInRoots'
    ? `Files: Roots (${device.allowedRootCount})`
    : `Files: ${device.filesPosture}`
  const parts = [files, `Shell: ${device.shellPosture}`]
  if (device.screenPosture && device.screenPosture !== 'Off') {
    parts.push(`Screen: ${device.screenPosture}`)
  }
  if (device.cuaPosture && device.cuaPosture !== 'Off') {
    parts.push(`CUA: ${device.cuaPosture}`)
  }
  const activeApps = (device.mcpServers ?? []).filter((m) => m.posture !== 'Off')
  if (activeApps.length > 0) {
    const appSummary = activeApps.map((m) => `${m.name} (${m.toolCount})`).join(', ')
    parts.push(`Apps: ${appSummary}`)
  }
  return parts.join(' · ')
}
</script>

<template>
  <template v-if="isPrivateRoom && primary">
    <Popover v-if="isDesktop" v-model:open="open">
      <PopoverTrigger as-child>
        <button
          type="button"
          data-device-header-pill
          class="inline-flex max-w-[14rem] shrink-0 items-center gap-1.5 rounded-full border border-border/70 bg-muted/60 px-2.5 py-1 text-xs font-medium text-foreground transition-colors hover:bg-muted focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11"
          :aria-label="`Paired device: ${pillLabel}`"
        >
          <span :class="['size-1.5 shrink-0 rounded-full', dotClass]" aria-hidden="true" />
          <Laptop class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span class="truncate">{{ pillLabel }}</span>
        </button>
      </PopoverTrigger>
      <PopoverContent align="end" class="w-80 max-w-[calc(100vw-2rem)] p-3">
        <div class="space-y-3">
          <div class="flex items-center justify-between gap-2">
            <h3 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">
              Connected Device{{ activeDevices.length > 1 ? 's' : '' }}
            </h3>
            <span class="text-xs text-muted-foreground">Private chat only</span>
          </div>
          <ul class="space-y-2">
            <li
              v-for="device in activeDevices"
              :key="device.id"
              :data-device-hud-item="device.id"
              class="rounded-lg border border-border/60 bg-muted/30 p-2.5 text-xs"
            >
              <div class="flex items-start justify-between gap-2">
                <div class="min-w-0 space-y-0.5">
                  <div class="flex items-center gap-1.5">
                    <span
                      :class="[
                        'size-2 shrink-0 rounded-full',
                        device.paused || !device.online ? 'bg-status-warning' : 'bg-status-success',
                      ]"
                      aria-hidden="true"
                    />
                    <span class="truncate font-semibold text-foreground">{{ device.name }}</span>
                  </div>
                  <p class="text-[0.72rem] text-muted-foreground">
                    {{ deviceStatusText(device) }} · {{ postureSummary(device) }}
                  </p>
                </div>
                <Button
                  type="button"
                  :variant="device.paused ? 'default' : 'outline'"
                  size="sm"
                  data-device-pause-toggle
                  class="h-7 shrink-0 gap-1 px-2 text-xs pointer-coarse:min-h-11"
                  :disabled="togglingIds.has(device.id)"
                  @click="toggleDevicePause(device)"
                >
                  <Play v-if="device.paused" class="size-3" aria-hidden="true" />
                  <Pause v-else class="size-3" aria-hidden="true" />
                  {{ device.paused ? 'Resume' : 'Pause' }}
                </Button>
              </div>
            </li>
          </ul>
          <div class="flex items-center justify-between border-t pt-2">
            <span class="text-[0.72rem] text-muted-foreground">Pausing blocks local tools immediately.</span>
            <Button type="button" variant="ghost" size="sm" class="h-7 gap-1 px-2 text-xs pointer-coarse:min-h-11" @click="openSettings">
              <Settings2 class="size-3.5" aria-hidden="true" />
              Manage
            </Button>
          </div>
        </div>
      </PopoverContent>
    </Popover>

    <template v-else>
      <button
        type="button"
        data-device-header-pill
        class="inline-flex min-h-8 max-w-[7.25rem] shrink-0 items-center gap-1.5 rounded-full border border-border/70 bg-muted/60 px-2 py-1 text-xs font-medium text-foreground transition-colors active:bg-muted focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11"
        :aria-label="`Paired device: ${pillLabel}`"
        @click="open = true"
      >
        <span :class="['size-1.5 shrink-0 rounded-full', dotClass]" aria-hidden="true" />
        <Laptop class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span class="truncate">{{ activeDevices.length === 1 ? primary.name : `${activeDevices.length} devices` }}</span>
      </button>

      <Sheet v-model:open="open">
        <SheetContent side="bottom" class="max-h-[80dvh] rounded-t-2xl p-4 pb-[max(1rem,env(safe-area-inset-bottom))]">
          <SheetHeader class="p-0 text-left">
            <SheetTitle>Connected Device{{ activeDevices.length > 1 ? 's' : '' }}</SheetTitle>
            <SheetDescription>
              Local device tools only run in your private 1-on-1 chat. Pause at any time without disconnecting.
            </SheetDescription>
          </SheetHeader>
          <div class="mt-4 space-y-2.5">
            <div
              v-for="device in activeDevices"
              :key="device.id"
              :data-device-hud-item="device.id"
              class="flex items-center justify-between gap-3 rounded-xl border bg-card p-3"
            >
              <div class="min-w-0 space-y-0.5">
                <div class="flex items-center gap-1.5">
                  <span
                    :class="[
                      'size-2 shrink-0 rounded-full',
                      device.paused || !device.online ? 'bg-status-warning' : 'bg-status-success',
                    ]"
                    aria-hidden="true"
                  />
                  <span class="truncate text-sm font-semibold text-foreground">{{ device.name }}</span>
                </div>
                <p class="text-xs text-muted-foreground">
                  {{ deviceStatusText(device) }} · {{ postureSummary(device) }}
                </p>
              </div>
              <Button
                type="button"
                :variant="device.paused ? 'default' : 'outline'"
                size="sm"
                data-device-pause-toggle
                class="min-h-11 shrink-0 gap-1.5 px-3"
                :disabled="togglingIds.has(device.id)"
                @click="toggleDevicePause(device)"
              >
                <Play v-if="device.paused" class="size-3.5" aria-hidden="true" />
                <Pause v-else class="size-3.5" aria-hidden="true" />
                {{ device.paused ? 'Resume' : 'Pause' }}
              </Button>
            </div>
            <Button type="button" variant="outline" class="min-h-11 w-full gap-1.5" @click="openSettings">
              <Settings2 class="size-4" aria-hidden="true" />
              Manage paired devices
            </Button>
          </div>
        </SheetContent>
      </Sheet>
    </template>
  </template>
</template>
