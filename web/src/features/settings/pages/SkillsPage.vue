<script setup lang="ts">
import { BookOpen, Plus, Upload } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, defineAsyncComponent, ref, useId, watch } from 'vue'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import SkillDetailDialog from '../components/SkillDetailDialog.vue'
import SkillImportDialog from '../components/SkillImportDialog.vue'
const SkillCreateDialog = defineAsyncComponent(() => import('../components/SkillCreateDialog.vue'))
import { listSharedSkills, listSkillChanges, listSkills, markSkillsSeen, type RecentSkillChange, type SkillRow, undoSkillChange } from '../skillsApi'

const SHARED_SCOPE = '__shared__'
const agentSelectId = useId()

const queryClient = useQueryClient()
const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agent = ref('')
watch(
  agents.data,
  (list) => {
    if (!agent.value && list !== undefined) agent.value = list[0]?.id ?? SHARED_SCOPE
  },
  { immediate: true },
)

const isSharedScope = computed(() => agent.value === SHARED_SCOPE)

const list = useQuery({
  queryKey: computed(() => keys.skills.of(agent.value)),
  queryFn: () => (isSharedScope.value ? listSharedSkills() : listSkills(agent.value)),
  enabled: computed(() => agent.value !== ''),
})

// What changed lately, and, once it has been shown, that the person has seen it (as far as it was shown: what came since stays new).
const recent = useQuery({
  queryKey: computed(() => keys.skills.changes(agent.value)),
  queryFn: async () => ({ of: agent.value, ...(await listSkillChanges(agent.value)) }),
  enabled: computed(() => agent.value !== '' && !isSharedScope.value),
})
watch(
  recent.data,
  async (now) => {
    if (!now?.newest || now.unread === 0) return
    await markSkillsSeen(now.of, now.newest).catch(() => {})
    void queryClient.invalidateQueries({ queryKey: keys.skills.unread() })
  },
  { flush: 'post' },
)

const did = (c: RecentSkillChange) =>
  ({ Deleted: 'Removed', Shared: 'Shared', Restored: 'Restored', Created: 'Saved', Imported: 'Saved', Forked: 'Saved' })[c.kind] ?? 'Updated'
/** Undo puts back what was there before a change, so only a skill's newest change offers it. */
const newestOf = (c: RecentSkillChange) => (recent.data.value?.changes ?? []).every((o) => o.skillId !== c.skillId || o.number <= c.number)

const act = useMutation({
  mutationFn: ({ run }: { run: () => Promise<unknown> }) => run(),
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.skills.root() }),
})

const openId = ref<string | null>(null)
const openInitialStep = ref<'read' | 'share'>('read')
const createOpen = ref(false)
const importOpen = ref(false)

function show(id: string) {
  openInitialStep.value = 'read'
  openId.value = id
}
function share(id: string) {
  openInitialStep.value = 'share'
  openId.value = id
}
function close() {
  openId.value = null
  openInitialStep.value = 'read'
}

const reachRank = (reach: SkillRow['reach']) => (reach === 'library' ? 0 : 1)

type SkillGroup = {
  name: string
  primary: SkillRow
  rows: SkillRow[]
  extraCount: number
  extraLabel: string
}

const groupedSkills = computed<SkillGroup[]>(() => {
  const skills = list.data.value?.skills ?? []
  const byName = new Map<string, SkillRow[]>()
  for (const row of skills) {
    const existing = byName.get(row.name)
    if (existing) existing.push(row)
    else byName.set(row.name, [row])
  }
  const groups: SkillGroup[] = []
  for (const [name, rows] of byName.entries()) {
    const sorted = rows.toSorted((a, b) => reachRank(a.reach) - reachRank(b.reach))
    const primary = sorted[0]!
    const extras = sorted.slice(1)
    const allExtraRooms = extras.every((r) => r.reach === 'room')
    const extraCount = extras.length
    const extraLabel = allExtraRooms
      ? `+ ${extraCount} thread ${extraCount === 1 ? 'copy' : 'copies'}`
      : `+ ${extraCount} other ${extraCount === 1 ? 'copy' : 'copies'}`
    groups.push({ name, primary, rows: sorted, extraCount, extraLabel })
  }
  return groups
})

const openGroupRows = computed<SkillRow[]>(() => {
  if (!openId.value) return []
  return groupedSkills.value.find((g) => g.rows.some((r) => r.id === openId.value))?.rows ?? []
})

const agentDisplayName = (id: string) => agents.data.value?.find((a) => a.id === id)?.displayName ?? id
const agentName = computed(() =>
  isSharedScope.value ? 'Shared library' : agentDisplayName(agent.value) || 'this agent',
)
const allChats = computed(() => `all ${agentName.value} threads`)
const libraryBadge = (row: SkillRow) => {
  const shared = row.sharedAgents ?? []
  if (row.allAgents) return 'Shared · All agents'
  if (shared.length === 1) return `Shared · ${agentDisplayName(shared[0]!)}`
  return `Shared · ${shared.length} ${shared.length === 1 ? 'agent' : 'agents'}`
}
const copied = (row: SkillRow) =>
  row.sharedVersion === null ? '' : ` · shared in library${row.sharedVersion < row.version ? ' · updated since' : ''}`
const where = (row: SkillRow) => {
  if (row.reach === 'library') return libraryBadge(row)
  return `${row.private ? 'Private thread' : `In ${row.roomName ?? 'a room'}`}${copied(row)}`
}
const who = (c: RecentSkillChange) => c.personName ?? (c.by === 'Person' ? 'Someone' : c.by === 'Reviewer' ? 'the reviewer' : c.by)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const isHighFriction = (row: SkillRow) => (row.frictionUseCount ?? 0) >= 2 && (row.frictionUseCount ?? 0) * 2 >= (row.useCount ?? 1)
const usageText = (row: SkillRow) => {
  const uses = row.useCount ?? 0
  if (uses <= 0) return ''
  return ` · used ${uses}×${row.lastUsedAt ? ` · last used ${date(row.lastUsedAt)}` : ''}`
}
const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
const error = computed(() => (list.error.value ? message(list.error.value) : null))
</script>

<template>
  <AdminPage title="Skills" description="Repeatable skills learned by agents or imported into your threads.">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div class="flex w-full max-w-xs flex-col gap-1.5">
        <Label :for="agentSelectId" class="text-sm font-semibold">Agent</Label>
        <Select v-model="agent" @update:model-value="close">
          <SelectTrigger :id="agentSelectId" data-agent class="w-full">
            <SelectValue placeholder="Select an agent" />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value="__shared__">Shared library</SelectItem>
            <SelectItem v-for="a in agents.data.value ?? []" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
          </SelectContent>
        </Select>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button size="sm" class="min-h-9 pointer-coarse:min-h-11" data-create-skill-open :disabled="!agent || (isSharedScope && !isAdmin)" @click="createOpen = true">
          <Plus class="mr-1.5 size-4" />
          New skill
        </Button>
        <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-import-open :disabled="!agent || (isSharedScope && !isAdmin)" @click="importOpen = true">
          <Upload class="mr-1.5 size-4" />
          Import skill
        </Button>
      </div>
    </div>

    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div v-if="list.isLoading.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading skills">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <template v-else-if="list.data.value">
      <Empty v-if="!groupedSkills.length && !list.data.value.bundled.length" data-empty>
        <EmptyHeader>
          <EmptyMedia variant="icon"><BookOpen /></EmptyMedia>
          <EmptyTitle>No skills yet</EmptyTitle>
          <EmptyDescription>{{ isSharedScope ? 'Skills shared across agents appear here.' : 'Skills saved by this agent appear here.' }}</EmptyDescription>
        </EmptyHeader>
      </Empty>
      <ul class="flex flex-col gap-3">
        <li v-for="group in groupedSkills" :key="group.name" data-skill>
          <button type="button" class="flex w-full flex-col gap-1 rounded-2xl border bg-card p-4 text-left shadow-soft" @click="show(group.primary.id)">
            <div class="flex flex-wrap items-center gap-2">
              <span class="text-[0.9375rem] font-semibold break-words text-foreground">{{ group.primary.name }}</span>
              <Badge v-if="group.primary.reach === 'library'" variant="secondary" data-shared-badge>{{ libraryBadge(group.primary) }}</Badge>
              <Badge v-if="group.extraCount > 0" variant="outline" data-extra-copies>{{ group.extraLabel }}</Badge>
              <Badge
                v-if="isHighFriction(group.primary)"
                data-friction-badge
                variant="outline"
                class="border-status-warning/40 bg-status-warning/10 text-status-warning"
              >
                Needs review · {{ group.primary.frictionUseCount }}/{{ group.primary.useCount }} friction
              </Badge>
            </div>
            <span class="text-sm break-words text-muted-foreground">{{ group.primary.description }}</span>
            <span data-where class="text-sm text-muted-foreground">{{ where(group.primary) }} · changed {{ date(group.primary.lastChangeAt) }}{{ usageText(group.primary) }}</span>
          </button>
        </li>
        <li v-for="b in list.data.value.bundled" :key="b.name" data-bundled class="rounded-2xl border bg-card p-4 shadow-soft">
          <p class="text-[0.9375rem] font-semibold">{{ b.name }}</p>
          <p class="text-sm text-muted-foreground">{{ b.description }} · Built-in</p>
        </li>
      </ul>
      <p v-if="list.data.value.hiddenCount" data-hidden class="text-sm text-muted-foreground">{{ list.data.value.hiddenCount }} more room skills hidden.</p>
    </template>

    <section v-if="!isSharedScope && recent.data.value && (recent.data.value.changes.length || recent.data.value.ready.length)" data-recent class="flex flex-col gap-2">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Recent changes</h2>
      <p v-for="r in recent.data.value.ready" :key="`ready-${r.skillId}`" data-ready class="flex items-center justify-between gap-3 text-sm">
        <span class="min-w-0 break-words">{{ r.name }} is ready to share across {{ allChats }}.</span>
        <Button variant="outline" size="sm" @click="share(r.skillId)">Use in {{ allChats }}</Button>
      </p>
      <p v-for="c in recent.data.value.changes" :key="c.changeId" data-recent-change class="flex items-center justify-between gap-3 text-sm">
        <span class="min-w-0 break-words">
          {{ c.name }}: {{ did(c) }} by {{ who(c) }}, {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}<template v-if="c.evidence === 'PersonCorrection'">, citing a person's message</template><template v-if="c.replacedCorrection">, replacing a person's correction</template>
          <span v-if="c.citedLine" class="block text-muted-foreground">“{{ c.citedLine }}”</span>
        </span>
        <Button v-if="c.canUndo && !c.undone && newestOf(c)" variant="outline" size="sm" data-recent-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
      </p>
      <p v-if="act.error.value && openId === null" data-recent-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>
    </section>

    <SkillDetailDialog
      :open-id="openId"
      :initial-step="openInitialStep"
      :group-rows="openGroupRows"
      :agent-id="agent"
      :agent-name="agentName"
      :agents="agents.data.value ?? []"
      :is-admin="isAdmin"
      @select-id="(id) => { openInitialStep = 'read'; openId = id }"
      @close="close"
    />

    <SkillCreateDialog
      :open="createOpen"
      :agent="agent"
      :agent-name="agentName"
      :agents="agents.data.value ?? []"
      :is-admin="isAdmin"
      @update:open="(v) => { createOpen = v }"
    />

    <SkillImportDialog
      :open="importOpen"
      :agent="agent"
      :agent-name="agentName"
      :agents="agents.data.value ?? []"
      :is-admin="isAdmin"
      @update:open="(v) => { importOpen = v }"
    />
  </AdminPage>
</template>
