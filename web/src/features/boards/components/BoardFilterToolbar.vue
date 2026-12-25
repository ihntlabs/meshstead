<script setup lang="ts">
import { Ellipsis, Search, Settings, SlidersHorizontal, Trash2 } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { Button } from '@/shared/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { CARD_PRIORITIES, type BoardSummary, type CardAssignee } from '../types'

defineProps<{
  activeBoard: BoardSummary | null
  assignees: CardAssignee[]
  busy: boolean
}>()

const emit = defineEmits<{
  openSettings: []
  archiveBoard: []
}>()

const searchQuery = defineModel<string>('searchQuery', { required: true })
const assigneeFilter = defineModel<string>('assigneeFilter', { required: true })
const priorityFilter = defineModel<string>('priorityFilter', { required: true })

const mobileFiltersOpen = shallowRef(false)
const activeFilterCount = computed(() =>
  (assigneeFilter.value !== 'all' ? 1 : 0) + (priorityFilter.value !== 'all' ? 1 : 0),
)
</script>

<template>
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
        <DropdownMenuItem class="pointer-coarse:min-h-11" @select="emit('openSettings')">
          <Settings class="mr-2 size-4" />
          Board settings
        </DropdownMenuItem>
        <DropdownMenuItem
          class="text-destructive focus:text-destructive pointer-coarse:min-h-11"
          @select="emit('archiveBoard')"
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
        @click="emit('openSettings')"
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
        @click="emit('archiveBoard')"
      >
        <Trash2 class="size-4" />
      </Button>
    </div>
  </div>
</template>
