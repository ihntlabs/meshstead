<script setup lang="ts">
import { AtSign, BellOff, Crown, Ellipsis, MessageSquare, UserMinus } from '@lucide/vue'
import { computed } from 'vue'
import AgentTag from '@/shared/ui/AgentTag.vue'
import { Button } from '@/shared/ui/button'
import {
  ContextMenu,
  ContextMenuContent,
  ContextMenuItem,
  ContextMenuSeparator,
  ContextMenuTrigger,
} from '@/shared/ui/context-menu'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { PresenceStatus } from '../types'

export type MemberRowAction = {
  id: 'message' | 'mention' | 'dismiss' | 'transfer' | 'remove'
  label: string
  variant?: 'default' | 'destructive'
}

const props = defineProps<{
  kind: 'person' | 'agent'
  memberId: string
  displayName: string
  presence?: PresenceStatus
  working?: boolean
  listening?: boolean
  roleLabel?: string | null
  badge?: string | null
  isSelf?: boolean
  muted?: boolean
  actions: MemberRowAction[]
}>()

const emit = defineEmits<{ action: [id: MemberRowAction['id']] }>()

const hasManageDivider = computed(() => {
  const hasTop = props.actions.some((a) => a.id === 'message' || a.id === 'mention' || a.id === 'dismiss')
  const hasBottom = props.actions.some((a) => a.id === 'transfer' || a.id === 'remove')
  return hasTop && hasBottom
})

const topActions = computed(() => props.actions.filter((a) => a.id === 'message' || a.id === 'mention' || a.id === 'dismiss'))
const manageActions = computed(() => props.actions.filter((a) => a.id === 'transfer' || a.id === 'remove'))
</script>

<template>
  <ContextMenu v-if="actions.length">
    <ContextMenuTrigger as-child>
      <div
        class="group flex items-center gap-2.5 rounded-xl px-2 py-1.5 transition-colors hover:bg-muted/60"
        :class="muted ? 'opacity-75 hover:opacity-100' : ''"
        :data-member-row="`${kind}:${memberId}`"
      >
        <SpeakerAvatar
          :name="displayName"
          :agent="kind === 'agent'"
          size="sm"
          :working="kind === 'agent' ? working : false"
          :presence="kind === 'person' ? presence : undefined"
        />
        <div class="min-w-0 flex-1">
          <div class="flex items-center gap-1.5">
            <span class="truncate text-sm font-medium">{{ displayName }}</span>
            <span v-if="isSelf" class="shrink-0 text-xs text-muted-foreground">(you)</span>
            <span
              v-if="badge"
              class="shrink-0 rounded-pill border border-border/80 bg-muted/70 px-1.5 text-[0.65rem] leading-4 font-semibold text-muted-foreground"
            >{{ badge }}</span>
            <AgentTag v-if="kind === 'agent'" class="shrink-0" />
          </div>
          <p v-if="roleLabel" class="truncate text-xs text-muted-foreground">{{ roleLabel }}</p>
        </div>
        <DropdownMenu>
          <DropdownMenuTrigger as-child>
            <Button
              type="button"
              variant="ghost"
              size="icon-xs"
              class="shrink-0 rounded-pill opacity-60 transition-opacity group-hover:opacity-100 focus-visible:opacity-100 pointer-coarse:min-h-11 pointer-coarse:min-w-11 pointer-coarse:opacity-100"
              :aria-label="`Actions for ${displayName}`"
              :data-member-menu="`${kind}:${memberId}`"
            >
              <Ellipsis class="size-3.5" />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" class="w-48">
            <DropdownMenuItem v-for="item in topActions" :key="item.id" @select="emit('action', item.id)">
              <MessageSquare v-if="item.id === 'message'" />
              <AtSign v-else-if="item.id === 'mention'" />
              <BellOff v-else-if="item.id === 'dismiss'" />
              {{ item.label }}
            </DropdownMenuItem>
            <DropdownMenuSeparator v-if="hasManageDivider" />
            <DropdownMenuItem v-for="item in manageActions" :key="item.id" :variant="item.variant" @select="emit('action', item.id)">
              <Crown v-if="item.id === 'transfer'" />
              <UserMinus v-else-if="item.id === 'remove'" />
              {{ item.label }}
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    </ContextMenuTrigger>
    <ContextMenuContent class="w-48">
      <ContextMenuItem v-for="item in topActions" :key="item.id" @select="emit('action', item.id)">
        <MessageSquare v-if="item.id === 'message'" />
        <AtSign v-else-if="item.id === 'mention'" />
        <BellOff v-else-if="item.id === 'dismiss'" />
        {{ item.label }}
      </ContextMenuItem>
      <ContextMenuSeparator v-if="hasManageDivider" />
      <ContextMenuItem v-for="item in manageActions" :key="item.id" :variant="item.variant" @select="emit('action', item.id)">
        <Crown v-if="item.id === 'transfer'" />
        <UserMinus v-else-if="item.id === 'remove'" />
        {{ item.label }}
      </ContextMenuItem>
    </ContextMenuContent>
  </ContextMenu>

  <div
    v-else
    class="flex items-center gap-2.5 rounded-xl px-2 py-1.5"
    :class="muted ? 'opacity-75' : ''"
    :data-member-row="`${kind}:${memberId}`"
  >
    <SpeakerAvatar
      :name="displayName"
      :agent="kind === 'agent'"
      size="sm"
      :working="kind === 'agent' ? working : false"
      :presence="kind === 'person' ? presence : undefined"
    />
    <div class="min-w-0 flex-1">
      <div class="flex items-center gap-1.5">
        <span class="truncate text-sm font-medium">{{ displayName }}</span>
        <span v-if="isSelf" class="shrink-0 text-xs text-muted-foreground">(you)</span>
        <span
          v-if="badge"
          class="shrink-0 rounded-pill border border-border/80 bg-muted/70 px-1.5 text-[0.65rem] leading-4 font-semibold text-muted-foreground"
        >{{ badge }}</span>
        <AgentTag v-if="kind === 'agent'" class="shrink-0" />
      </div>
      <p v-if="roleLabel" class="truncate text-xs text-muted-foreground">{{ roleLabel }}</p>
    </div>
  </div>
</template>
