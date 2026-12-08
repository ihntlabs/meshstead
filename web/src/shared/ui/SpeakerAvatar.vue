<script setup lang="ts">
import { computed } from 'vue'
import type { PresenceStatus } from '@/features/chat/types'
import { cn } from '@/shared/lib/utils'

/**
 * Who is speaking, at a glance: people are fern circles, agents are honey squircles.
 * `working` lights a small ember on the corner while an agent is answering.
 * `presence` shows a live online/away dot on a person's avatar when connected.
 * Decorative: the name (and any status) is always written next to it.
 */
const props = withDefaults(defineProps<{ name: string; agent?: boolean; size?: 'sm' | 'md' | 'lg'; working?: boolean; presence?: PresenceStatus }>(), { size: 'md' })
const initial = computed(() => props.name.trim().slice(0, 1).toUpperCase() || '?')
const sizes = { sm: 'size-7 text-[0.8rem]', md: 'size-9 text-[0.95rem]', lg: 'size-14 text-[1.4rem]' }
</script>

<template>
  <!-- The root carries the size, so a stretching flex row can't pull the ember away from the corner. -->
  <span aria-hidden="true" :class="cn('relative inline-grid shrink-0', sizes[size])">
    <span
      :class="cn(
        'grid size-full place-items-center font-bold select-none',
        agent
          ? 'rounded-agent bg-avatar-agent text-avatar-agent-foreground'
          : 'rounded-person bg-avatar-person text-avatar-person-foreground',
      )"
    >{{ initial }}</span>
    <Transition name="ember">
      <span v-if="working" class="ember" />
      <span
        v-else-if="!agent && (presence === 'online' || presence === 'away')"
        class="presence-dot"
        :class="size === 'sm' ? 'presence-dot-sm' : size === 'lg' ? 'presence-dot-lg' : ''"
        :data-presence="presence"
      />
    </Transition>
  </span>
</template>
