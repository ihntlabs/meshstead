<script setup lang="ts">
import { ChevronDown, ChevronRight, Radar } from '@lucide/vue'
import { useMutation } from '@tanstack/vue-query'
import { computed, onMounted, ref, shallowRef, useId, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { discoverLocalProviders, type DiscoveredLocalRuntime } from '../api'

const props = withDefaults(
  defineProps<{
    collapsedByDefault?: boolean
  }>(),
  { collapsedByDefault: false },
)

const emit = defineEmits<{
  select: [runtime: DiscoveredLocalRuntime]
}>()

const urlInputId = useId()
const expanded = ref(!props.collapsedByDefault)
const userToggled = ref(false)
const discoveredRuntimes = shallowRef<DiscoveredLocalRuntime[] | null>(null)
const customLocalUrl = ref('')
const discoveryError = ref<string | null>(null)

watch(
  () => props.collapsedByDefault,
  (collapsed) => {
    if (!userToggled.value) expanded.value = !collapsed
  },
)

const discoverMutation = useMutation({
  mutationFn: (customUrl?: string | null) => discoverLocalProviders(customUrl),
  onMutate: () => {
    discoveryError.value = null
  },
  onSuccess: (res) => {
    discoveredRuntimes.value = res.runtimes
  },
  onError: (e) => {
    discoveryError.value = e instanceof ApiError ? e.message : 'Could not probe local providers.'
  },
})

const isDiscovering = computed(() => discoverMutation.isPending.value)

function runtimeLabel(kind: DiscoveredLocalRuntime['kind']) {
  if (kind === 'ollama') return 'Ollama'
  if (kind === 'lmstudio') return 'LM Studio'
  return 'Local OpenAI-compatible'
}

function toggleExpanded() {
  userToggled.value = true
  expanded.value = !expanded.value
}

function runDiscover() {
  userToggled.value = true
  expanded.value = true
  discoverMutation.mutate(customLocalUrl.value)
}

onMounted(() => {
  if (typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('discover') === 'local') {
    userToggled.value = true
    expanded.value = true
    discoverMutation.mutate(null)
  }
})
</script>

<template>
  <Card data-local-discovery-card class="shadow-soft">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <button
        type="button"
        data-local-discovery-toggle
        class="flex min-h-9 min-w-0 flex-1 items-start gap-2 text-left pointer-coarse:min-h-11"
        :aria-expanded="expanded"
        @click="toggleExpanded"
      >
        <ChevronDown v-if="expanded" class="mt-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <ChevronRight v-else class="mt-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <div class="flex min-w-0 flex-col gap-0.5">
          <CardTitle class="flex items-center gap-2 text-base">
            <Radar class="size-4 text-primary" aria-hidden="true" />
            <span>Local runtimes (Ollama &amp; LM Studio)</span>
          </CardTitle>
          <p class="text-sm text-muted-foreground">
            Automatically detect unauthenticated Ollama, LM Studio, or OpenAI-compatible runtimes on this machine or LAN. API keys are optional for local endpoints — if your LAN server requires a key, add it via Add provider → Custom OpenAI-compatible.
          </p>
        </div>
      </button>
      <Button
        type="button"
        variant="outline"
        size="sm"
        data-discover-local
        class="min-h-9 shrink-0 pointer-coarse:min-h-11"
        :disabled="isDiscovering"
        @click="runDiscover"
      >
        {{ isDiscovering ? 'Detecting…' : 'Detect local Ollama / LM Studio' }}
      </Button>
    </CardHeader>
    <CardContent v-if="expanded" data-local-discovery-body class="flex flex-col gap-3 pt-0">
      <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
        <label :for="urlInputId" class="sr-only">Optional local LAN address</label>
        <Input
          :id="urlInputId"
          v-model="customLocalUrl"
          type="url"
          autocorrect="off"
          autocapitalize="none"
          spellcheck="false"
          data-discover-custom-url
          placeholder="Optional local LAN address (e.g. http://192.168.1.20:11434)"
          class="sm:max-w-md"
        />
        <span class="text-xs text-muted-foreground">Optional — defaults also check localhost and host.docker.internal.</span>
      </div>

      <p
        v-if="discoveryError"
        data-discover-error
        role="alert"
        class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-semibold text-destructive"
      >
        {{ discoveryError }}
      </p>

      <p
        v-else-if="discoveredRuntimes !== null && discoveredRuntimes.length === 0"
        data-discover-empty
        class="rounded-xl border border-border/70 bg-muted/30 px-3.5 py-2.5 text-sm text-muted-foreground"
      >
        No unauthenticated local runtime responded. Start Ollama/LM Studio, enter its LAN address above, or use Add provider if your LAN endpoint requires an API key.
      </p>

      <ul v-else-if="discoveredRuntimes && discoveredRuntimes.length > 0" data-discover-results class="flex flex-col gap-2.5">
        <li
          v-for="rt in discoveredRuntimes"
          :key="rt.baseUrl"
          :data-discovered-runtime="rt.kind"
          class="flex flex-col gap-2 rounded-xl border border-border bg-card px-3.5 py-3 sm:flex-row sm:items-center sm:justify-between"
        >
          <div class="min-w-0 flex-1">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-semibold text-foreground">{{ runtimeLabel(rt.kind) }}</span>
              <code class="rounded bg-muted px-1.5 py-0.5 text-xs text-muted-foreground break-all">{{ rt.baseUrl }}</code>
              <span class="text-xs text-muted-foreground tabular-nums">
                {{ rt.models.length }} {{ rt.models.length === 1 ? 'model' : 'models' }}
              </span>
            </div>
            <div v-if="rt.models.length > 0" class="mt-1.5 flex flex-wrap gap-1.5">
              <span
                v-for="model in rt.models.slice(0, 6)"
                :key="model"
                class="rounded-md border border-border bg-muted/40 px-2 py-0.5 font-mono text-xs text-foreground"
              >
                {{ model }}
              </span>
              <span v-if="rt.models.length > 6" class="self-center text-xs text-muted-foreground">
                +{{ rt.models.length - 6 }} more
              </span>
            </div>
          </div>
          <Button
            type="button"
            size="sm"
            data-use-local-runtime
            class="min-h-9 shrink-0 pointer-coarse:min-h-11"
            @click="emit('select', rt)"
          >
            Use this runtime
          </Button>
        </li>
      </ul>
    </CardContent>
  </Card>
</template>
