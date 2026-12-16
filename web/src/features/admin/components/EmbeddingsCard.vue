<script setup lang="ts">
import { Sparkles } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  getEmbeddings,
  listProviderSettings,
  reembedAllKnowledge,
  saveEmbeddings,
  testEmbeddings,
  type EmbeddingsTestView,
} from '../api'

const queryClient = useQueryClient()

const setting = useQuery({ queryKey: keys.embeddings.setting(), queryFn: getEmbeddings })
const providersQuery = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })

const view = computed(() => setting.data.value)
const isEnabled = computed(() => Boolean(view.value?.enabled))
const compatibleProviders = computed(() =>
  (providersQuery.data.value ?? []).filter((p) => p.kind === 'openai-compatible'),
)

const expanded = ref(false)
const provider = ref('')
const model = ref('')

function follow() {
  const v = view.value
  if (!v) return
  provider.value = v.provider ?? compatibleProviders.value[0]?.name ?? ''
  model.value = v.model ?? ''
}

let followed = false
watch(
  [view, compatibleProviders],
  ([v]) => {
    if (!v) return
    if (!followed) {
      followed = true
      follow()
    } else if (!provider.value && compatibleProviders.value.length > 0) {
      provider.value = compatibleProviders.value[0].name
    }
  },
  { immediate: true },
)

const summaryLine = computed(() => {
  const v = view.value
  if (!v || !v.enabled) {
    return 'Full-Text Only · Enables hybrid vector and full-text recall across built-in memory and knowledge collections.'
  }
  const parts = ['Hybrid (FTS + Vector)', v.provider, v.model].filter(Boolean)
  return parts.join(' · ')
})

const refusal = ref<string | null>(null)
const testResult = ref<EmbeddingsTestView | null>(null)

function clearFeedback() {
  refusal.value = null
  testResult.value = null
}

function toggleExpanded() {
  if (expanded.value) {
    cancelEdit()
  } else {
    follow()
    clearFeedback()
    expanded.value = true
  }
}

function cancelEdit() {
  follow()
  clearFeedback()
  expanded.value = false
}

const save = useMutation({
  mutationFn: (enabled: boolean) =>
    saveEmbeddings({
      enabled,
      provider: enabled ? provider.value.trim() || null : null,
      model: enabled ? model.value.trim() || null : null,
    }),
  onMutate: clearFeedback,
  onSuccess: async (_res, enabled) => {
    toast.success(enabled ? 'Embeddings saved.' : 'Embeddings turned off.')
    await queryClient.refetchQueries({ queryKey: keys.embeddings.root() })
    await queryClient.invalidateQueries({ queryKey: keys.knowledge.capabilities() })
    follow()
    expanded.value = false
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const test = useMutation({
  mutationFn: () =>
    testEmbeddings({
      provider: provider.value.trim() || null,
      model: model.value.trim() || null,
    }),
  onMutate: () => {
    refusal.value = null
    testResult.value = null
  },
  onSuccess: (res) => {
    testResult.value = res
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const reembedAll = useMutation({
  mutationFn: reembedAllKnowledge,
  onSuccess: (res) => {
    toast.success(
      res.documentsQueued === 0
        ? 'No knowledge documents need re-embedding.'
        : `Queued ${res.documentsQueued} documents across ${res.collectionsQueued} collections.`,
    )
  },
  onError: (e) => {
    toast.error(e instanceof ApiError ? e.message : 'Failed to queue re-embedding.')
  },
})

const busy = computed(() => save.isPending.value || test.isPending.value || reembedAll.isPending.value)
const loadError = computed(() =>
  setting.error.value
    ? setting.error.value instanceof ApiError
      ? setting.error.value.message
      : 'Embeddings settings could not be loaded.'
    : null,
)
</script>

<template>
  <Card data-capability-card="embeddings">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>Semantic embeddings</CardTitle>
          <Badge v-if="view" data-capability-status :variant="isEnabled ? 'default' : 'secondary'">
            {{ isEnabled ? 'Enabled' : 'Off' }}
          </Badge>
          <Badge v-if="view" variant="outline">
            {{ isEnabled ? 'Hybrid (FTS + Vector)' : 'Full-Text Only' }}
          </Badge>
        </div>
        <CardDescription data-capability-summary>
          {{ summaryLine }}
        </CardDescription>
      </div>
      <div v-if="view && !loadError" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button
          v-if="isEnabled"
          type="button"
          variant="outline"
          size="sm"
          class="pointer-coarse:min-h-11"
          :disabled="busy"
          @click="reembedAll.mutate()"
        >
          <Sparkles class="mr-1.5 size-3.5" aria-hidden="true" />
          {{ reembedAll.isPending.value ? 'Queuing…' : 'Re-embed all knowledge' }}
        </Button>
        <Button
          v-if="isEnabled"
          type="button"
          variant="outline"
          size="sm"
          class="pointer-coarse:min-h-11"
          :disabled="busy"
          @click="save.mutate(false)"
        >
          Turn off
        </Button>
        <Button
          type="button"
          :variant="expanded ? 'secondary' : 'outline'"
          size="sm"
          data-capability-configure
          class="pointer-coarse:min-h-11"
          :aria-expanded="expanded"
          :disabled="busy"
          @click="toggleExpanded"
        >
          {{ expanded ? 'Close' : isEnabled ? 'Edit' : 'Configure' }}
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="loadError || setting.isPending.value || expanded" :class="expanded && !loadError && !setting.isPending.value ? 'border-t pt-5' : undefined">
      <p
        v-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        {{ loadError }}
      </p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-3" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>
      <form v-else novalidate @submit.prevent="save.mutate(true)">
        <FieldGroup>
          <Field>
            <FieldLabel for="embeddings-provider">Provider</FieldLabel>
            <p v-if="compatibleProviders.length === 0" class="text-sm text-muted-foreground">
              Add an OpenAI-compatible provider under Providers first (OpenAI, OpenRouter, LiteLLM, or local Ollama/LM Studio).
            </p>
            <Select v-else v-model="provider" @update:model-value="clearFeedback">
              <SelectTrigger id="embeddings-provider" class="w-full">
                <SelectValue placeholder="Choose a provider" />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem v-for="p in compatibleProviders" :key="p.name" :value="p.name">
                    {{ p.name }}
                  </SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldDescription>
              Local OpenAI-compatible servers such as Ollama or LM Studio work with or without an API key.
            </FieldDescription>
          </Field>

          <Field>
            <FieldLabel for="embeddings-model">Embedding model</FieldLabel>
            <Input
              id="embeddings-model"
              v-model="model"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="text-embedding-3-small or nomic-embed-text"
              @input="clearFeedback"
            />
            <FieldDescription>
              Changing models does not break existing results, though you should re-embed knowledge collections to index with the new model.
            </FieldDescription>
          </Field>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div
            v-if="testResult"
            class="rounded-xl border px-3.5 py-2.5 text-sm"
            :class="testResult.ok ? 'border-status-success/40 bg-status-success/10 text-status-success' : 'border-destructive/40 bg-destructive/10 text-destructive'"
          >
            <template v-if="testResult.ok">
              Connected ({{ testResult.dimensions }} dimensions · {{ testResult.latencyMs }} ms).
            </template>
            <template v-else>
              {{ testResult.error || 'Embedding test failed.' }}
            </template>
          </div>

          <div class="flex flex-wrap items-center gap-2 pt-1">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy || compatibleProviders.length === 0">
              {{ save.isPending.value ? 'Saving…' : isEnabled ? 'Save' : 'Enable & save' }}
            </Button>
            <Button
              type="button"
              variant="outline"
              class="pointer-coarse:min-h-11"
              :disabled="busy || !provider || !model.trim()"
              @click="test.mutate()"
            >
              {{ test.isPending.value ? 'Testing…' : 'Test' }}
            </Button>
            <Button
              v-if="isEnabled"
              type="button"
              variant="outline"
              class="pointer-coarse:min-h-11"
              :disabled="busy"
              @click="save.mutate(false)"
            >
              Turn off
            </Button>
            <Button
              type="button"
              variant="ghost"
              class="pointer-coarse:min-h-11"
              :disabled="busy"
              @click="cancelEdit"
            >
              Cancel
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
