<script setup lang="ts">
import { CornerDownLeft, Users } from '@lucide/vue'
import { Empty, EmptyContent, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { Starter } from '../lib/starters'

/** An empty conversation is an invitation: who is here, and a few things worth asking. Picking one fills the composer; it doesn't send. */
defineProps<{ roomName: string; shared?: boolean; direct?: boolean; agentNames: string[]; starters: Starter[] }>()
defineEmits<{ pick: [text: string] }>()
</script>

<template>
  <Empty class="empty-in my-auto flex-none gap-5 border-0 px-2 pt-4 pb-10">
    <EmptyHeader class="gap-2">
      <EmptyMedia>
        <span v-if="shared" class="grid size-14 place-items-center rounded-person bg-avatar-person text-avatar-person-foreground" aria-hidden="true"><Users class="size-6" /></span>
        <SpeakerAvatar v-else-if="direct" :name="roomName" size="lg" />
        <SpeakerAvatar v-else :name="roomName" agent size="lg" />
      </EmptyMedia>
      <EmptyTitle class="font-serif text-2xl font-semibold tracking-[-0.01em] text-foreground">
        {{ shared ? `A fresh page in ${roomName}` : `Say hello to ${roomName}` }}
      </EmptyTitle>
      <EmptyDescription class="max-w-sm text-[0.9375rem] leading-relaxed text-muted-foreground">
        <template v-if="shared && agentNames.length">Everyone in this room sees what's said here. Mention {{ agentNames.join(' or ') }} to bring them in.</template>
        <template v-else-if="shared">Everyone in this room sees what's said here.</template>
        <template v-else-if="direct">A direct conversation between just the two of you.</template>
        <template v-else>Ask a question or hand over a chore. {{ roomName }} checks with you before doing anything that can't be undone.</template>
      </EmptyDescription>
    </EmptyHeader>
    <EmptyContent v-if="starters.length" class="w-full max-w-md">
      <ul class="flex w-full flex-col gap-2" aria-label="Ideas to start with">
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
