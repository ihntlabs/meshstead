<script setup lang="ts">
import {
  Boxes,
  CheckCircle2,
  Eye,
  Plus,
  RefreshCw,
  ShieldOff,
  Stethoscope,
  Trash2,
  XCircle,
} from '@lucide/vue'
import { useTimestamp } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import type {
  LocalMcpPreset,
  LocalMcpServerConfig,
  McpDoctorResult,
  NodeAdvertisedMcpServer,
  NodeLocalMcpPosture,
  NodeLocalMcpTransport,
} from '@/lib/bridgeTypes'

const props = defineProps<{
  configuredServers: LocalMcpServerConfig[]
  advertisedServers: NodeAdvertisedMcpServer[]
  presets: LocalMcpPreset[]
  doctorResults: Record<string, McpDoctorResult>
  leaseExpiries: Record<string, string>
  busyAction: string | null
}>()

const emit = defineEmits<{
  addPreset: [presetId: string]
  addCustom: [server: LocalMcpServerConfig]
  updateServer: [server: LocalMcpServerConfig]
  removeServer: [slug: string]
  runDoctor: [slug: string]
  refreshTools: [slug: string]
  revokeLease: [slug: string]
}>()

const now = useTimestamp()

const showCustomForm = shallowRef(false)
const customSlug = shallowRef('')
const customName = shallowRef('')
const customTransport = shallowRef<NodeLocalMcpTransport>('Stdio')
const customCommand = shallowRef('')
const customArgs = shallowRef('')
const customUrl = shallowRef('')
const expandedToolsSlug = shallowRef<string | null>(null)

const fallbackPresets: LocalMcpPreset[] = [
  {
    id: 'blender',
    name: 'Blender',
    description: '3D modeling, scene inspection, materials, and viewport rendering via blender-mcp.',
    transport: 'Stdio',
    command: 'uvx',
    args: ['blender-mcp'],
    defaultEnv: { BLENDER_HOST: 'localhost', BLENDER_PORT: '9876' },
    defaultPosture: 'Lease',
    defaultLeaseMinutes: 10,
    visionOnly: false,
    featured: true,
  },
  {
    id: 'godot',
    name: 'Godot',
    description: 'Godot Engine scene tree, GDScript, and project tooling via godot-mcp.',
    transport: 'Stdio',
    command: 'npx',
    args: ['-y', 'godot-mcp'],
    defaultEnv: {},
    defaultPosture: 'Lease',
    defaultLeaseMinutes: 10,
    visionOnly: false,
    featured: false,
  },
  {
    id: 'unity',
    name: 'Unity',
    description: 'Unity Editor scene, asset, and playmode control via local MCP bridge.',
    transport: 'Http',
    command: null,
    args: [],
    defaultEnv: {},
    defaultPosture: 'Lease',
    defaultLeaseMinutes: 10,
    visionOnly: false,
    featured: false,
  },
  {
    id: 'freecad',
    name: 'FreeCAD',
    description: 'Parametric CAD modeling and geometry export via FreeCAD MCP.',
    transport: 'Stdio',
    command: 'uvx',
    args: ['freecad-mcp'],
    defaultEnv: {},
    defaultPosture: 'Lease',
    defaultLeaseMinutes: 10,
    visionOnly: false,
    featured: false,
  },
  {
    id: 'ableton',
    name: 'Ableton Live',
    description: 'DAW session, track, and MIDI/clip control via ableton-mcp.',
    transport: 'Stdio',
    command: 'uvx',
    args: ['ableton-mcp'],
    defaultEnv: {},
    defaultPosture: 'Lease',
    defaultLeaseMinutes: 10,
    visionOnly: false,
    featured: false,
  },
  {
    id: 'custom',
    name: 'Custom MCP Server',
    description: 'User-configured local stdio or loopback Streamable HTTP MCP server.',
    transport: 'Stdio',
    command: null,
    args: [],
    defaultEnv: {},
    defaultPosture: 'Ask',
    defaultLeaseMinutes: 10,
    visionOnly: false,
    featured: false,
  },
]

const availablePresets = computed(() =>
  props.presets.length > 0 ? props.presets : fallbackPresets,
)

const advertisedBySlug = computed(() => {
  const map = new Map<string, NodeAdvertisedMcpServer>()
  for (const s of props.advertisedServers) {
    map.set(s.slug.toLowerCase(), s)
  }
  return map
})

const configuredSlugs = computed(
  () => new Set(props.configuredServers.map((s) => s.slug.toLowerCase())),
)

const postures: NodeLocalMcpPosture[] = ['Off', 'Ask', 'Lease', 'Allow']

function handlePresetClick(preset: LocalMcpPreset) {
  if (preset.id === 'custom') {
    showCustomForm.value = !showCustomForm.value
    return
  }
  emit('addPreset', preset.id)
}

function submitCustom() {
  const slug = customSlug.value.trim().toLowerCase()
  if (!slug) return
  const args = customArgs.value
    .split(/\s+/)
    .map((s) => s.trim())
    .filter(Boolean)

  emit('addCustom', {
    slug,
    name: customName.value.trim() || slug,
    preset: 'custom',
    transport: customTransport.value,
    command: customTransport.value === 'Stdio' ? customCommand.value.trim() || null : null,
    args: customTransport.value === 'Stdio' ? args : [],
    env: {},
    url: customTransport.value === 'Http' ? customUrl.value.trim() || null : null,
    posture: 'Ask',
    leaseMinutes: 10,
    visionOnly: false,
    disabledTools: [],
    allowedTools: [],
  })

  customSlug.value = ''
  customName.value = ''
  customCommand.value = ''
  customArgs.value = ''
  customUrl.value = ''
  showCustomForm.value = false
}

function setPosture(srv: LocalMcpServerConfig, posture: NodeLocalMcpPosture) {
  emit('updateServer', { ...srv, posture })
}

function setLeaseMinutes(srv: LocalMcpServerConfig, raw: string) {
  const mins = Math.max(1, Math.min(15, Number.parseInt(raw, 10) || 10))
  emit('updateServer', { ...srv, leaseMinutes: mins })
}

function toggleVisionOnly(srv: LocalMcpServerConfig) {
  emit('updateServer', { ...srv, visionOnly: !srv.visionOnly })
}

function isToolEnabled(srv: LocalMcpServerConfig, remoteName: string): boolean {
  return !srv.disabledTools.some((t) => t.toLowerCase() === remoteName.toLowerCase())
}

function toggleTool(srv: LocalMcpServerConfig, remoteName: string) {
  const disabled = [...srv.disabledTools]
  const idx = disabled.findIndex((t) => t.toLowerCase() === remoteName.toLowerCase())
  if (idx >= 0) {
    disabled.splice(idx, 1)
  } else {
    disabled.push(remoteName)
  }
  emit('updateServer', { ...srv, disabledTools: disabled })
}

function leaseRemaining(slug: string): string | null {
  const exp = props.leaseExpiries[slug.toLowerCase()] ?? props.leaseExpiries[slug]
  if (!exp) return null
  const ms = Date.parse(exp) - now.value
  if (!Number.isFinite(ms) || ms <= 0) return null
  const totalSec = Math.ceil(ms / 1000)
  const mins = Math.floor(totalSec / 60)
  const secs = totalSec % 60
  return mins > 0 ? `${mins}m ${secs}s` : `${secs}s`
}
</script>

<template>
  <section data-local-apps-panel class="space-y-4">
    <!-- One-click Add Preset picker -->
    <div class="space-y-2.5 rounded-xl border bg-card p-3.5 shadow-xs">
      <div class="flex items-center justify-between gap-2">
        <div class="flex items-center gap-2">
          <Boxes class="size-4 text-primary" aria-hidden="true" />
          <h2 class="text-xs font-semibold uppercase tracking-wide text-foreground">
            Add Local App (MCP)
          </h2>
        </div>
        <span class="text-xs text-muted-foreground">Private 1-on-1 chats only</span>
      </div>

      <div class="grid grid-cols-2 gap-2 sm:grid-cols-3">
        <button
          v-for="preset in availablePresets"
          :key="preset.id"
          type="button"
          :data-add-preset="preset.id"
          :disabled="
            busyAction === `add_mcp:${preset.id}` ||
            (preset.id !== 'custom' && configuredSlugs.has(preset.id))
          "
          :class="[
            'flex cursor-pointer flex-col items-start gap-1 rounded-lg border px-2.5 py-2 text-left transition-colors disabled:cursor-default disabled:opacity-60',
            preset.featured
              ? 'border-primary/40 bg-primary/8 hover:bg-primary/12'
              : 'border-border bg-background hover:bg-muted/60',
          ]"
          @click="handlePresetClick(preset)"
        >
          <div class="flex w-full items-center justify-between gap-1">
            <span class="text-xs font-semibold text-foreground">{{ preset.name }}</span>
            <span
              v-if="preset.featured"
              class="rounded bg-primary/15 px-1.5 py-0.5 text-[10px] font-semibold text-primary"
            >
              Featured
            </span>
            <Plus v-else-if="!configuredSlugs.has(preset.id)" class="size-3.5 text-muted-foreground" aria-hidden="true" />
          </div>
          <span class="line-clamp-2 text-[11px] text-muted-foreground">
            {{ configuredSlugs.has(preset.id) ? 'Configured' : preset.description }}
          </span>
        </button>
      </div>

      <form
        v-if="showCustomForm"
        data-custom-mcp-form
        class="mt-2 space-y-2 rounded-lg border bg-muted/40 p-3"
        @submit.prevent="submitCustom"
      >
        <div class="grid grid-cols-2 gap-2">
          <label class="space-y-1 text-xs">
            <span class="font-medium text-foreground">Slug</span>
            <input
              v-model="customSlug"
              data-custom-slug
              type="text"
              required
              placeholder="blender"
              class="w-full rounded-md border bg-background px-2.5 py-1.5 text-xs text-foreground"
            />
          </label>
          <label class="space-y-1 text-xs">
            <span class="font-medium text-foreground">Display name</span>
            <input
              v-model="customName"
              data-custom-name
              type="text"
              placeholder="Blender"
              class="w-full rounded-md border bg-background px-2.5 py-1.5 text-xs text-foreground"
            />
          </label>
        </div>

        <div class="flex items-center gap-2 text-xs">
          <span class="font-medium text-foreground">Transport:</span>
          <button
            type="button"
            :class="[
              'cursor-pointer rounded-md border px-2 py-1 text-xs font-medium',
              customTransport === 'Stdio'
                ? 'border-primary bg-primary/10 text-primary'
                : 'bg-background text-muted-foreground',
            ]"
            @click="customTransport = 'Stdio'"
          >
            Stdio
          </button>
          <button
            type="button"
            :class="[
              'cursor-pointer rounded-md border px-2 py-1 text-xs font-medium',
              customTransport === 'Http'
                ? 'border-primary bg-primary/10 text-primary'
                : 'bg-background text-muted-foreground',
            ]"
            @click="customTransport = 'Http'"
          >
            Loopback HTTP
          </button>
        </div>

        <div v-if="customTransport === 'Stdio'" class="grid grid-cols-2 gap-2">
          <label class="space-y-1 text-xs">
            <span class="font-medium text-foreground">Command</span>
            <input
              v-model="customCommand"
              data-custom-command
              type="text"
              required
              placeholder="uvx"
              class="w-full rounded-md border bg-background px-2.5 py-1.5 text-xs text-foreground"
            />
          </label>
          <label class="space-y-1 text-xs">
            <span class="font-medium text-foreground">Args</span>
            <input
              v-model="customArgs"
              data-custom-args
              type="text"
              placeholder="blender-mcp"
              class="w-full rounded-md border bg-background px-2.5 py-1.5 text-xs text-foreground"
            />
          </label>
        </div>

        <label v-else class="block space-y-1 text-xs">
          <span class="font-medium text-foreground">Loopback URL</span>
          <input
            v-model="customUrl"
            data-custom-url
            type="url"
            required
            placeholder="http://127.0.0.1:8080/mcp"
            class="w-full rounded-md border bg-background px-2.5 py-1.5 text-xs text-foreground"
          />
        </label>

        <div class="flex justify-end gap-2">
          <button
            type="button"
            class="cursor-pointer rounded-md border bg-card px-2.5 py-1 text-xs font-medium text-muted-foreground hover:text-foreground"
            @click="showCustomForm = false"
          >
            Cancel
          </button>
          <button
            type="submit"
            data-custom-submit
            class="cursor-pointer rounded-md bg-primary px-3 py-1 text-xs font-semibold text-primary-foreground"
          >
            Add server
          </button>
        </div>
      </form>
    </div>

    <!-- Configured Local Apps -->
    <div v-if="configuredServers.length === 0" class="rounded-xl border border-dashed bg-card/50 p-4 text-center text-xs text-muted-foreground">
      No local application MCP servers configured yet. Click <strong>Blender</strong> above to get started in seconds.
    </div>

    <div
      v-for="srv in configuredServers"
      :key="srv.slug"
      :data-mcp-server="srv.slug"
      class="space-y-3 rounded-xl border bg-card p-3.5 shadow-xs"
    >
      <div class="flex items-start justify-between gap-2">
        <div class="min-w-0">
          <div class="flex flex-wrap items-center gap-2">
            <h3 class="text-sm font-semibold text-foreground">{{ srv.name }}</h3>
            <code class="rounded bg-muted px-1.5 py-0.5 font-mono text-[11px] text-muted-foreground">
              {{ srv.slug }}
            </code>
            <span
              v-if="advertisedBySlug.get(srv.slug.toLowerCase())"
              :class="[
                'inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-[11px] font-medium',
                advertisedBySlug.get(srv.slug.toLowerCase())?.healthy
                  ? 'border-status-success/40 bg-status-success/10 text-status-success'
                  : 'border-destructive/40 bg-destructive/10 text-destructive',
              ]"
            >
              {{
                advertisedBySlug.get(srv.slug.toLowerCase())?.healthy
                  ? `${advertisedBySlug.get(srv.slug.toLowerCase())?.tools?.length ?? 0} tools`
                  : 'Unhealthy'
              }}
            </span>
          </div>
          <p class="mt-0.5 truncate font-mono text-[11px] text-muted-foreground">
            {{
              srv.transport === 'Http'
                ? srv.url
                : `${srv.command ?? ''} ${srv.args.join(' ')}`.trim()
            }}
          </p>
        </div>

        <button
          type="button"
          :data-remove-mcp="srv.slug"
          :disabled="busyAction === `remove_mcp:${srv.slug}`"
          aria-label="Remove local app"
          class="cursor-pointer rounded-lg border border-border p-1.5 text-muted-foreground transition-colors hover:border-destructive/40 hover:bg-destructive/10 hover:text-destructive"
          @click="emit('removeServer', srv.slug)"
        >
          <Trash2 class="size-3.5" aria-hidden="true" />
        </button>
      </div>

      <!-- Active lease banner -->
      <div
        v-if="leaseRemaining(srv.slug)"
        :data-app-lease-active="srv.slug"
        class="flex items-center justify-between gap-2 rounded-lg border border-status-warning/40 bg-accent/70 px-2.5 py-1.5 text-xs text-accent-foreground"
      >
        <span class="font-medium">Lease active ({{ leaseRemaining(srv.slug) }} left)</span>
        <button
          type="button"
          :data-app-revoke-lease="srv.slug"
          class="inline-flex cursor-pointer items-center gap-1 rounded border border-destructive/40 bg-card px-2 py-0.5 text-xs font-semibold text-destructive hover:bg-destructive/10"
          @click="emit('revokeLease', srv.slug)"
        >
          <ShieldOff class="size-3" aria-hidden="true" />
          Revoke
        </button>
      </div>

      <!-- Posture & lease controls -->
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div class="inline-flex rounded-lg border bg-muted/50 p-0.5" role="group" :aria-label="`${srv.name} posture`">
          <button
            v-for="p in postures"
            :key="p"
            type="button"
            :data-mcp-posture="`${srv.slug}:${p}`"
            :class="[
              'cursor-pointer rounded-md px-2.5 py-1 text-xs font-medium transition-colors',
              srv.posture === p
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="setPosture(srv, p)"
          >
            {{ p }}
          </button>
        </div>

        <div class="flex items-center gap-2">
          <label v-if="srv.posture === 'Lease'" class="flex items-center gap-1 text-xs text-muted-foreground">
            <span>Lease</span>
            <select
              :value="srv.leaseMinutes"
              :data-mcp-lease-minutes="srv.slug"
              class="rounded-md border bg-background px-1.5 py-1 text-xs text-foreground"
              @change="setLeaseMinutes(srv, ($event.target as HTMLSelectElement).value)"
            >
              <option :value="1">1m</option>
              <option :value="5">5m</option>
              <option :value="10">10m</option>
              <option :value="15">15m</option>
            </select>
          </label>

          <button
            type="button"
            :data-mcp-vision-only="srv.slug"
            :aria-pressed="srv.visionOnly"
            :class="[
              'inline-flex cursor-pointer items-center gap-1 rounded-md border px-2 py-1 text-xs font-medium transition-colors',
              srv.visionOnly
                ? 'border-primary/50 bg-primary/10 text-primary'
                : 'bg-background text-muted-foreground hover:text-foreground',
            ]"
            title="Keep returned images in model vision only without saving to chat history"
            @click="toggleVisionOnly(srv)"
          >
            <Eye class="size-3" aria-hidden="true" />
            Vision-only
          </button>
        </div>
      </div>

      <!-- Actions row: Doctor, Refresh, Tools -->
      <div class="flex flex-wrap items-center gap-2">
        <button
          type="button"
          :data-mcp-doctor="srv.slug"
          :disabled="busyAction === `mcp_doctor:${srv.slug}`"
          class="inline-flex cursor-pointer items-center gap-1 rounded-lg border bg-background px-2.5 py-1 text-xs font-medium text-foreground hover:bg-muted disabled:opacity-50"
          @click="emit('runDoctor', srv.slug)"
        >
          <Stethoscope class="size-3.5" aria-hidden="true" />
          Run Doctor
        </button>

        <button
          type="button"
          :data-mcp-refresh="srv.slug"
          :disabled="busyAction === `refresh_mcp:${srv.slug}`"
          class="inline-flex cursor-pointer items-center gap-1 rounded-lg border bg-background px-2.5 py-1 text-xs font-medium text-foreground hover:bg-muted disabled:opacity-50"
          @click="emit('refreshTools', srv.slug)"
        >
          <RefreshCw class="size-3.5" aria-hidden="true" />
          Refresh
        </button>

        <button
          v-if="advertisedBySlug.get(srv.slug.toLowerCase())?.tools?.length"
          type="button"
          :data-mcp-toggle-tools="srv.slug"
          class="cursor-pointer rounded-lg border bg-background px-2.5 py-1 text-xs font-medium text-muted-foreground hover:text-foreground"
          @click="expandedToolsSlug = expandedToolsSlug === srv.slug ? null : srv.slug"
        >
          {{ expandedToolsSlug === srv.slug ? 'Hide tools' : 'Tools' }}
        </button>
      </div>

      <!-- Doctor report -->
      <div
        v-if="doctorResults[srv.slug]"
        :data-mcp-doctor-report="srv.slug"
        class="space-y-1.5 rounded-lg border bg-muted/40 p-2.5 text-xs"
      >
        <div
          v-for="chk in doctorResults[srv.slug].checks"
          :key="chk.name"
          class="flex items-start gap-2"
        >
          <CheckCircle2 v-if="chk.ok" class="mt-0.5 size-3.5 shrink-0 text-status-success" aria-hidden="true" />
          <XCircle v-else class="mt-0.5 size-3.5 shrink-0 text-destructive" aria-hidden="true" />
          <div class="min-w-0">
            <span class="font-semibold text-foreground">{{ chk.name }}: </span>
            <span class="text-muted-foreground">{{ chk.detail }}</span>
          </div>
        </div>
      </div>

      <!-- Per-tool enable/disable toggles -->
      <div
        v-if="expandedToolsSlug === srv.slug && advertisedBySlug.get(srv.slug.toLowerCase())?.tools?.length"
        :data-mcp-tools-list="srv.slug"
        class="max-h-40 space-y-1 overflow-y-auto rounded-lg border bg-muted/30 p-2"
      >
        <label
          v-for="tool in advertisedBySlug.get(srv.slug.toLowerCase())?.tools ?? []"
          :key="tool.remoteName"
          class="flex cursor-pointer items-center justify-between gap-2 rounded px-1.5 py-1 text-xs hover:bg-muted/60"
        >
          <span class="truncate font-mono text-foreground">{{ tool.remoteName }}</span>
          <input
            type="checkbox"
            :checked="isToolEnabled(srv, tool.remoteName)"
            :data-mcp-tool-toggle="`${srv.slug}:${tool.remoteName}`"
            @change="toggleTool(srv, tool.remoteName)"
          />
        </label>
      </div>
    </div>
  </section>
</template>
