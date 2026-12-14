<script setup lang="ts">
import { Check, ChevronRight, Copy, FolderPlus, Stethoscope, Trash2 } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, useId } from 'vue'
import type {
  CuaDoctorResult,
  NodeCuaPosture,
  NodeFilesPosture,
  NodePolicyConfig,
  NodeScreenPosture,
  NodeShellPosture,
} from '@/lib/bridgeTypes'

const props = defineProps<{
  policy: NodePolicyConfig | null
  cuaDriverInstalled: boolean
  cuaDriverPath: string | null
  cuaDoctor: CuaDoctorResult | null
  autostartEnabled: boolean
  busyAction: string | null
}>()

const emit = defineEmits<{
  updatePolicy: [policy: NodePolicyConfig]
  addFolder: []
  removeFolder: [path: string]
  runCuaDoctor: []
  toggleAutostart: [enabled: boolean]
}>()

const autostartId = useId()
const isWindows = computed(() =>
  typeof navigator !== 'undefined' && /windows/i.test(navigator.userAgent),
)
const cuaInstallCommand = computed(() =>
  isWindows.value ? 'irm https://cua.ai/driver/install.ps1 | iex' : 'curl -fsSL https://cua.ai/driver/install.sh | sh',
)
const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })

function setFilesPosture(files: NodeFilesPosture) {
  if (!props.policy) return
  emit('updatePolicy', { ...props.policy, files })
}

function setShellPosture(shell: NodeShellPosture) {
  if (!props.policy) return
  emit('updatePolicy', { ...props.policy, shell })
}

function setScreenPosture(screen: NodeScreenPosture) {
  if (!props.policy) return
  emit('updatePolicy', { ...props.policy, screen })
}

function setCuaPosture(cua: NodeCuaPosture) {
  if (!props.policy) return
  emit('updatePolicy', { ...props.policy, cua })
}

function setCuaLeaseMinutes(minutes: number) {
  if (!props.policy) return
  emit('updatePolicy', { ...props.policy, cuaLeaseMinutes: minutes })
}

const FILE_OPTIONS: Array<{ value: NodeFilesPosture; label: string }> = [
  { value: 'Off', label: 'Off' },
  { value: 'Ask', label: 'Ask' },
  { value: 'AllowInRoots', label: 'Allow in folders' },
]

const ASK_OPTIONS: Array<{ value: 'Off' | 'Ask' | 'Allow'; label: string }> = [
  { value: 'Off', label: 'Off' },
  { value: 'Ask', label: 'Ask' },
  { value: 'Allow', label: 'Allow' },
]

const CUA_OPTIONS: Array<{ value: NodeCuaPosture; label: string }> = [
  { value: 'Off', label: 'Off' },
  { value: 'Ask', label: 'Ask' },
  { value: 'Lease', label: 'Lease' },
]

const LEASE_DURATIONS = [1, 3, 5, 10, 15]
</script>

<template>
  <div v-if="policy" data-permissions-panel class="space-y-4">
    <section class="space-y-3 rounded-xl border bg-card p-3.5">
      <h2 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Local permissions</h2>

      <div class="space-y-1.5">
        <div class="flex items-center justify-between text-xs">
          <span class="font-medium text-foreground">Files</span>
          <span class="text-muted-foreground">Read & edit inside allowed folders</span>
        </div>
        <div class="grid grid-cols-3 gap-1 rounded-lg bg-muted p-1">
          <button
            v-for="opt in FILE_OPTIONS"
            :key="opt.value"
            type="button"
            :data-posture-files="opt.value"
            :disabled="busyAction === 'update_policy'"
            :class="[
              'cursor-pointer rounded-md px-2 py-1.5 text-xs font-medium transition-colors',
              policy.files === opt.value
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="setFilesPosture(opt.value)"
          >
            {{ opt.label }}
          </button>
        </div>
      </div>

      <div class="space-y-1.5">
        <div class="flex items-center justify-between text-xs">
          <span class="font-medium text-foreground">Shell commands</span>
          <span class="text-muted-foreground">Run terminal commands</span>
        </div>
        <div class="grid grid-cols-3 gap-1 rounded-lg bg-muted p-1">
          <button
            v-for="opt in ASK_OPTIONS"
            :key="opt.value"
            type="button"
            :data-posture-shell="opt.value"
            :disabled="busyAction === 'update_policy'"
            :class="[
              'cursor-pointer rounded-md px-2 py-1.5 text-xs font-medium transition-colors',
              policy.shell === opt.value
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="setShellPosture(opt.value)"
          >
            {{ opt.label }}
          </button>
        </div>
      </div>

      <div class="space-y-1.5">
        <div class="flex items-center justify-between text-xs">
          <span class="font-medium text-foreground">Screen capture</span>
          <span class="text-muted-foreground">Single screenshots</span>
        </div>
        <div class="grid grid-cols-3 gap-1 rounded-lg bg-muted p-1">
          <button
            v-for="opt in ASK_OPTIONS"
            :key="opt.value"
            type="button"
            :data-posture-screen="opt.value"
            :disabled="busyAction === 'update_policy'"
            :class="[
              'cursor-pointer rounded-md px-2 py-1.5 text-xs font-medium transition-colors',
              policy.screen === opt.value
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="setScreenPosture(opt.value)"
          >
            {{ opt.label }}
          </button>
        </div>
      </div>

      <div class="space-y-1.5">
        <div class="flex items-center justify-between text-xs">
          <span class="font-medium text-foreground">Desktop control (CUA)</span>
          <span class="text-muted-foreground">Mouse, keyboard & windows</span>
        </div>
        <div class="grid grid-cols-3 gap-1 rounded-lg bg-muted p-1">
          <button
            v-for="opt in CUA_OPTIONS"
            :key="opt.value"
            type="button"
            :data-posture-cua="opt.value"
            :disabled="busyAction === 'update_policy'"
            :class="[
              'cursor-pointer rounded-md px-2 py-1.5 text-xs font-medium transition-colors',
              policy.cua === opt.value
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="setCuaPosture(opt.value)"
          >
            {{ opt.label }}
          </button>
        </div>

        <div v-if="policy.cua === 'Lease'" class="flex items-center justify-between pt-1 text-xs">
          <span class="text-muted-foreground">Lease duration</span>
          <div class="flex items-center gap-1">
            <button
              v-for="mins in LEASE_DURATIONS"
              :key="mins"
              type="button"
              :disabled="busyAction === 'update_policy'"
              :class="[
                'cursor-pointer rounded-md border px-2 py-0.5 text-xs font-medium transition-colors',
                policy.cuaLeaseMinutes === mins
                  ? 'border-primary bg-primary/12 text-primary'
                  : 'border-border bg-background text-muted-foreground hover:text-foreground',
              ]"
              @click="setCuaLeaseMinutes(mins)"
            >
              {{ mins }}m
            </button>
          </div>
        </div>
      </div>
    </section>

    <section class="space-y-2.5 rounded-xl border bg-card p-3.5">
      <div class="flex items-center justify-between gap-2">
        <div>
          <h2 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Allowed folders</h2>
          <p class="text-xs text-muted-foreground">Agents can access files inside these folders.</p>
        </div>
        <button
          type="button"
          data-add-folder
          :disabled="busyAction === 'update_policy'"
          class="inline-flex shrink-0 cursor-pointer items-center gap-1.5 rounded-lg border bg-background px-2.5 py-1.5 text-xs font-medium text-foreground transition-colors hover:bg-muted disabled:opacity-50"
          @click="emit('addFolder')"
        >
          <FolderPlus class="size-3.5" aria-hidden="true" />
          Add folder…
        </button>
      </div>

      <p v-if="policy.allowInRoots.length === 0" class="rounded-lg bg-muted/60 px-3 py-2 text-xs text-muted-foreground">
        No folders added yet.
      </p>

      <ul v-else class="divide-y rounded-lg border bg-background">
        <li
          v-for="folder in policy.allowInRoots"
          :key="folder"
          class="flex items-center justify-between gap-2 px-3 py-2 text-xs"
        >
          <span class="min-w-0 truncate font-mono text-foreground select-text" :title="folder">{{ folder }}</span>
          <button
            type="button"
            :aria-label="`Remove ${folder}`"
            class="shrink-0 cursor-pointer rounded p-1 text-muted-foreground transition-colors hover:bg-destructive/10 hover:text-destructive"
            @click="emit('removeFolder', folder)"
          >
            <Trash2 class="size-3.5" aria-hidden="true" />
          </button>
        </li>
      </ul>
    </section>

    <section class="space-y-2.5 rounded-xl border bg-card p-3.5">
      <div class="flex items-center justify-between gap-2">
        <div class="min-w-0">
          <h2 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Desktop control driver</h2>
          <p class="truncate text-xs text-muted-foreground">
            {{ cuaDriverInstalled ? (cuaDriverPath || 'cua-driver installed') : 'cua-driver not detected yet' }}
          </p>
        </div>
        <button
          type="button"
          data-run-cua-doctor
          :disabled="busyAction === 'cua_doctor'"
          class="inline-flex shrink-0 cursor-pointer items-center gap-1.5 rounded-lg border bg-background px-2.5 py-1.5 text-xs font-medium text-foreground transition-colors hover:bg-muted disabled:opacity-50"
          @click="emit('runCuaDoctor')"
        >
          <Stethoscope class="size-3.5" aria-hidden="true" />
          {{ busyAction === 'cua_doctor' ? 'Checking…' : 'Run Doctor' }}
        </button>
      </div>

      <p
        v-if="cuaDoctor"
        data-cua-doctor-result
        :class="[
          'rounded-lg border px-2.5 py-2 text-xs',
          cuaDoctor.ok
            ? 'border-status-success/40 bg-status-success/10 text-status-success'
            : 'border-status-warning/40 bg-accent/60 text-accent-foreground',
        ]"
      >
        {{ cuaDoctor.message }}
        <template v-if="cuaDoctor.tools.length > 0">
          ({{ cuaDoctor.tools.length }} driver tools)
        </template>
      </p>

      <details v-if="!cuaDriverInstalled" class="group rounded-lg border bg-muted/30 px-3 py-2 text-xs text-muted-foreground">
        <summary class="flex cursor-pointer list-none items-center gap-1 font-medium text-foreground [&::-webkit-details-marker]:hidden">
          <ChevronRight class="size-3.5 transition-transform group-open:rotate-90" aria-hidden="true" />
          How to install cua-driver
        </summary>
        <div class="mt-2 flex items-center gap-2">
          <pre class="flex-1 overflow-x-auto rounded border bg-card px-2 py-1.5 font-mono text-xs text-foreground select-text"><code>{{ cuaInstallCommand }}</code></pre>
          <button
            type="button"
            class="inline-flex shrink-0 cursor-pointer items-center gap-1 rounded border bg-card px-2 py-1.5 text-xs font-medium text-foreground hover:bg-muted"
            @click="copy(cuaInstallCommand)"
          >
            <Check v-if="copied" class="size-3.5" aria-hidden="true" />
            <Copy v-else class="size-3.5" aria-hidden="true" />
            {{ copied ? 'Copied' : 'Copy' }}
          </button>
        </div>
      </details>

      <label :for="autostartId" class="flex cursor-pointer items-center justify-between gap-2 border-t pt-2.5 text-xs">
        <span class="font-medium text-foreground">Start Meshstead Node at login</span>
        <input
          :id="autostartId"
          type="checkbox"
          :checked="autostartEnabled"
          class="size-4 accent-primary"
          @change="emit('toggleAutostart', ($event.target as HTMLInputElement).checked)"
        />
      </label>
    </section>
  </div>
</template>
