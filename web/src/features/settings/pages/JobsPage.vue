<script setup lang="ts">
import { CalendarClock, Mail, Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, shallowRef, useTemplateRef } from 'vue'
import { useRouter } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { isPluginEnabled } from '@/features/auth/api'
import { useSession } from '@/features/auth/store'
import { setPendingDraft } from '@/features/chat/lib/pendingDraft'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import JobArrivalDialog from '../components/JobArrivalDialog.vue'
import JobCard from '../components/JobCard.vue'
import JobDetailDialog from '../components/JobDetailDialog.vue'
import JobEditorDialog from '../components/JobEditorDialog.vue'
import JobsInboxSection from '../components/JobsInboxSection.vue'
import {
  createArrivalJob,
  createJob,
  type CreateJobInput,
  deleteJob,
  type Job,
  listJobs,
  pauseJob,
  resumeJob,
  runJobNow,
  setJobArrival,
  setJobCodeShip,
  setJobDenyAndCarryOn,
  setJobNotify,
  setJobSecrets,
  setJobYolo,
  updateJob,
  type UpdateJobInput,
} from '../jobsApi'
import { listMailCalAccounts, listSharedMailCalAccounts } from '../mailCalApi'
import type { CreateArrivalJobInput, JobArrivalInput } from '../mailCalTypes'
import { getAvailableWebhooks } from '@/features/admin/webhooksApi'
import { listSecrets } from '../secretsApi'

const queryClient = useQueryClient()
const router = useRouter()
const chat = useChat()
const session = useSession()
const mailCalEnabled = computed(() => isPluginEnabled(session.me, 'mail_calendar'))

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why. A run's result lands a
// minute or so after it is asked for, so the list reads itself again now and then.
const jobsQuery = useQuery({ queryKey: keys.jobs.mine(), queryFn: listJobs, refetchInterval: 30_000 })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const secretsQuery = useQuery({ queryKey: keys.secrets.mine(), queryFn: listSecrets, retry: false })
const mailCalQuery = useQuery({ queryKey: keys.mailCal.mine(), queryFn: listMailCalAccounts, enabled: mailCalEnabled, retry: false })
const sharedMailCalQuery = useQuery({ queryKey: keys.mailCal.shared(), queryFn: listSharedMailCalAccounts, enabled: mailCalEnabled, retry: false })
const webhooksQuery = useQuery({ queryKey: keys.webhooks.available(), queryFn: getAvailableWebhooks, retry: false })
const data = computed(() => jobsQuery.data.value)
const agents = computed(() => agentsQuery.data.value ?? [])
const savedSecrets = computed(() => secretsQuery.data.value?.secrets ?? [])
const mailCalAccounts = computed(() => [...(mailCalQuery.data.value ?? []), ...(sharedMailCalQuery.data.value ?? [])])
const availableWebhooks = computed(() => webhooksQuery.data.value ?? [])

const agentName = (id: string) => agentsQuery.data.value?.find((a) => a.id === id)?.displayName ?? id

// Every action changes what the list says, and one the server refuses means the page was out of date: either way it reads the list
// again, and a refusal's own sentence is shown as it is. Afterwards focus goes back to the job it was for (the button pressed may be
// gone), or to the list when that job was deleted.
const cards = new Map<string, InstanceType<typeof JobCard>>()
function keepCard(id: string, el: unknown) {
  if (el) cards.set(id, el as InstanceType<typeof JobCard>)
  else cards.delete(id)
}
const region = useTemplateRef<HTMLElement>('region')
const act = useMutation({
  mutationFn: ({ run }: { run: () => Promise<unknown>; focusId: string | null }) => run(),
  onSettled: async (_data, _error, { focusId }) => {
    await queryClient.invalidateQueries({ queryKey: keys.jobs.root() })
    await nextTick()
    const card = focusId ? cards.get(focusId) : undefined
    if (card) card.focus()
    else region.value?.focus()
  },
})
const doing = (id: string, run: () => Promise<unknown>) => act.mutate({ run, focusId: id })

const deleting = ref<Job | null>(null)
const deleteDialogOpen = computed({
  get: () => deleting.value !== null,
  set: (open: boolean) => {
    if (!open) deleting.value = null
  },
})
function confirmDelete() {
  const job = deleting.value
  if (!job) return
  deleting.value = null
  act.mutate({ run: () => deleteJob(job.id), focusId: null })
}

const enablingYolo = ref<Job | null>(null)
const enableYoloDialogOpen = computed({
  get: () => enablingYolo.value !== null,
  set: (open: boolean) => {
    if (!open) enablingYolo.value = null
  },
})
function onToggleYolo(job: Job) {
  if (job.yolo) doing(job.id, () => setJobYolo(job.id, false))
  else enablingYolo.value = job
}
function confirmEnableYolo() {
  const job = enablingYolo.value
  if (!job) return
  enablingYolo.value = null
  doing(job.id, () => setJobYolo(job.id, true))
}

const enablingCodeShip = ref<Job | null>(null)
const enableCodeShipDialogOpen = computed({
  get: () => enablingCodeShip.value !== null,
  set: (open: boolean) => {
    if (!open) enablingCodeShip.value = null
  },
})
function onToggleCodeShip(job: Job) {
  if (job.allowCodeShip) doing(job.id, () => setJobCodeShip(job.id, false))
  else enablingCodeShip.value = job
}
function confirmEnableCodeShip() {
  const job = enablingCodeShip.value
  if (!job) return
  enablingCodeShip.value = null
  doing(job.id, () => setJobCodeShip(job.id, true))
}

const configuringSecrets = ref<Job | null>(null)
const selectedSecrets = ref<string[]>([])
function openSecretsDialog(job: Job) {
  selectedSecrets.value = [...(job.secrets ?? [])]
  configuringSecrets.value = job
}
function toggleSecret(secretName: string, checked: boolean) {
  if (checked) {
    if (!selectedSecrets.value.includes(secretName)) {
      selectedSecrets.value = [...selectedSecrets.value, secretName]
    }
  } else {
    selectedSecrets.value = selectedSecrets.value.filter((name) => name !== secretName)
  }
}
function confirmJobSecrets() {
  const job = configuringSecrets.value
  if (!job) return
  configuringSecrets.value = null
  doing(job.id, () => setJobSecrets(job.id, [...selectedSecrets.value]))
}

const arrivalDialogOpen = shallowRef(false)
const arrivalDialogMode = shallowRef<'create' | 'edit'>('create')
const arrivalEditingJob = ref<Job | null>(null)

const saveArrival = useMutation({
  mutationFn: (run: () => Promise<unknown>) => run(),
  onSuccess: async () => {
    const focusId = arrivalDialogMode.value === 'edit' ? (arrivalEditingJob.value?.id ?? null) : null
    arrivalDialogOpen.value = false
    arrivalEditingJob.value = null
    await queryClient.invalidateQueries({ queryKey: keys.jobs.root() })
    await nextTick()
    const card = focusId ? cards.get(focusId) : undefined
    if (card) card.focus()
    else region.value?.focus()
  },
})

function openCreateArrival() {
  saveArrival.reset()
  arrivalDialogMode.value = 'create'
  arrivalEditingJob.value = null
  arrivalDialogOpen.value = true
}

function openEditArrival(job: Job) {
  if (job.targetRoomId && job.arrival?.source !== 'Webhook' && availableWebhooks.value.length === 0) return
  saveArrival.reset()
  arrivalDialogMode.value = 'edit'
  arrivalEditingJob.value = job
  arrivalDialogOpen.value = true
}

function handleCreateArrival(input: CreateArrivalJobInput) {
  saveArrival.mutate(() => createArrivalJob(input))
}

function handleUpdateArrival(payload: { jobId: string; arrival: JobArrivalInput }) {
  saveArrival.mutate(() => setJobArrival(payload.jobId, payload.arrival))
}

const arrivalError = computed(() =>
  saveArrival.error.value ? message(saveArrival.error.value, 'Could not save the arrival trigger.') : null,
)

const editorOpen = shallowRef(false)
const editorMode = shallowRef<'create' | 'edit'>('create')
const editingJob = ref<Job | null>(null)
const inspectingJob = ref<Job | null>(null)

const saveJob = useMutation({
  mutationFn: (run: () => Promise<unknown>) => run(),
  onSuccess: async () => {
    const focusId = editorMode.value === 'edit' ? (editingJob.value?.id ?? null) : null
    editorOpen.value = false
    editingJob.value = null
    await queryClient.invalidateQueries({ queryKey: keys.jobs.root() })
    await nextTick()
    const card = focusId ? cards.get(focusId) : undefined
    if (card) card.focus()
    else region.value?.focus()
  },
})

function openCreateJob() {
  saveJob.reset()
  editorMode.value = 'create'
  editingJob.value = null
  editorOpen.value = true
}

function openEditJob(job: Job) {
  saveJob.reset()
  editorMode.value = 'edit'
  editingJob.value = job
  editorOpen.value = true
}

function handleCreateJob(input: CreateJobInput) {
  saveJob.mutate(() => createJob(input))
}

function handleUpdateJob(payload: { jobId: string; input: UpdateJobInput }) {
  saveJob.mutate(() => updateJob(payload.jobId, payload.input))
}

const editorError = computed(() =>
  saveJob.error.value ? message(saveJob.error.value, 'Could not save job.') : null,
)

/** Opens a new chat in the person's private room with the agent, with the start of the sentence already typed. */
const edit = useMutation({
  mutationFn: async (job: Job) => {
    const roomId = await chat.openPrivateRoom(job.agent)
    setPendingDraft(roomId, `Change the job '${job.name}': `)
    await router.push(`/rooms/${roomId}/new`)
  },
})

const busy = computed(() => act.isPending.value || edit.isPending.value || saveArrival.isPending.value || saveJob.isPending.value)

/**
 * What a failure says. The server's refusals for a person ("It's already running.") are shown as they are. A lost version check (the
 * engine wrote the same job in the same moment) comes back as a 409 titled "Conflict" (whose detail is the app-wide plain sentence), so it
 * gets a sentence of its own that says what to do on this page: the list has been read again by then.
 */
const message = (e: unknown, fallback: string) => {
  if (!(e instanceof ApiError)) return fallback
  if (e.status === 409 && e.title === 'Conflict') return 'This job was modified elsewhere. The list has been refreshed; try again.'
  return e.message
}
const error = computed(() => {
  if (act.error.value) return message(act.error.value, 'Action failed.')
  if (edit.error.value) return message(edit.error.value, 'Could not open thread.')
  if (jobsQuery.error.value) return message(jobsQuery.error.value, 'Could not load jobs.')
  return null
})
</script>

<template>
  <AdminPage title="Jobs" description="Scheduled tasks for your agents. Ask an agent in a thread to create or edit a scheduled job, or create an arrival job below.">
    <!-- Outside the chain below, so a message can never hide the list or the empty state next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <p v-if="data?.jobsPaused" data-jobs-paused role="status" class="rounded-2xl border bg-card px-4 py-3 text-sm shadow-soft">
      <span class="font-semibold">Jobs are paused for everyone.</span> Nothing runs until an admin turns them back on.
    </p>

    <JobsInboxSection :agent-name="agentName" />

    <div class="flex flex-wrap items-center justify-end gap-2">
      <Button type="button" size="sm" data-new-job :disabled="busy" @click="openCreateJob">
        <Plus class="size-3.5" />
        <span>New job</span>
      </Button>
      <Button v-if="mailCalEnabled || availableWebhooks.length > 0" type="button" variant="outline" size="sm" data-new-arrival-job :disabled="busy" @click="openCreateArrival">
        <Mail class="size-3.5" />
        <span>New arrival job</span>
      </Button>
    </div>

    <div ref="region" data-jobs-region tabindex="-1" class="flex flex-col gap-4 outline-none">
    <div v-if="jobsQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your jobs">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="data && !data.jobs.length" data-empty class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><CalendarClock class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No jobs yet</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Ask an agent to run a recurring task, or create an arrival job above.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <ul v-else-if="data" class="flex flex-col gap-4">
      <li v-for="job in data.jobs" :key="job.id">
        <JobCard
          :ref="(el) => keepCard(job.id, el)"
          :job="job"
          :agent-name="agentName(job.agent)"
          :jobs-paused="data.jobsPaused"
          :daily-tokens="data.dailyTokens"
          :busy="busy"
          :has-saved-secrets="savedSecrets.length > 0"
          :has-mail-cal-accounts="mailCalAccounts.length > 0"
          :has-webhooks="availableWebhooks.length > 0"
          @pause="doing(job.id, () => pauseJob(job.id))"
          @resume="doing(job.id, () => resumeJob(job.id))"
          @run="doing(job.id, () => runJobNow(job.id))"
          @toggle-notify="doing(job.id, () => setJobNotify(job.id, !job.notify))"
          @toggle-yolo="onToggleYolo(job)"
          @toggle-deny-and-carry-on="doing(job.id, () => setJobDenyAndCarryOn(job.id, !job.denyAndCarryOn))"
          @toggle-code-ship="onToggleCodeShip(job)"
          @configure-secrets="openSecretsDialog(job)"
          @configure-arrival="openEditArrival(job)"
          @inspect="inspectingJob = job"
          @edit-job="openEditJob(job)"
          @edit="edit.mutate(job)"
          @delete="deleting = job"
        />
      </li>
    </ul>
    </div>

    <ConfirmDialog
      v-model:open="deleteDialogOpen"
      :title="`Delete '${deleting?.name ?? ''}'?`"
      description="This cannot be undone. Active runs will finish before removal."
      confirm-label="Delete job"
      confirming-label="Deleting…"
      variant="destructive"
      :busy="act.isPending.value"
      @confirm="confirmDelete"
    />

    <ConfirmDialog
      v-model:open="enableYoloDialogOpen"
      :title="`Enable auto-approve for '${enablingYolo?.name ?? ''}'?`"
      description="Scheduled runs will automatically approve eligible workspace and tool actions without pausing for confirmation. High-risk actions (workspace deletion, job changes, and shared-room resources) still require approval. Auto-approve resets if you edit the job's instructions."
      confirm-label="Enable auto-approve"
      confirming-label="Enabling…"
      variant="default"
      :busy="act.isPending.value"
      @confirm="confirmEnableYolo"
    />

    <ConfirmDialog
      v-model:open="enableCodeShipDialogOpen"
      :title="`Allow code-ship for '${enablingCodeShip?.name ?? ''}'?`"
      description="Unattended runs will be permitted to push to default/protected branches, merge PRs, and publish releases. Code-ship resets automatically if you edit the job's instructions or arrival trigger."
      confirm-label="Allow code-ship"
      confirming-label="Saving…"
      variant="default"
      :busy="act.isPending.value"
      @confirm="confirmEnableCodeShip"
    />

    <Dialog :open="configuringSecrets !== null" @update:open="(open) => { if (!open) configuringSecrets = null }">
      <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle class="break-words">Secrets for '{{ configuringSecrets?.name }}'</DialogTitle>
          <DialogDescription>
            Selected secrets are injected during scheduled runs without prompting for approval. Secret grants clear automatically if you edit the job's instructions.
          </DialogDescription>
        </DialogHeader>
        <div class="flex flex-col gap-2 py-2">
          <div
            v-for="s in savedSecrets"
            :key="s.name"
            class="flex items-start gap-2.5 text-sm"
          >
            <Checkbox
              :id="`job-secret-${s.name}`"
              :model-value="selectedSecrets.includes(s.name)"
              :data-job-secret-option="s.name"
              class="mt-0.5"
              @update:model-value="(v) => toggleSecret(s.name, v === true)"
            />
            <Label :for="`job-secret-${s.name}`" class="flex cursor-pointer flex-col items-start font-normal">
              <span class="font-mono font-semibold">{{ s.name }}</span>
              <span v-if="s.description" class="text-xs text-muted-foreground">{{ s.description }}</span>
            </Label>
          </div>
          <p v-if="savedSecrets.length === 0" class="text-sm text-muted-foreground">No saved secrets found in Secrets &amp; API Keys → Secrets.</p>
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" @click="configuringSecrets = null">Cancel</Button>
          <Button type="button" data-job-secrets-save @click="confirmJobSecrets">Save secrets</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <JobArrivalDialog
      :open="arrivalDialogOpen"
      :mode="arrivalDialogMode"
      :job="arrivalEditingJob"
      :agents="agents"
      :accounts="mailCalAccounts"
      :webhooks="availableWebhooks"
      :mail-cal-enabled="mailCalEnabled"
      :busy="saveArrival.isPending.value"
      :error="arrivalError"
      @update:open="(val) => { arrivalDialogOpen = val; if (!val) arrivalEditingJob = null }"
      @create="handleCreateArrival"
      @update="handleUpdateArrival"
    />

    <JobEditorDialog
      v-model:open="editorOpen"
      :mode="editorMode"
      :job="editingJob"
      :agents="agents"
      :busy="saveJob.isPending.value"
      :error="editorError"
      @create="handleCreateJob"
      @update="handleUpdateJob"
    />

    <JobDetailDialog
      :open="inspectingJob !== null"
      :job-id="inspectingJob?.id ?? null"
      :agent-name="inspectingJob ? agentName(inspectingJob.agent) : ''"
      @update:open="(val) => { if (!val) inspectingJob = null }"
    />
  </AdminPage>
</template>
