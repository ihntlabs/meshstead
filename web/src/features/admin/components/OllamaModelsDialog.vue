<script setup lang="ts">
import { Download, Info, RefreshCw, Search, Trash2 } from '@lucide/vue'
import { computed, useId } from 'vue'
import { ApiError } from '@/shared/api/client'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Field, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import type { ProviderSetting } from '../api'
import { useOllamaModels } from '../composables/useOllamaModels'
import { formatModelBytes, type InstalledOllamaModel } from '../ollamaApi'
import OllamaPullProgressRow from './OllamaPullProgressRow.vue'

const props = defineProps<{
  provider: ProviderSetting
}>()

const open = defineModel<boolean>('open', { required: true })

const providerName = computed(() => props.provider.name)
const modelInputId = useId()
const filterInputId = useId()

const {
  catalog,
  installedModels,
  pulls,
  suggestedModels,
  showFilter,
  filteredModels,
  modelInput,
  pullError,
  filterQuery,
  confirmRemoveTarget,
  cancellingIds,
  isModelPulling,
  ollamaModelsQuery,
  ollamaPullsQuery,
  startPullMutation,
  submitPull,
  retryPull,
  cancelPull,
  requestRemove,
  confirmRemove,
  removeMutation,
  refreshAll,
} = useOllamaModels(providerName, open)

const isRefreshing = computed(
  () => ollamaModelsQuery.isFetching.value || ollamaPullsQuery.isFetching.value,
)

const queryErrorMessage = computed(() => {
  const err = ollamaModelsQuery.error.value
  if (!err) return null
  return err instanceof ApiError ? err.message : 'Could not load Ollama models.'
})

const isCatalogIssue = computed(() => {
  const status = catalog.value?.status
  return status === 'Unreachable' || status === 'AuthFailed' || status === 'Misconfigured'
})

function referencesFor(model: InstalledOllamaModel): string[] {
  return [...model.referencedByAgents, ...model.referencedByCapabilities]
}

const removeDescription = computed(() => {
  const target = confirmRemoveTarget.value
  if (!target) return ''
  const refs: string[] = []
  if (target.referencedByAgents.length > 0) {
    refs.push(`agents: ${target.referencedByAgents.join(', ')}`)
  }
  if (target.referencedByCapabilities.length > 0) {
    refs.push(`capabilities: ${target.referencedByCapabilities.join(', ')}`)
  }
  if (refs.length === 0) {
    return `This deletes ${target.model} from ${props.provider.name}. You can pull it again later if needed.`
  }
  return `This deletes ${target.model} from ${props.provider.name}. It is currently used by ${refs.join('; ')}. Requests using this model will fail until it is pulled again or reconfigured.`
})

function handleOpenAutoFocus(e: Event) {
  if (typeof window !== 'undefined' && !window.matchMedia?.('(pointer: fine)').matches) {
    e.preventDefault()
  }
}

function formatModified(iso: string | null): string | null {
  if (!iso) return null
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return null
  return date.toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent
      data-ollama-models-dialog
      class="sm:max-w-2xl"
      @open-auto-focus="handleOpenAutoFocus"
    >
      <DialogHeader class="pr-10">
        <div class="flex flex-wrap items-start justify-between gap-2">
          <div class="min-w-0 space-y-1">
            <DialogTitle class="break-words">Models on {{ provider.name }}</DialogTitle>
            <DialogDescription>
              Inspect installed Ollama models, pull new tags in the background, or remove unused ones.
            </DialogDescription>
          </div>
          <Button
            type="button"
            variant="outline"
            size="sm"
            data-ollama-refresh
            class="shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
            :disabled="isRefreshing"
            @click="refreshAll"
          >
            <RefreshCw data-icon="inline-start" :class="isRefreshing ? 'animate-spin' : ''" />
            Refresh
          </Button>
        </div>
      </DialogHeader>

      <div class="flex min-w-0 flex-col gap-5">
        <div
          v-if="ollamaModelsQuery.isPending.value"
          class="flex flex-col gap-3"
          aria-busy="true"
          aria-label="Loading Ollama models"
        >
          <Skeleton v-for="n in 3" :key="n" class="h-14 w-full rounded-xl" />
        </div>

        <Alert v-else-if="ollamaModelsQuery.isError.value" variant="destructive" data-ollama-error>
          <AlertTitle>Could not load models</AlertTitle>
          <AlertDescription class="flex flex-col gap-3">
            <p class="break-all">{{ queryErrorMessage }}</p>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="self-start pointer-coarse:min-h-11"
              @click="refreshAll"
            >
              Try again
            </Button>
          </AlertDescription>
        </Alert>

        <div
          v-else-if="catalog?.status === 'NotOllama'"
          data-ollama-not-ollama
          role="status"
          class="flex items-start gap-3 rounded-xl border border-notice-border bg-notice px-4 py-3 text-sm text-notice-foreground"
        >
          <Info class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
          <p class="min-w-0 break-words">
            {{ catalog.error || 'This provider did not respond to the Ollama model API (/api/tags).' }}
          </p>
        </div>

        <Alert v-else-if="isCatalogIssue" variant="destructive" data-ollama-status-error>
          <AlertTitle>Ollama unavailable</AlertTitle>
          <AlertDescription class="flex flex-col gap-3">
            <p class="break-all">{{ catalog?.error || 'Could not reach this Ollama server.' }}</p>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="self-start pointer-coarse:min-h-11"
              @click="refreshAll"
            >
              Try again
            </Button>
          </AlertDescription>
        </Alert>

        <form
          v-else-if="catalog?.status === 'Ok'"
          data-ollama-pull-form
          class="flex flex-col gap-3 rounded-xl border border-border bg-muted/20 p-3.5"
          @submit.prevent="submitPull()"
        >
          <Field>
            <FieldLabel :for="modelInputId">Pull a model</FieldLabel>
            <div class="flex flex-col gap-2 sm:flex-row">
              <Input
                :id="modelInputId"
                v-model="modelInput"
                data-ollama-pull-input
                class="min-w-0 flex-1 font-mono text-xs pointer-coarse:min-h-11"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="llama3.2:3b or ollama pull qwen2.5-coder:7b"
                :disabled="startPullMutation.isPending.value"
              />
              <Button
                type="submit"
                data-ollama-pull-submit
                class="shrink-0 pointer-coarse:min-h-11"
                :disabled="startPullMutation.isPending.value"
              >
                <Download data-icon="inline-start" />
                {{ startPullMutation.isPending.value ? 'Starting…' : 'Pull model' }}
              </Button>
            </div>
          </Field>

          <p v-if="pullError" data-ollama-pull-error role="alert" class="text-xs font-medium break-all text-destructive">
            {{ pullError }}
          </p>

          <div v-if="suggestedModels.length > 0" class="flex flex-wrap items-center gap-1.5">
            <span class="text-xs text-muted-foreground">Quick fill:</span>
            <Button
              v-for="tag in suggestedModels"
              :key="tag"
              type="button"
              variant="outline"
              size="sm"
              class="h-7 px-2.5 font-mono text-xs pointer-coarse:min-h-11"
              @click="modelInput = tag"
            >
              {{ tag }}
            </Button>
          </div>
        </form>

        <section v-if="pulls.length > 0" data-ollama-pulls-section class="flex flex-col gap-2.5">
          <h3 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">
            Active &amp; recent pulls
          </h3>
          <div class="flex flex-col gap-2">
            <OllamaPullProgressRow
              v-for="pull in pulls"
              :key="pull.id"
              :pull="pull"
              :cancelling="cancellingIds.has(pull.id)"
              :retrying="startPullMutation.isPending.value"
              @cancel="cancelPull"
              @retry="retryPull"
            />
          </div>
        </section>

        <section v-if="catalog?.status === 'Ok'" data-ollama-installed-section class="flex flex-col gap-3">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <h3 class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">
              Installed models ({{ installedModels.length }})
            </h3>
            <div v-if="showFilter" class="relative w-full sm:w-56">
              <label :for="filterInputId" class="sr-only">Filter installed models</label>
              <Search class="pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
              <Input
                :id="filterInputId"
                v-model="filterQuery"
                data-ollama-filter-input
                class="h-8 pl-8 text-xs pointer-coarse:min-h-11"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="Filter models..."
              />
            </div>
          </div>

          <Empty v-if="installedModels.length === 0" data-ollama-empty class="rounded-xl border border-solid bg-card py-8">
            <EmptyHeader>
              <EmptyMedia variant="icon" class="size-10 rounded-xl bg-secondary text-secondary-foreground">
                <Download class="size-5" />
              </EmptyMedia>
              <EmptyTitle class="font-serif text-base font-semibold text-foreground">No models installed yet</EmptyTitle>
              <EmptyDescription class="text-muted-foreground">
                Pull a model above to make it available for agents and embeddings.
              </EmptyDescription>
            </EmptyHeader>
          </Empty>

          <div
            v-else-if="filteredModels.length === 0"
            data-ollama-filtered-empty
            class="flex flex-col items-center gap-2 rounded-xl border border-border bg-muted/20 px-4 py-6 text-center text-sm"
          >
            <p class="break-all text-muted-foreground">
              No installed models match "{{ filterQuery.trim() }}".
            </p>
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-ollama-clear-filter
              class="pointer-coarse:min-h-11"
              @click="filterQuery = ''"
            >
              Clear filter
            </Button>
          </div>

          <ul v-else class="flex flex-col gap-2">
            <li
              v-for="m in filteredModels"
              :key="m.model"
              :data-ollama-model-row="m.model"
              class="flex min-w-0 flex-col gap-2 rounded-xl border border-border bg-card px-3.5 py-3 sm:flex-row sm:items-center sm:justify-between"
            >
              <div class="min-w-0 flex-1 space-y-1">
                <div class="flex flex-wrap items-center gap-2">
                  <span class="font-mono text-xs font-semibold break-all text-foreground">{{ m.model }}</span>
                  <span class="text-xs text-muted-foreground tabular-nums">{{ formatModelBytes(m.sizeBytes) }}</span>
                </div>
                <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground">
                  <span v-if="m.parameterSize">{{ m.parameterSize }}</span>
                  <span v-if="m.quantizationLevel">{{ m.quantizationLevel }}</span>
                  <span v-if="m.family">{{ m.family }}</span>
                  <span v-if="m.digest" class="font-mono break-all">{{ m.digest.slice(0, 12) }}</span>
                  <span v-if="formatModified(m.modifiedAt)">{{ formatModified(m.modifiedAt) }}</span>
                </div>
                <div v-if="referencesFor(m).length > 0" class="flex flex-wrap gap-1.5 pt-0.5">
                  <Badge variant="secondary" data-ollama-model-usage class="max-w-full break-all whitespace-normal">
                    Used by {{ referencesFor(m).join(', ') }}
                  </Badge>
                </div>
              </div>
              <Button
                type="button"
                variant="outline"
                size="sm"
                :data-remove-ollama-model="m.model"
                class="shrink-0 self-start text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11 pointer-coarse:min-w-11 sm:self-center"
                :disabled="isModelPulling(m.model)"
                @click="requestRemove(m)"
              >
                <Trash2 data-icon="inline-start" />
                Remove
              </Button>
            </li>
          </ul>
        </section>
      </div>
    </DialogContent>
  </Dialog>

  <ConfirmDialog
    :open="confirmRemoveTarget !== null"
    :title="`Remove ${confirmRemoveTarget?.model ?? 'model'}?`"
    :description="removeDescription"
    confirm-label="Remove model"
    confirming-label="Removing…"
    confirm-test-id="confirm-remove-ollama-model"
    :busy="removeMutation.isPending.value"
    @update:open="(v) => { if (!v) confirmRemoveTarget = null }"
    @confirm="confirmRemove"
  />
</template>
