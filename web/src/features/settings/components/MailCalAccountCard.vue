<script setup lang="ts">
import { CheckCircle2, Mail, Pencil, RefreshCw, Trash2, XCircle } from '@lucide/vue'
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import type { MailCalAccountKind, MailCalAccountView, MailCalCheckView } from '../mailCalTypes'

const props = defineProps<{
  account: MailCalAccountView
  busy: boolean
  checking: boolean
  checkResult: MailCalCheckView | null
  checkError: string | null
  agentName?: string | null
  readonly?: boolean
  togglingShared?: boolean
}>()

const emit = defineEmits<{
  edit: []
  check: []
  remove: []
  toggleSharedRooms: [allow: boolean]
}>()

const kindLabels: Record<MailCalAccountKind, string> = {
  jmap: 'JMAP',
  imap: 'IMAP / SMTP',
  caldav: 'CalDAV',
  google: 'Google',
}

const day = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', year: 'numeric' })
const connectedDate = computed(() => day.format(new Date(props.account.connectedAt)))
const protocolLabel = computed(() => kindLabels[props.account.kind] ?? props.account.kind.toUpperCase())
const scopeLabel = computed(() => {
  if (props.account.scope === 'org') return 'Org / Family'
  if (props.account.scope === 'agent') return `Agent: ${props.agentName || props.account.agentId || 'agent'}`
  return 'Personal'
})
</script>

<template>
  <li
    :data-mail-cal-account="account.id"
    class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft"
  >
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div class="flex min-w-0 flex-1 flex-col gap-1.5">
        <div class="flex flex-wrap items-center gap-2">
          <Mail class="size-4 text-muted-foreground" />
          <span class="font-mono text-sm font-semibold text-card-foreground">{{ account.label }}</span>
          <Badge variant="outline">{{ protocolLabel }}</Badge>
          <Badge :variant="account.scope === 'personal' ? 'outline' : 'default'" data-mail-cal-scope-badge>
            {{ scopeLabel }}
          </Badge>
          <Badge v-if="account.supportsMail" variant="secondary">Mail</Badge>
          <Badge v-if="account.supportsCalendar" variant="secondary">Calendar</Badge>
        </div>

        <p class="text-sm text-foreground">{{ account.accountAddress }}</p>
        <p class="font-mono text-xs text-muted-foreground">
          {{ account.endpoint }}
          <template v-if="account.kind === 'imap'">
            ({{ account.useTls ? 'TLS' : 'STARTTLS' }})
          </template>
          <template v-if="account.smtpEndpoint">
            · SMTP {{ account.smtpEndpoint }} ({{ account.smtpUseTls ? 'TLS' : 'STARTTLS' }})
          </template>
        </p>
        <p v-if="account.defaultCalendarId" class="text-xs text-muted-foreground">
          Default calendar: <span class="font-mono">{{ account.defaultCalendarId }}</span>
        </p>
        <p class="text-xs text-muted-foreground">Connected {{ connectedDate }}</p>

        <label
          v-if="account.scope === 'personal' && !readonly"
          class="mt-1 flex cursor-pointer items-center gap-2 text-xs text-muted-foreground"
        >
          <input
            type="checkbox"
            :checked="account.allowInSharedRoomsWithApproval"
            :data-mail-cal-toggle-shared="account.id"
            :disabled="busy || togglingShared"
            class="size-3.5 shrink-0 rounded border-input accent-primary"
            @change="emit('toggleSharedRooms', ($event.target as HTMLInputElement).checked)"
          />
          <span>Allow in shared rooms (with my approval)</span>
        </label>
      </div>

      <div v-if="!readonly" class="flex shrink-0 flex-wrap gap-2">
        <Button
          type="button"
          variant="outline"
          size="sm"
          :data-mail-cal-test="account.id"
          :disabled="busy || checking"
          @click="emit('check')"
        >
          <RefreshCw class="size-3.5" :class="checking ? 'animate-spin' : ''" />
          <span>{{ checking ? 'Testing…' : 'Test connection' }}</span>
        </Button>
        <Button
          type="button"
          variant="outline"
          size="sm"
          :data-mail-cal-edit="account.id"
          :disabled="busy"
          @click="emit('edit')"
        >
          <Pencil class="size-3.5" />
          <span>Edit</span>
        </Button>
        <Button
          type="button"
          variant="destructive"
          size="sm"
          :data-mail-cal-delete="account.id"
          :disabled="busy"
          @click="emit('remove')"
        >
          <Trash2 class="size-3.5" />
          <span>Delete</span>
        </Button>
      </div>
    </div>

    <div
      v-if="checkError"
      data-mail-cal-check-result
      role="alert"
      class="flex items-center gap-2 rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-semibold text-destructive"
    >
      <XCircle class="size-4 shrink-0" />
      <span>{{ checkError }}</span>
    </div>
    <div
      v-else-if="checkResult"
      data-mail-cal-check-result
      :role="checkResult.ok ? 'status' : 'alert'"
      :class="checkResult.ok
        ? 'flex items-center gap-2 rounded-xl border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-xs font-medium text-emerald-700 dark:text-emerald-300'
        : 'flex items-center gap-2 rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-semibold text-destructive'"
    >
      <CheckCircle2 v-if="checkResult.ok" class="size-4 shrink-0" />
      <XCircle v-else class="size-4 shrink-0" />
      <span v-if="checkResult.ok">
        Connection verified{{ checkResult.accountDisplay ? ` (${checkResult.accountDisplay})` : '' }}.
      </span>
      <span v-else>
        {{ checkResult.error || 'Connection test failed.' }}
      </span>
    </div>
  </li>
</template>
