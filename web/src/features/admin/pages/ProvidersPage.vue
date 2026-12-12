<script setup lang="ts">
import { Plus, Radar } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectLabel, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  cancelChatGptSignIn,
  deleteProvider,
  discoverLocalProviders,
  listProviderSettings,
  pollChatGptSignIn,
  saveProvider,
  startChatGptSignIn,
  testAdminProvider,
  type DiscoveredLocalRuntime,
  type ProviderSetting,
  type TestProviderResult,
} from '../api'
import AdminPage from '../components/AdminPage.vue'
import { presetFor, providerPresets, suggestedName, type ProviderPreset } from '../providerPresets'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const list = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })
const providers = computed(() => list.data.value ?? [])
const selected = ref<string | null>(null) // provider name, or null for a new provider
const form = ref({ name: '', baseUrl: '', key: '' })
const testResult = shallowRef<TestProviderResult | null>(null)

const selectedProvider = computed(() => providers.value.find((p) => p.name === selected.value) ?? null)
const isNew = computed(() => selected.value === null)
const locked = computed(() => selectedProvider.value?.source === 'config')

// What a new provider starts from: a common provider (which fills in the name and address), a ChatGPT account (linked by signing in,
// not with an address and a key; an org has at most one), or any other OpenAI-compatible endpoint.
const preset = ref('other')
const chosen = computed(() => providerPresets.find((p) => p.id === preset.value)!)
const groups: { label: string; items: ProviderPreset[] }[] = [
  { label: 'Hosted', items: providerPresets.filter((p) => p.group === 'hosted') },
  { label: 'Self-hosted', items: providerPresets.filter((p) => p.group === 'local') },
  { label: 'Account', items: providerPresets.filter((p) => p.group === 'account') },
  { label: 'Other', items: providerPresets.filter((p) => p.group === 'other') },
]
const isChatGpt = computed(() => (isNew.value ? preset.value === 'chatgpt' : selectedProvider.value?.kind === 'chatgpt-account'))
const hasChatGpt = computed(() => providers.value.some((p) => p.kind === 'chatgpt-account'))
const account = computed(() => selectedProvider.value?.account ?? null)

// Choosing another preset moves the address, so a key typed for the last one is dropped; a name the person typed is kept (only the name
// the last preset suggested is replaced).
function choosePreset(id: string) {
  const next = providerPresets.find((p) => p.id === id)
  if (!next || next.id === preset.value) return // choosing the same one again keeps what was typed
  if (form.value.name === suggestedName(chosen.value)) form.value.name = suggestedName(next)
  form.value.baseUrl = next.baseUrl ?? ''
  form.value.key = ''
  testResult.value = null
  preset.value = next.id
}

// Adding never replaces a provider: a name already in the list (configured names match whatever their case) can't be added, and the
// server refuses one that appeared since. Until the list has loaded it isn't known, so adding waits for it.
const listed = computed(() => list.data.value !== undefined)
const nameTaken = computed(() => {
  const name = form.value.name.trim().toLowerCase()
  return isNew.value && name !== '' && providers.value.some((p) => p.name.toLowerCase() === name)
})

// What an existing provider is: a ChatGPT account, a common provider (by its address), or another endpoint of its kind.
const kindLabel = computed(() => {
  const p = selectedProvider.value
  if (!p) return null
  if (p.kind === 'chatgpt-account') return 'ChatGPT account'
  if (p.kind === 'anthropic') return 'Anthropic'
  if (p.kind !== 'openai-compatible') return p.kind
  return presetFor(p.baseUrl)?.label ?? 'OpenAI-compatible endpoint'
})
const plan = computed(() => {
  const p = account.value?.plan
  return p ? p.charAt(0).toUpperCase() + p.slice(1) : null
})

// The key itself is never shown again — at most its last four digits, as a placeholder.
const keyPlaceholder = computed(() => {
  const p = selectedProvider.value
  if (!p?.keySet) return ''
  return p.keyLast4 ? `•••• ${p.keyLast4}` : '••••'
})

function pristine() {
  return form.value.name === '' && form.value.baseUrl === '' && form.value.key === ''
}

function select(p: ProviderSetting) {
  if (pending.value) void cancelSignIn()
  selected.value = p.name
  form.value = { name: p.name, baseUrl: p.baseUrl ?? '', key: '' }
  testResult.value = null
}

function selectNew() {
  if (pending.value) void cancelSignIn()
  selected.value = null
  preset.value = 'other'
  form.value = { name: '', baseUrl: '', key: '' }
  testResult.value = null
}

// A sign-in in progress. The server holds it and asks OpenAI; the page asks the server every 5 seconds.
const pending = ref<{ name: string; id: string; userCode: string; url: string } | null>(null)
const signInNote = ref<string | null>(null)
const expired = ref(false)
const starting = ref(false)
let timer: ReturnType<typeof setInterval> | null = null
// While a sign-in starts or waits, its kind and name stay as they are: approving it opens the provider it was started for.
const signingIn = computed(() => starting.value || pending.value !== null)

function stopPolling() {
  if (timer !== null) clearInterval(timer)
  timer = null
}
onBeforeUnmount(stopPolling)

async function signIn() {
  if (isNew.value && (nameTaken.value || !listed.value)) return
  const name = form.value.name.trim()
  signInNote.value = null
  expired.value = false
  starting.value = true
  try {
    const started = await startChatGptSignIn(name, isNew.value)
    pending.value = { name, id: started.signInId, userCode: started.userCode, url: started.verificationUrl }
    stopPolling()
    timer = setInterval(check, 5000)
  } catch (e) {
    signInNote.value = e instanceof ApiError ? e.message : 'The sign-in could not be started.'
  } finally {
    starting.value = false
  }
}

async function check() {
  const p = pending.value
  if (!p) return
  try {
    const answer = await pollChatGptSignIn(p.name, p.id)
    if (pending.value !== p) return // cancelled while it was asked: what it says is no longer this page's
    if (answer.state === 'waiting') return
    stopPolling()
    pending.value = null
    if (answer.state === 'expired') expired.value = true
    else if (answer.state === 'refused') signInNote.value = answer.title ?? 'The sign-in was refused.'
    else {
      await queryClient.refetchQueries({ queryKey: keys.providers.root() })
      const saved = providers.value.find((x) => x.name === p.name)
      if (saved) select(saved)
    }
  } catch (e) {
    if (pending.value !== p) return
    stopPolling()
    pending.value = null
    signInNote.value = e instanceof ApiError ? e.message : 'The sign-in stopped.'
  }
}

async function cancelSignIn() {
  const p = pending.value
  stopPolling()
  pending.value = null
  if (p) await cancelChatGptSignIn(p.name, p.id).catch(() => undefined)
}

// Set up after the sign-in state it reads: on a return visit the list is already cached and this runs at once.
// When the list first arrives, show the first provider (or a new form) — but only if the form is still
// empty, so someone who started a new provider before it did keeps their draft (a name it already has then says so).
const initialized = ref(false)
watch(
  () => list.data.value,
  (settings) => {
    if (initialized.value || !settings) return
    initialized.value = true
    if (!pristine()) return
    if (settings[0]) select(settings[0])
    else selectNew()
  },
  { immediate: true },
)

// Saving or removing changes the list and what the agent form's provider choice offers, so the whole group
// is refetched, and the form follows the fresh list to the saved provider.
const testMutation = useMutation({
  mutationFn: () => {
    const kind = isNew.value ? (chosen.value.kind ?? 'openai-compatible') : (selectedProvider.value?.kind ?? 'openai-compatible')
    const canReuseStoredKey = !isNew.value && Boolean(selectedProvider.value?.keySet)
    return testAdminProvider({
      name: canReuseStoredKey ? form.value.name.trim() : null,
      kind,
      baseUrl: form.value.baseUrl.trim() || null,
      apiKey: form.value.key || null,
    })
  },
  onMutate: () => {
    testResult.value = null
  },
  onSuccess: (res) => {
    testResult.value = res
  },
  onError: (e) => {
    testResult.value = { ok: false, modelCount: 0, error: e instanceof ApiError ? e.message : 'Connection test failed.' }
  },
})

const save = useMutation({
  mutationFn: (input: { name: string; kind: string; baseUrl: string | null; key: string; create: boolean }) =>
    saveProvider(input.name, { kind: input.kind, baseUrl: input.baseUrl, apiKey: input.key || null, ...(input.create ? { create: true } : {}) }),
  onMutate: () => {
    testResult.value = null
  },
  onSuccess: async (_result, input) => {
    toast.success(`${input.name} saved.`)
    await queryClient.refetchQueries({ queryKey: keys.providers.root() })
    const saved = providers.value.find((p) => p.name === input.name)
    if (saved) select(saved)
    else selectNew()
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The provider was not saved.'),
})
const confirmingRemoveProvider = shallowRef<string | null>(null)

const remove = useMutation({
  mutationFn: (name: string) => deleteProvider(name),
  onSuccess: async () => {
    confirmingRemoveProvider.value = null
    await queryClient.refetchQueries({ queryKey: keys.providers.root() })
    selectNew()
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The provider was not removed.'),
})
const busy = computed(() => save.isPending.value || remove.isPending.value)

const error = computed(() => {
  if (save.error.value) return save.error.value instanceof ApiError ? save.error.value.message : 'Could not save provider.'
  if (remove.error.value) return remove.error.value instanceof ApiError ? remove.error.value.message : 'Could not remove provider.'
  return list.error.value ? (list.error.value instanceof ApiError ? list.error.value.message : 'Could not load providers.') : null
})

function submit() {
  if (isChatGpt.value) {
    if (!pending.value) void signIn()
    return
  }
  if (isNew.value && (nameTaken.value || !listed.value)) return
  const name = form.value.name.trim()
  const kind = isNew.value ? (chosen.value.kind ?? 'openai-compatible') : (selectedProvider.value?.kind ?? 'openai-compatible')
  save.mutate({ name, kind, baseUrl: form.value.baseUrl.trim() || null, key: form.value.key, create: isNew.value })
}

const discoveredRuntimes = shallowRef<DiscoveredLocalRuntime[] | null>(null)
const customLocalUrl = ref('')
const discoveryError = ref<string | null>(null)

const discoverMutation = useMutation({
  mutationFn: (customUrl?: string | null) => discoverLocalProviders(customUrl),
  onMutate: () => {
    discoveryError.value = null
  },
  onSuccess: (res) => {
    discoveredRuntimes.value = res.runtimes
  },
  onError: (e) => {
    discoveryError.value = e instanceof ApiError ? e.message : 'Could not probe local providers.'
  },
})

function uniqueProviderSlug(base: string) {
  const existing = new Set(providers.value.map((p) => p.name.toLowerCase()))
  if (!existing.has(base.toLowerCase())) return base
  for (let i = 2; i <= 99; i++) {
    const candidate = `${base}-${i}`
    if (!existing.has(candidate.toLowerCase())) return candidate
  }
  return base
}

function runtimeLabel(kind: DiscoveredLocalRuntime['kind']) {
  if (kind === 'ollama') return 'Ollama'
  if (kind === 'lmstudio') return 'LM Studio'
  return 'Local OpenAI-compatible'
}

function applyDiscoveredRuntime(runtime: DiscoveredLocalRuntime) {
  if (pending.value) void cancelSignIn()
  selected.value = null
  preset.value = runtime.kind === 'ollama' || runtime.kind === 'lmstudio' ? runtime.kind : 'other'
  form.value = {
    name: uniqueProviderSlug(runtime.suggestedSlug),
    baseUrl: runtime.baseUrl,
    key: '',
  }
  testResult.value = null
}

onMounted(() => {
  if (typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('discover') === 'local') {
    discoverMutation.mutate(null)
  }
})

const isTesting = computed(() => testMutation.isPending.value)
const isRemoving = computed(() => remove.isPending.value)
const isDiscovering = computed(() => discoverMutation.isPending.value)

function runTest() {
  testMutation.mutate()
}

function runDiscover() {
  discoverMutation.mutate(customLocalUrl.value)
}

function confirmRemove() {
  if (confirmingRemoveProvider.value) remove.mutate(confirmingRemoveProvider.value)
}

function drop() {
  confirmingRemoveProvider.value = form.value.name
}
</script>

<template>
  <AdminPage title="Providers" description="Model providers for your agents. Keys are stored encrypted and never shown again.">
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
        :disabled="signingIn"
        @click="select(p)"
      >
        {{ p.name }}
      </Button>
      <Button :variant="isNew ? 'secondary' : 'ghost'" class="h-11" :aria-pressed="isNew" :disabled="signingIn" @click="selectNew">
        <Plus data-icon="inline-start" />
        New provider
      </Button>
    </div>

    <Card data-local-discovery-card class="shadow-soft">
      <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div class="flex flex-col gap-1">
          <CardTitle class="flex items-center gap-2 text-base">
            <Radar class="size-4 text-primary" aria-hidden="true" />
            <span>Local runtimes (Ollama &amp; LM Studio)</span>
          </CardTitle>
          <p class="text-sm text-muted-foreground">
            Automatically detect local models on this machine or a LAN host. Local providers do not require an API key.
          </p>
        </div>
        <Button
          type="button"
          variant="outline"
          size="sm"
          data-discover-local
          class="min-h-10 shrink-0 pointer-coarse:min-h-11"
          :disabled="isDiscovering"
          @click="runDiscover"
        >
          {{ isDiscovering ? 'Detecting…' : 'Detect local Ollama / LM Studio' }}
        </Button>
      </CardHeader>
      <CardContent class="flex flex-col gap-3 pt-0">
        <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
          <Input
            v-model="customLocalUrl"
            type="url"
            data-discover-custom-url
            placeholder="Optional local LAN address (e.g. http://192.168.1.20:11434)"
            class="sm:max-w-md"
          />
          <span class="text-xs text-muted-foreground">Optional — defaults also check localhost and host.docker.internal.</span>
        </div>

        <p
          v-if="discoveryError"
          data-discover-error
          role="alert"
          class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-semibold text-destructive"
        >
          {{ discoveryError }}
        </p>

        <p
          v-else-if="discoveredRuntimes !== null && discoveredRuntimes.length === 0"
          data-discover-empty
          class="rounded-xl border border-border/70 bg-muted/30 px-3.5 py-2.5 text-sm text-muted-foreground"
        >
          No local Ollama or LM Studio runtime responded on default local ports. Start Ollama/LM Studio or enter its LAN address above.
        </p>

        <ul v-else-if="discoveredRuntimes && discoveredRuntimes.length > 0" data-discover-results class="flex flex-col gap-2.5">
          <li
            v-for="rt in discoveredRuntimes"
            :key="rt.baseUrl"
            :data-discovered-runtime="rt.kind"
            class="flex flex-col gap-2 rounded-xl border border-border bg-card px-3.5 py-3 sm:flex-row sm:items-center sm:justify-between"
          >
            <div class="min-w-0 flex-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-semibold text-foreground">{{ runtimeLabel(rt.kind) }}</span>
                <code class="rounded bg-muted px-1.5 py-0.5 text-xs text-muted-foreground break-all">{{ rt.baseUrl }}</code>
                <span class="text-xs text-muted-foreground tabular-nums">
                  {{ rt.models.length }} {{ rt.models.length === 1 ? 'model' : 'models' }}
                </span>
              </div>
              <div v-if="rt.models.length > 0" class="mt-1.5 flex flex-wrap gap-1.5">
                <span
                  v-for="model in rt.models.slice(0, 6)"
                  :key="model"
                  class="rounded-md border border-border bg-muted/40 px-2 py-0.5 font-mono text-xs text-foreground"
                >
                  {{ model }}
                </span>
                <span v-if="rt.models.length > 6" class="self-center text-xs text-muted-foreground">
                  +{{ rt.models.length - 6 }} more
                </span>
              </div>
            </div>
            <Button
              type="button"
              size="sm"
              data-use-local-runtime
              class="min-h-9 shrink-0 pointer-coarse:min-h-11"
              @click="applyDiscoveredRuntime(rt)"
            >
              Use this runtime
            </Button>
          </li>
        </ul>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>{{ isNew ? 'New provider' : form.name }}</CardTitle>
        <p v-if="kindLabel" data-provider-kind class="text-sm text-muted-foreground">{{ kindLabel }}</p>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="submit">
          <FieldGroup>
            <Field v-if="isNew">
              <FieldLabel for="provider-kind">Kind</FieldLabel>
              <Select :model-value="preset" :disabled="signingIn" @update:model-value="(v) => choosePreset(String(v))">
                <SelectTrigger id="provider-kind" class="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectGroup v-for="g in groups" :key="g.label">
                    <SelectLabel>{{ g.label }}</SelectLabel>
                    <SelectItem v-for="p in g.items" :key="p.id" :value="p.id" :disabled="p.id === 'chatgpt' && hasChatGpt">{{ p.label }}</SelectItem>
                  </SelectGroup>
                </SelectContent>
              </Select>
              <FieldDescription v-if="hasChatGpt">This organization already has a ChatGPT account.</FieldDescription>
            </Field>
            <Field v-if="isChatGpt">
              <FieldLabel for="provider-name">Name</FieldLabel>
              <Input id="provider-name" v-model="form.name" :disabled="!isNew || signingIn" pattern="[a-z][a-z0-9\-]{1,31}" required />
              <FieldDescription v-if="isNew">Lowercase letters, digits and dashes, starting with a letter.</FieldDescription>
              <FieldDescription v-if="nameTaken" class="text-destructive">A provider named {{ form.name.trim() }} already exists. Choose another name, or open it above.</FieldDescription>
            </Field>
            <div v-if="isChatGpt" class="flex flex-col gap-3 text-sm">
              <p v-if="account?.needsSignIn" class="font-semibold text-destructive">Signed out. Sign in again to keep using it.</p>
              <p v-else-if="account">Signed in as {{ account.email ?? 'an unknown account' }}<template v-if="plan"> · {{ plan }}</template></p>
              <div v-if="pending" class="flex flex-col gap-2 rounded-2xl border border-border px-4 py-3" role="status">
                <p>
                  Go to
                  <a :href="pending.url" target="_blank" rel="noopener noreferrer" class="font-semibold underline">{{ pending.url.replace(/^https:\/\//, '') }}</a>
                  and enter <strong class="font-mono tracking-wider">{{ pending.userCode }}</strong>
                </p>
                <div class="flex flex-wrap items-center gap-2">
                  <span class="text-muted-foreground">Waiting for approval…</span>
                  <Button type="button" variant="ghost" @click="cancelSignIn">Cancel</Button>
                </div>
              </div>
              <p v-if="expired">The code expired.</p>
              <p v-if="signInNote" role="alert" class="text-destructive">{{ signInNote }}</p>
              <div v-if="!pending" class="flex flex-wrap items-center gap-2">
                <Button type="button" size="lg" :disabled="busy || starting || (isNew && (nameTaken || !listed))" @click="signIn">
                  {{ expired ? 'Start again' : isNew ? 'Sign in with ChatGPT' : 'Sign in again' }}
                </Button>
                <Button v-if="!isNew" variant="destructive" type="button" :disabled="busy" @click="drop">Remove</Button>
              </div>
            </div>
            <div v-if="!isChatGpt" class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="provider-name">Name</FieldLabel>
                <Input id="provider-name" v-model="form.name" :disabled="!isNew" pattern="[a-z][a-z0-9\-]{1,31}" required />
                <FieldDescription v-if="isNew">Lowercase letters, digits and dashes, starting with a letter.</FieldDescription>
                <FieldDescription v-if="nameTaken" class="text-destructive">A provider named {{ form.name.trim() }} already exists. Choose another name, or open it above.</FieldDescription>
              </Field>
              <Field>
                <FieldLabel for="provider-base-url">Address</FieldLabel>
                <Input id="provider-base-url" v-model="form.baseUrl" type="url" :disabled="locked" required />
                <FieldDescription v-if="isNew && chosen.group === 'local'">
                  When running in a container, use <code>http://host.docker.internal:11434/v1</code> or the host machine's LAN address (for example <code>http://192.168.1.20:11434/v1</code>) rather than <code>localhost</code>. API key is optional for local providers.
                </FieldDescription>
              </Field>
            </div>
            <Field v-if="!isChatGpt">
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
              <FieldDescription v-if="selectedProvider?.keyUnreadable">Stored key could not be decrypted. Enter it again.</FieldDescription>
              <FieldDescription v-if="locked">Managed in server configuration.</FieldDescription>
            </Field>
            <div v-if="!isChatGpt" class="flex flex-wrap items-center gap-2">
              <Button type="submit" size="lg" :disabled="busy || locked || (isNew && (nameTaken || !listed))">{{ isNew ? 'Add provider' : 'Save provider' }}</Button>
              <Button
                type="button"
                variant="outline"
                size="lg"
                :disabled="busy || locked || isTesting || (chosen.kind !== 'anthropic' && !form.baseUrl.trim())"
                @click="runTest"
              >
                {{ isTesting ? 'Testing…' : 'Test connection' }}
              </Button>
              <Button v-if="!isNew && !locked" variant="destructive" type="button" :disabled="busy" @click="drop">Remove</Button>
            </div>
            <p
              v-if="!isChatGpt && testResult"
              data-provider-test-result
              :role="testResult.ok ? 'status' : 'alert'"
              :class="testResult.ok
                ? 'rounded-2xl border border-status-success/40 bg-status-success/10 px-4 py-3 text-sm font-semibold text-status-success'
                : 'rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive'"
            >
              {{ testResult.ok ? `Ok · ${testResult.modelCount} ${testResult.modelCount === 1 ? 'model' : 'models'}` : `Error: ${testResult.error || 'Connection test failed.'}` }}
            </p>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <ConfirmDialog
      :open="confirmingRemoveProvider !== null"
      :title="`Remove ${confirmingRemoveProvider ?? 'provider'}?`"
      description="Agents using this provider will no longer be able to send requests through it."
      confirm-label="Remove provider"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-provider"
      :busy="isRemoving"
      @update:open="(open) => { if (!open) confirmingRemoveProvider = null }"
      @confirm="confirmRemove"
    />
  </AdminPage>
</template>
