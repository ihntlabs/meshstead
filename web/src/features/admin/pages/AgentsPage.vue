<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { onBeforeRouteLeave } from 'vue-router'
import { toast } from 'vue-sonner'
import type { AgentSummary } from '@/features/chat/types'
import { useChat } from '@/features/chat/store'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import { createAgent, deleteAgent, getSandbox, listAgents, listProviderModels, listProviders, listTools, type AgentInput, type ProviderModels, type SandboxView, updateAgent } from '../api'
import AdminPage from '../components/AdminPage.vue'
import AgentGroupsPicker from '../components/AgentGroupsPicker.vue'
import AgentKnowledgePicker from '../components/AgentKnowledgePicker.vue'
import PlatformPromptPanel from '../components/PlatformPromptPanel.vue'
import SoulTemplatePicker from '../components/SoulTemplatePicker.vue'
import ToolGroups from '../components/ToolGroups.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale lists stay and the error line above them says why.
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const providerNamesQuery = useQuery({ queryKey: keys.providers.names(), queryFn: listProviders })
const toolsQuery = useQuery({ queryKey: keys.tools.all(), queryFn: listTools })
const agents = computed(() => agentsQuery.data.value ?? [])
const providers = computed(() => providerNamesQuery.data.value ?? [])
const installed = computed(() => toolsQuery.data.value ?? [])
/** What an admin decides: a tool every agent may use, or one only a job's check hands out, is not shown (an agent that has it stored keeps it). */
const tools = computed(() => installed.value.filter((t) => !t.automatic))
/** Names the agent holds that no tool has any more: the server refuses a save that still lists one. */
const uninstalled = computed(() => (toolsQuery.data.value ? form.value.tools.filter((name) => !installed.value.some((t) => t.name === name)) : []))
/** The lists have arrived. Until then their places hold skeletons; the form itself is usable throughout. */
const loading = computed(() => agentsQuery.isPending.value || providerNamesQuery.isPending.value || toolsQuery.isPending.value)
const editing = ref<string | null>(null) // agent id, or null for a new agent
const blank = () => ({ id: '', displayName: '', role: '', ttsVoice: '', provider: '', model: '', soul: '', tools: [] as string[], fallbacks: [] as { provider: string; model: string }[], groupIds: [] as string[], knowledgeCollectionIds: [] as string[], contextWindow: '', commandSeconds: '', containers: false, skillReview: true, learns: true, memoryScope: 'Conversation' as 'Conversation' | 'Shared', excludePrivateChatsFromSharedMemory: false })
type Draft = ReturnType<typeof blank>
const form = ref<Draft>(blank())
// The form as the server last gave it, or as it was last saved: what is unsaved is what differs from it. `containers` and `skillReview` are
// sent only when they differ, because an agent has no version to check, so a save that did not touch a box must not overwrite another
// admin's change to it. Only opening an agent, a save that succeeded and Discard set it: a refetch of the list changes nothing here.
const baseline = ref<Draft>(blank())
// A number field gives a number once it is edited and text until then: the same value either way.
// The backups are copied row by row: the form's rows are never the baseline's.
const copy = (d: Draft): Draft => ({ ...d, tools: [...d.tools].sort(), fallbacks: d.fallbacks.map((f) => ({ provider: f.provider, model: f.model })), groupIds: [...d.groupIds].sort(), knowledgeCollectionIds: [...d.knowledgeCollectionIds].sort(), contextWindow: String(d.contextWindow ?? ''), commandSeconds: String(d.commandSeconds ?? '') })
const dirty = computed(() => JSON.stringify(copy(form.value)) !== JSON.stringify(copy(baseline.value)))
const loadedContainers = computed(() => baseline.value.containers)
const chat = useChat()
const session = useSession()

const isNew = computed(() => editing.value === null)

// What the chosen provider says it offers. Null models: type the id (echo, or the provider couldn't be asked).
const offered = ref<ProviderModels>({ models: null })
watch(
  () => form.value.provider,
  async (provider) => {
    offered.value = { models: null }
    if (!provider) return
    try {
      const result = await listProviderModels(provider)
      if (form.value.provider === provider) offered.value = result
    } catch {
      if (form.value.provider === provider) offered.value = { models: null, error: `Couldn't ask ${provider} for its models.` }
    }
  },
)
// A person choosing another provider: a model is a provider's own, so the old one goes, and choosing the saved provider again brings
// back the saved model. Opening an agent and the first load's default provider don't pass through here, so they keep the model.
function chooseProvider(provider: string) {
  if (provider === form.value.provider) return // choosing the same one again keeps the model typed for it
  form.value.provider = provider
  form.value.model = provider === baseline.value.provider ? baseline.value.model : ''
}
const notOffered = computed(() => {
  const models = offered.value.models
  return models && form.value.model && !models.includes(form.value.model) ? form.value.model : null
})

// An agent has at most this many backups (the server's AgentDefinition.MaxFallbacks).
const maxBackups = 2
const backupModelMissing = computed(() => form.value.fallbacks.some((f) => !f.model.trim()))
function addBackup() {
  if (form.value.fallbacks.length >= maxBackups) return
  form.value.fallbacks.push({ provider: providers.value[0] ?? '', model: '' })
}

// Non-empty and not a whole number of 30 to 600: an empty field sends null, which means the default 180.
const commandSecondsInvalid = computed(() => {
  const v = form.value.commandSeconds
  return v !== '' && (!/^\d+$/.test(v) || Number(v) < 30 || Number(v) > 600)
})

const pristine = () => {
  const { tools, fallbacks, groupIds, knowledgeCollectionIds, containers, skillReview, learns, memoryScope, excludePrivateChatsFromSharedMemory, ...text } = form.value
  return tools.length === 0 && fallbacks.length === 0 && groupIds.length === 0 && knowledgeCollectionIds.length === 0 && !containers && skillReview && learns && memoryScope === 'Conversation' && !excludePrivateChatsFromSharedMemory && Object.values(text).every((v) => v === '')
}

// Saving changes what the list and the chat's directory of agents show, so both are refetched.
const saveAgent = useMutation({
  mutationFn: ({ id, input, create }: { id: string; input: AgentInput; create: boolean; draft: Draft }) => (create ? createAgent(id.trim(), input) : updateAgent(id, input)),
  onSuccess: (_result, { id, input, draft }) => {
    // What was sent is what is saved; what was typed since stays unsaved. (Another agent can't be opened while a save is on its way.)
    baseline.value = draft
    editing.value = id
    void queryClient.invalidateQueries({ queryKey: keys.agents.root() })
    void chat.loadDirectory()
    toast.success(`${input.displayName} saved.`)
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The agent was not saved.'),
})
const busy = computed(() => saveAgent.isPending.value || archiveAgent.isPending.value)

const confirmArchive = ref(false)
const archiveAgent = useMutation({
  mutationFn: (id: string) => deleteAgent(id),
  onSuccess: (_res, id) => {
    confirmArchive.value = false
    const remaining = agents.value.filter((a) => a.id !== id)
    if (remaining[0]) open(remaining[0])
    else openNew()
    void queryClient.invalidateQueries({ queryKey: keys.agents.root() })
    void chat.loadDirectory()
    toast.success('Agent archived.')
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The agent could not be archived.'),
})

// When the lists first arrive, pick the first agent to show (or a new form) — but only if the form is still
// empty, so someone who started typing before they did is never reset.
const initialized = ref(false)
watch(
  [() => agentsQuery.data.value, () => providerNamesQuery.data.value],
  ([agentList, providerList]) => {
    if (initialized.value || !agentList || !providerList) return
    initialized.value = true
    if (!pristine()) {
      // The default provider is the form's own, not something the person changed.
      baseline.value.provider ||= providerList[0] ?? ''
      form.value.provider ||= providerList[0] ?? ''
      return
    }
    if (agentList[0]) open(agentList[0])
    else openNew()
  },
  { immediate: true },
)

function show(id: string | null, draft: Draft) {
  editing.value = id
  baseline.value = copy(draft)
  form.value = copy(draft)
  saveAgent.reset()
}
function openNew() {
  show(null, { ...blank(), provider: providerNamesQuery.data.value?.[0] ?? '' })
}
function open(agent: AgentSummary) {
  show(agent.id, {
    id: agent.id,
    displayName: agent.displayName,
    role: agent.role ?? '',
    ttsVoice: agent.ttsVoice ?? '',
    provider: agent.provider ?? '',
    model: agent.model ?? '',
    soul: agent.soul ?? '',
    tools: [...(agent.tools ?? [])],
    fallbacks: (agent.fallbacks ?? []).map((f) => ({ provider: f.provider, model: f.model })),
    groupIds: [...(agent.groupIds ?? [])],
    knowledgeCollectionIds: [...(agent.knowledgeCollectionIds ?? [])],
    contextWindow: agent.contextWindow == null ? '' : String(agent.contextWindow),
    commandSeconds: agent.commandSeconds == null ? '' : String(agent.commandSeconds),
    containers: agent.containers === true,
    skillReview: agent.skillReview !== false,
    learns: agent.learns !== false,
    memoryScope: agent.memoryScope ?? 'Conversation',
    excludePrivateChatsFromSharedMemory: agent.excludePrivateChatsFromSharedMemory === true,
  })
}

// Leaving a form with unsaved changes asks first: another agent, a new one, another page (the browser itself asks for a closed tab).
const asking = ref<((leave: boolean) => void) | null>(null)
async function mayLeave(): Promise<boolean> {
  // Signed out: there is nothing to save with, and the page must go.
  if (!session.me) return true
  // A save on its way is let finish: only then is it known what is unsaved.
  if (busy.value) await new Promise<void>((done) => { const stop = watch(busy, (now) => { if (!now) { stop(); done() } }) })
  if (!dirty.value) return true
  answer(false) // a later way out takes over the question of an earlier one
  return new Promise((resolve) => (asking.value = resolve))
}
function answer(leave: boolean) {
  asking.value?.(leave)
  asking.value = null
}
async function edit(agent: AgentSummary) {
  if (agent.id !== editing.value && (await mayLeave())) open(agent)
}
async function startNew() {
  if (!isNew.value && (await mayLeave())) openNew()
}
function discard() {
  form.value = copy(baseline.value)
  saveAgent.reset()
}
onBeforeRouteLeave(() => mayLeave())
function beforeUnload(e: BeforeUnloadEvent) {
  if (dirty.value || busy.value) e.preventDefault()
}
onMounted(() => window.addEventListener('beforeunload', beforeUnload))
onBeforeUnmount(() => {
  window.removeEventListener('beforeunload', beforeUnload)
  answer(true)
})

// Why the sandbox can't take containers now, in the order the server checks (UpdateAgentEndpoint): can't be reached (or none set up, or its
// status can't be read), then too old to honour the flag, then a runtime image without the containers label. Null once it can, and while
// the status is still loading (the box waits, with no sentence).
const SANDBOX_UNREACHABLE = "The sandbox can't be reached, so containers can't be turned on."
const SANDBOX_TOO_OLD = 'Update the sandbox to turn on containers.'
const IMAGE_WITHOUT_CONTAINERS = "The sandbox's runtime image is from before containers; rebuild it (see the README) to turn them on."
const sandboxQuery = useQuery({ queryKey: keys.sandbox.status(), queryFn: getSandbox })
const containersRefusal = (view: SandboxView | undefined, failed: boolean): string | null => {
  if (failed || (view && (!view.configured || !view.reachable))) return SANDBOX_UNREACHABLE
  if (!view) return null
  if (!view.machine || !view.machine.containersSupported) return SANDBOX_TOO_OLD
  return view.machine.imageHasContainers ? null : IMAGE_WITHOUT_CONTAINERS
}
const refusal = computed(() => containersRefusal(sandboxQuery.data.value, sandboxQuery.isError.value))
// Under microVMs whose guest runs compose, every machine with sudo runs containers whatever the flag: the box shows ticked and locked, and a
// save leaves the stored flag alone (it still matters if the sandbox goes back to the container backend), so a stale page cannot untick it.
const ALWAYS_ON = 'Always on where commands have sudo: this sandbox runs each machine as a microVM.'
const alwaysOn = computed(() => {
  const view = sandboxQuery.data.value
  return view?.isolation === 'microvm' && view.machine?.guestCompose === true
})
// Only turning containers ON needs the sandbox (the server never asks it for an untick), so an agent that has them on keeps an enabled box
// whatever the sandbox says, and one that has them off is locked while the sandbox can't take them (or hasn't answered yet).
// A box that is ticked is never locked, so a status that turns bad after the tick (a refetch on focus) cannot trap an unsaved tick: unticking
// goes back to the loaded value, which needs nothing from the sandbox.
const containersLocked = computed(() => !loadedContainers.value && !form.value.containers && (sandboxQuery.isPending.value || refusal.value !== null))
// The sentence shows whenever turning containers on would be refused, so a ticked box also says why its save will be.
const showRefusal = computed(() => !loadedContainers.value && refusal.value !== null)

// The soul picker's suggested tools: add the given names that can be chosen to the form, keeping it sorted and free of duplicates.
function addSuggestedTools(names: string[]) {
  form.value.tools = [...new Set([...form.value.tools, ...names.filter((n) => tools.value.some((t) => t.name === n))])].sort()
}

// Every installed tool is on, including those that ask first (each use of those still waits for a person).
const allToolsOn = computed(() => tools.value.length > 0 && tools.value.every((t) => form.value.tools.includes(t.name)))
const allToolsButtons = ref<HTMLElement | null>(null)
// A button that has just disabled itself would drop the keyboard focus to the page, so the focus moves to the other one.
async function focusAllToolsButton(selector: string) {
  await nextTick()
  allToolsButtons.value?.querySelector<HTMLButtonElement>(selector)?.focus()
}
function turnOnAllTools() {
  addSuggestedTools(tools.value.map((t) => t.name))
  void focusAllToolsButton('[data-tools-off-all]')
}
// Only what is shown: a tool that is not for an admin to tick is kept, and one no longer installed has a Remove of its own.
function turnOffAllTools() {
  form.value.tools = form.value.tools.filter((name) => !tools.value.some((t) => t.name === name))
  void focusAllToolsButton('[data-tools-on-all]')
}

// The soul picker suggests its summary as the role; a role already written is never replaced.
function suggestRole(summary: string) {
  if (form.value.role.trim() === '') form.value.role = summary
}


const saveError = computed(() => {
  const e = saveAgent.error.value
  return e ? (e instanceof ApiError ? e.message : 'The agent was not saved.') : null
})
// What could not be loaded; a save that failed says so beside its button.
const error = computed(() => {
  const failed = [agentsQuery, providerNamesQuery, toolsQuery].find((q) => q.error.value)
  return failed ? (failed.error.value instanceof ApiError ? failed.error.value.message : 'It could not be loaded.') : null
})

function save() {
  // The disabled button stops a click; this stops an Enter-key submit too.
  if (commandSecondsInvalid.value || busy.value || !form.value.provider || !form.value.model.trim() || backupModelMissing.value) return
  const draft = copy(form.value)
  const { id, ...rest } = draft
  const input: AgentInput = { displayName: rest.displayName, role: rest.role, ttsVoice: rest.ttsVoice.trim(), soul: rest.soul, provider: rest.provider, model: rest.model, tools: rest.tools, fallbacks: rest.fallbacks.map((f) => ({ provider: f.provider, model: f.model.trim() })), groupIds: rest.groupIds, knowledgeCollectionIds: rest.knowledgeCollectionIds, contextWindow: rest.contextWindow === '' ? null : Number(rest.contextWindow), commandSeconds: rest.commandSeconds === '' ? null : Number(rest.commandSeconds), memoryScope: rest.memoryScope, excludePrivateChatsFromSharedMemory: rest.memoryScope === 'Shared' ? rest.excludePrivateChatsFromSharedMemory : false }
  // Only a changed box is sent, and never for a new agent (it has none yet: the box is off until the agent exists).
  if (!isNew.value && !alwaysOn.value && rest.containers !== baseline.value.containers) input.containers = rest.containers
  if (!isNew.value && rest.skillReview !== baseline.value.skillReview) input.skillReview = rest.skillReview
  if (!isNew.value && rest.learns !== baseline.value.learns) input.learns = rest.learns
  saveAgent.mutate({ id, input, create: isNew.value, draft: { ...draft, id: draft.id.trim() } })
}
</script>

<template>
  <AdminPage title="Agents" :description="`Who your ${nouns.org} talks with: their name, their model, and their persona.`">
    <!-- Outside the chain below, so a message can never hide the list or the form next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div class="flex flex-wrap gap-2">
      <template v-if="loading">
        <Skeleton v-for="n in 2" :key="n" class="h-11 w-28 rounded-xl" />
      </template>
      <Button
        v-for="agent in agents"
        :key="agent.id"
        :variant="editing === agent.id ? 'secondary' : 'ghost'"
        :class="cn('h-11 gap-2 pl-1.5', editing === agent.id && 'border-border shadow-soft')"
        :aria-pressed="editing === agent.id"
        :disabled="busy"
        @click="edit(agent)"
      >
        <SpeakerAvatar :name="agent.displayName" agent size="sm" />
        {{ agent.displayName }}
      </Button>
      <Button :variant="isNew ? 'secondary' : 'ghost'" class="h-11" :aria-pressed="isNew" :disabled="busy" @click="startNew">
        <Plus data-icon="inline-start" />
        New agent
      </Button>
    </div>

    <Card>
      <CardHeader>
        <CardTitle>{{ isNew ? 'New agent' : form.displayName }}</CardTitle>
      </CardHeader>
      <CardContent>
        <form id="agent-form" @submit.prevent="save">
          <FieldGroup>
            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="agent-name">Name</FieldLabel>
                <Input id="agent-name" v-model="form.displayName" maxlength="100" required />
              </Field>
              <Field>
                <FieldLabel for="agent-id">Id</FieldLabel>
                <Input id="agent-id" v-model="form.id" :disabled="!isNew || busy" pattern="[a-z][a-z0-9\-]{1,31}" required />
                <FieldDescription>Lowercase letters, digits and dashes. It can't change later.</FieldDescription>
              </Field>
              <Field class="sm:col-span-2">
                <FieldLabel for="agent-role">Role (one line)</FieldLabel>
                <Input id="agent-role" v-model="form.role" maxlength="160" />
                <FieldDescription>What this agent is for. Other agents in a shared room are told it, and people there may hear it from them. Leave empty if it has no set role.</FieldDescription>
              </Field>
              <Field class="sm:col-span-2">
                <FieldLabel for="agent-tts-voice">Voice override (optional)</FieldLabel>
                <Input id="agent-tts-voice" v-model="form.ttsVoice" maxlength="128" placeholder="en-US-AndrewNeural" />
                <FieldDescription>Optional TTS voice ID for this agent (for example <code class="font-mono">en-US-AndrewNeural</code> or an ElevenLabs voice ID). Leave empty to use the organization default.</FieldDescription>
              </Field>
              <Field>
                <FieldLabel for="agent-provider">Provider</FieldLabel>
                <Select :model-value="form.provider" @update:model-value="(v) => chooseProvider(String(v))">
                  <SelectTrigger id="agent-provider" class="w-full"><SelectValue placeholder="Choose a provider" /></SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem v-for="p in providers" :key="p" :value="p">{{ p }}</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
                <FieldDescription v-if="!providers.length">No providers are configured on the server yet.</FieldDescription>
              </Field>
              <Field :data-invalid="notOffered ? true : undefined">
                <FieldLabel for="agent-model">Model</FieldLabel>
                <template v-if="offered.models">
                  <Select v-model="form.model">
                    <SelectTrigger id="agent-model" class="w-full" :aria-invalid="notOffered ? true : undefined">
                      <SelectValue placeholder="Choose a model" />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem v-for="m in offered.models" :key="m" :value="m">{{ m }}</SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                  <FieldDescription v-if="notOffered">{{ form.provider }} doesn't offer {{ notOffered }}. Choose one of its models.</FieldDescription>
                </template>
                <template v-else>
                  <Input id="agent-model" v-model="form.model" required />
                  <FieldDescription v-if="offered.error">{{ offered.error }} Type the model id exactly as the provider names it.</FieldDescription>
                </template>
              </Field>
              <Field>
                <FieldLabel for="agent-context-window">Context window (tokens)</FieldLabel>
                <Input id="agent-context-window" v-model="form.contextWindow" type="number" min="1000" />
                <FieldDescription>Leave it empty to use what the provider reports for this model (32,000 if it reports nothing).</FieldDescription>
              </Field>
              <Field :data-invalid="commandSecondsInvalid ? true : undefined">
                <FieldLabel for="agent-command-seconds">Command time (seconds)</FieldLabel>
                <Input id="agent-command-seconds" data-command-seconds v-model="form.commandSeconds" type="number" min="30" max="600" placeholder="180" :aria-invalid="commandSecondsInvalid ? true : undefined" />
                <FieldError v-if="commandSecondsInvalid">Between 30 and 600.</FieldError>
                <FieldDescription v-else>How long one command may run. Leave empty for 180.</FieldDescription>
              </Field>
            </div>
            <FieldSet data-backups>
              <FieldLegend variant="label">Backups</FieldLegend>
              <FieldDescription>If this model fails, the agent answers with these, in order. Each one is sent the conversation.</FieldDescription>
              <div v-for="(backup, i) in form.fallbacks" :key="i" data-backup class="grid gap-2 sm:grid-cols-[1fr_1fr_auto] sm:items-center">
                <Select v-model="backup.provider">
                  <SelectTrigger :id="`agent-backup-provider-${i}`" class="w-full" :aria-label="`Backup ${i + 1} provider`"><SelectValue placeholder="Choose a provider" /></SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem v-for="p in providers" :key="p" :value="p">{{ p }}</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
                <Input :id="`agent-backup-model-${i}`" v-model="backup.model" :aria-label="`Backup ${i + 1} model`" placeholder="Model" required />
                <Button type="button" size="sm" variant="outline" :aria-label="`Remove backup ${i + 1}`" @click="form.fallbacks.splice(i, 1)">Remove backup</Button>
              </div>
              <div v-if="form.fallbacks.length < maxBackups">
                <Button type="button" size="sm" variant="outline" data-add-backup @click="addBackup"><Plus data-icon="inline-start" />Add a backup</Button>
              </div>
            </FieldSet>
            <FieldSet>
              <FieldLegend variant="label">Tools</FieldLegend>
              <FieldDescription>What this agent may use. A tool marked “asks first” waits for a person to approve each use, even when it is turned on.</FieldDescription>
              <div ref="allToolsButtons" class="flex flex-wrap gap-2" role="group" aria-label="All tools">
                <Button type="button" size="sm" variant="outline" data-tools-on-all :disabled="loading || !tools.length || allToolsOn" @click="turnOnAllTools">Turn on all</Button>
                <Button type="button" size="sm" variant="outline" data-tools-off-all :disabled="loading || !tools.some((t) => form.tools.includes(t.name))" @click="turnOffAllTools">Turn off all</Button>
              </div>
              <div v-if="loading" class="flex flex-col gap-2" aria-busy="true" aria-label="Loading tools">
                <Skeleton v-for="n in 3" :key="n" class="h-16 rounded-xl" />
              </div>
              <p v-else-if="!tools.length" class="text-muted-foreground">No tools are installed.</p>
              <ToolGroups v-else v-model="form.tools" :tools="tools" />
              <p v-for="name in uninstalled" :key="name" data-uninstalled class="flex items-center justify-between gap-3 text-sm">
                <span class="min-w-0 break-words">No longer installed: <span class="font-mono">{{ name }}</span></span>
                <Button type="button" size="sm" variant="outline" :aria-label="`Remove ${name}`" @click="form.tools = form.tools.filter((n) => n !== name)">Remove</Button>
              </p>
            </FieldSet>
            <Field v-if="!isNew && form.tools.includes('skill_manage')" data-skill-review>
              <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                <input type="checkbox" class="check mt-px" id="agent-skill-review" v-model="form.skillReview" aria-describedby="agent-skill-review-about" />
                <span class="font-semibold">Reviews its quiet chats and improves its skills</span>
              </label>
              <FieldDescription id="agent-skill-review-about">Half an hour after a chat goes quiet, at most once a day for each chat, with this agent's model. Its changes are listed under Settings, Skills, where they can be undone.</FieldDescription>
            </Field>
            <Field v-if="!isNew && form.tools.includes('memory_search')" data-learns>
              <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                <input type="checkbox" class="check mt-px" id="agent-learns" v-model="form.learns" aria-describedby="agent-learns-about" />
                <span class="font-semibold">Learns from chats</span>
              </label>
              <FieldDescription id="agent-learns-about">After a chat goes quiet, remembers lasting facts people said there (only where everyone listening can read them). What it learned can be forgotten under Settings, Memory.</FieldDescription>
            </Field>
            <Field data-memory-scope>
              <FieldLabel for="agent-memory-scope">Memory sharing</FieldLabel>
              <Select v-model="form.memoryScope">
                <SelectTrigger id="agent-memory-scope" class="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectGroup>
                    <SelectItem value="Conversation">Isolated per conversation</SelectItem>
                    <SelectItem value="Shared">Shared across everyone who can use this agent</SelectItem>
                  </SelectGroup>
                </SelectContent>
              </Select>
              <FieldDescription>
                Shared memory lets this agent carry saved notes and learned facts across rooms and people who can access this agent.
              </FieldDescription>
            </Field>
            <Field v-if="form.memoryScope === 'Shared'" data-exclude-private-shared>
              <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                <input type="checkbox" class="check mt-px" id="agent-exclude-private-shared" v-model="form.excludePrivateChatsFromSharedMemory" aria-describedby="agent-exclude-private-shared-about" />
                <span class="font-semibold">Keep private chats out of shared memory</span>
              </label>
              <FieldDescription id="agent-exclude-private-shared-about">Private 1:1 chats can still read shared memory, but facts saved or learned there stay private to that person.</FieldDescription>
            </Field>
            <Field v-if="!isNew" data-containers>
              <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 has-[:disabled]:cursor-not-allowed has-[:disabled]:opacity-60">
                <input
                  v-if="alwaysOn"
                  type="checkbox"
                  class="check mt-px"
                  id="agent-containers"
                  checked
                  disabled
                  aria-describedby="agent-containers-about"
                />
                <input
                  v-else
                  type="checkbox"
                  class="check mt-px"
                  id="agent-containers"
                  v-model="form.containers"
                  :disabled="containersLocked"
                  :aria-describedby="showRefusal ? 'agent-containers-about agent-containers-reason' : 'agent-containers-about'"
                />
                <span class="font-semibold">Containers in its machine</span>
              </label>
              <FieldDescription v-if="alwaysOn" id="agent-containers-about" data-containers-about>{{ ALWAYS_ON }}</FieldDescription>
              <FieldDescription v-else id="agent-containers-about" data-containers-about>Lets this agent run containers in its machine. That makes the wall between the agent and this computer thinner: keep this computer's kernel updated. Changing it remakes this agent's machines (only /workspace is kept), and turning it off stops what runs in them at once.</FieldDescription>
              <FieldDescription v-if="showRefusal && !alwaysOn" id="agent-containers-reason" data-containers-reason class="font-medium text-notice-foreground">{{ refusal }}</FieldDescription>
            </Field>
            <AgentGroupsPicker :key="form.id || 'new'" v-model="form.groupIds" />
            <AgentKnowledgePicker :key="`kc-${form.id || 'new'}`" v-model="form.knowledgeCollectionIds" />
            <SoulTemplatePicker :key="form.id || 'new'" :soul="form.soul" :tools="form.tools" @update:soul="form.soul = $event" @update:role="suggestRole" @turn-on="addSuggestedTools" />
            <Field>
              <FieldLabel for="agent-soul">Persona (SOUL.md)</FieldLabel>
              <Textarea id="agent-soul" v-model="form.soul" class="min-h-[22rem] font-mono text-sm leading-relaxed" spellcheck="true" />
              <FieldDescription>Optional. With no persona the agent is plain and still follows every platform rule.</FieldDescription>
            </Field>
            <PlatformPromptPanel v-if="!isNew" :key="form.id" :agent-id="form.id" />
            <div v-if="!isNew" class="flex items-center justify-between border-t pt-4">
              <div class="text-sm text-muted-foreground">
                Archiving hides this agent from new chats and removes it from shared rooms.
              </div>
              <Button type="button" variant="destructive" size="sm" data-archive-agent :disabled="busy" @click="confirmArchive = true">
                Archive agent
              </Button>
            </div>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <!-- The page's last thing, held at the bottom of what scrolls: a change looks unsaved until it is saved, wherever it was made. -->
    <div v-if="isNew || dirty || busy || saveError" data-save-bar class="sticky bottom-0 z-10 -mx-4 flex flex-wrap items-center gap-3 border-t bg-background/95 px-4 pt-3 pb-[max(0.75rem,env(safe-area-inset-bottom))] backdrop-blur sm:mx-0 sm:rounded-t-2xl sm:border-x">
      <p class="min-w-0 flex-1 text-sm">
        <span v-if="saveError" data-save-error role="alert" class="font-semibold break-words text-destructive">{{ saveError }}</span>
        <span v-else class="text-muted-foreground" aria-live="polite">{{ busy ? 'Saving…' : isNew ? 'Not created yet' : 'Unsaved changes' }}</span>
      </p>
      <Button v-if="!isNew" type="button" variant="outline" data-discard :disabled="busy" @click="discard">Discard</Button>
      <Button type="submit" form="agent-form" data-save :disabled="busy || !form.provider || !form.model.trim() || backupModelMissing || commandSecondsInvalid || (!isNew && !dirty)">{{ isNew ? 'Create agent' : 'Save changes' }}</Button>
    </div>

    <Dialog :open="confirmArchive" @update:open="(now) => { if (!now) confirmArchive = false }">
      <DialogContent class="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Archive {{ form.displayName || editing }}?</DialogTitle>
          <DialogDescription>
            This agent will be removed from shared rooms and hidden from new chats. Existing chat history is preserved.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="confirmArchive = false">Cancel</Button>
          <Button
            type="button"
            variant="destructive"
            data-confirm-archive
            :disabled="archiveAgent.isPending.value"
            @click="editing && archiveAgent.mutate(editing)"
          >
            Archive agent
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="asking !== null" @update:open="(now) => { if (!now) answer(false) }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle>Leave without saving?</DialogTitle>
          <DialogDescription>Your changes to {{ form.displayName || 'the new agent' }} are not saved.</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" data-keep-editing @click="answer(false)">Keep editing</Button>
          <Button type="button" variant="destructive" data-leave @click="answer(true)">Discard changes</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
