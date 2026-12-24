<script setup lang="ts">
import { Globe, Lock, Settings2, Users } from '@lucide/vue'
import { computed } from 'vue'
import { shortWhen } from '@/shared/lib/time'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { resolveAppIcon, scopeLabel } from '../lib/appIcons'
import type { AppSummaryView } from '../types'

const props = defineProps<{
  app: AppSummaryView
}>()

const emit = defineEmits<{
  open: [appId: string]
  settings: [appId: string]
}>()

const iconComponent = computed(() => resolveAppIcon(props.app.icon))
const scopeIcon = computed(() => {
  if (props.app.scopeKind === 'Personal') return Lock
  if (props.app.scopeKind === 'Org') return Globe
  return Users
})
const formattedScope = computed(() => scopeLabel(props.app.scopeKind, props.app.groupNames))
const updatedLabel = computed(() => shortWhen(props.app.updatedAt))
</script>

<template>
  <article
    class="group flex flex-col gap-3 rounded-2xl border border-border bg-card p-4 transition-colors hover:border-primary/40 hover:bg-card"
    :data-app-card="app.slug"
  >
    <div class="flex items-start justify-between gap-2">
      <button
        type="button"
        class="flex min-w-0 flex-1 items-start gap-3 rounded-xl text-left focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
        :data-open-app="app.id"
        @click="emit('open', app.id)"
      >
        <div class="flex size-10 shrink-0 items-center justify-center rounded-xl bg-primary/10 text-primary">
          <component :is="iconComponent" class="size-5" aria-hidden="true" />
        </div>
        <div class="min-w-0 flex-1">
          <h3 class="truncate font-serif text-base font-semibold leading-snug text-foreground">
            {{ app.name }}
          </h3>
          <p class="mt-0.5 line-clamp-2 text-sm text-muted-foreground">
            {{ app.description || 'No description yet.' }}
          </p>
        </div>
      </button>

      <Button
        v-if="app.canManage"
        type="button"
        variant="ghost"
        size="icon-sm"
        class="shrink-0 text-muted-foreground hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-11"
        :aria-label="`Settings for ${app.name}`"
        :data-app-settings="app.id"
        @click="emit('settings', app.id)"
      >
        <Settings2 class="size-4" aria-hidden="true" />
      </Button>
    </div>

    <div class="mt-auto flex flex-wrap items-center justify-between gap-2 border-t border-border/60 pt-3 text-xs text-muted-foreground">
      <div class="flex flex-wrap items-center gap-1.5">
        <Badge variant="secondary" class="inline-flex items-center gap-1 px-2 py-0.5 font-normal">
          <component :is="scopeIcon" class="size-3 shrink-0" aria-hidden="true" />
          <span class="max-w-32 truncate">{{ formattedScope }}</span>
        </Badge>
        <span class="font-mono text-[0.7rem] tabular-nums">v{{ app.currentVersion }}</span>
      </div>
      <span class="truncate">{{ app.ownerName }} · {{ updatedLabel }}</span>
    </div>
  </article>
</template>
