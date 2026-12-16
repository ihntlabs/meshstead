<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectLabel, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  cancelChatGptSignIn, deleteProvider, listProviderSettings, pollChatGptSignIn,
  saveProvider, startChatGptSignIn, testAdminProvider,
  type DiscoveredLocalRuntime, type ProviderSetting, type TestProviderResult,
} from '../api'
import AdminPage from '../components/AdminPage.vue'
import LocalProviderDiscoveryCard from '../components/LocalProviderDiscoveryCard.vue'
import ProviderSummaryCard from '../components/ProviderSummaryCard.vue'
import { DEFAULT_NEW_PRESET_ID, presetForProvider, providerKindLabel, providerPresets, suggestedName, type ProviderPreset } from '../providerPresets'

const queryClient = useQueryClient()
const list = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })
const providers = computed(() => list.data.value ?? [])
const listed = computed(() => list.data.value !== undefined)

const editorOpen = ref(false)
const selected = ref<string | null>(null)
const preset = ref(DEFAULT_NEW_PRESET_ID)
const form = ref({ name: '', baseUrl: '', key: '' })
const testResult = shallowRef<TestProviderResult | null>(null)
const cardTestResults = ref<Record<string, TestProviderResult>>({})
const testingProviderName = ref<string | null>(null)

const selectedProvider = computed(() => providers.value.find((p) => p.name === selected.value) ?? null)
const isNew = computed(() => selected.value === null)
const locked = computed(() => selectedProvider.value?.source === 'config')
const chosen = computed(() => providerPresets.find((p) => p.id === preset.value) ?? providerPresets[0]!)
const effectiveKind = computed(() =>
  isNew.value ? (chosen.value.kind ?? 'openai-compatible') : (selectedProvider.value?.kind ?? 'openai-compatible'),
)
const isChatGpt = computed(() => effectiveKind.value === 'chatgpt-account')
const isHostedPreset = computed(() => !isChatGpt.value && chosen.value.group === 'hosted')
const hasChatGpt = computed(() => providers.value.some((p) => p.kind === 'chatgpt-account'))
const account = computed(() => selectedProvider.value?.account ?? null)

const groups: { label: string; items: ProviderPreset[] }[] = [
  { label: 'Hosted', items: providerPresets.filter((p) => p.group === 'hosted') },
  { label: 'Self-hosted', items: providerPresets.filter((p) => p.group === 'local') },
  { label: 'Account', items: providerPresets.filter((p) => p.group === 'account') },
  { label: 'Custom', items: providerPresets.filter((p) => p.group === 'other') },
]

const nameTaken = computed(() => {
  const name = form.value.name.trim().toLowerCase()
  return isNew.value && name !== '' && providers.value.some((p) => p.name.toLowerCase() === name)
})
const kindLabel = computed(() => (selectedProvider.value ? providerKindLabel(selectedProvider.value) : null))
const plan = computed(() => (account.value?.plan ? account.value.plan.charAt(0).toUpperCase() + account.value.plan.slice(1) : null))
const keyPlaceholder = computed(() => (!selectedProvider.value?.keySet ? '' : selectedProvider.value.keyLast4 ? `•••• ${selectedProvider.value.keyLast4}` : '••••'))

function choosePreset(id: string) {
  const next = providerPresets.find((p) => p.id === id)
  if (!next || next.id === preset.value) return
  if (form.value.name === suggestedName(chosen.value)) form.value.name = suggestedName(next)
  form.value.baseUrl = next.baseUrl ?? ''
  form.value.key = ''
  testResult.value = null
  preset.value = next.id
}

function openEdit(p: ProviderSetting) {
  if (pending.value) void cancelSignIn()
  selected.value = p.name; preset.value = presetForProvider(p).id
  form.value = { name: p.name, baseUrl: p.baseUrl ?? '', key: '' }
  testResult.value = null; editorOpen.value = true
}

function openNew() {
  if (pending.value) void cancelSignIn()
  const existing = new Set(providers.value.map((p) => p.name.toLowerCase()))
  const defaultPreset = providerPresets.find((p) => p.group === 'hosted' && !existing.has(p.id)) ?? providerPresets.find((p) => p.id === DEFAULT_NEW_PRESET_ID)!
  selected.value = null; preset.value = defaultPreset.id
  form.value = { name: suggestedName(defaultPreset), baseUrl: defaultPreset.baseUrl ?? '', key: '' }
  testResult.value = null; editorOpen.value = true
}

function closeEditor() {
  if (pending.value) void cancelSignIn()
  editorOpen.value = false; selected.value = null; testResult.value = null
}

const initialized = ref(false)
watch(() => list.data.value, (settings) => {
  if (initialized.value || !settings) return
  initialized.value = true
  if (settings.length === 0) openNew()
}, { immediate: true })

const pending = ref<{ name: string; id: string; userCode: string; url: string } | null>(null)
const signInNote = ref<string | null>(null)
const expired = ref(false)
const starting = ref(false)
let timer: ReturnType<typeof setInterval> | null = null
const signingIn = computed(() => starting.value || pending.value !== null)

function stopPolling() {
  if (timer !== null) clearInterval(timer)
  timer = null
}
onBeforeUnmount(stopPolling)

async function signIn() {
  if (isNew.value && (nameTaken.value || !listed.value)) return
  const name = form.value.name.trim()
  signInNote.value = null; expired.value = false; starting.value = true
  try {
    const started = await startChatGptSignIn(name, isNew.value)
    pending.value = { name, id: started.signInId, userCode: started.userCode, url: started.verificationUrl }
    stopPolling(); timer = setInterval(check, 5000)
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
    if (pending.value !== p || answer.state === 'waiting') return
    stopPolling(); pending.value = null
    if (answer.state === 'expired') expired.value = true
    else if (answer.state === 'refused') signInNote.value = answer.title ?? 'The sign-in was refused.'
    else {
      await queryClient.refetchQueries({ queryKey: keys.providers.root() })
      const saved = providers.value.find((x) => x.name === p.name)
      if (saved) openEdit(saved)
    }
  } catch (e) {
    if (pending.value !== p) return
    stopPolling(); pending.value = null
    signInNote.value = e instanceof ApiError ? e.message : 'The sign-in stopped.'
  }
}

async function cancelSignIn() {
  const p = pending.value
  stopPolling(); pending.value = null
  if (p) await cancelChatGptSignIn(p.name, p.id).catch(() => undefined)
}

const testMutation = useMutation({
  mutationFn: () => testAdminProvider({
    name: !isNew.value && selectedProvider.value?.keySet ? form.value.name.trim() : null,
    kind: effectiveKind.value,
    baseUrl: form.value.baseUrl.trim() || null,
    apiKey: form.value.key || null,
  }),
  onMutate: () => { testResult.value = null },
  onSuccess: (res) => { testResult.value = res },
  onError: (e) => { testResult.value = { ok: false, modelCount: 0, error: e instanceof ApiError ? e.message : 'Connection test failed.' } },
})

async function testSavedProvider(p: ProviderSetting) {
  testingProviderName.value = p.name
  try {
    const res = await testAdminProvider({ name: p.keySet ? p.name : null, kind: p.kind, baseUrl: p.baseUrl, apiKey: null })
    cardTestResults.value = { ...cardTestResults.value, [p.name]: res }
  } catch (e) {
    cardTestResults.value = { ...cardTestResults.value, [p.name]: { ok: false, modelCount: 0, error: e instanceof ApiError ? e.message : 'Connection test failed.' } }
  } finally {
    testingProviderName.value = null
  }
}

const save = useMutation({
  mutationFn: (input: { name: string; kind: string; baseUrl: string | null; key: string; create: boolean }) =>
    saveProvider(input.name, { kind: input.kind, baseUrl: input.baseUrl, apiKey: input.key || null, ...(input.create ? { create: true } : {}) }),
  onMutate: () => { testResult.value = null },
  onSuccess: async (_result, input) => {
    toast.success(`${input.name} saved.`)
    await queryClient.refetchQueries({ queryKey: keys.providers.root() })
    form.value.key = ''
    closeEditor()
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The provider was not saved.'),
})

const confirmingRemoveProvider = shallowRef<string | null>(null)
const remove = useMutation({
  mutationFn: (name: string) => deleteProvider(name),
  onSuccess: async (_res, removedName) => {
    confirmingRemoveProvider.value = null
    if (selected.value === removedName) closeEditor()
    await queryClient.refetchQueries({ queryKey: keys.providers.root() })
    if (providers.value.length === 0) openNew()
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The provider was not removed.'),
})

const busy = computed(() => save.isPending.value || remove.isPending.value)
const isTesting = computed(() => testMutation.isPending.value)
const isRemoving = computed(() => remove.isPending.value)
const error = computed(() => {
  if (save.error.value) return save.error.value instanceof ApiError ? save.error.value.message : 'Could not save provider.'
  if (remove.error.value) return remove.error.value instanceof ApiError ? remove.error.value.message : 'Could not remove provider.'
  return list.error.value ? (list.error.value instanceof ApiError ? list.error.value.message : 'Could not load providers.') : null
})

function submit() {
  if (isChatGpt.value) { if (!pending.value) void signIn(); return }
  if (isNew.value && (nameTaken.value || !listed.value)) return
  save.mutate({ name: form.value.name.trim(), kind: effectiveKind.value, baseUrl: form.value.baseUrl.trim() || null, key: form.value.key, create: isNew.value })
}

function uniqueProviderSlug(base: string) {
  const existing = new Set(providers.value.map((p) => p.name.toLowerCase()))
  if (!existing.has(base.toLowerCase())) return base
  for (let i = 2; i <= 99; i++) {
    const candidate = `${base}-${i}`
    if (!existing.has(candidate.toLowerCase())) return candidate
  }
  return base
}

function applyDiscoveredRuntime(runtime: DiscoveredLocalRuntime) {
  if (pending.value) void cancelSignIn()
  selected.value = null; preset.value = runtime.kind === 'ollama' || runtime.kind === 'lmstudio' ? runtime.kind : 'other'
  form.value = { name: uniqueProviderSlug(runtime.suggestedSlug), baseUrl: runtime.baseUrl, key: '' }
  testResult.value = null; editorOpen.value = true
}
</script>

<template>
  <AdminPage title="Providers" description="Model providers for your agents. Keys are stored encrypted and never shown again.">
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div class="flex flex-wrap items-center justify-between gap-2">
      <h2 v-if="providers.length > 0" class="font-serif text-lg font-semibold tracking-[-0.01em]">Configured providers</h2>
      <span v-else />
      <Button type="button" data-add-provider class="min-h-10 pointer-coarse:min-h-11" :disabled="signingIn" @click="openNew">
        <Plus data-icon="inline-start" />
        Add provider
      </Button>
    </div>

    <div v-if="list.isPending.value" class="flex flex-col gap-3" aria-busy="true">
      <Skeleton v-for="n in 2" :key="n" class="h-20 w-full rounded-xl" />
    </div>

    <div v-else-if="providers.length > 0" data-provider-list class="flex flex-col gap-3">
      <ProviderSummaryCard
        v-for="p in providers"
        :key="p.name"
        :provider="p"
        :editing="editorOpen && selected === p.name"
        :busy="busy"
        :signing-in="signingIn"
        :testing="testingProviderName === p.name"
        :test-result="cardTestResults[p.name]"
        @test="testSavedProvider"
        @edit="openEdit"
        @remove="confirmingRemoveProvider = $event"
      />
    </div>

    <Card v-if="editorOpen" data-provider-editor>
      <CardHeader class="flex flex-row items-start justify-between gap-2">
        <div>
          <CardTitle>{{ isNew ? 'Add provider' : form.name }}</CardTitle>
          <p v-if="kindLabel" data-provider-kind class="text-sm text-muted-foreground">{{ kindLabel }}</p>
        </div>
        <Button v-if="providers.length > 0" type="button" variant="ghost" size="sm" class="pointer-coarse:min-h-11" :disabled="signingIn" @click="closeEditor">Close</Button>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="submit">
          <FieldGroup>
            <Field v-if="isNew">
              <FieldLabel for="provider-kind">Provider</FieldLabel>
              <Select :model-value="preset" :disabled="signingIn" @update:model-value="(v) => choosePreset(String(v))">
                <SelectTrigger id="provider-kind" class="w-full"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectGroup v-for="g in groups" :key="g.label">
                    <SelectLabel>{{ g.label }}</SelectLabel>
                    <SelectItem v-for="p in g.items" :key="p.id" :value="p.id" :disabled="p.id === 'chatgpt' && hasChatGpt">{{ p.label }}</SelectItem>
                  </SelectGroup>
                </SelectContent>
              </Select>
              <FieldDescription v-if="hasChatGpt">This organization already has a ChatGPT account.</FieldDescription>
            </Field>

            <template v-if="isChatGpt">
              <Field>
                <FieldLabel for="provider-name">Name</FieldLabel>
                <Input id="provider-name" v-model="form.name" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="!isNew || signingIn" pattern="[a-z][a-z0-9\-]{1,31}" required />
                <FieldDescription v-if="isNew">Lowercase letters, digits and dashes, starting with a letter.</FieldDescription>
                <FieldDescription v-if="nameTaken" class="text-destructive">A provider named {{ form.name.trim() }} already exists. Choose another name, or edit it above.</FieldDescription>
              </Field>
              <div class="flex flex-col gap-3 text-sm">
                <p v-if="account?.needsSignIn" class="font-semibold text-destructive">Signed out. Sign in again to keep using it.</p>
                <p v-else-if="account">Signed in as {{ account.email ?? 'an unknown account' }}<template v-if="plan"> · {{ plan }}</template></p>
                <div v-if="pending" class="flex flex-col gap-2 rounded-2xl border border-border px-4 py-3" role="status">
                  <p>Go to <a :href="pending.url" target="_blank" rel="noopener noreferrer" class="font-semibold underline">{{ pending.url.replace(/^https:\/\//, '') }}</a> and enter <strong class="font-mono tracking-wider">{{ pending.userCode }}</strong></p>
                  <div class="flex flex-wrap items-center gap-2">
                    <span class="text-muted-foreground">Waiting for approval…</span>
                    <Button type="button" variant="ghost" @click="cancelSignIn">Cancel</Button>
                  </div>
                </div>
                <p v-if="expired">The code expired.</p>
                <p v-if="signInNote" role="alert" class="text-destructive">{{ signInNote }}</p>
                <div v-if="!pending" class="flex flex-wrap items-center gap-2">
                  <Button type="button" size="lg" :disabled="busy || starting || (isNew && (nameTaken || !listed))" @click="signIn">{{ expired ? 'Start again' : isNew ? 'Sign in with ChatGPT' : 'Sign in again' }}</Button>
                  <Button v-if="!isNew" variant="outline" class="text-destructive hover:bg-destructive/10" type="button" :disabled="busy" @click="confirmingRemoveProvider = form.name">Remove</Button>
                </div>
              </div>
            </template>

            <template v-else>
              <Field>
                <FieldLabel for="provider-key">API key</FieldLabel>
                <SecretInput id="provider-key" v-model="form.key" autocomplete="off" :disabled="locked" :placeholder="keyPlaceholder" />
                <FieldDescription v-if="selectedProvider?.keySet">Leave empty to keep the current key.</FieldDescription>
                <FieldDescription v-else-if="!locked && (chosen.group === 'local' || chosen.group === 'other')">Optional for unauthenticated local or LAN runtimes; enter a key if your server requires one.</FieldDescription>
                <FieldDescription v-if="selectedProvider?.keyUnreadable">Stored key could not be decrypted. Enter it again.</FieldDescription>
                <FieldDescription v-if="locked">Managed in server configuration.</FieldDescription>
              </Field>

              <p v-if="nameTaken && isHostedPreset" class="text-sm text-destructive">A provider named {{ form.name.trim() }} already exists. Open Advanced below to choose another slug, or edit it above.</p>

              <details v-if="isHostedPreset" data-provider-advanced :open="nameTaken ? true : undefined" class="rounded-xl border border-border/80 bg-muted/20 px-4 py-3">
                <summary class="cursor-pointer select-none text-sm font-medium text-foreground">Advanced</summary>
                <div class="mt-3 grid gap-4 sm:grid-cols-2">
                  <Field>
                    <FieldLabel for="provider-name">Slug</FieldLabel>
                    <Input id="provider-name" v-model="form.name" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="!isNew" pattern="[a-z][a-z0-9\-]{1,31}" required />
                    <FieldDescription v-if="isNew">Lowercase letters, digits and dashes, starting with a letter.</FieldDescription>
                  </Field>
                  <Field>
                    <FieldLabel for="provider-base-url">Base URL</FieldLabel>
                    <Input id="provider-base-url" v-model="form.baseUrl" type="url" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="locked" required />
                  </Field>
                </div>
              </details>

              <div v-else class="grid gap-4 sm:grid-cols-2">
                <Field>
                  <FieldLabel for="provider-name">Name</FieldLabel>
                  <Input id="provider-name" v-model="form.name" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="!isNew" pattern="[a-z][a-z0-9\-]{1,31}" required />
                  <FieldDescription v-if="isNew">Lowercase letters, digits and dashes, starting with a letter.</FieldDescription>
                  <FieldDescription v-if="nameTaken" class="text-destructive">A provider named {{ form.name.trim() }} already exists. Choose another name, or edit it above.</FieldDescription>
                </Field>
                <Field>
                  <FieldLabel for="provider-base-url">Base URL</FieldLabel>
                  <Input id="provider-base-url" v-model="form.baseUrl" type="url" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="locked" required />
                  <FieldDescription v-if="isNew && chosen.group === 'local'">
                    When running in a container, use <code>{{ chosen.baseUrl?.replace('localhost', 'host.docker.internal') ?? 'http://host.docker.internal:11434/v1' }}</code> or the host machine's LAN address rather than <code>localhost</code>.
                  </FieldDescription>
                </Field>
              </div>

              <div class="flex flex-wrap items-center gap-2">
                <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy || locked || (isNew && (nameTaken || !listed))">{{ isNew ? 'Add provider' : 'Save provider' }}</Button>
                <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="busy || locked || isTesting || (effectiveKind !== 'anthropic' && effectiveKind !== 'gemini' && !form.baseUrl.trim())" @click="testMutation.mutate()">{{ isTesting ? 'Testing…' : 'Test connection' }}</Button>
                <Button v-if="!isNew && !locked" variant="outline" class="pointer-coarse:min-h-11 text-destructive hover:bg-destructive/10" type="button" :disabled="busy" @click="confirmingRemoveProvider = form.name">Remove</Button>
              </div>

              <p
                v-if="testResult"
                data-provider-test-result
                :role="testResult.ok ? 'status' : 'alert'"
                :class="testResult.ok ? 'rounded-2xl border border-status-success/40 bg-status-success/10 px-4 py-3 text-sm font-semibold text-status-success' : 'rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive'"
              >
                {{ testResult.ok ? `Ok · ${testResult.modelCount} ${testResult.modelCount === 1 ? 'model' : 'models'}` : `Error: ${testResult.error || 'Connection test failed.'}` }}
              </p>
            </template>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <LocalProviderDiscoveryCard :collapsed-by-default="providers.length > 0" @select="applyDiscoveredRuntime" />

    <ConfirmDialog
      :open="confirmingRemoveProvider !== null"
      :title="`Remove ${confirmingRemoveProvider ?? 'provider'}?`"
      description="Agents using this provider will no longer be able to send requests through it."
      confirm-label="Remove provider" confirming-label="Removing…" confirm-test-id="confirm-remove-provider" :busy="isRemoving"
      @update:open="(open) => { if (!open) confirmingRemoveProvider = null }"
      @confirm="confirmingRemoveProvider && remove.mutate(confirmingRemoveProvider)"
    />
  </AdminPage>
</template>
