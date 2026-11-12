<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { computed, onMounted, ref } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { deleteProvider, listProviderSettings, saveProvider, type ProviderSetting } from '../api'
import AdminPage from '../components/AdminPage.vue'

const providers = ref<ProviderSetting[]>([])
const selected = ref<string | null>(null) // provider name, or null for a new provider
const form = ref({ name: '', baseUrl: '', key: '' })
const busy = ref(false)
const loaded = ref(false)

const selectedProvider = computed(() => providers.value.find((p) => p.name === selected.value) ?? null)
const isNew = computed(() => selected.value === null)
const locked = computed(() => selectedProvider.value?.source === 'config')

// The key itself is never shown again — at most its last four digits, as a placeholder.
const keyPlaceholder = computed(() => {
  const p = selectedProvider.value
  if (!p?.keySet) return ''
  return p.keyLast4 ? `•••• ${p.keyLast4}` : '••••'
})

onMounted(async () => {
  try {
    providers.value = await listProviderSettings()
  } finally {
    loaded.value = true
  }
  if (providers.value[0]) select(providers.value[0])
  else selectNew()
})

function select(p: ProviderSetting) {
  selected.value = p.name
  form.value = { name: p.name, baseUrl: p.baseUrl ?? '', key: '' }
}

function selectNew() {
  selected.value = null
  form.value = { name: '', baseUrl: '', key: '' }
}

async function save() {
  busy.value = true
  const name = form.value.name.trim()
  try {
    await saveProvider(name, { kind: 'openai-compatible', baseUrl: form.value.baseUrl.trim() || null, apiKey: form.value.key || null })
    providers.value = await listProviderSettings()
    const saved = providers.value.find((p) => p.name === name)
    if (saved) select(saved)
    else selectNew()
    toast.success(`${name} saved.`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'The provider was not saved.')
  } finally {
    busy.value = false
  }
}

async function remove() {
  const name = form.value.name
  busy.value = true
  try {
    await deleteProvider(name)
    providers.value = await listProviderSettings()
    selectNew()
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'The provider was not removed.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <AdminPage title="Model keys" description="The model providers your agents use. Keys are stored encrypted and are never shown again.">
    <div class="flex flex-wrap gap-2">
      <template v-if="!loaded">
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
        <form @submit.prevent="save">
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
              <Button v-if="!isNew && !locked" variant="destructive" type="button" :disabled="busy" @click="remove">Remove</Button>
            </div>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>
  </AdminPage>
</template>
