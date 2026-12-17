<script setup lang="ts">
import { Globe } from '@lucide/vue'
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Textarea } from '@/shared/ui/textarea'
import WorkspaceEgressGrantsSection from './WorkspaceEgressGrantsSection.vue'
import {
  setWorkspaceNetwork,
  setWorkspaceNetworkPolicy,
  type WorkspaceNetworkMode,
  type WorkspaceNetworkPolicyUpdate,
  type WorkspaceNetworkView,
} from '../api'

const props = defineProps<{
  network: WorkspaceNetworkView
}>()

const MEANS =
  'When enabled, agent commands can reach the public internet (package installs, git over HTTPS, downloads, and public APIs) without per-request approval. Local network hosts and non-HTTPS ports stay blocked unless explicitly allowed in Infrastructure & Safety → Network rules.'
const ACCEPTS =
  'An agent reading untrusted content could exfiltrate conversation or workspace data (including shared room files) to external hosts or act from this server’s IP address.'

const mode = computed<WorkspaceNetworkMode>(() => props.network.mode ?? (props.network.on ? 'full' : 'off'))

/** "On (the default)" until an admin has changed it; after that, when and by whom. */
const networkLine = (n: WorkspaceNetworkView, m: WorkspaceNetworkMode) => {
  const state = m === 'off' ? 'Off' : m === 'allowlist' ? 'Allow-list' : 'On'
  if (!n.since) return m === 'full' ? 'On (default)' : state
  const date = new Date(n.since).toLocaleDateString('en-US')
  return `${state} since ${date}${n.byName ? `, by ${n.byName}` : ''}`
}

const networkAbout = (m: WorkspaceNetworkMode) => {
  if (m === 'off') return 'Workspace commands cannot access the internet. Agents can still fetch public web pages with the web fetch tool.'
  if (m === 'allowlist') return 'Commands can only reach hosts matched by the enabled presets and custom domain entries below.'
  return 'Workspace commands can reach the public internet.'
}

const editorOpen = ref(mode.value === 'allowlist')
const selectedPresets = ref<string[]>([...(props.network.presets ?? [])])
const hostsText = ref((props.network.allowedHosts ?? []).join('\n'))

watch(
  () => props.network,
  (n) => {
    const m: WorkspaceNetworkMode = n.mode ?? (n.on ? 'full' : 'off')
    selectedPresets.value = [...(n.presets ?? [])]
    hostsText.value = (n.allowedHosts ?? []).join('\n')
    editorOpen.value = m === 'allowlist'
  },
)

const queryClient = useQueryClient()
const card = useTemplateRef<HTMLElement>('card')
const lastAction = ref<'toggle' | 'policy'>('toggle')

// One toggle button, one policy mutation. While either is pending, buttons stay disabled to stop duplicate saves.
const toggleChange = useMutation({
  mutationFn: (on: boolean) => {
    lastAction.value = 'toggle'
    return setWorkspaceNetwork(on)
  },
  onSuccess: (_result, on) => {
    toast.success(on ? 'Workspace network is on.' : 'Workspace network is off. Open connections were closed.')
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.sandbox.root() }),
})

const policyChange = useMutation({
  mutationFn: (policy: WorkspaceNetworkPolicyUpdate) => {
    lastAction.value = 'policy'
    return setWorkspaceNetworkPolicy(policy)
  },
  onSuccess: (_result, policy) => {
    if (policy.mode === 'allowlist') {
      toast.success('Workspace network allow-list saved. Existing connections were refreshed.')
    } else if (policy.mode === 'full') {
      editorOpen.value = false
      toast.success('Workspace network is on.')
    } else {
      editorOpen.value = false
      toast.success('Workspace network is off. Open connections were closed.')
    }
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.sandbox.root() }),
})

const pending = computed(() => toggleChange.isPending.value || policyChange.isPending.value)

// Restore focus to the toggle button after the toggle completes (matches existing keyboard behaviour).
watch(toggleChange.isPending, async (isPending, was) => {
  if (!was || isPending) return
  await nextTick()
  card.value?.querySelector<HTMLButtonElement>('[data-network-toggle]')?.focus()
})

const changeError = computed(() => {
  const e = lastAction.value === 'policy' ? policyChange.error.value : toggleChange.error.value
  if (!e) return null
  if (e instanceof ApiError) {
    return e.status === 409
      ? 'Settings changed concurrently. Refreshed with the latest state.'
      : e.message
  }
  return 'Could not update workspace network policy.'
})

const openEditor = () => {
  selectedPresets.value = [...(props.network.presets ?? [])]
  hostsText.value = (props.network.allowedHosts ?? []).join('\n')
  editorOpen.value = true
}

const togglePreset = (id: string, checked: boolean | 'indeterminate') => {
  const on = checked === true
  selectedPresets.value = on
    ? selectedPresets.value.includes(id)
      ? selectedPresets.value
      : [...selectedPresets.value, id]
    : selectedPresets.value.filter((p) => p !== id)
}

const saveAllowlist = () => {
  const allowedHosts = hostsText.value
    .split(/[\s,]+/)
    .map((s) => s.trim())
    .filter(Boolean)
  policyChange.mutate({
    mode: 'allowlist',
    presets: [...selectedPresets.value],
    allowedHosts,
  })
}
</script>

<template>
  <section ref="card" data-network class="flex items-start gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5" aria-labelledby="workspace-network-title">
    <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
      <Globe class="size-5" />
    </span>
    <div class="flex min-w-0 flex-1 flex-col gap-3">
      <div class="flex flex-col gap-1">
        <h2 id="workspace-network-title" class="font-serif text-base font-semibold text-card-foreground">Workspace network</h2>
        <p data-network-state class="text-[0.9375rem] font-semibold leading-relaxed text-card-foreground">{{ networkLine(network, mode) }}</p>
        <p data-network-about class="text-sm leading-snug text-muted-foreground">{{ networkAbout(mode) }}</p>
        <p v-if="!network.on" data-network-means class="text-sm leading-snug text-muted-foreground">{{ MEANS }}</p>
        <!-- Shown in all states: on is the default, so the risk must be visible while it is enabled. -->
        <p data-network-accepts class="text-sm leading-snug text-muted-foreground">{{ ACCEPTS }}</p>
      </div>
      <p v-if="changeError" data-network-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ changeError }}</p>
      <div class="flex flex-wrap items-center gap-x-3 gap-y-2">
        <Button
          type="button"
          data-network-toggle
          :variant="network.on ? 'outline' : 'default'"
          :disabled="pending"
          :aria-describedby="network.on ? 'workspace-network-hint' : undefined"
          @click="toggleChange.mutate(!network.on)"
        >{{ network.on ? 'Turn off' : 'Turn on' }}</Button>
        <Button
          v-if="mode === 'full' && !editorOpen"
          type="button"
          data-network-restrict
          variant="outline"
          :disabled="pending"
          @click="openEditor"
        >Restrict to allow-list</Button>
        <Button
          v-if="mode === 'allowlist'"
          type="button"
          data-network-full
          variant="outline"
          :disabled="pending"
          @click="policyChange.mutate({ mode: 'full' })"
        >Allow full internet</Button>
        <p v-if="network.on" id="workspace-network-hint" class="text-sm text-muted-foreground">Turning off closes all active connections immediately.</p>
      </div>
      <div v-if="editorOpen && mode !== 'off'" data-allowlist-editor class="flex flex-col gap-3 rounded-xl border bg-background/60 p-3.5">
        <div v-if="network.availablePresets?.length" class="flex flex-col gap-2">
          <p class="text-sm font-semibold text-card-foreground">Curated presets</p>
          <div class="flex flex-col gap-2">
            <label
              v-for="preset in network.availablePresets"
              :key="preset.id"
              class="flex cursor-pointer items-start gap-2.5 text-sm"
            >
              <Checkbox
                :model-value="selectedPresets.includes(preset.id)"
                :data-network-preset="preset.id"
                :disabled="pending"
                class="mt-0.5"
                @update:model-value="(v) => togglePreset(preset.id, v)"
              />
              <span class="flex flex-col">
                <span class="font-medium text-card-foreground">{{ preset.name }}</span>
                <span class="text-xs text-muted-foreground">{{ preset.description }}</span>
              </span>
            </label>
          </div>
        </div>
        <div class="flex flex-col gap-1.5">
          <label for="workspace-network-hosts" class="text-sm font-semibold text-card-foreground">Custom domains</label>
          <Textarea
            id="workspace-network-hosts"
            v-model="hostsText"
            data-network-hosts
            rows="3"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            :disabled="pending"
            placeholder="api.openai.com&#10;*.internal.example"
            class="font-mono text-xs"
          />
          <p class="text-xs text-muted-foreground">One domain or *.domain wildcard per line (schemes, paths, ports, and bare TLDs like *.com are rejected).</p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <Button type="button" data-network-save-allowlist :disabled="pending" @click="saveAllowlist">Save allow-list</Button>
          <Button v-if="mode === 'full'" type="button" variant="ghost" :disabled="pending" @click="editorOpen = false">Cancel</Button>
        </div>
      </div>
      <WorkspaceEgressGrantsSection v-if="mode === 'allowlist'" show-when-empty />
    </div>
  </section>
</template>
