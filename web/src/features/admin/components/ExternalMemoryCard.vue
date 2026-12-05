<script setup lang="ts">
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
  deleteExternalMemoryProvider,
  getExternalMemoryProvider,
  saveExternalMemoryProvider,
  testExternalMemoryProvider,
  type ExternalMemoryMode,
  type ExternalMemoryProviderKind,
  type ExternalMemoryTestView,
} from '../api'

const queryClient = useQueryClient()

const setting = useQuery({
  queryKey: keys.externalMemory.setting(),
  queryFn: getExternalMemoryProvider,
})
const view = computed(() => setting.data.value)

const providerKind = ref<ExternalMemoryProviderKind>('None')
const baseUrl = ref('')
const bankPrefix = ref('')
const apiKey = ref('')
const mode = ref<ExternalMemoryMode>('Augment')
const timeoutSeconds = ref('3')

function follow() {
  const v = view.value
  if (!v) return
  providerKind.value = v.providerKind
  baseUrl.value = v.baseUrl ?? ''
  bankPrefix.value = v.bankPrefix ?? ''
  apiKey.value = ''
  mode.value = v.mode
  timeoutSeconds.value = String(v.timeoutSeconds ?? 3)
}

let followed = false
watch(
  view,
  (v) => {
    if (!v || followed) return
    followed = true
    follow()
  },
  { immediate: true },
)

const keyPlaceholder = computed(() =>
  view.value?.apiKeySet ? (view.value.apiKeyLast4 ? `•••• ${view.value.apiKeyLast4}` : '••••') : '',
)

const refusal = ref<string | null>(null)
const testResult = ref<ExternalMemoryTestView | null>(null)

function clearFeedback() {
  refusal.value = null
  testResult.value = null
}

const save = useMutation({
  mutationFn: (kind: ExternalMemoryProviderKind) =>
    saveExternalMemoryProvider({
      providerKind: kind,
      baseUrl: kind === 'None' ? null : baseUrl.value.trim() || null,
      bankPrefix: kind === 'None' ? null : bankPrefix.value.trim() || null,
      apiKey: kind === 'None' ? null : apiKey.value.trim() || null,
      mode: mode.value,
      timeoutSeconds: Number.parseInt(timeoutSeconds.value, 10) || 3,
    }),
  onMutate: clearFeedback,
  onSuccess: async (_result, kind) => {
    toast.success(kind === 'None' ? 'External memory turned off.' : 'External memory provider saved.')
    await queryClient.refetchQueries({ queryKey: keys.externalMemory.root() })
    follow()
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const remove = useMutation({
  mutationFn: () => deleteExternalMemoryProvider(),
  onMutate: clearFeedback,
  onSuccess: async () => {
    toast.success('External memory provider removed.')
    await queryClient.refetchQueries({ queryKey: keys.externalMemory.root() })
    follow()
  },
  onError: (e) => {
    toast.error(e.message)
  },
})

const testConn = useMutation({
  mutationFn: () =>
    testExternalMemoryProvider({
      providerKind: providerKind.value,
      baseUrl: baseUrl.value.trim() || null,
      bankPrefix: bankPrefix.value.trim() || null,
      apiKey: apiKey.value.trim() || null,
      timeoutSeconds: Number.parseInt(timeoutSeconds.value, 10) || 3,
    }),
  onMutate: () => {
    clearFeedback()
  },
  onSuccess: (res) => {
    testResult.value = res
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const busy = computed(() => save.isPending.value || remove.isPending.value)
const testing = computed(() => testConn.isPending.value)
const loadError = computed(() =>
  setting.error.value
    ? setting.error.value instanceof ApiError
      ? setting.error.value.message
      : 'External memory settings could not be loaded.'
    : null,
)

function submit() {
  if (busy.value) return
  save.mutate(providerKind.value)
}
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>External memory provider</CardTitle>
      <CardDescription>
        Connect Hindsight, Honcho, or a generic HTTP memory service to augment or replace recall while keeping per-person and per-room scopes isolated.
      </CardDescription>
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
      <form v-else novalidate @submit.prevent="submit">
        <FieldGroup>
          <Field>
            <FieldLabel for="ext-memory-provider">Provider</FieldLabel>
            <Select v-model="providerKind" @update:model-value="clearFeedback">
              <SelectTrigger id="ext-memory-provider" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="None">Off (built-in memory only)</SelectItem>
                  <SelectItem value="Hindsight">Hindsight</SelectItem>
                  <SelectItem value="Honcho">Honcho</SelectItem>
                  <SelectItem value="GenericHttp">Generic HTTP</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
          </Field>

          <template v-if="providerKind !== 'None'">
            <Field>
              <FieldLabel for="ext-memory-url">Base URL</FieldLabel>
              <Input
                id="ext-memory-url"
                v-model="baseUrl"
                type="url"
                placeholder="https://memory.example.com"
                @input="clearFeedback"
              />
            </Field>

            <Field>
              <FieldLabel for="ext-memory-prefix">Bank prefix</FieldLabel>
              <Input
                id="ext-memory-prefix"
                v-model="bankPrefix"
                type="text"
                placeholder="Optional namespace prefix"
                @input="clearFeedback"
              />
              <FieldDescription>
                Every bank key automatically includes the organization and scope (private person or room) so memories never mix across people.
              </FieldDescription>
            </Field>

            <Field>
              <FieldLabel for="ext-memory-key">API key</FieldLabel>
              <Input
                id="ext-memory-key"
                v-model="apiKey"
                type="password"
                autocomplete="off"
                :placeholder="keyPlaceholder || 'Optional bearer token'"
                @input="clearFeedback"
              />
              <FieldDescription v-if="view?.apiKeySet">
                Leave blank to keep the currently saved key.
              </FieldDescription>
            </Field>

            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="ext-memory-mode">Recall mode</FieldLabel>
                <Select v-model="mode" @update:model-value="clearFeedback">
                  <SelectTrigger id="ext-memory-mode" class="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem value="Augment">Augment (combine with built-in)</SelectItem>
                      <SelectItem value="ReplaceRecall">Replace recall (fallback on error)</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>

              <Field>
                <FieldLabel for="ext-memory-timeout">Timeout (seconds)</FieldLabel>
                <Input
                  id="ext-memory-timeout"
                  v-model="timeoutSeconds"
                  type="number"
                  min="1"
                  max="30"
                  @input="clearFeedback"
                />
              </Field>
            </div>
          </template>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div v-if="testResult" data-testid="ext-memory-test-result" class="flex items-center gap-2 text-sm">
            <Badge :variant="testResult.reachable ? 'default' : 'destructive'">
              {{ testResult.reachable ? 'Reachable' : 'Unreachable' }}
            </Badge>
            <span v-if="testResult.statusCode !== null" class="text-muted-foreground">
              HTTP {{ testResult.statusCode }}
            </span>
            <span class="text-muted-foreground">{{ testResult.latencyMs }} ms</span>
          </div>

          <div class="flex flex-wrap items-center gap-2 pt-2">
            <Button type="submit" :disabled="busy">Save</Button>
            <Button
              v-if="providerKind !== 'None'"
              type="button"
              variant="outline"
              :disabled="busy || testing"
              @click="testConn.mutate()"
            >
              {{ testing ? 'Testing…' : 'Test connection' }}
            </Button>
            <Button
              v-if="view && view.providerKind !== 'None'"
              type="button"
              variant="ghost"
              :disabled="busy"
              @click="remove.mutate()"
            >
              Remove
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
