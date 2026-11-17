<script setup lang="ts">
import { CalendarClock } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { useRouter } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { setPendingDraft } from '@/features/chat/lib/pendingDraft'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import JobCard from '../components/JobCard.vue'
import { deleteJob, type Job, listJobs, pauseJob, resumeJob, runJobNow } from '../jobsApi'

const queryClient = useQueryClient()
const router = useRouter()
const chat = useChat()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why. A run's result lands a
// minute or so after it is asked for, so the list reads itself again now and then.
const jobsQuery = useQuery({ queryKey: keys.jobs.mine(), queryFn: listJobs, refetchInterval: 30_000 })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const data = computed(() => jobsQuery.data.value)

const agentName = (id: string) => agentsQuery.data.value?.find((a) => a.id === id)?.displayName ?? id

// Every action changes what the list says, and one the server refuses means the page was out of date: either way it reads the list
// again, and a refusal's own sentence is shown as it is.
const act = useMutation({
  mutationFn: (run: () => Promise<unknown>) => run(),
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.jobs.root() }),
})

const deleting = ref<Job | null>(null)
function confirmDelete() {
  const job = deleting.value
  if (!job) return
  deleting.value = null
  act.mutate(() => deleteJob(job.id))
}

/** Opens a new chat in the person's private room with the agent, with the start of the sentence already typed. */
const edit = useMutation({
  mutationFn: async (job: Job) => {
    const roomId = await chat.openPrivateRoom(job.agent)
    setPendingDraft(roomId, `Change the job '${job.name}': `)
    await router.push(`/rooms/${roomId}/new`)
  },
})

const busy = computed(() => act.isPending.value || edit.isPending.value)

const message = (e: unknown, fallback: string) => (e instanceof ApiError ? e.message : fallback)
const error = computed(() => {
  if (act.error.value) return message(act.error.value, 'That could not be done.')
  if (edit.error.value) return message(edit.error.value, 'The chat could not be opened.')
  if (jobsQuery.error.value) return message(jobsQuery.error.value, 'The jobs could not be loaded.')
  return null
})
</script>

<template>
  <AdminPage title="Jobs" description="Things your agents do on a schedule, for you alone. To make a job or change one, ask an agent in a private chat.">
    <!-- Outside the chain below, so a message can never hide the list or the empty state next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <p v-if="data?.jobsPaused" data-jobs-paused role="status" class="rounded-2xl border bg-card px-4 py-3 text-sm shadow-soft">
      <span class="font-semibold">Jobs are paused for everyone.</span> Nothing runs until an admin turns them back on.
    </p>

    <div v-if="jobsQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your jobs">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="data && !data.jobs.length" data-empty class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><CalendarClock class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No jobs yet.</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Ask an agent in a private chat to do something on a schedule, such as a weekly summary every Monday at 8.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <ul v-else-if="data" class="flex flex-col gap-4">
      <li v-for="job in data.jobs" :key="job.id">
        <JobCard
          :job="job"
          :agent-name="agentName(job.agent)"
          :jobs-paused="data.jobsPaused"
          :daily-tokens="data.dailyTokens"
          :busy="busy"
          @pause="act.mutate(() => pauseJob(job.id))"
          @resume="act.mutate(() => resumeJob(job.id))"
          @run="act.mutate(() => runJobNow(job.id))"
          @edit="edit.mutate(job)"
          @delete="deleting = job"
        />
      </li>
    </ul>

    <Dialog :open="deleting !== null" @update:open="(open) => { if (!open) deleting = null }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle class="break-words">Delete '{{ deleting?.name }}'?</DialogTitle>
          <DialogDescription>It stops running and can't be brought back. A run that has already started finishes.</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="deleting = null">Cancel</Button>
          <Button type="button" variant="destructive" @click="confirmDelete">Delete job</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
