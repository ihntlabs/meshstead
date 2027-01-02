<script setup lang="ts">
import { Laptop, LogOut } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import type { MySessionSummary } from '../signInApi'

const props = defineProps<{
  sessions: MySessionSummary[]
  recentSignIn: boolean
  busy: boolean
  error: string
  revokeSessionAction: (id: string) => Promise<boolean>
  signOutOthersAction: () => Promise<boolean>
}>()

const emit = defineEmits<{
  requireReverify: []
}>()

const confirmRevokeTarget = shallowRef<MySessionSummary | null>(null)
const revokeDialogOpen = computed({
  get: () => confirmRevokeTarget.value !== null,
  set: (v: boolean) => {
    if (!v) confirmRevokeTarget.value = null
  },
})

const signOutOthersDialogOpen = shallowRef(false)

const hasOtherSessions = computed(() => props.sessions.some((s) => !s.isCurrent))

function methodLabel(method: string): string {
  switch (method) {
    case 'pwd':
      return 'Password'
    case 'pwd+totp':
      return 'Password + 2FA'
    case 'passkey':
      return 'Passkey'
    case 'oidc':
      return 'Single sign-on'
    default:
      return method
  }
}

function formatDateTime(iso: string): string {
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  return d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
}

function promptRevoke(session: MySessionSummary) {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  confirmRevokeTarget.value = session
}

async function confirmRevoke() {
  if (!confirmRevokeTarget.value) return
  await props.revokeSessionAction(confirmRevokeTarget.value.id)
  confirmRevokeTarget.value = null
}

function promptSignOutOthers() {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  signOutOthersDialogOpen.value = true
}

async function confirmSignOutOthers() {
  await props.signOutOthersAction()
  signOutOthersDialogOpen.value = false
}
</script>

<template>
  <Card data-card="sessions">
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
      <div class="flex flex-col gap-1">
        <CardTitle>Active sessions</CardTitle>
        <CardDescription>Devices and browsers currently signed in to your account.</CardDescription>
      </div>
      <Button
        v-if="hasOtherSessions"
        type="button"
        variant="outline"
        size="sm"
        class="min-h-11 sm:min-h-9"
        data-sessions-signout-others
        :disabled="busy"
        @click="promptSignOutOthers"
      >
        <LogOut data-icon="inline-start" />
        Sign out all other sessions
      </Button>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <p v-if="error" data-sessions-error role="alert" class="text-sm font-semibold text-destructive">{{ error }}</p>

      <p v-if="sessions.length === 0" class="text-sm text-muted-foreground" data-sessions-empty>
        No active sessions found.
      </p>

      <ul v-else class="flex flex-col gap-2.5" data-sessions-list>
        <li
          v-for="s in sessions"
          :key="s.id"
          :data-session-id="s.id"
          class="flex flex-col gap-2.5 rounded-xl border border-border bg-card p-3.5 sm:flex-row sm:items-center sm:justify-between"
        >
          <div class="flex min-w-0 flex-1 flex-col gap-1">
            <div class="flex flex-wrap items-center gap-2">
              <Laptop class="size-4 shrink-0 text-muted-foreground" />
              <span class="font-medium text-foreground">{{ s.deviceLabel }}</span>
              <Badge v-if="s.isCurrent" variant="default" data-session-current>Current</Badge>
              <Badge variant="secondary">{{ methodLabel(s.signInMethod) }}</Badge>
              <Badge variant="outline">{{ s.isPersistent ? 'Remembered' : 'Browser session' }}</Badge>
            </div>
            <p class="text-xs text-muted-foreground">
              Started {{ formatDateTime(s.createdAt) }} · Last active {{ formatDateTime(s.lastSeenAt) }}
            </p>
          </div>

          <Button
            v-if="!s.isCurrent"
            type="button"
            variant="outline"
            size="sm"
            class="min-h-11 shrink-0 sm:min-h-9"
            data-session-revoke
            :disabled="busy"
            @click="promptRevoke(s)"
          >
            Sign out
          </Button>
        </li>
      </ul>
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="revokeDialogOpen"
    title="Sign out session"
    :description="`Sign out ${confirmRevokeTarget?.deviceLabel || 'this device'}?`"
    confirm-label="Sign out"
    confirming-label="Signing out…"
    confirm-test-id="confirm-revoke-session"
    :busy="busy"
    @confirm="confirmRevoke"
  />

  <ConfirmDialog
    v-model:open="signOutOthersDialogOpen"
    title="Sign out all other sessions"
    description="This signs out every other browser and device except this one."
    confirm-label="Sign out others"
    confirming-label="Signing out…"
    confirm-test-id="confirm-signout-others"
    :busy="busy"
    @confirm="confirmSignOutOthers"
  />
</template>
