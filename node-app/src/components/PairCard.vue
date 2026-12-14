<script setup lang="ts">
import { Link2, X } from '@lucide/vue'
import { shallowRef, useId, watch } from 'vue'
import type { PairDeepLink } from '@/lib/deepLink'

const props = defineProps<{
  pendingPairLink: PairDeepLink | null
  busyAction: string | null
  sidecarRunning: boolean
}>()

const emit = defineEmits<{
  pair: [payload: { serverUrl: string; code: string; deviceName?: string }]
  dismissLink: []
}>()

const serverId = useId()
const codeId = useId()
const nameId = useId()

const serverUrl = shallowRef(props.pendingPairLink?.serverUrl ?? '')
const code = shallowRef(props.pendingPairLink?.code ?? '')
const deviceName = shallowRef(props.pendingPairLink?.deviceName ?? '')

watch(
  () => props.pendingPairLink,
  (link) => {
    if (link) {
      serverUrl.value = link.serverUrl
      code.value = link.code
      deviceName.value = link.deviceName
    }
  },
  { immediate: true },
)

function submitPair() {
  if (!serverUrl.value.trim() || !code.value.trim()) return
  emit('pair', {
    serverUrl: serverUrl.value.trim(),
    code: code.value.trim(),
    deviceName: deviceName.value.trim() || undefined,
  })
}
</script>

<template>
  <section data-pair-card class="space-y-4 rounded-xl border bg-card p-4">
    <div class="space-y-1">
      <h2 class="text-sm font-semibold text-foreground">Pair this computer</h2>
      <p class="text-xs text-muted-foreground">
        Generate a 6-character pairing code in Meshstead under <span class="font-medium text-foreground">Settings → Devices</span>, or click <span class="font-medium text-foreground">Open in Meshstead Node</span>.
      </p>
    </div>

    <div
      v-if="pendingPairLink"
      data-deeplink-banner
      class="flex items-start justify-between gap-2 rounded-lg border border-notice-border bg-notice px-3 py-2 text-xs text-notice-foreground"
    >
      <div class="flex items-start gap-2">
        <Link2 class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
        <p>
          Ready to pair from your browser link. Confirm the server and code below before connecting.
        </p>
      </div>
      <button
        type="button"
        aria-label="Dismiss deep link"
        class="shrink-0 cursor-pointer rounded p-0.5 opacity-75 hover:opacity-100"
        @click="emit('dismissLink')"
      >
        <X class="size-3.5" aria-hidden="true" />
      </button>
    </div>

    <form class="space-y-3" @submit.prevent="submitPair">
      <div class="space-y-1">
        <label :for="serverId" class="block text-xs font-medium text-foreground">Server URL</label>
        <input
          :id="serverId"
          v-model="serverUrl"
          type="url"
          required
          placeholder="https://meshstead.example.com"
          class="w-full rounded-lg border border-input bg-background px-3 py-2 text-sm text-foreground placeholder:text-muted-foreground focus:outline-2 focus:outline-ring"
        />
      </div>

      <div class="grid grid-cols-2 gap-2.5">
        <div class="space-y-1">
          <label :for="codeId" class="block text-xs font-medium text-foreground">Pairing code</label>
          <input
            :id="codeId"
            v-model="code"
            type="text"
            required
            placeholder="ABC123"
            class="w-full rounded-lg border border-input bg-background px-3 py-2 font-mono text-sm uppercase text-foreground placeholder:text-muted-foreground focus:outline-2 focus:outline-ring"
          />
        </div>

        <div class="space-y-1">
          <label :for="nameId" class="block text-xs font-medium text-foreground">Device name</label>
          <input
            :id="nameId"
            v-model="deviceName"
            type="text"
            maxlength="80"
            placeholder="Optional"
            class="w-full rounded-lg border border-input bg-background px-3 py-2 text-sm text-foreground placeholder:text-muted-foreground focus:outline-2 focus:outline-ring"
          />
        </div>
      </div>

      <button
        type="submit"
        data-pair-submit
        :disabled="!sidecarRunning || busyAction === 'pair' || !serverUrl.trim() || !code.trim()"
        class="w-full cursor-pointer rounded-lg bg-primary px-4 py-2 text-sm font-semibold text-primary-foreground transition-opacity hover:opacity-90 disabled:cursor-not-allowed disabled:opacity-50"
      >
        {{ busyAction === 'pair' ? 'Pairing…' : 'Pair this computer' }}
      </button>
    </form>
  </section>
</template>
