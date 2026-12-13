<script setup lang="ts">
import { CornerDownLeft, SlidersHorizontal, Users } from '@lucide/vue'
import { Empty, EmptyContent, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { PresenceStatus } from '../types'
import type { AdminStarter, Starter } from '../lib/starters'

/** An empty conversation is an invitation: who is here, and a few things worth asking. Picking one fills the composer; it doesn't send. */
defineProps<{
  roomName: string
  shared?: boolean
  direct?: boolean
  directPresence?: PresenceStatus
  agentNames: string[]
  starters: Starter[]
  adminStarters?: AdminStarter[]
}>()
defineEmits<{ pick: [text: string] }>()
</script>

<template>
  <Empty class="empty-in my-auto flex-none gap-5 border-0 px-2 pt-4 pb-10">
    <EmptyHeader class="gap-2">
      <EmptyMedia>
        <span v-if="shared" class="grid size-14 place-items-center rounded-person bg-avatar-person text-avatar-person-foreground" aria-hidden="true"><Users class="size-6" /></span>
        <SpeakerAvatar v-else-if="direct" :name="roomName" size="lg" :presence="directPresence" />
        <SpeakerAvatar v-else :name="roomName" agent size="lg" />
      </EmptyMedia>
      <EmptyTitle class="font-serif text-2xl font-semibold tracking-[-0.01em] text-foreground">
        {{ roomName }}
      </EmptyTitle>
      <EmptyDescription class="max-w-sm text-[0.9375rem] leading-relaxed text-muted-foreground">
        <template v-if="shared && agentNames.length">Mention {{ agentNames.join(' or ') }} to include an agent.</template>
        <template v-else-if="shared">Start a thread in {{ roomName }}.</template>
        <template v-else-if="direct">Direct message with {{ roomName }}.</template>
        <template v-else>Start a conversation with {{ roomName }}.</template>
      </EmptyDescription>
    </EmptyHeader>
    <EmptyContent v-if="adminStarters?.length || starters.length" class="flex w-full max-w-md flex-col gap-4">
      <div
        v-if="adminStarters?.length"
        data-admin-starters
        class="flex w-full flex-col gap-2 rounded-2xl border border-primary/20 bg-primary/5 p-3.5 text-left"
      >
        <div class="flex items-center gap-1.5 text-xs font-semibold text-primary">
          <SlidersHorizontal class="size-3.5 shrink-0" aria-hidden="true" />
          <span>Finish setting up in chat</span>
        </div>
        <div class="flex flex-wrap gap-2" role="group" aria-label="Workspace setup quick actions">
          <button
            v-for="chip in adminStarters"
            :key="chip.key"
            type="button"
            :data-admin-starter="chip.key"
            class="inline-flex min-h-10 items-center rounded-pill border border-border bg-card px-3.5 py-2 text-xs font-semibold text-card-foreground shadow-soft transition-[border-color,background-color] hover:border-primary/45 hover:bg-accent/50 pointer-coarse:min-h-11"
            @click="$emit('pick', chip.text)"
          >
            {{ chip.label }}
          </button>
        </div>
      </div>

      <ul v-if="starters.length" class="flex w-full flex-col gap-2" aria-label="Suggested prompts">
        <li v-for="(starter, i) in starters" :key="starter.text" class="starter" :style="{ '--i': i }">
          <button
            type="button"
            data-starter
            class="group/starter flex min-h-12 w-full items-center gap-3 rounded-2xl border bg-card px-4 py-2.5 text-left text-[0.9375rem] font-semibold text-card-foreground shadow-soft transition-[border-color,translate,box-shadow] hover:-translate-y-px hover:border-primary/40 hover:shadow-lift active:translate-y-0"
            @click="$emit('pick', starter.text)"
          >
            <span class="min-w-0 flex-1">{{ starter.label }}</span>
            <CornerDownLeft class="size-4 shrink-0 text-muted-foreground transition-colors group-hover/starter:text-primary" aria-hidden="true" />
          </button>
        </li>
      </ul>
    </EmptyContent>
  </Empty>
</template>

<style scoped>
/* One arrival: the greeting settles, then the ideas follow one after another. */
.empty-in { animation: rise-in var(--motion-slow) var(--ease-settle) both; }
.starter { animation: rise-in var(--motion-slow) var(--ease-settle) both; animation-delay: calc(120ms + var(--i) * 60ms); }
</style>
