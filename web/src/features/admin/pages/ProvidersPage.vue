<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { deleteProvider, listProviderSettings, saveProvider, type ProviderSetting } from '../api'
import AdminPage from '../components/AdminPage.vue'
import SearchCard from '../components/SearchCard.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const list = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })
const providers = computed(() => list.data.value ?? [])
const selected = ref<string | null>(null) // provider name, or null for a new provider
const form = ref({ name: '', baseUrl: '', key: '' })

const selectedProvider = computed(() => providers.value.find((p) => p.name === selected.value) ?? null)
const isNew = computed(() => selected.value === null)
const locked = computed(() => selectedProvider.value?.source === 'config')

// The key itself is never shown again — at most its last four digits, as a placeholder.
const keyPlaceholder = computed(() => {
  const p = selectedProvider.value
  if (!p?.keySet) return ''
  return p.keyLast4 ? `•••• ${p.keyLast4}` : '••••'
})

// When the list first arrives, show the first provider (or a new form) — but only if the form is still
// empty, so someone who started typing before it did is never reset.
const initialized = ref(false)
watch(
  () => list.data.value,
  (settings) => {
    if (initialized.value || !settings) return
    initialized.value = true
    if (!pristine()) {
      if (settings.some((p) => p.name === form.value.name.trim())) select(settings.find((p) => p.name === form.value.name.trim())!)
      else selectNew()
      return
    }
    if (settings[0]) select(settings[0])
    else selectNew()
  },
  { immediate: true },
)

function pristine() {
  return form.value.name === '' && form.value.baseUrl === '' && form.value.key === ''
}

function select(p: ProviderSetting) {
  selected.value = p.name
  form.value = { name: p.name, baseUrl: p.baseUrl ?? '', key: '' }
}

function selectNew() {
  selected.value = null
  form.value = { name: '', baseUrl: '', key: '' }
}

// Saving or removing changes the list and what the agent form's provider choice offers, so the whole group
// is refetched, and the form follows the fresh list to the saved provider.
const save = useMutation({
  mutationFn: (input: { name: string; baseUrl: string | null; key: string }) =>
    saveProvider(input.name, { kind: 'openai-compatible', baseUrl: input.baseUrl, apiKey: input.key || null }),
  onSuccess: async (_result, input) => {
    toast.success(`${input.name} saved.`)
    await queryClient.refetchQueries({ queryKey: keys.providers.root() })
    const saved = providers.value.find((p) => p.name === input.name)
    if (saved) select(saved)
    else selectNew()
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The provider was not saved.'),
})
const remove = useMutation({
  mutationFn: (name: string) => deleteProvider(name),
  onSuccess: async () => {
    await queryClient.refetchQueries({ queryKey: keys.providers.root() })
    selectNew()
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The provider was not removed.'),
})
const busy = computed(() => save.isPending.value || remove.isPending.value)

const error = computed(() => {
  if (save.error.value) return save.error.value instanceof ApiError ? save.error.value.message : 'The provider was not saved.'
  if (remove.error.value) return remove.error.value instanceof ApiError ? remove.error.value.message : 'The provider was not removed.'
  return list.error.value ? (list.error.value instanceof ApiError ? list.error.value.message : 'It could not be loaded.') : null
})

function submit() {
  const name = form.value.name.trim()
  save.mutate({ name, baseUrl: form.value.baseUrl.trim() || null, key: form.value.key })
}

function drop() {
  remove.mutate(form.value.name)
}
</script>

<template>
  <AdminPage title="Model keys" description="The model providers your agents use. Keys are stored encrypted and are never shown again.">
    <!-- Outside the chain below, so a message can never hide the list or the form next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div class="flex flex-wrap gap-2">
      <template v-if="list.isPending.value">
        <Skeleton v-for="n in 2" :key="n" class="h-11 w-24 rounded-xl" />
      </template>
      <Button
        v-for="p in providers"
        :key="p.name"
        :variant="selected === p.name ? 'secondary' : 'ghost'"
        :class="cn('h-11', selected === p.name && 'border-border shadow-soft')"
        :aria-pressed="selected === p.name"
        @click="select(p)"
      >
        {{ p.name }}
      </Button>
      <Button :variant="isNew ? 'secondary' : 'ghost'" class="h-11" :aria-pressed="isNew" @click="selectNew">
        <Plus data-icon="inline-start" />
        New provider
      </Button>
    </div>

    <Card>
      <CardHeader>
        <CardTitle>{{ isNew ? 'New provider' : form.name }}</CardTitle>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="submit">
          <FieldGroup>
            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="provider-name">Name</FieldLabel>
                <Input id="provider-name" v-model="form.name" :disabled="!isNew" pattern="[a-z][a-z0-9\-]{1,31}" required />
              </Field>
              <Field>
                <FieldLabel for="provider-base-url">Address</FieldLabel>
                <Input id="provider-base-url" v-model="form.baseUrl" type="url" :disabled="locked" required />
              </Field>
            </div>
            <Field>
              <FieldLabel for="provider-key">Key</FieldLabel>
              <Input
                id="provider-key"
                v-model="form.key"
                type="password"
                autocomplete="off"
                :disabled="locked"
                :placeholder="keyPlaceholder"
              />
              <FieldDescription v-if="selectedProvider?.keySet">Leave empty to keep the current key.</FieldDescription>
              <FieldDescription v-if="selectedProvider?.keyUnreadable">This key can't be read any more. Enter it again.</FieldDescription>
              <FieldDescription v-if="locked">Set in the server's configuration. Change it there.</FieldDescription>
            </Field>
            <div class="flex flex-wrap items-center gap-2">
              <Button type="submit" size="lg" :disabled="busy || locked">{{ isNew ? 'Add provider' : 'Save provider' }}</Button>
              <Button v-if="!isNew && !locked" variant="destructive" type="button" :disabled="busy" @click="drop">Remove</Button>
            </div>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <SearchCard />
  </AdminPage>
</template>
