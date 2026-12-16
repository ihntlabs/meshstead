<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { nextTick, useTemplateRef } from 'vue'
import { nouns } from '@/shared/nouns'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { Textarea } from '@/shared/ui/textarea'
import AdminPage from '../components/AdminPage.vue'
import AgentGroupsPicker from '../components/AgentGroupsPicker.vue'
import AgentKnowledgePicker from '../components/AgentKnowledgePicker.vue'
import PlatformPromptPanel from '../components/PlatformPromptPanel.vue'
import SoulTemplatePicker from '../components/SoulTemplatePicker.vue'
import ToolGroups from '../components/ToolGroups.vue'
import { ALWAYS_ON_CONTAINERS_HINT, useAgents } from '../composables/useAgents'

const {
  agents,
  providers,
  tools,
  uninstalled,
  loading,
  editing,
  form,
  dirty,
  isNew,
  offered,
  chooseProvider,
  notOffered,
  maxBackups,
  backupModelMissing,
  addBackup,
  commandSecondsInvalid,
  confirmArchive,
  archiveAgent,
  busy,
  asking,
  answer,
  edit,
  startNew,
  discard,
  refusal,
  alwaysOn,
  containersLocked,
  showRefusal,
  addSuggestedTools,
  allToolsOn,
  suggestRole,
  saveError,
  error,
  save,
} = useAgents()

const allToolsButtons = useTemplateRef<HTMLElement>('allToolsButtons')

async function focusAllToolsButton(selector: string) {
  await nextTick()
  allToolsButtons.value?.querySelector<HTMLButtonElement>(selector)?.focus()
}

function turnOnAllTools() {
  addSuggestedTools(tools.value.map((t) => t.name))
  void focusAllToolsButton('[data-tools-off-all]')
}

function turnOffAllTools() {
  form.value.tools = form.value.tools.filter((name) => !tools.value.some((t) => t.name === name))
  void focusAllToolsButton('[data-tools-on-all]')
}
</script>

<template>
  <AdminPage title="Agents" :description="`Configure ${nouns.org} agents, models, tools, and personas.`">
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
                <FieldLabel for="agent-id">ID</FieldLabel>
                <Input
                  id="agent-id"
                  v-model="form.id"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  :disabled="!isNew || busy"
                  pattern="[a-z][a-z0-9\-]{1,31}"
                  required
                />
                <FieldDescription>Lowercase letters, digits, and dashes. Cannot be changed after creation.</FieldDescription>
              </Field>
              <Field class="sm:col-span-2">
                <FieldLabel for="agent-role">Role</FieldLabel>
                <Input id="agent-role" v-model="form.role" maxlength="160" />
                <FieldDescription>Short description of this agent's role, shared with other agents in rooms. Optional.</FieldDescription>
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
                  <Input
                    id="agent-model"
                    v-model="form.model"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    required
                  />
                  <FieldDescription v-if="offered.error">{{ offered.error }} Enter the exact model ID from the provider.</FieldDescription>
                </template>
              </Field>
            </div>

            <Field>
              <div class="flex flex-wrap items-center justify-between gap-2">
                <FieldLabel for="agent-soul">Persona (SOUL.md)</FieldLabel>
              </div>
              <SoulTemplatePicker :key="form.id || 'new'" :soul="form.soul" :tools="form.tools" @update:soul="form.soul = $event" @update:role="suggestRole" @turn-on="addSuggestedTools" />
              <Textarea id="agent-soul" v-model="form.soul" class="min-h-[18rem] font-mono text-sm leading-relaxed" spellcheck="true" />
              <FieldDescription>Optional system instructions for this agent's persona.</FieldDescription>
            </Field>

            <FieldSet>
              <FieldLegend variant="label">Tools</FieldLegend>
              <FieldDescription>Enabled tools for this agent. Tools marked “requires approval” prompt before each run.</FieldDescription>
              <div ref="allToolsButtons" class="flex flex-wrap gap-2" role="group" aria-label="All tools">
                <Button type="button" size="sm" variant="outline" data-tools-on-all class="pointer-coarse:min-h-11" :disabled="loading || !tools.length || allToolsOn" @click="turnOnAllTools">Turn on all</Button>
                <Button type="button" size="sm" variant="outline" data-tools-off-all class="pointer-coarse:min-h-11" :disabled="loading || !tools.some((t) => form.tools.includes(t.name))" @click="turnOffAllTools">Turn off all</Button>
              </div>
              <div v-if="loading" class="flex flex-col gap-2" aria-busy="true" aria-label="Loading tools">
                <Skeleton v-for="n in 3" :key="n" class="h-16 rounded-xl" />
              </div>
              <p v-else-if="!tools.length" class="text-muted-foreground">No tools are installed.</p>
              <ToolGroups v-else v-model="form.tools" :tools="tools" />
              <p v-for="name in uninstalled" :key="name" data-uninstalled class="flex items-center justify-between gap-3 text-sm">
                <span class="min-w-0 break-words">No longer installed: <span class="font-mono">{{ name }}</span></span>
                <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" :aria-label="`Remove ${name}`" @click="form.tools = form.tools.filter((n) => n !== name)">Remove</Button>
              </p>
            </FieldSet>

            <AgentGroupsPicker :key="form.id || 'new'" v-model="form.groupIds" />
            <AgentKnowledgePicker :key="`kc-${form.id || 'new'}`" v-model="form.knowledgeCollectionIds" />

            <details
              data-agent-advanced-runtime
              :open="commandSecondsInvalid || backupModelMissing ? true : undefined"
              class="rounded-xl border border-border/80 bg-muted/20 px-4 py-3"
            >
              <summary class="cursor-pointer select-none text-sm font-semibold text-foreground">
                Advanced runtime
              </summary>
              <div class="mt-4 space-y-5">
                <div class="grid gap-4 sm:grid-cols-2">
                  <Field>
                    <FieldLabel for="agent-context-window">Context window (tokens)</FieldLabel>
                    <Input id="agent-context-window" v-model="form.contextWindow" type="number" min="1000" />
                    <FieldDescription>Leave empty to use the provider's reported limit (defaults to 32,000).</FieldDescription>
                  </Field>
                  <Field :data-invalid="commandSecondsInvalid ? true : undefined">
                    <FieldLabel for="agent-command-seconds">Command timeout (seconds)</FieldLabel>
                    <Input id="agent-command-seconds" data-command-seconds v-model="form.commandSeconds" type="number" min="30" max="600" placeholder="180" :aria-invalid="commandSecondsInvalid ? true : undefined" />
                    <FieldError v-if="commandSecondsInvalid">Between 30 and 600.</FieldError>
                    <FieldDescription v-else>Maximum runtime per command. Defaults to 180.</FieldDescription>
                  </Field>
                  <Field class="sm:col-span-2" data-default-reasoning-effort>
                    <FieldLabel for="agent-reasoning-effort">Default reasoning effort</FieldLabel>
                    <Select v-model="form.defaultReasoningEffort">
                      <SelectTrigger id="agent-reasoning-effort" class="w-full"><SelectValue /></SelectTrigger>
                      <SelectContent>
                        <SelectGroup>
                          <SelectItem value="Auto">Auto (model default)</SelectItem>
                          <SelectItem value="Low">Low</SelectItem>
                          <SelectItem value="Medium">Medium</SelectItem>
                          <SelectItem value="High">High</SelectItem>
                        </SelectGroup>
                      </SelectContent>
                    </Select>
                    <FieldDescription>Default thinking depth for reasoning-capable models. Can be overridden per message in chat.</FieldDescription>
                  </Field>
                  <Field class="sm:col-span-2">
                    <FieldLabel for="agent-tts-voice">Voice override (optional)</FieldLabel>
                    <Input
                      id="agent-tts-voice"
                      v-model="form.ttsVoice"
                      autocorrect="off"
                      autocapitalize="none"
                      spellcheck="false"
                      maxlength="128"
                      placeholder="en-US-AndrewNeural"
                    />
                    <FieldDescription>Optional TTS voice ID (for example <code class="font-mono">en-US-AndrewNeural</code> or an ElevenLabs voice ID). Defaults to the {{ nouns.org }} setting.</FieldDescription>
                  </Field>
                </div>

                <FieldSet data-backups>
                  <FieldLegend variant="label">Fallback models</FieldLegend>
                  <FieldDescription>Tried in order if the primary model fails.</FieldDescription>
                  <div v-for="(backup, i) in form.fallbacks" :key="backup.id" data-backup class="grid gap-2 sm:grid-cols-[1fr_1fr_auto] sm:items-center">
                    <Select v-model="backup.provider">
                      <SelectTrigger :id="`agent-backup-provider-${i}`" class="w-full" :aria-label="`Fallback ${i + 1} provider`"><SelectValue placeholder="Choose a provider" /></SelectTrigger>
                      <SelectContent>
                        <SelectGroup>
                          <SelectItem v-for="p in providers" :key="p" :value="p">{{ p }}</SelectItem>
                        </SelectGroup>
                      </SelectContent>
                    </Select>
                    <Input
                      :id="`agent-backup-model-${i}`"
                      v-model="backup.model"
                      autocorrect="off"
                      autocapitalize="none"
                      spellcheck="false"
                      :aria-label="`Fallback ${i + 1} model`"
                      placeholder="Model"
                      required
                    />
                    <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" :aria-label="`Remove fallback ${i + 1}`" @click="form.fallbacks.splice(i, 1)">Remove fallback</Button>
                  </div>
                  <div v-if="form.fallbacks.length < maxBackups">
                    <Button type="button" size="sm" variant="outline" data-add-backup class="pointer-coarse:min-h-11" @click="addBackup"><Plus data-icon="inline-start" />Add fallback</Button>
                  </div>
                </FieldSet>

                <Field v-if="!isNew && form.tools.includes('skill_manage')" data-skill-review>
                  <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                    <Checkbox id="agent-skill-review" v-model="form.skillReview" class="mt-0.5" aria-describedby="agent-skill-review-about" />
                    <span class="font-semibold">Auto-improve skills</span>
                  </label>
                  <FieldDescription id="agent-skill-review-about">Reviews inactive threads (30 minutes after the last message, up to once per day) to refine skills. Changes can be reverted under Memory &amp; Skills → Skills.</FieldDescription>
                </Field>
                <Field v-if="!isNew && form.tools.includes('memory_search')" data-learns>
                  <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                    <Checkbox id="agent-learns" v-model="form.learns" class="mt-0.5" aria-describedby="agent-learns-about" />
                    <span class="font-semibold">Auto-learn memory</span>
                  </label>
                  <FieldDescription id="agent-learns-about">Extracts lasting facts from inactive threads (excluding off-the-record threads). Learned facts can be removed under Memory &amp; Skills → Memory.</FieldDescription>
                </Field>
                <Field data-memory-scope>
                  <FieldLabel for="agent-memory-scope">Memory scope</FieldLabel>
                  <Select v-model="form.memoryScope">
                    <SelectTrigger id="agent-memory-scope" class="w-full"><SelectValue /></SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem value="Conversation">Isolated per thread</SelectItem>
                        <SelectItem value="Shared">Shared across members with access</SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                  <FieldDescription>Shared memory lets this agent carry saved memories across rooms and members with access.</FieldDescription>
                </Field>
                <Field v-if="form.memoryScope === 'Shared'" data-exclude-private-shared>
                  <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3">
                    <Checkbox id="agent-exclude-private-shared" v-model="form.excludePrivateChatsFromSharedMemory" class="mt-0.5" aria-describedby="agent-exclude-private-shared-about" />
                    <span class="font-semibold">Keep private chats out of shared memory</span>
                  </label>
                  <FieldDescription id="agent-exclude-private-shared-about">Private 1:1 chats can still read shared memory, but facts saved or learned there stay private to that person.</FieldDescription>
                </Field>
                <Field v-if="!isNew" data-containers>
                  <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 has-[:disabled]:cursor-not-allowed has-[:disabled]:opacity-60">
                    <Checkbox v-if="alwaysOn" id="agent-containers" :model-value="true" class="mt-0.5" disabled aria-describedby="agent-containers-about" />
                    <Checkbox
                      v-else
                      id="agent-containers"
                      v-model="form.containers"
                      class="mt-0.5"
                      :disabled="containersLocked"
                      :aria-describedby="showRefusal ? 'agent-containers-about agent-containers-reason' : 'agent-containers-about'"
                    />
                    <span class="font-semibold">Allow containers in sandbox</span>
                  </label>
                  <FieldDescription v-if="alwaysOn" id="agent-containers-about" data-containers-about>{{ ALWAYS_ON_CONTAINERS_HINT }}</FieldDescription>
                  <FieldDescription v-else id="agent-containers-about" data-containers-about>Allows this agent to run containers inside its sandbox, which reduces host isolation (keep the host kernel updated). Changing this recreates the agent's sandboxes (preserving /workspace) and stops running containers immediately.</FieldDescription>
                  <FieldDescription v-if="showRefusal && !alwaysOn" id="agent-containers-reason" data-containers-reason class="font-medium text-notice-foreground">{{ refusal }}</FieldDescription>
                </Field>
              </div>
            </details>

            <PlatformPromptPanel v-if="!isNew" :key="form.id" :agent-id="form.id" />
            <div v-if="!isNew" class="flex items-center justify-between border-t pt-4">
              <div class="text-sm text-muted-foreground">Archiving hides this agent from new threads and removes it from rooms.</div>
              <Button type="button" variant="destructive" size="sm" data-archive-agent class="pointer-coarse:min-h-11" :disabled="busy" @click="confirmArchive = true">
                Archive agent
              </Button>
            </div>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <div v-if="isNew || dirty || busy || saveError" data-save-bar class="sticky bottom-0 z-10 -mx-4 flex flex-wrap items-center gap-3 border-t bg-background/95 px-4 pt-3 pb-[max(0.75rem,env(safe-area-inset-bottom))] backdrop-blur sm:mx-0 sm:rounded-t-2xl sm:border-x">
      <p class="min-w-0 flex-1 text-sm">
        <span v-if="saveError" data-save-error role="alert" class="font-semibold break-words text-destructive">{{ saveError }}</span>
        <span v-else class="text-muted-foreground" aria-live="polite">{{ busy ? 'Saving…' : isNew ? 'Not created yet' : 'Unsaved changes' }}</span>
      </p>
      <Button v-if="!isNew" type="button" variant="outline" data-discard class="pointer-coarse:min-h-11" :disabled="busy" @click="discard">Discard</Button>
      <Button type="submit" form="agent-form" data-save class="pointer-coarse:min-h-11" :disabled="busy || !form.provider || !form.model.trim() || backupModelMissing || commandSecondsInvalid || (!isNew && !dirty)">{{ isNew ? 'Create agent' : 'Save changes' }}</Button>
    </div>

    <ConfirmDialog
      v-model:open="confirmArchive"
      :title="`Archive ${form.displayName || editing}?`"
      description="This agent will be removed from shared rooms and hidden from new chats. Existing chat history is preserved."
      confirm-label="Archive agent"
      confirming-label="Archiving…"
      variant="destructive"
      :busy="archiveAgent.isPending.value"
      confirm-test-id="confirm-archive-agent"
      @confirm="editing && archiveAgent.mutate(editing)"
    />

    <Dialog :open="asking !== null" @update:open="(now) => { if (!now) answer(false) }">
      <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" :show-close-button="false">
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
