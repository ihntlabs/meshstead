<script setup lang="ts">
import { ArrowLeft, Upload } from '@lucide/vue'
import { useMutation } from '@tanstack/vue-query'
import { computed, reactive, ref, shallowRef, useId, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import { hasCriticalVettingSignal, type VettingReportView } from '@/shared/types/vetting'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import type { InstallSourceMode } from '../composables/useExtensionPacks'
import {
  vetExtensionPackJson,
  vetExtensionPackZip,
  type ExtensionPackCatalogItemView,
  type ExtensionPackInstallOptions,
  type ExtensionPackPreviewView,
} from '../extensionPacksApi'
import ExtensionPackReviewStep from './ExtensionPackReviewStep.vue'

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
const criticalAck = ref(false)
const vetReport = shallowRef<VettingReportView | null>(null)
const vetError = shallowRef<string | null>(null)

const fileInputId = useId()
const jsonInputId = useId()

const vetMutation = useMutation({
  mutationFn: async () => {
    const p = props.preview
    if (!p) throw new Error('No pack preview loaded.')
    if (p.sourceKind === 'zip' && selectedFile.value) {
      return vetExtensionPackZip(selectedFile.value, true)
    }
    return vetExtensionPackJson({
      ...(p.sourceKind === 'curated' ? { catalogSlug: selectedCatalogSlug.value ?? p.slug } : {}),
      ...(p.sourceKind === 'manifest' ? { manifestJson: manifestJson.value } : {}),
      dryRun: true,
    })
  },
  onMutate: () => {
    vetError.value = null
  },
  onSuccess: (res) => {
    vetReport.value = res
    vetError.value = null
    if (hasCriticalVettingSignal(res.disclosure, res)) {
      criticalAck.value = false
    }
  },
  onError: (err) => {
    vetError.value = err instanceof ApiError ? err.message : 'Sandboxed dry-run failed.'
  },
})

const isVetting = computed(() => vetMutation.isPending.value)

function runDryRun() {
  vetMutation.mutate()
}

watch(
  () => props.preview,
  (p) => {
    for (const k of Object.keys(serverSecrets)) delete serverSecrets[k]
    for (const k of Object.keys(serverEnvSecrets)) delete serverEnvSecrets[k]
    vetReport.value = null
    vetError.value = null
    criticalAck.value = false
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

const hasCritical = computed(() =>
  hasCriticalVettingSignal(props.preview?.disclosure, vetReport.value)
  || Boolean(props.preview?.capabilities.hasHiddenUnicode),
)

const installBlocked = computed(() =>
  props.installing || hasConflicts.value || missingRequiredSecrets.value || (hasCritical.value && !criticalAck.value),
)

function setServerSecret(slug: string, value: string) {
  serverSecrets[slug] = value
}

function setServerEnvSecret(slug: string, key: string, value: string) {
  if (!serverEnvSecrets[slug]) serverEnvSecrets[slug] = {}
  serverEnvSecrets[slug][key] = value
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
  if (!p || installBlocked.value) return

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
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader>
        <DialogTitle>{{ preview ? `Review ${preview.name}` : 'Install extension pack' }}</DialogTitle>
        <DialogDescription>
          {{
            preview
              ? 'Review declared capabilities, findings, and optional dry-run results before installing.'
              : 'Choose a curated starter pack, upload a Portable Agent Plugin .zip archive, or paste a JSON manifest.'
          }}
        </DialogDescription>
      </DialogHeader>

      <p v-if="error" role="alert" data-ext-dialog-error class="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-medium text-destructive">
        {{ error }}
      </p>

      <!-- Step 1: Choose source -->
      <div v-if="!preview" class="flex flex-col gap-4">
        <div class="flex flex-wrap gap-1.5" role="tablist" aria-label="Extension pack source">
          <Button type="button" size="sm" class="min-h-9 pointer-coarse:min-h-11" :variant="sourceMode === 'catalog' ? 'default' : 'outline'" data-ext-tab="catalog" @click="sourceMode = 'catalog'">
            Starter packs
          </Button>
          <Button type="button" size="sm" class="min-h-9 pointer-coarse:min-h-11" :variant="sourceMode === 'zip' ? 'default' : 'outline'" data-ext-tab="zip" @click="sourceMode = 'zip'">
            Upload .zip
          </Button>
          <Button type="button" size="sm" class="min-h-9 pointer-coarse:min-h-11" :variant="sourceMode === 'json' ? 'default' : 'outline'" data-ext-tab="json" @click="sourceMode = 'json'">
            Paste JSON
          </Button>
        </div>

        <div v-if="sourceMode === 'catalog'" class="flex flex-col gap-2">
          <Skeleton v-if="catalogPending" class="h-32 rounded-xl" />
          <button
            v-for="item in catalog"
            :key="item.slug"
            type="button"
            :disabled="previewing"
            :data-ext-catalog-item="item.slug"
            class="flex flex-col gap-1 rounded-xl border bg-card p-3.5 text-left transition-colors hover:bg-accent/50 disabled:opacity-60 pointer-coarse:min-h-11"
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
          <input :id="fileInputId" type="file" accept=".zip,application/zip" data-ext-zip-input class="sr-only" @change="onFileChange" />
          <div class="flex justify-center">
            <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" as-child>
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
            <Button type="button" size="sm" class="min-h-9 pointer-coarse:min-h-11" :disabled="previewing || !manifestJson.trim()" data-ext-preview-json @click="previewJson">
              {{ previewing ? 'Inspecting…' : 'Inspect capabilities' }}
            </Button>
          </div>
        </div>
      </div>

      <!-- Step 2: Capability Disclosure & Secrets -->
      <ExtensionPackReviewStep
        v-else-if="preview"
        v-model:trust="trust"
        v-model:all-agents="allAgents"
        v-model:acknowledged="criticalAck"
        :preview="preview"
        :has-conflicts="hasConflicts"
        :server-secrets="serverSecrets"
        :server-env-secrets="serverEnvSecrets"
        :vet-report="vetReport"
        :vetting="isVetting"
        :vet-error="vetError"
        @dry-run="runDryRun"
        @update-secret="setServerSecret"
        @update-env-secret="setServerEnvSecret"
      />

      <DialogFooter class="flex-row flex-wrap items-center justify-between gap-2">
        <Button v-if="preview" type="button" variant="ghost" size="sm" class="min-h-9 pointer-coarse:min-h-11" @click="emit('resetPreview')">
          <ArrowLeft class="size-4" />
          Back
        </Button>
        <div class="ml-auto flex gap-2">
          <Button type="button" variant="outline" class="min-h-9 pointer-coarse:min-h-11" @click="open = false">Cancel</Button>
          <Button v-if="preview" type="button" class="min-h-9 pointer-coarse:min-h-11" :disabled="installBlocked" data-ext-confirm-install @click="submitInstall">
            {{ installing ? 'Installing…' : 'Install pack' }}
          </Button>
        </div>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
