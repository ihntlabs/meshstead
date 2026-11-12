<script setup lang="ts">
import { computed } from 'vue'
import { cn } from '@/shared/lib/utils'

/**
 * Who is speaking, at a glance: people are fern circles, agents are honey squircles.
 * `working` lights a small ember on the corner while an agent is answering.
 * Decorative: the name (and any status) is always written next to it.
 */
const props = withDefaults(defineProps<{ name: string; agent?: boolean; size?: 'sm' | 'md' | 'lg'; working?: boolean }>(), { size: 'md' })
const initial = computed(() => props.name.trim().slice(0, 1).toUpperCase() || '?')
const sizes = { sm: 'size-7 text-[0.8rem]', md: 'size-9 text-[0.95rem]', lg: 'size-14 text-[1.4rem]' }
</script>

<template>
  <span aria-hidden="true" class="relative inline-grid shrink-0">
    <span
      :class="cn(
        'grid place-items-center font-bold select-none',
        sizes[size],
        agent
          ? 'rounded-agent bg-avatar-agent text-avatar-agent-foreground'
          : 'rounded-person bg-avatar-person text-avatar-person-foreground',
      )"
    >{{ initial }}</span>
    <Transition name="ember">
      <span v-if="working" class="ember" />
    </Transition>
  </span>
</template>
