<script setup lang="ts">
import { Check, Info, ShieldAlert } from '@lucide/vue'
import { useMediaQuery } from '@vueuse/core'
import { computed, ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Popover, PopoverContent, PopoverTrigger } from '@/shared/ui/popover'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/shared/ui/sheet'

const props = withDefaults(
  defineProps<{
    shared?: boolean
    active?: boolean
    busy?: boolean
    triggerLabel?: string
  }>(),
  {
    shared: false,
    active: false,
    busy: false,
    triggerLabel: "What's covered?",
  },
)

const emit = defineEmits<{
  extend: [durationMinutes: number]
  turnOff: []
}>()

const desktop = useMediaQuery('(min-width: 640px)')
const open = ref(false)

const coveredItems = computed(() =>
  props.shared
    ? [
        'Your own @mention turns in this shared room (workspace commands & file edits)',
        'Trusted MCP server write tools (non-destructive actions)',
        'Shared household/team lists, knowledge writes, and org or agent calendar/mail drafts',
        'Delegated subagent calls on covered actions',
      ]
    : [
        'Routine workspace commands, multi-step edits, and file changes',
        'Trusted MCP server write tools (non-destructive actions)',
        'Shared lists, knowledge writes, calendar updates, and mail drafts',
        'Plain private schedules, new sealed SSH keypairs, and delegated subagent calls',
      ],
)

const alwaysAskedItems = computed(() => [
  'Catastrophic commands (rm -rf, fork bombs, git push --force, deleting remotes/repos, making repos public)',
  'Org admin, network allowlist, and MCP server registration changes',
  'Untrusted MCP servers, sending emails, and external calendar invites',
  'Irreversible deletes (clearing lists, deleting knowledge docs, rotating SSH keys) and locks/alarms/covers/valves',
  'Scheduled jobs with web checks, arrival triggers, shared-room targets, or secrets',
  ...(props.shared
    ? ['Other members’ turns, listening turns (without @mention), and your personal secrets, mail, or calendar']
    : []),
])

function onExtend(minutes: number) {
  emit('extend', minutes)
  open.value = false
}

function onTurnOff() {
  emit('turnOff')
  open.value = false
}
</script>

<template>
  <Popover v-if="desktop" v-model:open="open">
    <PopoverTrigger as-child>
      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-yolo-coverage-trigger
        class="h-7 gap-1 px-2 text-xs text-current hover:bg-status-warning/15"
      >
        <Info class="size-3.5 shrink-0" aria-hidden="true" />
        <span>{{ triggerLabel }}</span>
      </Button>
    </PopoverTrigger>
    <PopoverContent
      align="end"
      data-yolo-coverage-content
      class="w-80 max-w-[calc(100vw-2rem)] p-4 text-popover-foreground"
    >
      <div class="flex flex-col gap-3">
        <div class="flex flex-col gap-1">
          <p class="text-sm font-semibold">Auto-approve coverage</p>
          <p class="text-xs text-muted-foreground">
            {{ shared ? 'Applies only to your own @mention turns in this shared room.' : 'Applies only to your turns in this thread.' }}
          </p>
        </div>

        <div class="flex flex-col gap-1.5">
          <p class="flex items-center gap-1.5 text-xs font-semibold text-status-success">
            <Check class="size-3.5 shrink-0" aria-hidden="true" />
            Auto-approved for you
          </p>
          <ul class="flex flex-col gap-1 pl-5 text-xs leading-relaxed text-muted-foreground list-disc">
            <li v-for="item in coveredItems" :key="item">{{ item }}</li>
          </ul>
        </div>

        <div class="flex flex-col gap-1.5">
          <p class="flex items-center gap-1.5 text-xs font-semibold text-status-warning">
            <ShieldAlert class="size-3.5 shrink-0" aria-hidden="true" />
            Always asks first
          </p>
          <ul class="flex flex-col gap-1 pl-5 text-xs leading-relaxed text-muted-foreground list-disc">
            <li v-for="item in alwaysAskedItems" :key="item">{{ item }}</li>
          </ul>
        </div>

        <div v-if="active" class="flex flex-wrap items-center gap-1.5 border-t border-border pt-2.5">
          <Button
            type="button"
            variant="outline"
            size="sm"
            data-yolo-extend="60"
            class="h-8 px-2.5 text-xs"
            :disabled="busy"
            @click="onExtend(60)"
          >
            Extend 1h
          </Button>
          <Button
            type="button"
            variant="outline"
            size="sm"
            data-yolo-extend="480"
            class="h-8 px-2.5 text-xs"
            :disabled="busy"
            @click="onExtend(480)"
          >
            Extend 8h
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="sm"
            class="ml-auto h-8 px-2.5 text-xs text-destructive"
            :disabled="busy"
            @click="onTurnOff"
          >
            Turn off
          </Button>
        </div>
      </div>
    </PopoverContent>
  </Popover>

  <template v-else>
    <Button
      type="button"
      variant="ghost"
      size="sm"
      data-yolo-coverage-trigger
      class="h-7 gap-1 px-2 text-xs text-current hover:bg-status-warning/15"
      @click="open = true"
    >
      <Info class="size-3.5 shrink-0" aria-hidden="true" />
      <span>{{ triggerLabel }}</span>
    </Button>
    <Sheet v-model:open="open">
      <SheetContent
        side="bottom"
        data-yolo-coverage-content
        class="max-h-[85vh] overflow-y-auto rounded-t-2xl px-4 pb-[max(1.25rem,env(safe-area-inset-bottom))]"
      >
        <SheetHeader class="px-0 text-left">
          <SheetTitle>Auto-approve coverage</SheetTitle>
          <SheetDescription>
            {{ shared ? 'Applies only to your own @mention turns in this shared room.' : 'Applies only to your turns in this thread.' }}
          </SheetDescription>
        </SheetHeader>
        <div class="mt-3 flex flex-col gap-4">
          <div class="flex flex-col gap-1.5">
            <p class="flex items-center gap-1.5 text-xs font-semibold text-status-success">
              <Check class="size-3.5 shrink-0" aria-hidden="true" />
              Auto-approved for you
            </p>
            <ul class="flex flex-col gap-1.5 pl-5 text-xs leading-relaxed text-muted-foreground list-disc">
              <li v-for="item in coveredItems" :key="item">{{ item }}</li>
            </ul>
          </div>

          <div class="flex flex-col gap-1.5">
            <p class="flex items-center gap-1.5 text-xs font-semibold text-status-warning">
              <ShieldAlert class="size-3.5 shrink-0" aria-hidden="true" />
              Always asks first
            </p>
            <ul class="flex flex-col gap-1.5 pl-5 text-xs leading-relaxed text-muted-foreground list-disc">
              <li v-for="item in alwaysAskedItems" :key="item">{{ item }}</li>
            </ul>
          </div>

          <div v-if="active" class="flex flex-wrap items-center gap-2 border-t border-border pt-3">
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-yolo-extend="60"
              class="min-h-10 flex-1 text-xs"
              :disabled="busy"
              @click="onExtend(60)"
            >
              Extend 1h
            </Button>
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-yolo-extend="480"
              class="min-h-10 flex-1 text-xs"
              :disabled="busy"
              @click="onExtend(480)"
            >
              Extend 8h
            </Button>
            <Button
              type="button"
              variant="ghost"
              size="sm"
              class="min-h-10 w-full text-xs text-destructive"
              :disabled="busy"
              @click="onTurnOff"
            >
              Turn off auto-approve
            </Button>
          </div>
        </div>
      </SheetContent>
    </Sheet>
  </template>
</template>
