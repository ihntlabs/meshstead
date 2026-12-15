<script setup lang="ts">
import { ListChecks, Plus } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { ApiError } from '@/shared/api/client'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import CreateListDialog from '../components/CreateListDialog.vue'
import ListDetailPanel from '../components/ListDetailPanel.vue'
import { useLists } from '../composables/useLists'

const {
  listsQuery,
  detailQuery,
  filteredLists,
  personalLists,
  roomLists,
  sharedRooms,
  selectedListId,
  roomFilter,
  scopeFilter,
  selectList,
  clearSelection,
  clearFilter,
  createMutation,
  renameMutation,
  deleteMutation,
  addItemMutation,
  updateItemMutation,
  deleteItemMutation,
  clearCompletedMutation,
} = useLists()

const createOpen = shallowRef(false)

const activeFilterLabel = computed(() => {
  if (roomFilter.value) {
    const roomName =
      sharedRooms.value.find((r) => r.id === roomFilter.value)?.name ??
      roomLists.value[0]?.roomName ??
      'selected room'
    return `Filtered to room: ${roomName}`
  }
  if (scopeFilter.value === 'person') return 'Filtered to personal lists'
  return null
})

const activeError = computed(
  () =>
    renameMutation.error.value ??
    deleteMutation.error.value ??
    addItemMutation.error.value ??
    updateItemMutation.error.value ??
    deleteItemMutation.error.value ??
    clearCompletedMutation.error.value,
)

const activeBusy = computed(
  () =>
    renameMutation.isPending.value ||
    deleteMutation.isPending.value ||
    addItemMutation.isPending.value ||
    updateItemMutation.isPending.value ||
    deleteItemMutation.isPending.value ||
    clearCompletedMutation.isPending.value,
)

function handleCreate(payload: { name: string; scope: 'person' | 'room'; roomId?: string | null }) {
  createMutation.mutate(payload, {
    onSuccess: () => {
      createOpen.value = false
    },
  })
}
</script>

<template>
  <AppShell>
    <div class="mx-auto flex h-full min-h-0 w-full max-w-6xl flex-1 flex-col gap-4 px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-4 sm:px-6 sm:pb-6 lg:pt-6">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="flex items-center gap-3">
          <NavButton />
          <div>
            <h1 class="font-serif text-2xl font-semibold tracking-tight">Shared Lists</h1>
            <p class="text-sm text-muted-foreground">Personal and room checklists shared with your agents.</p>
          </div>
        </div>
        <Button type="button" class="min-h-10" data-new-list @click="createOpen = true">
          <Plus class="mr-1.5 size-4" />
          New list
        </Button>
      </div>

    <div
      v-if="activeFilterLabel"
      data-lists-filter-bar
      class="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-border bg-muted/40 px-3 py-2 text-sm"
    >
      <Badge variant="secondary" data-lists-filter-chip>{{ activeFilterLabel }}</Badge>
      <Button type="button" variant="outline" size="sm" data-clear-lists-filter @click="clearFilter">
        Show all lists
      </Button>
    </div>

    <div v-if="listsQuery.isPending.value" class="grid gap-4 md:grid-cols-[18rem_1fr]">
      <Skeleton class="h-64 rounded-xl" />
      <Skeleton class="h-96 rounded-xl" />
    </div>

    <Alert v-else-if="listsQuery.isError.value" variant="destructive" data-lists-error>
      <AlertTitle>Couldn't load lists</AlertTitle>
      <AlertDescription class="flex flex-wrap items-center justify-between gap-3">
        <span>{{ listsQuery.error.value instanceof ApiError ? listsQuery.error.value.message : 'Something went wrong while loading your lists.' }}</span>
        <Button type="button" variant="outline" size="sm" @click="listsQuery.refetch()">Try again</Button>
      </AlertDescription>
    </Alert>

    <Empty v-else-if="filteredLists.length === 0" class="rounded-2xl border border-dashed border-border bg-card/50 p-10">
      <EmptyHeader>
        <EmptyMedia variant="icon">
          <ListChecks class="size-6" />
        </EmptyMedia>
        <EmptyTitle>{{ activeFilterLabel ? 'No lists in this view' : 'No lists yet' }}</EmptyTitle>
        <EmptyDescription>
          {{ activeFilterLabel ? 'No lists match the active filter. Show all lists or create a new one.' : 'Create a shopping, packing, or project checklist here, or ask an agent in chat to start one.' }}
        </EmptyDescription>
      </EmptyHeader>
      <div class="mt-4 flex flex-wrap items-center justify-center gap-2">
        <Button v-if="activeFilterLabel" type="button" variant="outline" @click="clearFilter">
          Show all lists
        </Button>
        <Button type="button" @click="createOpen = true">
          <Plus class="mr-1.5 size-4" />
          New list
        </Button>
      </div>
    </Empty>

    <div v-else class="grid min-h-0 flex-1 gap-4 md:grid-cols-[18rem_1fr]">
      <aside
        class="flex min-h-0 flex-col gap-4 overflow-y-auto rounded-2xl border border-border bg-card p-3"
        :class="selectedListId ? 'hidden md:flex' : 'flex'"
      >
        <section v-if="personalLists.length" class="flex flex-col gap-1">
          <p class="px-2 text-xs font-semibold tracking-wide text-muted-foreground uppercase">Personal</p>
          <button
            v-for="l in personalLists"
            :key="l.id"
            type="button"
            class="flex min-h-11 items-center justify-between gap-2 rounded-xl px-3 py-2 text-left text-sm transition-colors"
            :class="selectedListId === l.id ? 'bg-accent font-semibold text-accent-foreground' : 'hover:bg-accent/50'"
            @click="selectList(l.id)"
          >
            <span class="min-w-0 truncate">{{ l.name }}</span>
            <span class="shrink-0 text-xs text-muted-foreground tabular-nums">{{ l.doneCount }}/{{ l.totalCount }}</span>
          </button>
        </section>

        <section v-if="roomLists.length" class="flex flex-col gap-1">
          <p class="px-2 text-xs font-semibold tracking-wide text-muted-foreground uppercase">Shared rooms</p>
          <button
            v-for="l in roomLists"
            :key="l.id"
            type="button"
            class="flex min-h-11 items-center justify-between gap-2 rounded-xl px-3 py-2 text-left text-sm transition-colors"
            :class="selectedListId === l.id ? 'bg-accent font-semibold text-accent-foreground' : 'hover:bg-accent/50'"
            @click="selectList(l.id)"
          >
            <div class="min-w-0 flex-1">
              <p class="truncate">{{ l.name }}</p>
              <div class="flex items-center gap-1.5">
                <span class="truncate text-xs text-muted-foreground">{{ l.roomName ?? 'Room' }}</span>
                <Badge v-if="l.roomArchived" variant="outline" class="h-4 px-1 text-[0.65rem]">Archived</Badge>
              </div>
            </div>
            <span class="shrink-0 text-xs text-muted-foreground tabular-nums">{{ l.doneCount }}/{{ l.totalCount }}</span>
          </button>
        </section>
      </aside>

      <section
        class="flex min-h-0 flex-col rounded-2xl border border-border bg-card p-4 sm:p-5"
        :class="selectedListId ? 'flex' : 'hidden md:flex'"
      >
        <Skeleton v-if="selectedListId && detailQuery.isPending.value" class="h-64 rounded-xl" />
        <ListDetailPanel
          v-else-if="detailQuery.data.value"
          :list="detailQuery.data.value"
          :busy="activeBusy"
          :error="activeError"
          @back="clearSelection"
          @rename="(name) => renameMutation.mutate({ id: detailQuery.data.value!.id, name })"
          @delete-list="deleteMutation.mutate(detailQuery.data.value!.id)"
          @add-item="(text) => addItemMutation.mutate({ listId: detailQuery.data.value!.id, text })"
          @toggle-item="(item) => updateItemMutation.mutate({ listId: detailQuery.data.value!.id, itemId: item.id, input: { done: !item.done } })"
          @edit-item="(item, text) => updateItemMutation.mutate({ listId: detailQuery.data.value!.id, itemId: item.id, input: { text } })"
          @delete-item="(item) => deleteItemMutation.mutate({ listId: detailQuery.data.value!.id, itemId: item.id })"
          @clear-completed="clearCompletedMutation.mutate(detailQuery.data.value!.id)"
        />
        <div v-else class="grid flex-1 place-items-center text-sm text-muted-foreground">
          Select a list to view and check off items.
        </div>
      </section>
    </div>

    <CreateListDialog
      v-model:open="createOpen"
      :rooms="sharedRooms"
      :default-room-id="roomFilter"
      :busy="createMutation.isPending.value"
      :error="createMutation.error.value"
      @create="handleCreate"
    />
    </div>
  </AppShell>
</template>
