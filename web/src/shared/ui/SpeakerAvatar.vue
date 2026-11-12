<script setup lang="ts">
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'

/**
 * Who is speaking, at a glance: people are fern circles, agents are honey squircles.
 * Decorative: the name is always written next to it.
 */
const props = withDefaults(defineProps<{ name: string; agent?: boolean; size?: 'sm' | 'md' }>(), { size: 'md' })
const initial = computed(() => props.name.trim().slice(0, 1).toUpperCase() || '?')
</script>

<template>
  <span
    aria-hidden="true"
    :class="cn(
      'grid shrink-0 place-items-center font-bold select-none',
      size === 'sm' ? 'size-7 text-[0.8rem]' : 'size-9 text-[0.95rem]',
      agent
        ? 'rounded-agent bg-avatar-agent text-avatar-agent-foreground'
        : 'rounded-person bg-avatar-person text-avatar-person-foreground',
    )"
  >{{ initial }}</span>
</template>
