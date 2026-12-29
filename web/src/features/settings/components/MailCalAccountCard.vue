<script setup lang="ts">
import { CheckCircle2, ExternalLink, Mail, Pencil, RefreshCw, Trash2, XCircle } from '@lucide/vue'
import { computed, useId } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { MailAccessMode, MailCalAccountKind, MailCalAccountView, MailCalCheckView } from '../mailCalTypes'

const props = defineProps<{
  account: MailCalAccountView
  busy: boolean
  checking: boolean
  checkResult: MailCalCheckView | null
  checkError: string | null
  agentName?: string | null
  readonly?: boolean
  togglingShared?: boolean
  togglingAccessMode?: boolean
}>()

const emit = defineEmits<{
  edit: []
  check: []
  remove: []
  toggleSharedRooms: [allow: boolean]
  changeAccessMode: [mode: MailAccessMode]
}>()

const accessModeLabels: Record<MailAccessMode, string> = {
  full: 'Full mail',
  draft_only: 'Draft-only',
  read_only: 'Read-only',
}

const kindLabels: Record<MailCalAccountKind, string> = {
  jmap: 'JMAP',
  imap: 'IMAP / SMTP',
  caldav: 'CalDAV',
  google: 'Google',
}

const idPrefix = useId()
const day = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', year: 'numeric' })
const connectedDate = computed(() => day.format(new Date(props.account.connectedAt)))
const protocolLabel = computed(() => kindLabels[props.account.kind] ?? props.account.kind.toUpperCase())
const scopeLabel = computed(() => {
  if (props.account.scope === 'org') return 'Organization'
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
          <Badge v-if="account.supportsMail && account.mailAccessMode && account.mailAccessMode !== 'full'" data-mail-access-badge variant="outline">
            {{ accessModeLabels[account.mailAccessMode] }}
          </Badge>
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
        <a
          v-if="!readonly && account.connectedAppsUrl"
          data-connected-apps-link
          :href="account.connectedAppsUrl"
          target="_blank"
          rel="noopener noreferrer"
          class="inline-flex w-fit items-center gap-1 text-xs text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
        >
          <span>{{ account.kind === 'google' ? 'Manage Google access' : 'Manage app access' }}</span>
          <ExternalLink class="size-3" />
        </a>

        <div
          v-if="account.scope === 'personal' && !readonly"
          class="mt-1 flex items-center gap-2 text-xs text-muted-foreground"
        >
          <Checkbox
            :id="`${idPrefix}-shared`"
            :model-value="account.allowInSharedRoomsWithApproval"
            :data-mail-cal-toggle-shared="account.id"
            :disabled="busy || togglingShared"
            @update:model-value="(v) => emit('toggleSharedRooms', v === true)"
          />
          <Label :for="`${idPrefix}-shared`" class="cursor-pointer text-xs font-normal text-muted-foreground">
            Allow in shared rooms (with my approval)
          </Label>
        </div>

        <div v-if="account.supportsMail && !readonly" class="mt-1 flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
          <Label :for="`${idPrefix}-access`" class="text-xs font-normal text-muted-foreground">Mail access:</Label>
          <Select
            :model-value="account.mailAccessMode ?? 'full'"
            :disabled="busy || togglingAccessMode"
            @update:model-value="(v) => emit('changeAccessMode', String(v) as MailAccessMode)"
          >
            <SelectTrigger
              :id="`${idPrefix}-access`"
              :data-mail-cal-access-mode="account.id"
              aria-label="Mail access mode"
              class="h-8 w-auto min-w-44 text-xs"
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="full">Full (read, draft, send)</SelectItem>
              <SelectItem value="draft_only">Draft-only (read, draft)</SelectItem>
              <SelectItem value="read_only">Read-only (read only)</SelectItem>
            </SelectContent>
          </Select>
        </div>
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
        ? 'flex items-center gap-2 rounded-xl border border-status-success/40 bg-status-success/10 px-3 py-2 text-xs font-medium text-status-success'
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
