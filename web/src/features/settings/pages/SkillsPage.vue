<script setup lang="ts">
import { BookOpen } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { deleteSkill, getSkill, getSkillVersion, listSkillChanges, listSkills, markSkillsSeen, type RecentSkillChange, shareSkill, type SkillChange, type SkillRow, undoSkillChange } from '../skillsApi'

const queryClient = useQueryClient()
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agent = ref('')
watch(agents.data, (list) => {
  if (!agent.value && list?.length) agent.value = list[0]!.id
}, { immediate: true })

const list = useQuery({ queryKey: computed(() => keys.skills.of(agent.value)), queryFn: () => listSkills(agent.value), enabled: computed(() => agent.value !== '') })

// What changed lately, and, once it has been shown, that the person has seen it (as far as it was shown: what came since stays new).
const recent = useQuery({ queryKey: computed(() => keys.skills.changes(agent.value)), queryFn: async () => ({ of: agent.value, ...(await listSkillChanges(agent.value)) }), enabled: computed(() => agent.value !== '') })
watch(recent.data, async (now) => {
  if (!now?.newest || now.unread === 0) return
  await markSkillsSeen(now.of, now.newest).catch(() => {}) // it stays new until a read of the page is marked
  void queryClient.invalidateQueries({ queryKey: keys.skills.unread() })
}, { flush: 'post' })
const did = (c: RecentSkillChange) =>
  ({ Deleted: 'Removed', Shared: 'Shared', Restored: 'Restored', Created: 'Saved', Imported: 'Saved', Forked: 'Saved' })[c.kind] ?? 'Updated'
/** Undo puts back what was there before a change, so only a skill's newest change offers it. */
const newestOf = (c: RecentSkillChange) => (recent.data.value?.changes ?? []).every((o) => o.skillId !== c.skillId || o.number <= c.number)

const openId = ref<string | null>(null)
const step = ref<'read' | 'share' | 'delete'>('read')
const open = useQuery({ queryKey: computed(() => keys.skills.one(openId.value ?? '')), queryFn: () => getSkill(openId.value!), enabled: computed(() => openId.value !== null) })
const shown = computed(() => (openId.value ? open.data.value : undefined))

// What a share copies, in full: the person sees every word before it goes to the agent's other chats.
const sharing = useQuery({
  queryKey: computed(() => keys.skills.version(openId.value ?? '', shown.value?.row.version ?? 0)),
  queryFn: () => getSkillVersion(openId.value!, shown.value!.row.version),
  enabled: computed(() => step.value === 'share' && shown.value !== undefined),
})

function show(id: string) {
  act.reset()
  step.value = 'read'
  openId.value = id
}
function share(id: string) {
  show(id)
  step.value = 'share'
}
function close() {
  openId.value = null
  step.value = 'read'
}

// One act at a time. Each reads the list and the open skill again; one that removed the skill, or a reader who may no longer see it, closes it.
const act = useMutation({
  mutationFn: ({ run }: { run: () => Promise<unknown>; closes?: boolean }) => run(),
  onSuccess: (_data, { closes }) => {
    if (closes) close()
    else step.value = 'read'
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.skills.root() }),
})
watch(open.error, (e) => {
  if (e instanceof ApiError && (e.status === 403 || e.status === 404)) close()
})

const undoable = (c: SkillChange, all: SkillChange[]) =>
  c.canUndo && !c.undone && c.kind !== 'Deleted' && (c.number === 1 || all.some((o) => o.number === c.number - 1))

const where = (row: SkillRow) =>
  row.reach === 'agent' ? "Shared with this agent's chats" : row.private ? 'Your private chat' : `In ${row.roomName ?? 'a room'}`
const who = (c: SkillChange) => c.personName ?? (c.by === 'Person' ? 'Someone' : c.by === 'Reviewer' ? 'the reviewer' : c.by)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
const error = computed(() => (list.error.value ? message(list.error.value) : null))
</script>

<template>
  <AdminPage title="Skills" description="What each agent has learned to do. You see the skills used in your conversations.">
    <label class="flex w-full max-w-xs flex-col gap-1.5 text-sm font-semibold">
      Agent
      <select v-model="agent" data-agent class="h-10 rounded-xl border bg-card px-3 text-sm font-normal" @change="close">
        <option v-for="a in agents.data.value ?? []" :key="a.id" :value="a.id">{{ a.displayName }}</option>
      </select>
    </label>

    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div v-if="list.isLoading.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading skills">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <template v-else-if="list.data.value">
      <Empty v-if="!list.data.value.skills.length && !list.data.value.bundled.length" data-empty>
        <EmptyHeader>
          <EmptyMedia variant="icon"><BookOpen /></EmptyMedia>
          <EmptyTitle>No skills yet</EmptyTitle>
          <EmptyDescription>When this agent works something out, it can save it as a skill.</EmptyDescription>
        </EmptyHeader>
      </Empty>
      <ul class="flex flex-col gap-3">
        <li v-for="row in list.data.value.skills" :key="row.id" data-skill>
          <button type="button" class="flex w-full flex-col gap-0.5 rounded-2xl border bg-card p-4 text-left shadow-soft" @click="show(row.id)">
            <span class="text-[0.9375rem] font-semibold break-words text-foreground">{{ row.name }}</span>
            <span class="text-sm break-words text-muted-foreground">{{ row.description }}</span>
            <span class="text-sm text-muted-foreground">{{ where(row) }} · changed {{ date(row.lastChangeAt) }}</span>
          </button>
        </li>
        <li v-for="b in list.data.value.bundled" :key="b.name" data-bundled class="rounded-2xl border bg-card p-4 shadow-soft">
          <p class="text-[0.9375rem] font-semibold">{{ b.name }}</p>
          <p class="text-sm text-muted-foreground">{{ b.description }} · comes with Meshstead</p>
        </li>
      </ul>
      <p v-if="list.data.value.hiddenCount" data-hidden class="text-sm text-muted-foreground">{{ list.data.value.hiddenCount }} more room skills you can't see.</p>
    </template>

    <section v-if="recent.data.value && (recent.data.value.changes.length || recent.data.value.ready.length || recent.data.value.stays.length)" data-recent class="flex flex-col gap-2">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Recent changes</h2>
      <p v-for="r in recent.data.value.ready" :key="`ready-${r.skillId}`" data-ready class="flex items-center justify-between gap-3 text-sm">
        <span class="min-w-0 break-words">{{ r.name }} looks safe to share with everyone.</span>
        <Button variant="outline" size="sm" @click="share(r.skillId)">Share</Button>
      </p>
      <p v-for="s in recent.data.value.stays" :key="`stays-${s.skillId}`" data-stays class="text-sm break-words text-muted-foreground">{{ s.name }} stays in its conversation: it holds {{ s.holds }}.</p>
      <p v-for="c in recent.data.value.changes" :key="c.changeId" data-recent-change class="flex items-center justify-between gap-3 text-sm">
        <span class="min-w-0 break-words">
          {{ c.name }}: {{ did(c) }} by {{ who(c) }}, {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}<template v-if="c.evidence === 'PersonCorrection'">, citing a person's message</template><template v-if="c.replacedCorrection">, replacing a person's correction</template>
          <span v-if="c.citedLine" class="block text-muted-foreground">“{{ c.citedLine }}”</span>
        </span>
        <Button v-if="c.canUndo && !c.undone && newestOf(c)" variant="outline" size="sm" data-recent-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
      </p>
      <p v-if="act.error.value && openId === null" data-recent-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>
    </section>

    <Dialog :open="openId !== null" @update:open="(value) => { if (!value) close() }">
      <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-2xl">
        <DialogHeader>
          <DialogTitle>{{ step === 'share' ? 'Share this skill?' : step === 'delete' ? 'Delete this skill?' : (shown?.row.name ?? 'Skill') }}</DialogTitle>
          <DialogDescription>
            {{ step === 'share' ? 'Every chat of this agent will use it, with everyone in them. This is all of what is copied:' : step === 'delete' ? 'It and its history are removed. This cannot be undone.' : shown?.row.description }}
          </DialogDescription>
        </DialogHeader>
        <p v-if="act.error.value" data-act-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>

        <template v-if="shown && step === 'read'">
          <pre data-body class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ shown.body }}</pre>
          <p v-if="shown.note" class="text-sm break-words whitespace-pre-wrap">{{ shown.note }}</p>
          <ul v-if="shown.files.length" class="text-sm text-muted-foreground">
            <li v-for="file in shown.files" :key="file.path">{{ file.path }} · {{ file.bytes }} bytes</li>
          </ul>
          <ul class="flex flex-col gap-2">
            <li v-for="c in shown.history" :key="c.changeId" data-change class="flex items-center justify-between gap-3 text-sm">
              <span>{{ c.kind }} by {{ who(c) }} · {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}</span>
              <Button v-if="undoable(c, shown.history)" variant="outline" size="sm" data-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
            </li>
          </ul>
          <DialogFooter>
            <Button v-if="shown.row.canDelete" variant="outline" data-delete :disabled="act.isPending.value" @click="step = 'delete'">Delete</Button>
            <Button v-if="shown.row.canShare" data-share :disabled="act.isPending.value" @click="step = 'share'">Share</Button>
          </DialogFooter>
        </template>

        <template v-else-if="shown && step === 'share'">
          <template v-if="sharing.data.value">
            <p class="text-sm font-semibold break-words">{{ sharing.data.value.name }}</p>
            <p class="text-sm break-words">{{ sharing.data.value.description }}</p>
            <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ sharing.data.value.body }}</pre>
            <div v-for="file in sharing.data.value.files" :key="file.path" data-share-file>
              <p class="text-sm font-semibold">{{ file.path }}</p>
              <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ file.text }}</pre>
            </div>
          </template>
          <p v-if="sharing.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(sharing.error.value) }}</p>
          <DialogFooter>
            <Button variant="outline" @click="step = 'read'">Back</Button>
            <Button data-share-confirm :disabled="!sharing.data.value || act.isPending.value" @click="sharing.data.value && act.mutate({ run: () => shareSkill(openId!, sharing.data.value!.number) })">Share</Button>
          </DialogFooter>
        </template>

        <DialogFooter v-else-if="shown">
          <Button variant="outline" @click="step = 'read'">Keep it</Button>
          <Button variant="destructive" data-delete-confirm :disabled="act.isPending.value" @click="act.mutate({ run: () => deleteSkill(openId!), closes: true })">Delete</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
