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
const compatibleProviders = computed(() =>
  (providersQuery.data.value ?? []).filter((p) => p.kind === 'openai-compatible'),
)

const mode = ref<'off' | 'enabled'>('off')
const provider = ref('')
const model = ref('')

function follow() {
  const v = view.value
  if (!v) return
  mode.value = v.enabled ? 'enabled' : 'off'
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

const refusal = ref<string | null>(null)
const testResult = ref<EmbeddingsTestView | null>(null)

function clearFeedback() {
  refusal.value = null
  testResult.value = null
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
  <Card>
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-2">
      <div class="space-y-1">
        <CardTitle>Semantic embeddings</CardTitle>
        <CardDescription>
          Enables hybrid vector and full-text recall across built-in memory and knowledge collections.
        </CardDescription>
      </div>
      <Badge v-if="view" :variant="view.enabled ? 'default' : 'secondary'">
        {{ view.enabled ? 'Hybrid (FTS + Vector)' : 'Full-Text Only' }}
      </Badge>
    </CardHeader>
    <CardContent>
      <p
        v-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        {{ loadError }}
      </p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-4" aria-busy="true">
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-11 w-full rounded-lg" />
      </div>
      <form v-else novalidate @submit.prevent="save.mutate(mode === 'enabled')">
        <FieldGroup>
          <Field>
            <FieldLabel for="embeddings-mode">Status</FieldLabel>
            <Select v-model="mode" @update:model-value="clearFeedback">
              <SelectTrigger id="embeddings-mode" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="off">Off (Full-Text Search only)</SelectItem>
                  <SelectItem value="enabled">Enabled (OpenAI-compatible provider)</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
          </Field>

          <template v-if="mode === 'enabled'">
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
          </template>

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
            <Button type="submit" :disabled="busy || (mode === 'enabled' && compatibleProviders.length === 0)">
              {{ save.isPending.value ? 'Saving…' : 'Save' }}
            </Button>
            <Button
              v-if="mode === 'enabled'"
              type="button"
              variant="outline"
              :disabled="busy || !provider || !model.trim()"
              @click="test.mutate()"
            >
              {{ test.isPending.value ? 'Testing…' : 'Test' }}
            </Button>
            <Button
              v-if="view?.enabled"
              type="button"
              variant="outline"
              :disabled="busy"
              @click="reembedAll.mutate()"
            >
              <Sparkles class="mr-1.5 size-3.5" />
              {{ reembedAll.isPending.value ? 'Queuing…' : 'Re-embed all knowledge' }}
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
