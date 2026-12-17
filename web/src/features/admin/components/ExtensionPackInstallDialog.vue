<script setup lang="ts">
import { AlertTriangle, ArrowLeft, CheckCircle2, Globe, ShieldAlert, Terminal, Upload } from '@lucide/vue'
import { computed, reactive, ref, useId, watch } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import type { InstallSourceMode } from '../composables/useExtensionPacks'
import type {
  ExtensionPackCatalogItemView,
  ExtensionPackInstallOptions,
  ExtensionPackPreviewView,
} from '../extensionPacksApi'

const props = defineProps<{
  catalog: ExtensionPackCatalogItemView[]
  catalogPending: boolean
  preview: ExtensionPackPreviewView | null
  previewing: boolean
  installing: boolean
  error: string | null
}>()

const emit = defineEmits<{
  preview: [payload: { file?: File; catalogSlug?: string; manifestJson?: string }]
  install: [payload: { file?: File | null; options: ExtensionPackInstallOptions }]
  resetPreview: []
}>()

const open = defineModel<boolean>('open', { required: true })
const sourceMode = defineModel<InstallSourceMode>('sourceMode', { required: true })
const selectedFile = defineModel<File | null>('selectedFile', { required: true })
const manifestJson = defineModel<string>('manifestJson', { required: true })

const trust = ref<'untrusted' | 'trusted'>('untrusted')
const allAgents = ref(true)
const selectedCatalogSlug = ref<string | null>(null)
const serverSecrets = reactive<Record<string, string>>({})
const serverEnvSecrets = reactive<Record<string, Record<string, string>>>({})

const fileInputId = useId()
const jsonInputId = useId()
const trustId = useId()
const allAgentsId = useId()

watch(
  () => props.preview,
  (p) => {
    for (const k of Object.keys(serverSecrets)) delete serverSecrets[k]
    for (const k of Object.keys(serverEnvSecrets)) delete serverEnvSecrets[k]
    if (!p) return
    trust.value = 'untrusted'
    allAgents.value = true
    for (const s of p.mcpServers) {
      if (s.requiresAuthSecret) serverSecrets[s.slug] = ''
      if (s.secretEnvKeys.length) {
        serverEnvSecrets[s.slug] = {}
        for (const envKey of s.secretEnvKeys) serverEnvSecrets[s.slug][envKey] = ''
      }
    }
  },
)

const hasConflicts = computed(() => {
  const p = props.preview
  if (!p) return false
  return (
    p.packAlreadyInstalled
    || p.mcpServers.some((s) => s.alreadyExists)
    || p.skills.some((sk) => sk.alreadyExists)
  )
})

const missingRequiredSecrets = computed(() => {
  const p = props.preview
  if (!p) return false
  for (const s of p.mcpServers) {
    if (s.requiresAuthSecret && !(serverSecrets[s.slug] ?? '').trim()) return true
    for (const envKey of s.secretEnvKeys) {
      if (!(serverEnvSecrets[s.slug]?.[envKey] ?? '').trim()) return true
    }
  }
  return false
})

function getServerSecret(slug: string): string {
  return serverSecrets[slug] ?? ''
}

function setServerSecret(slug: string, value: string | number) {
  serverSecrets[slug] = String(value)
}

function getServerEnvSecret(slug: string, key: string): string {
  return serverEnvSecrets[slug]?.[key] ?? ''
}

function setServerEnvSecret(slug: string, key: string, value: string | number) {
  if (!serverEnvSecrets[slug]) serverEnvSecrets[slug] = {}
  serverEnvSecrets[slug][key] = String(value)
}

function onFileChange(e: Event) {
  const target = e.target as HTMLInputElement
  const file = target.files?.[0] ?? null
  selectedFile.value = file
  if (file) emit('preview', { file })
}

function previewCatalog(item: ExtensionPackCatalogItemView) {
  selectedCatalogSlug.value = item.slug
  emit('preview', { catalogSlug: item.slug })
}

function previewJson() {
  selectedCatalogSlug.value = null
  emit('preview', { manifestJson: manifestJson.value })
}

function submitInstall() {
  const p = props.preview
  if (!p || hasConflicts.value || missingRequiredSecrets.value) return

  const options: ExtensionPackInstallOptions = {
    trust: trust.value,
    allAgents: allAgents.value,
    serverSecrets: { ...serverSecrets },
    serverEnvSecrets: { ...serverEnvSecrets },
  }
  if (p.sourceKind === 'curated') options.catalogSlug = selectedCatalogSlug.value ?? p.slug
  else if (p.sourceKind === 'manifest') options.manifestJson = manifestJson.value

  emit('install', {
    file: p.sourceKind === 'zip' ? selectedFile.value : null,
    options,
  })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[85vh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader>
        <DialogTitle>{{ preview ? `Review ${preview.name}` : 'Install extension pack' }}</DialogTitle>
        <DialogDescription>
          {{
            preview
              ? 'Inspect declared network hosts, sandboxed commands, scripts, and secrets before installing.'
              : 'Choose a curated starter pack, upload a Portable Agent Plugin .zip archive, or paste a JSON manifest.'
          }}
        </DialogDescription>
      </DialogHeader>

      <p v-if="error" role="alert" data-ext-dialog-error class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-medium text-destructive">
        {{ error }}
      </p>

      <!-- Step 1: Choose source -->
      <div v-if="!preview" class="flex flex-col gap-4">
        <div class="flex flex-wrap gap-1.5" role="tablist" aria-label="Extension pack source">
          <Button
            type="button"
            size="sm"
            class="min-h-9 pointer-coarse:min-h-11"
            :variant="sourceMode === 'catalog' ? 'default' : 'outline'"
            data-ext-tab="catalog"
            @click="sourceMode = 'catalog'"
          >
            Starter packs
          </Button>
          <Button
            type="button"
            size="sm"
            class="min-h-9 pointer-coarse:min-h-11"
            :variant="sourceMode === 'zip' ? 'default' : 'outline'"
            data-ext-tab="zip"
            @click="sourceMode = 'zip'"
          >
            Upload .zip
          </Button>
          <Button
            type="button"
            size="sm"
            class="min-h-9 pointer-coarse:min-h-11"
            :variant="sourceMode === 'json' ? 'default' : 'outline'"
            data-ext-tab="json"
            @click="sourceMode = 'json'"
          >
            Paste JSON
          </Button>
        </div>

        <div v-if="sourceMode === 'catalog'" class="flex flex-col gap-2.5">
          <Skeleton v-if="catalogPending" class="h-32 rounded-xl" />
          <button
            v-for="item in catalog"
            :key="item.slug"
            type="button"
            :disabled="previewing"
            :data-ext-catalog-item="item.slug"
            class="flex flex-col gap-1.5 rounded-xl border bg-card p-3.5 text-left transition-colors hover:bg-accent/50 disabled:opacity-60"
            @click="previewCatalog(item)"
          >
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-medium text-foreground">{{ item.name }}</span>
                <Badge variant="outline">{{ item.category }}</Badge>
                <Badge v-if="item.installed" variant="secondary">Installed</Badge>
              </div>
              <span class="text-xs text-muted-foreground">
                {{ item.mcpServers.length }} MCP · {{ item.skills.length }} skill{{ item.skills.length === 1 ? '' : 's' }}
              </span>
            </div>
            <p class="text-sm text-muted-foreground">{{ item.description }}</p>
          </button>
        </div>

        <div v-else-if="sourceMode === 'zip'" class="flex flex-col gap-3 rounded-xl border border-dashed p-5">
          <Label :for="fileInputId" class="flex cursor-pointer flex-col items-center gap-2 text-center">
            <Upload class="size-6 text-muted-foreground" />
            <span class="text-sm font-medium text-foreground">
              {{ selectedFile ? selectedFile.name : 'Choose a Portable Extension Pack (.zip)' }}
            </span>
            <span class="text-xs text-muted-foreground">
              Supports plugin.json / .claude-plugin/plugin.json + .mcp.json + skills/&lt;name&gt;/SKILL.md (max 2 MiB)
            </span>
          </Label>
          <input
            :id="fileInputId"
            type="file"
            accept=".zip,application/zip"
            data-ext-zip-input
            class="sr-only"
            @change="onFileChange"
          />
          <div class="flex justify-center">
            <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" as-child>
              <label :for="fileInputId" class="cursor-pointer">Browse .zip file</label>
            </Button>
          </div>
        </div>

        <div v-else class="flex flex-col gap-3">
          <Label :for="jsonInputId">Extension pack manifest JSON</Label>
          <Textarea
            :id="jsonInputId"
            v-model="manifestJson"
            rows="7"
            class="font-mono text-xs"
            placeholder="{&quot;name&quot;:&quot;My Pack&quot;,&quot;mcpServers&quot;:{&quot;demo&quot;:{&quot;url&quot;:&quot;https://example.com/mcp&quot;}},&quot;skills&quot;:[]}"
            data-ext-json-input
          />
          <div class="flex justify-end">
            <Button type="button" size="sm" :disabled="previewing || !manifestJson.trim()" data-ext-preview-json @click="previewJson">
              {{ previewing ? 'Inspecting…' : 'Inspect capabilities' }}
            </Button>
          </div>
        </div>
      </div>

      <!-- Step 2: Capability Disclosure & Secrets -->
      <div v-else-if="preview" class="flex flex-col gap-4" data-ext-preview>
        <div class="flex flex-wrap items-center gap-2 rounded-xl border bg-muted/30 p-3">
          <span class="font-medium text-foreground">{{ preview.name }}</span>
          <Badge variant="outline">v{{ preview.version }}</Badge>
          <Badge variant="outline">{{ preview.category }}</Badge>
          <span class="w-full text-sm text-muted-foreground">{{ preview.description }}</span>
        </div>

        <div
          v-if="hasConflicts"
          role="alert"
          class="flex items-start gap-2 rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2.5 text-sm text-destructive"
        >
          <ShieldAlert class="mt-0.5 size-4 shrink-0" />
          <span>
            Conflicts detected:
            {{ preview.packAlreadyInstalled ? `pack "${preview.slug}" is already installed.` : 'one or more MCP slugs or library skill names already exist.' }}
            Remove conflicting items before installing.
          </span>
        </div>

        <div
          v-if="preview.warnings.length > 0"
          class="flex flex-col gap-1.5 rounded-xl border border-status-warning/40 bg-status-warning/15 px-3 py-2.5 text-sm text-status-warning"
        >
          <div v-for="(w, idx) in preview.warnings" :key="idx" class="flex items-start gap-2">
            <AlertTriangle class="mt-0.5 size-4 shrink-0" />
            <span>{{ w }}</span>
          </div>
        </div>

        <div v-if="preview.mcpServers.length > 0" class="flex flex-col gap-2.5">
          <h3 class="text-sm font-semibold text-foreground">MCP servers ({{ preview.mcpServers.length }})</h3>
          <div v-for="srv in preview.mcpServers" :key="srv.slug" class="flex flex-col gap-2 rounded-xl border bg-card p-3">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex items-center gap-2">
                <Terminal v-if="srv.transport === 'stdio'" class="size-4 text-muted-foreground" />
                <Globe v-else class="size-4 text-muted-foreground" />
                <span class="font-medium">{{ srv.name }}</span>
                <Badge variant="outline">{{ srv.transport }}</Badge>
                <Badge variant="outline">{{ srv.authKind }}</Badge>
                <Badge v-if="srv.alreadyExists" variant="destructive">Slug in use</Badge>
              </div>
            </div>
            <p class="font-mono text-xs text-muted-foreground">
              {{ srv.transport === 'stdio' ? `${srv.command} ${srv.args.join(' ')}`.trim() : srv.url }}
            </p>
            <div v-if="srv.requiresAuthSecret" class="flex flex-col gap-1 pt-1">
              <Label :for="`${trustId}-tok-${srv.slug}`" class="text-xs">
                {{ srv.authHeaderName ? `${srv.authHeaderName} token` : 'Bearer token' }} (required)
              </Label>
              <SecretInput
                :id="`${trustId}-tok-${srv.slug}`"
                :model-value="getServerSecret(srv.slug)"
                placeholder="Sealed via SecretBox"
                :data-ext-secret="srv.slug"
                @update:model-value="setServerSecret(srv.slug, $event)"
              />
            </div>
            <div v-for="envKey in srv.secretEnvKeys" :key="envKey" class="flex flex-col gap-1 pt-1">
              <Label :for="`${trustId}-env-${srv.slug}-${envKey}`" class="font-mono text-xs">{{ envKey }} (required)</Label>
              <SecretInput
                :id="`${trustId}-env-${srv.slug}-${envKey}`"
                :model-value="getServerEnvSecret(srv.slug, envKey)"
                placeholder="Sealed via SecretBox"
                :data-ext-env-secret="`${srv.slug}:${envKey}`"
                @update:model-value="setServerEnvSecret(srv.slug, envKey, $event)"
              />
            </div>
          </div>
        </div>

        <div v-if="preview.skills.length > 0" class="flex flex-col gap-2">
          <h3 class="text-sm font-semibold text-foreground">Bundled skills ({{ preview.skills.length }})</h3>
          <div v-for="sk in preview.skills" :key="sk.name" class="flex flex-col gap-1 rounded-xl border bg-card p-3">
            <div class="flex flex-wrap items-center gap-2">
              <CheckCircle2 class="size-4 text-primary" />
              <span class="font-mono text-xs font-semibold">{{ sk.name }}</span>
              <Badge v-if="sk.hasScripts" variant="outline">{{ sk.scriptPaths.length }} script(s)</Badge>
              <Badge v-if="sk.alreadyExists" variant="destructive">Name in use</Badge>
            </div>
            <p class="text-xs text-muted-foreground">{{ sk.description }}</p>
          </div>
        </div>

        <div class="grid gap-3 rounded-xl border bg-muted/20 p-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label :for="trustId" class="text-xs font-medium">MCP tool trust policy</Label>
            <Select v-model="trust">
              <SelectTrigger :id="trustId" data-ext-trust><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectItem value="untrusted">Untrusted (approve every call)</SelectItem>
                <SelectItem value="trusted">Trusted (respect tool annotations)</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div v-if="preview.skills.length > 0" class="flex items-center gap-2 pt-5">
            <Checkbox :id="allAgentsId" v-model="allAgents" />
            <Label :for="allAgentsId" class="text-sm font-normal">Share bundled skills with all agents</Label>
          </div>
        </div>
      </div>

      <DialogFooter class="flex flex-wrap items-center justify-between gap-2">
        <Button v-if="preview" type="button" variant="ghost" size="sm" @click="emit('resetPreview')">
          <ArrowLeft class="size-4" />
          Back
        </Button>
        <div class="ml-auto flex gap-2">
          <Button type="button" variant="outline" @click="open = false">Cancel</Button>
          <Button
            v-if="preview"
            type="button"
            :disabled="installing || hasConflicts || missingRequiredSecrets"
            data-ext-confirm-install
            @click="submitInstall"
          >
            {{ installing ? 'Installing…' : 'Install pack' }}
          </Button>
        </div>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
