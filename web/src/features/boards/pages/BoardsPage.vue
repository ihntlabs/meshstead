<script setup lang="ts">
import { Ellipsis, Kanban, Plus, Search, Settings, SlidersHorizontal, Trash2 } from '@lucide/vue'
import { useEventListener } from '@vueuse/core'
import { computed, shallowRef, useTemplateRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import BoardColumn from '../components/BoardColumn.vue'
import BoardSettingsDialog from '../components/BoardSettingsDialog.vue'
import CardDetailDialog from '../components/CardDetailDialog.vue'
import CreateBoardDialog from '../components/CreateBoardDialog.vue'
import CreateCardDialog from '../components/CreateCardDialog.vue'
import MoveCardDialog from '../components/MoveCardDialog.vue'
import { useBoards } from '../composables/useBoards'
import {
  CARD_COLUMNS,
  CARD_PRIORITIES,
  type CardColumn,
  type CreateBoardInput,
  type CreateCardInput,
  type UpdateBoardSettingsInput,
  type WorkCard,
} from '../types'

const route = useRoute()
const router = useRouter()
const routeBoardId = computed(() => (typeof route.params.boardId === 'string' ? route.params.boardId : undefined))
const columnsStrip = useTemplateRef<HTMLElement>('columnsStrip')
const boardTablist = useTemplateRef<HTMLElement>('boardTablist')

const {
  boards,
  assignees,
  sharedRooms,
  selectedBoardId,
  boardsQuery,
  detailQuery,
  searchQuery,
  assigneeFilter,
  priorityFilter,
  cardsByColumn,
  busy,
  errorMessage,
  createBoardMutation,
  archiveBoardMutation,
  createCardMutation,
  updateCardMutation,
  moveCardMutation,
  assignCardMutation,
  commentCardMutation,
  deleteCardMutation,
  updateBoardSettingsMutation,
  dispatchCardMutation,
} = useBoards(routeBoardId)

const activeBoard = computed(() => boards.value.find((b) => b.id === selectedBoardId.value) ?? null)
const createBoardOpen = shallowRef(false)
const createCardOpen = shallowRef(false)
const boardSettingsOpen = shallowRef(false)
const createCardColumn = shallowRef<CardColumn>('Backlog')
const selectedCardId = shallowRef<string | null>(null)
const movingCardId = shallowRef<string | null>(null)
const activeMobileColumn = shallowRef<CardColumn>('Backlog')
const mobileFiltersOpen = shallowRef(false)
const confirmingArchiveBoard = shallowRef<{ id: string; name: string } | null>(null)
const activeFilterCount = computed(() =>
  (assigneeFilter.value !== 'all' ? 1 : 0) + (priorityFilter.value !== 'all' ? 1 : 0),
)

const selectedCard = computed<WorkCard | null>(() => {
  if (!selectedCardId.value) return null
  return detailQuery.data.value?.cards.find((c) => c.id === selectedCardId.value) ?? null
})

const movingCardContext = computed(() => {
  if (!movingCardId.value) return null
  for (const col of CARD_COLUMNS) {
    const list = cardsByColumn.value[col.id]
    const idx = list.findIndex((c) => c.id === movingCardId.value)
    if (idx >= 0) {
      return { card: list[idx]!, index: idx, columnCount: list.length }
    }
  }
  return null
})

// Support notification deep-links like /boards/:boardId?card=:cardId
watch(
  [() => route.query.card, () => detailQuery.data.value?.cards],
  ([cardParam, cards]) => {
    if (typeof cardParam === 'string' && cards?.some((c) => c.id === cardParam)) {
      selectedCardId.value = cardParam
    }
  },
  { immediate: true },
)

function selectBoard(boardId: string) {
  selectedBoardId.value = boardId
  void router.replace(`/boards/${boardId}`)
}

function onBoardTabKeydown(event: KeyboardEvent, index: number) {
  const list = boards.value
  if (list.length < 2) return
  let nextIndex: number | null = null
  if (event.key === 'ArrowRight') nextIndex = (index + 1) % list.length
  else if (event.key === 'ArrowLeft') nextIndex = (index - 1 + list.length) % list.length
  else if (event.key === 'Home') nextIndex = 0
  else if (event.key === 'End') nextIndex = list.length - 1
  if (nextIndex === null) return
  event.preventDefault()
  const nextBoard = list[nextIndex]
  if (!nextBoard) return
  selectBoard(nextBoard.id)
  const tabs = boardTablist.value?.querySelectorAll<HTMLElement>('[role="tab"]')
  tabs?.[nextIndex]?.focus()
}

function openCreateCard(column: CardColumn) {
  createCardColumn.value = column
  createCardOpen.value = true
}

function jumpToColumn(column: CardColumn) {
  activeMobileColumn.value = column
  const el = columnsStrip.value?.querySelector<HTMLElement>(`[data-board-column="${column}"]`)
  el?.scrollIntoView({ behavior: 'smooth', inline: 'start', block: 'nearest' })
}

function syncActiveMobileColumn() {
  const strip = columnsStrip.value
  if (!strip) return
  const cols = Array.from(strip.querySelectorAll<HTMLElement>('[data-board-column]'))
  if (!cols.length) return
  const stripRect = strip.getBoundingClientRect()
  const hasLayoutRects = cols.some((el) => el.getBoundingClientRect().width > 0)
  let closestCol: CardColumn | null = null
  let minDistance = Number.POSITIVE_INFINITY
  for (const el of cols) {
    const colId = el.dataset.boardColumn as CardColumn | undefined
    if (!colId) continue
    const distance = hasLayoutRects
      ? Math.abs(el.getBoundingClientRect().left - stripRect.left)
      : Math.abs(el.offsetLeft - strip.scrollLeft)
    if (distance < minDistance) {
      minDistance = distance
      closestCol = colId
    }
  }
  if (closestCol && closestCol !== activeMobileColumn.value) {
    activeMobileColumn.value = closestCol
  }
}

useEventListener(columnsStrip, 'scroll', syncActiveMobileColumn, { passive: true })

async function handleCreateBoard(payload: CreateBoardInput) {
  try {
    const { board } = await createBoardMutation.mutateAsync(payload)
    createBoardOpen.value = false
    await router.replace(`/boards/${board.id}`)
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not create board.')
  }
}

async function confirmArchiveBoard() {
  if (!confirmingArchiveBoard.value) return
  try {
    await archiveBoardMutation.mutateAsync(confirmingArchiveBoard.value.id)
    confirmingArchiveBoard.value = null
    toast.success('Board archived.')
    await router.replace('/boards')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not archive board.')
  }
}

async function handleCreateCard(payload: CreateCardInput) {
  if (!selectedBoardId.value) return
  try {
    await createCardMutation.mutateAsync({ boardId: selectedBoardId.value, input: payload })
    createCardOpen.value = false
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not create card.')
  }
}

function handleDropCard(cardId: string, column: CardColumn, rawPosition?: number) {
  if (!selectedBoardId.value) return
  const current = detailQuery.data.value?.cards.find((c) => c.id === cardId)
  if (!current) return

  let position = rawPosition
  if (current.column === column) {
    const siblings = cardsByColumn.value[column]
    const currentIndex = siblings.findIndex((c) => c.id === cardId)
    if (currentIndex === -1 || rawPosition === undefined) return
    const adjusted = rawPosition > currentIndex ? rawPosition - 1 : rawPosition
    if (adjusted === currentIndex) return
    position = adjusted
  }

  moveCardMutation.mutate({ boardId: selectedBoardId.value, cardId, input: { column, position } })
}

function handleMoveCard(cardId: string, column: CardColumn, position?: number, reason?: string | null) {
  if (!selectedBoardId.value) return
  moveCardMutation.mutate({ boardId: selectedBoardId.value, cardId, input: { column, position, reason } })
}

async function handleSaveSettings(payload: UpdateBoardSettingsInput) {
  if (!selectedBoardId.value) return
  try {
    await updateBoardSettingsMutation.mutateAsync({ boardId: selectedBoardId.value, input: payload })
    boardSettingsOpen.value = false
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not update board settings.')
  }
}

async function handleDeleteCard(cardId: string) {
  if (!selectedBoardId.value) return
  try {
    await deleteCardMutation.mutateAsync({ boardId: selectedBoardId.value, cardId })
    selectedCardId.value = null
    toast.success('Card deleted.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not delete card.')
  }
}
</script>

<template>
  <AppShell>
    <div class="flex min-h-0 flex-1 flex-col overflow-hidden">
      <header class="flex flex-col gap-3 border-b bg-background px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-3 sm:px-6 lg:pt-5">
        <div class="flex flex-wrap items-center justify-between gap-3">
          <div class="flex items-center gap-3">
            <NavButton />
            <div>
              <h1 class="font-serif text-2xl font-semibold tracking-tight">Work boards</h1>
              <p class="text-sm text-muted-foreground">Coordinate tasks across agents and members.</p>
            </div>
          </div>
          <div class="flex items-center gap-2">
            <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" data-new-board @click="createBoardOpen = true">
              <Plus class="mr-1.5 size-4" />
              New board
            </Button>
            <Button v-if="activeBoard" type="button" size="sm" class="pointer-coarse:min-h-11" data-new-card @click="openCreateCard('Backlog')">
              <Plus class="mr-1.5 size-4" />
              New card
            </Button>
          </div>
        </div>

        <div v-if="boards.length" class="flex flex-wrap items-center justify-between gap-2">
          <div ref="boardTablist" class="flex flex-wrap items-center gap-1.5" role="tablist" aria-label="Boards">
            <Button
              v-for="(board, idx) in boards"
              :key="board.id"
              type="button"
              role="tab"
              :aria-selected="board.id === selectedBoardId"
              :tabindex="board.id === selectedBoardId ? 0 : -1"
              size="sm"
              class="pointer-coarse:min-h-11"
              :variant="board.id === selectedBoardId ? 'secondary' : 'ghost'"
              @click="selectBoard(board.id)"
              @keydown="onBoardTabKeydown($event, idx)"
            >
              {{ board.name }}
              <span class="ml-1.5 text-xs text-muted-foreground tabular-nums">{{ board.totalCards }}</span>
            </Button>
          </div>

          <div class="flex w-full flex-wrap items-center gap-2 sm:w-auto">
            <div class="relative min-w-0 flex-1 sm:w-44 sm:flex-none">
              <Search class="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-muted-foreground" />
              <Input v-model="searchQuery" class="h-9 pl-8 text-sm pointer-coarse:min-h-11" placeholder="Filter cards..." />
            </div>
            <Button
              v-if="activeBoard"
              type="button"
              variant="outline"
              size="sm"
              data-mobile-filters-toggle
              :aria-expanded="mobileFiltersOpen"
              class="shrink-0 gap-1.5 sm:hidden pointer-coarse:min-h-11"
              @click="mobileFiltersOpen = !mobileFiltersOpen"
            >
              <SlidersHorizontal class="size-4" />
              Filters
              <span v-if="activeFilterCount > 0" class="rounded-full bg-primary/15 px-1.5 py-0.5 text-[0.65rem] font-semibold text-primary tabular-nums">
                {{ activeFilterCount }}
              </span>
            </Button>
            <DropdownMenu v-if="activeBoard">
              <DropdownMenuTrigger as-child>
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  data-mobile-board-actions
                  aria-label="Board actions"
                  class="size-9 shrink-0 sm:hidden pointer-coarse:size-11"
                  :disabled="busy"
                >
                  <Ellipsis class="size-4" />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" class="w-52">
                <DropdownMenuLabel class="text-xs font-normal text-muted-foreground">
                  Auto-dispatch: {{ activeBoard.settings.autoDispatch ? 'On' : 'Off' }}
                </DropdownMenuLabel>
                <DropdownMenuSeparator />
                <DropdownMenuItem class="pointer-coarse:min-h-11" @select="boardSettingsOpen = true">
                  <Settings class="mr-2 size-4" />
                  Board settings
                </DropdownMenuItem>
                <DropdownMenuItem
                  class="text-destructive focus:text-destructive pointer-coarse:min-h-11"
                  @select="activeBoard && (confirmingArchiveBoard = { id: activeBoard.id, name: activeBoard.name })"
                >
                  <Trash2 class="mr-2 size-4" />
                  Archive board
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>

            <div
              data-board-filters
              :class="mobileFiltersOpen ? 'grid w-full grid-cols-2 gap-2' : 'hidden'"
              class="sm:flex sm:w-auto sm:items-center sm:gap-2"
            >
              <Select v-model="assigneeFilter">
                <SelectTrigger aria-label="Filter by assignee" class="h-9 w-full rounded-xl text-sm sm:w-auto sm:min-w-[9.5rem] pointer-coarse:min-h-11">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="all">All assignees</SelectItem>
                  <SelectItem value="unassigned">Unassigned</SelectItem>
                  <SelectItem v-for="a in assignees" :key="`${a.kind}:${a.id}`" :value="a.id">
                    {{ a.displayName }}
                  </SelectItem>
                </SelectContent>
              </Select>
              <Select v-model="priorityFilter">
                <SelectTrigger aria-label="Filter by priority" class="h-9 w-full rounded-xl text-sm sm:w-auto sm:min-w-[8.5rem] pointer-coarse:min-h-11">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="all">All priorities</SelectItem>
                  <SelectItem v-for="p in CARD_PRIORITIES" :key="p" :value="p">{{ p }}</SelectItem>
                </SelectContent>
              </Select>
              <Button
                v-if="mobileFiltersOpen && activeFilterCount > 0"
                type="button"
                variant="ghost"
                size="sm"
                class="col-span-2 justify-self-start text-xs text-muted-foreground sm:hidden pointer-coarse:min-h-11"
                @click="assigneeFilter = 'all'; priorityFilter = 'all'"
              >
                Clear filters
              </Button>
            </div>

            <div class="hidden items-center gap-2 sm:flex">
              <span
                v-if="activeBoard"
                data-auto-dispatch-pill
                class="rounded-pill border px-2.5 py-1 text-xs font-medium text-muted-foreground"
              >
                Auto-dispatch: {{ activeBoard.settings.autoDispatch ? 'On' : 'Off' }}
              </span>
              <Button
                v-if="activeBoard"
                type="button"
                variant="outline"
                size="icon"
                class="size-9 pointer-coarse:size-11"
                aria-label="Board settings"
                data-board-settings-button
                :disabled="busy"
                @click="boardSettingsOpen = true"
              >
                <Settings class="size-4" />
              </Button>
              <Button
                v-if="activeBoard"
                type="button"
                variant="ghost"
                size="icon"
                class="size-9 text-muted-foreground hover:text-destructive pointer-coarse:size-11"
                aria-label="Archive board"
                data-archive-board
                :disabled="busy"
                @click="activeBoard && (confirmingArchiveBoard = { id: activeBoard.id, name: activeBoard.name })"
              >
                <Trash2 class="size-4" />
              </Button>
            </div>
          </div>
        </div>

        <nav
          v-if="activeBoard"
          data-mobile-column-nav
          aria-label="Jump to board column"
          class="-mx-1 flex items-center gap-1.5 overflow-x-auto px-1 pb-0.5 sm:hidden"
        >
          <Button
            v-for="col in CARD_COLUMNS"
            :key="col.id"
            type="button"
            size="sm"
            :variant="activeMobileColumn === col.id ? 'secondary' : 'outline'"
            :data-jump-column="col.id"
            class="min-h-9 shrink-0 rounded-pill px-3 text-xs pointer-coarse:min-h-11"
            @click="jumpToColumn(col.id)"
          >
            {{ col.label }}
            <span class="ml-1.5 text-muted-foreground tabular-nums">{{ cardsByColumn[col.id].length }}</span>
          </Button>
        </nav>
      </header>

      <p v-if="errorMessage" role="alert" class="mx-6 mt-3 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-2.5 text-sm font-semibold text-destructive">
        {{ errorMessage }}
      </p>

      <div ref="columnsStrip" class="min-h-0 flex-1 snap-x snap-mandatory overflow-auto p-4 sm:snap-none sm:p-6">
        <div v-if="boardsQuery.isPending.value" class="flex gap-4">
          <Skeleton v-for="n in 4" :key="n" class="h-64 w-72 shrink-0 rounded-2xl" />
        </div>

        <Empty v-else-if="!boards.length" data-boards-empty class="mx-auto max-w-md rounded-2xl border bg-card py-12 shadow-soft">
          <EmptyHeader>
            <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground">
              <Kanban class="size-5" />
            </EmptyMedia>
            <EmptyTitle class="font-serif text-lg font-semibold">No boards yet</EmptyTitle>
            <EmptyDescription>Create a board to track work across agents and members, or ask an agent to create cards in a thread.</EmptyDescription>
          </EmptyHeader>
          <div class="mt-4 flex justify-center">
            <Button type="button" @click="createBoardOpen = true">
              <Plus class="mr-1.5 size-4" />
              New board
            </Button>
          </div>
        </Empty>

        <div v-else class="flex min-h-full items-start gap-4 pb-4">
          <BoardColumn
            v-for="col in CARD_COLUMNS"
            :key="col.id"
            :column-id="col.id"
            :label="col.label"
            :description="col.description"
            :cards="cardsByColumn[col.id]"
            :busy="busy"
            @add-card="openCreateCard"
            @select-card="selectedCardId = $event.id"
            @drop-card="handleDropCard"
            @open-move="movingCardId = $event.id"
          />
        </div>
      </div>

      <CreateBoardDialog
        v-model:open="createBoardOpen"
        :shared-rooms="sharedRooms"
        :busy="busy"
        @submit="handleCreateBoard"
      />

      <CreateCardDialog
        v-model:open="createCardOpen"
        :initial-column="createCardColumn"
        :assignees="assignees"
        :busy="busy"
        @submit="handleCreateCard"
      />

      <CardDetailDialog
        :card="selectedCard"
        :assignees="assignees"
        :busy="busy"
        @close="selectedCardId = null"
        @update="(cardId, input) => selectedBoardId && updateCardMutation.mutate({ boardId: selectedBoardId, cardId, input })"
        @move="(cardId, input) => selectedBoardId && moveCardMutation.mutate({ boardId: selectedBoardId, cardId, input })"
        @assign="(cardId, input) => selectedBoardId && assignCardMutation.mutate({ boardId: selectedBoardId, cardId, input })"
        @comment="(cardId, body, notifyAssignee) => selectedBoardId && commentCardMutation.mutate({ boardId: selectedBoardId, cardId, body, notifyAssignee })"
        @dispatch="(cardId) => selectedBoardId && dispatchCardMutation.mutate({ boardId: selectedBoardId, cardId })"
        @delete="handleDeleteCard"
      />

      <BoardSettingsDialog
        v-model:open="boardSettingsOpen"
        :board="activeBoard"
        :assignees="assignees"
        :shared-rooms="sharedRooms"
        :busy="busy"
        @submit="handleSaveSettings"
      />

      <MoveCardDialog
        :card="movingCardContext?.card ?? null"
        :index="movingCardContext?.index ?? 0"
        :column-count="movingCardContext?.columnCount ?? 1"
        :busy="busy"
        @close="movingCardId = null"
        @move-card="(cardId, column, position, reason) => { movingCardId = null; handleMoveCard(cardId, column, position, reason) }"
      />

      <ConfirmDialog
        :open="confirmingArchiveBoard !== null"
        :title="`Archive ${confirmingArchiveBoard?.name ?? 'board'}?`"
        description="This archives the board and hides it from active work boards."
        confirm-label="Archive board"
        confirming-label="Archiving…"
        confirm-test-id="confirm-archive-board"
        :busy="archiveBoardMutation.isPending.value"
        @update:open="(open) => { if (!open) confirmingArchiveBoard = null }"
        @confirm="confirmArchiveBoard"
      />
    </div>
  </AppShell>
</template>
