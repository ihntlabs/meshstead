<script setup lang="ts">
import { Info } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { getSearch, saveSearch, type SearchKind } from '../api'

const queryClient = useQueryClient()

// The server's answer. The key is never part of it: only whether one is stored, and its last four characters.
const setting = useQuery({ queryKey: keys.search.setting(), queryFn: getSearch })
const view = computed(() => setting.data.value)

const kind = ref<SearchKind>('off')
const url = ref('')
const key = ref('') // only ever what a person typed; never filled from the server

// The form follows the server's answer: once when it first arrives (unless the person has already started), and again after each save.
function follow() {
  const v = view.value
  if (!v) return
  kind.value = v.kind
  url.value = v.url ?? ''
  key.value = ''
}
const initialized = ref(false)
watch(
  view,
  (v) => {
    if (initialized.value || !v) return
    initialized.value = true
    if (kind.value === 'off' && url.value === '' && key.value === '') follow()
  },
  { immediate: true },
)

const keySaved = computed(() => view.value?.kind === 'brave' && view.value.keySet)
const keyPlaceholder = computed(() => (keySaved.value ? (view.value?.keyLast4 ? `•••• ${view.value.keyLast4}` : '••••') : ''))
const keySavedLine = computed(() => (view.value?.keyLast4 ? `A key is saved (ending ${view.value.keyLast4}).` : 'A key is saved.'))

const NOTICE: Record<Exclude<SearchKind, 'off'>, string> = {
  brave:
    "The words of each search are sent to the service chosen here. An agent chooses those words from the conversation. Nothing else is sent with them. That service's terms apply.",
  searxng:
    'The words of each search are sent to the server named here, which passes them on to the search engines it is set to use. An agent chooses those words from the conversation. Nothing else is sent with them.',
}

// A 400 carries one sentence from the server. It is shown under the field it is about: the key for Brave, the address for SearXNG,
// and under the service when the kind itself is refused.
const refusal = ref<string | null>(null)
const KIND_REFUSED = 'Choose Brave, SearXNG or off.'
const refusalFor = computed(() => (refusal.value === KIND_REFUSED ? 'kind' : kind.value === 'searxng' ? 'url' : 'key'))
function clearRefusal() {
  refusal.value = null
}

const save = useMutation({
  mutationFn: (input: { kind: SearchKind; url: string | null; apiKey: string | null }) => saveSearch(input),
  onMutate: clearRefusal,
  onSuccess: async (_result, input) => {
    toast.success(input.kind === 'off' ? 'Web search turned off.' : 'Web search saved.')
    await queryClient.refetchQueries({ queryKey: keys.search.root() })
    follow()
    // The tools list carries a note while search is off, so the agent page must read it again.
    await queryClient.invalidateQueries({ queryKey: keys.tools.root() })
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e instanceof ApiError ? e.message : 'Web search was not saved.')
  },
})
const busy = computed(() => save.isPending.value)

const loadError = computed(() => (setting.error.value ? (setting.error.value instanceof ApiError ? setting.error.value.message : 'It could not be loaded.') : null))

function submit() {
  if (busy.value) return
  const k = kind.value
  save.mutate({
    kind: k,
    url: k === 'searxng' ? url.value.trim() : null,
    apiKey: k === 'brave' ? key.value.trim() || null : null,
  })
}

function turnOff() {
  if (busy.value) return
  save.mutate({ kind: 'off', url: null, apiKey: null })
}
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>Web search</CardTitle>
      <CardDescription>Lets agents search the web with web_search. Off until a service is chosen here.</CardDescription>
    </CardHeader>
    <CardContent>
      <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-4" aria-busy="true" aria-label="Loading the web search setting">
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-11 w-full rounded-lg" />
      </div>
      <form v-else @submit.prevent="submit">
        <FieldGroup>
          <Field :data-invalid="refusalFor === 'kind' && refusal ? true : undefined">
            <FieldLabel for="search-kind">Service</FieldLabel>
            <Select v-model="kind" @update:model-value="clearRefusal">
              <SelectTrigger id="search-kind" class="w-full" :aria-invalid="refusalFor === 'kind' && refusal ? true : undefined">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="off">Off</SelectItem>
                  <SelectItem value="brave">Brave Search API</SelectItem>
                  <SelectItem value="searxng">SearXNG (a server of your own)</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldError v-if="refusalFor === 'kind' && refusal">{{ refusal }}</FieldError>
          </Field>

          <Field v-if="kind === 'brave'" :data-invalid="refusalFor === 'key' && refusal ? true : undefined">
            <FieldLabel for="search-key">API key</FieldLabel>
            <Input
              id="search-key"
              v-model="key"
              type="password"
              autocomplete="off"
              :placeholder="keyPlaceholder"
              :aria-invalid="refusalFor === 'key' && refusal ? true : undefined"
              @input="clearRefusal"
            />
            <FieldError v-if="refusalFor === 'key' && refusal">{{ refusal }}</FieldError>
            <FieldDescription>From the Brave Search API dashboard.</FieldDescription>
            <FieldDescription v-if="keySaved">{{ keySavedLine }} Leave empty to keep it.</FieldDescription>
          </Field>

          <Field v-else-if="kind === 'searxng'" :data-invalid="refusalFor === 'url' && refusal ? true : undefined">
            <FieldLabel for="search-url">Server address</FieldLabel>
            <Input
              id="search-url"
              v-model="url"
              type="url"
              autocomplete="off"
              required
              :aria-invalid="refusalFor === 'url' && refusal ? true : undefined"
              @input="clearRefusal"
            />
            <FieldError v-if="refusalFor === 'url' && refusal">{{ refusal }}</FieldError>
            <FieldDescription>The address of a SearXNG server, such as http://searxng:8080. Its settings must allow the json format.</FieldDescription>
          </Field>

          <!-- Always shown for the chosen service, above Save: this is what the admin agrees to. -->
          <div
            v-if="kind !== 'off'"
            data-notice
            class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm leading-snug text-notice-foreground"
          >
            <Info class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
            <p class="min-w-0">{{ NOTICE[kind] }}</p>
          </div>

          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" size="lg" :disabled="busy">Save</Button>
            <Button v-if="view && view.kind !== 'off'" variant="outline" type="button" :disabled="busy" @click="turnOff">Turn off</Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
