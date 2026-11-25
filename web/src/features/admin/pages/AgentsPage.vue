<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import type { AgentSummary } from '@/features/chat/types'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import { createAgent, getSandbox, listAgents, listProviderModels, listProviders, listTools, type AgentInput, type ProviderModels, type SandboxView, updateAgent } from '../api'
import AdminPage from '../components/AdminPage.vue'
import PlatformPromptPanel from '../components/PlatformPromptPanel.vue'
import SoulTemplatePicker from '../components/SoulTemplatePicker.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale lists stay and the error line above them says why.
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const providerNamesQuery = useQuery({ queryKey: keys.providers.names(), queryFn: listProviders })
const toolsQuery = useQuery({ queryKey: keys.tools.all(), queryFn: listTools })
const agents = computed(() => agentsQuery.data.value ?? [])
const providers = computed(() => providerNamesQuery.data.value ?? [])
const tools = computed(() => toolsQuery.data.value ?? [])
/** The lists have arrived. Until then their places hold skeletons; the form itself is usable throughout. */
const loading = computed(() => agentsQuery.isPending.value || providerNamesQuery.isPending.value || toolsQuery.isPending.value)
const editing = ref<string | null>(null) // agent id, or null for a new agent
const form = ref({ id: '', displayName: '', role: '', provider: '', model: '', soul: '', tools: [] as string[], contextWindow: '', commandSeconds: '', containers: false, skillReview: true })
// The container flag as the server last gave it (or as this form last saved it): the form sends `containers` only when the box differs from it,
// because an agent has no version to check, so a save that did not touch the box must not overwrite another admin's change to it.
const loadedContainers = ref(false)
// Whether the agent reviews its chats, the same way: sent only when the box differs, so a save never undoes another tab's.
const loadedSkillReview = ref(true)
const chat = useChat()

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
const notOffered = computed(() => {
  const models = offered.value.models
  return models && form.value.model && !models.includes(form.value.model) ? form.value.model : null
})

// Non-empty and not a whole number of 30 to 600: an empty field sends null, which means the default 180.
const commandSecondsInvalid = computed(() => {
  const v = form.value.commandSeconds
  return v !== '' && (!/^\d+$/.test(v) || Number(v) < 30 || Number(v) > 600)
})

const pristine = () => {
  const { tools, containers, skillReview, ...text } = form.value
  return tools.length === 0 && !containers && skillReview && Object.values(text).every((v) => v === '')
}

// When the lists first arrive, pick the first agent to show (or a new form) — but only if the form is still
// empty, so someone who started typing before they did is never reset.
const initialized = ref(false)
watch(
  [() => agentsQuery.data.value, () => providerNamesQuery.data.value],
  ([agentList, providerList]) => {
    if (initialized.value || !agentList || !providerList) return
    initialized.value = true
    if (!pristine()) {
      form.value.provider ||= providerList[0] ?? ''
      return
    }
    if (agentList[0]) edit(agentList[0])
    else startNew()
  },
  { immediate: true },
)

function startNew() {
  editing.value = null
  form.value = { id: '', displayName: '', role: '', provider: providerNamesQuery.data.value?.[0] ?? '', model: '', soul: '', tools: [], contextWindow: '', commandSeconds: '', containers: false, skillReview: true }
  loadedContainers.value = false
  loadedSkillReview.value = true
}

function edit(agent: AgentSummary) {
  editing.value = agent.id
  form.value = {
    id: agent.id,
    displayName: agent.displayName,
    role: agent.role ?? '',
    provider: agent.provider ?? '',
    model: agent.model ?? '',
    soul: agent.soul ?? '',
    tools: [...(agent.tools ?? [])],
    contextWindow: agent.contextWindow == null ? '' : String(agent.contextWindow),
    commandSeconds: agent.commandSeconds == null ? '' : String(agent.commandSeconds),
    containers: agent.containers === true,
    skillReview: agent.skillReview !== false,
  }
  loadedContainers.value = agent.containers === true
  loadedSkillReview.value = agent.skillReview !== false
}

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
// Only turning containers ON needs the sandbox (the server never asks it for an untick), so an agent that has them on keeps an enabled box
// whatever the sandbox says, and one that has them off is locked while the sandbox can't take them (or hasn't answered yet).
// A box that is ticked is never locked, so a status that turns bad after the tick (a refetch on focus) cannot trap an unsaved tick: unticking
// goes back to the loaded value, which needs nothing from the sandbox.
const containersLocked = computed(() => !loadedContainers.value && !form.value.containers && (sandboxQuery.isPending.value || refusal.value !== null))
// The sentence shows whenever turning containers on would be refused, so a ticked box also says why its save will be.
const showRefusal = computed(() => !loadedContainers.value && refusal.value !== null)

function toggleTool(name: string) {
  const i = form.value.tools.indexOf(name)
  if (i === -1) form.value.tools.push(name)
  else form.value.tools.splice(i, 1)
}

// The soul picker's suggested tools: add the given names to the form, keeping it sorted and free of duplicates.
function addSuggestedTools(names: string[]) {
  form.value.tools = [...new Set([...form.value.tools, ...names])].sort()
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
// Deliberately enabled while the form holds a name that is not installed: it has no checkbox, and this is the one way to clear it.
function turnOffAllTools() {
  form.value.tools = []
  void focusAllToolsButton('[data-tools-on-all]')
}

// The soul picker suggests its summary as the role; a role already written is never replaced.
function suggestRole(summary: string) {
  if (form.value.role.trim() === '') form.value.role = summary
}

// Saving changes what the list and the chat's directory of agents show, so both are refetched.
const saveAgent = useMutation({
  mutationFn: ({ id, input, create }: { id: string; input: AgentInput; create: boolean }) => (create ? createAgent(id.trim(), input) : updateAgent(id, input)),
  onSuccess: (_result, { id, input }) => {
    // The form may show another agent by now (a save does not block switching): its state is not this save's to change.
    const showing = form.value.id === id
    if (showing && input.containers !== undefined) loadedContainers.value = input.containers
    if (showing && input.skillReview !== undefined) loadedSkillReview.value = input.skillReview
    void queryClient.invalidateQueries({ queryKey: keys.agents.root() })
    void chat.loadDirectory()
    toast.success(`${input.displayName} saved.`)
    if (showing) editing.value = id
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The agent was not saved.'),
})
const busy = computed(() => saveAgent.isPending.value)

const error = computed(() => {
  if (saveAgent.error.value) return saveAgent.error.value instanceof ApiError ? saveAgent.error.value.message : 'The agent was not saved.'
  const failed = [agentsQuery, providerNamesQuery, toolsQuery].find((q) => q.error.value)
  return failed ? (failed.error.value instanceof ApiError ? failed.error.value.message : 'It could not be loaded.') : null
})

function save() {
  // The disabled button stops a click; this stops an Enter-key submit too.
  if (commandSecondsInvalid.value) return
  const { id, ...rest } = form.value
  const input: AgentInput = { displayName: rest.displayName, role: rest.role, soul: rest.soul, provider: rest.provider, model: rest.model, tools: [...form.value.tools].sort(), contextWindow: form.value.contextWindow === '' ? null : Number(form.value.contextWindow), commandSeconds: form.value.commandSeconds === '' ? null : Number(form.value.commandSeconds) }
  // Only a changed box is sent, and never for a new agent (it has none yet: the box is off until the agent exists).
  if (!isNew.value && form.value.containers !== loadedContainers.value) input.containers = form.value.containers
  if (!isNew.value && form.value.skillReview !== loadedSkillReview.value) input.skillReview = form.value.skillReview
  saveAgent.mutate({ id, input, create: isNew.value })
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
        @click="edit(agent)"
      >
        <SpeakerAvatar :name="agent.displayName" agent size="sm" />
        {{ agent.displayName }}
      </Button>
      <Button :variant="isNew ? 'secondary' : 'ghost'" class="h-11" :aria-pressed="isNew" @click="startNew">
        <Plus data-icon="inline-start" />
        New agent
      </Button>
    </div>

    <Card>
      <CardHeader>
        <CardTitle>{{ isNew ? 'New agent' : form.displayName }}</CardTitle>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="save">
          <FieldGroup>
            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="agent-name">Name</FieldLabel>
                <Input id="agent-name" v-model="form.displayName" maxlength="100" required />
              </Field>
              <Field>
                <FieldLabel for="agent-id">Id</FieldLabel>
                <Input id="agent-id" v-model="form.id" :disabled="!isNew" pattern="[a-z][a-z0-9\-]{1,31}" required />
                <FieldDescription>Lowercase letters, digits and dashes. It can't change later.</FieldDescription>
              </Field>
              <Field class="sm:col-span-2">
                <FieldLabel for="agent-role">Role (one line)</FieldLabel>
                <Input id="agent-role" v-model="form.role" maxlength="160" />
                <FieldDescription>What this agent is for. Other agents in a shared room are told it, and people there may hear it from them. Leave empty if it has no set role.</FieldDescription>
              </Field>
              <Field>
                <FieldLabel for="agent-provider">Provider</FieldLabel>
                <Select v-model="form.provider">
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
            <FieldSet>
              <FieldLegend variant="label">Tools</FieldLegend>
              <FieldDescription>What this agent may use. A tool marked “asks first” waits for a person to approve each use, even when it is turned on.</FieldDescription>
              <div ref="allToolsButtons" class="flex flex-wrap gap-2" role="group" aria-label="All tools">
                <Button type="button" size="sm" variant="outline" data-tools-on-all :disabled="loading || !tools.length || allToolsOn" @click="turnOnAllTools">Turn on all</Button>
                <Button type="button" size="sm" variant="outline" data-tools-off-all :disabled="loading || !tools.length || !form.tools.length" @click="turnOffAllTools">Turn off all</Button>
              </div>
              <div v-if="loading" class="flex flex-col gap-2" aria-busy="true" aria-label="Loading tools">
                <Skeleton v-for="n in 3" :key="n" class="h-16 rounded-xl" />
              </div>
              <p v-else-if="!tools.length" class="text-muted-foreground">No tools are installed.</p>
              <div v-else class="flex flex-col divide-y overflow-hidden rounded-xl border bg-card">
                <label
                  v-for="tool in tools"
                  :key="tool.name"
                  class="flex min-h-12 cursor-pointer items-start gap-3.5 px-3.5 py-3 transition-colors hover:bg-muted/60 has-[:checked]:bg-primary/[0.06] has-[:focus-visible]:bg-muted/60"
                >
                  <input
                    type="checkbox"
                    class="check mt-px"
                    :id="`agent-tool-${tool.name}`"
                    :checked="form.tools.includes(tool.name)"
                    @change="toggleTool(tool.name)"
                  />
                  <span class="flex min-w-0 flex-1 flex-col gap-1">
                    <span class="flex flex-wrap items-center gap-2">
                      <span class="font-mono text-[0.9375rem] font-semibold break-all">{{ tool.name }}</span>
                      <Badge v-if="tool.effect === 'Destructive'" variant="outline" class="border-notice-border bg-notice text-notice-foreground">asks first</Badge>
                    </span>
                    <span class="text-sm leading-snug text-muted-foreground">{{ tool.description }}</span>
                    <span v-if="tool.note" data-tool-note class="text-sm leading-snug font-medium text-notice-foreground">{{ tool.note }}</span>
                  </span>
                </label>
              </div>
            </FieldSet>
            <Field v-if="!isNew && form.tools.includes('skill_manage')" data-skill-review>
              <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                <input type="checkbox" class="check mt-px" id="agent-skill-review" v-model="form.skillReview" aria-describedby="agent-skill-review-about" />
                <span class="font-semibold">Reviews its quiet chats and improves its skills</span>
              </label>
              <FieldDescription id="agent-skill-review-about">Half an hour after a chat goes quiet, at most once a day for each chat, with this agent's model. Its changes are listed under Settings, Skills, where they can be undone.</FieldDescription>
            </Field>
            <Field v-if="!isNew" data-containers>
              <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 has-[:disabled]:cursor-not-allowed has-[:disabled]:opacity-60">
                <input
                  type="checkbox"
                  class="check mt-px"
                  id="agent-containers"
                  v-model="form.containers"
                  :disabled="containersLocked"
                  :aria-describedby="showRefusal ? 'agent-containers-about agent-containers-reason' : 'agent-containers-about'"
                />
                <span class="font-semibold">Containers in its machine</span>
              </label>
              <FieldDescription id="agent-containers-about" data-containers-about>Lets this agent run containers in its machine. That makes the wall between the agent and this computer thinner: keep this computer's kernel updated. Changing it remakes this agent's machines (only /workspace is kept), and turning it off stops what runs in them at once.</FieldDescription>
              <FieldDescription v-if="showRefusal" id="agent-containers-reason" data-containers-reason class="font-medium text-notice-foreground">{{ refusal }}</FieldDescription>
            </Field>
            <SoulTemplatePicker :key="form.id || 'new'" :soul="form.soul" :tools="form.tools" @update:soul="form.soul = $event" @update:role="suggestRole" @turn-on="addSuggestedTools" />
            <Field>
              <FieldLabel for="agent-soul">Persona (SOUL.md)</FieldLabel>
              <Textarea id="agent-soul" v-model="form.soul" class="min-h-[22rem] font-mono text-sm leading-relaxed" spellcheck="true" />
              <FieldDescription>Optional. With no persona the agent is plain and still follows every platform rule.</FieldDescription>
            </Field>
            <PlatformPromptPanel v-if="!isNew" :key="form.id" :agent-id="form.id" />
            <Button type="submit" size="lg" class="self-start" :disabled="busy || !form.provider || commandSecondsInvalid">{{ isNew ? 'Create agent' : 'Save changes' }}</Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>
  </AdminPage>
</template>
