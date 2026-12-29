<script setup lang="ts">
import { ExternalLink } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { connectGit, listGitConnections, removeGitConnection, type GitConnectionView } from '../connectionsApi'
import { startConnectionOAuth } from '../oauthApi'
import OAuthConnectBanner from './OAuthConnectBanner.vue'

const queryClient = useQueryClient()

// The server's answer: one card per registered Git provider, with the connected state where the caller has one. The card text is the
// server's own, so the page carries no provider-specific copy. When a refetch fails, the stale cards stay and the error line says why.
const connections = useQuery({ queryKey: keys.connections.mine(), queryFn: listGitConnections })
const startingOAuthKind = shallowRef<string | null>(null)
const cards = computed(() => connections.data.value)

// The typed token lives only in this page-local record, keyed by the card it belongs to: it is never a query key, never cached as
// query data, and cleared after a successful save. A blank refusal is page-local too, so no card asks the server for nothing.
const secrets = reactive<Record<string, string>>({})
const blank = reactive<Record<string, boolean>>({})
const editingKinds = reactive<Record<string, boolean>>({})

const loadError = computed(() => {
  const e = connections.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'The connections could not be loaded.'
})

// A save and a removal never overlap: read secrets inside mutationFn so variables never hold the token in TanStack cache.
const connect = useMutation({
  mutationFn: ({ kind }: { kind: string }) => connectGit(kind, (secrets[kind] ?? '').trim()),
  onSuccess: (_data, { kind }) => {
    secrets[kind] = ''
    editingKinds[kind] = false
    return queryClient.invalidateQueries({ queryKey: keys.connections.root() })
  },
})
const confirmingRemove = shallowRef<GitConnectionView | null>(null)

const remove = useMutation({
  mutationFn: (id: string) => removeGitConnection(id),
  onSuccess: () => {
    confirmingRemove.value = null
    return queryClient.invalidateQueries({ queryKey: keys.connections.root() })
  },
  onError: () => {
    confirmingRemove.value = null
  },
})

const busy = computed(() => connect.isPending.value || remove.isPending.value)

const day = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', year: 'numeric' })
const date = (iso: string) => day.format(new Date(iso))

function save(card: GitConnectionView) {
  if (busy.value) return
  const secret = (secrets[card.kind] ?? '').trim()
  if (!secret) {
    blank[card.kind] = true
    return
  }
  blank[card.kind] = false
  connect.mutate({ kind: card.kind })
}

/** The one failure a card shows: its own blank refusal, its own declined save, or its own failed removal. */
function cardError(card: GitConnectionView): string | null {
  if (blank[card.kind]) return 'Enter a token first.'
  const tried = connect.variables.value
  if (connect.error.value && tried?.kind === card.kind)
    return connect.error.value instanceof ApiError ? connect.error.value.message : 'Could not save Git connection.'
  if (remove.error.value && remove.variables.value === card.id)
    return remove.error.value instanceof ApiError ? remove.error.value.message : 'Could not remove Git connection.'
  return null
}

function isFormOpen(card: GitConnectionView): boolean {
  return !card.account || Boolean(editingKinds[card.kind]) || Boolean(cardError(card))
}

async function handleOAuthConnect(card: GitConnectionView, scopePreset: string | null) {
  startingOAuthKind.value = card.kind
  try {
    const res = await startConnectionOAuth(card.kind, {
      scopePreset,
      returnUrl: '/settings/integrations?tab=connections',
    })
    window.location.assign(res.authorizeUrl)
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : `Could not start ${card.displayName} OAuth flow.`)
    startingOAuthKind.value = null
  }
}

function handleReconnect(card: GitConnectionView) {
  if (card.oauth?.available) {
    void handleOAuthConnect(card, card.oauth.scopeOptions[0]?.id ?? null)
    return
  }
  editingKinds[card.kind] = true
}

function expiresLabel(iso: string | null | undefined): string {
  return iso ? new Date(iso).toLocaleString() : ''
}

function connectedAppsUrlOf(card: GitConnectionView): string | null {
  return card.connectedAppsUrl ?? card.oauth?.connectedAppsUrl ?? null
}

function supportsUpstreamRevocationOf(card: GitConnectionView | null): boolean {
  if (!card) return false
  if (typeof card.supportsUpstreamRevocation === 'boolean') return card.supportsUpstreamRevocation
  return Boolean(card.connectedViaOAuth && card.oauth?.supportsUpstreamRevocation)
}

const removeDialogDescription = computed(() => {
  const card = confirmingRemove.value
  if (supportsUpstreamRevocationOf(card)) {
    return 'Your saved token will be deleted, Meshstead will revoke this OAuth grant with the provider, and workspace commands will no longer authenticate until you reconnect.'
  }
  return "Your saved token will be deleted and workspace commands will no longer authenticate with this Git provider until you reconnect. If this token was created manually, revoke it in your provider's settings too."
})
</script>

<template>
  <section v-if="connections.isPending.value || loadError || (cards && cards.length)" class="flex flex-col gap-3">
    <h2 class="font-serif text-base font-semibold tracking-[-0.01em] text-muted-foreground">Git providers</h2>

    <!-- Outside the chain below, so a message can never hide the cards or the empty state next to it, and a failed refetch never hides the stale cards. -->
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <div v-if="connections.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your connections">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <ul v-else-if="cards && cards.length" class="flex flex-col gap-4">
      <li v-for="card in cards" :key="card.kind" :data-connection="card.kind" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div class="flex min-w-0 flex-1 flex-col gap-1">
            <div class="flex flex-wrap items-center gap-2">
              <h3 class="font-serif text-lg font-semibold tracking-[-0.01em]">{{ card.displayName }}</h3>
              <Badge
                v-if="card.reconnectRequired === true"
                variant="outline"
                data-reconnect-required
                class="border-status-warning/40 bg-status-warning/15 text-status-warning"
              >
                Reconnect required
              </Badge>
              <Badge v-else-if="card.account" variant="outline" class="border-status-success/40 bg-status-success/10 text-status-success">
                Connected
              </Badge>
            </div>
            <p v-if="card.account" data-connected class="text-sm text-muted-foreground">
              Connected as {{ card.account }} since {{ card.connectedAt ? date(card.connectedAt) : '' }}
              <span v-if="card.accessTokenExpiresAt"> · Token expires {{ expiresLabel(card.accessTokenExpiresAt) }}</span>
            </p>
            <a
              v-if="card.account && card.connectedViaOAuth === true && connectedAppsUrlOf(card)"
              data-connected-apps-link
              :href="connectedAppsUrlOf(card)!"
              target="_blank"
              rel="noopener noreferrer"
              class="inline-flex w-fit items-center gap-1 text-xs text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
            >
              <span>Manage app access</span>
              <ExternalLink class="size-3" />
            </a>
          </div>

          <div v-if="card.account" class="flex shrink-0 flex-wrap items-center gap-2">
            <Button
              v-if="card.reconnectRequired === true"
              type="button"
              size="sm"
              data-reconnect-action
              class="min-h-9 pointer-coarse:min-h-11"
              :disabled="busy || startingOAuthKind !== null"
              @click="handleReconnect(card)"
            >
              Reconnect
            </Button>
            <Button
              type="button"
              variant="outline"
              size="sm"
              data-update-credentials
              class="min-h-9 pointer-coarse:min-h-11"
              :disabled="busy"
              @click="editingKinds[card.kind] = !editingKinds[card.kind]"
            >
              {{ isFormOpen(card) ? 'Hide form' : 'Update credentials' }}
            </Button>
            <Button
              v-if="card.id"
              type="button"
              variant="outline"
              size="sm"
              data-remove
              class="min-h-9 text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
              :disabled="busy"
              @click="confirmingRemove = card"
            >
              Remove
            </Button>
          </div>
        </div>

        <p
          v-if="card.reconnectRequired === true && card.lastRefreshError"
          data-refresh-error
          role="status"
          class="rounded-xl border border-status-warning/40 bg-status-warning/10 px-3.5 py-2.5 text-sm text-status-warning"
        >
          {{ card.lastRefreshError }}
        </p>

        <p v-if="card.account" data-lfs class="rounded-xl border border-border bg-secondary/40 px-3.5 py-2.5 text-sm leading-relaxed text-muted-foreground">
          Git LFS is refused while this connection is active, rather than silently falling back to anonymous access.
        </p>

        <p v-if="cardError(card)" data-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-semibold text-destructive">{{ cardError(card) }}</p>

        <template v-if="isFormOpen(card)">
          <!-- The setup help and link are the provider's own sentences; the page composes nothing with them. -->
          <p class="text-sm leading-relaxed text-muted-foreground">{{ card.secretHelp }}</p>
          <a v-if="card.helpUrl" data-help :href="card.helpUrl" target="_blank" rel="noopener noreferrer" class="w-fit text-sm text-primary underline-offset-4 hover:underline">
            How to create a token
          </a>

          <p data-warning class="rounded-xl border border-border bg-secondary/40 px-3.5 py-2.5 text-sm leading-relaxed text-muted-foreground">
            While a command runs, any process or Git hook in the workspace can use this connection for anything the token allows,
            including another member's process in a shared room. Meshstead does not narrow what the token itself allows. A token that can
            push can also change or merge into main: only your provider's branch rules can stop that.
          </p>

          <OAuthConnectBanner
            v-if="card.oauth?.available"
            :kind="card.kind"
            :display-name="card.displayName"
            :connected="Boolean(card.account)"
            :scope-options="card.oauth.scopeOptions"
            :busy="busy || startingOAuthKind !== null"
            @connect="handleOAuthConnect(card, $event)"
          />

          <form class="flex flex-col gap-3 sm:flex-row" @submit.prevent="save(card)">
            <Field class="min-w-0 flex-1">
              <FieldLabel :for="`token-${card.kind}`">{{ card.secretLabel }}</FieldLabel>
              <SecretInput
                :id="`token-${card.kind}`"
                v-model="secrets[card.kind]"
                autocomplete="off"
                :disabled="busy"
              />
              <FieldDescription v-if="card.account">Enter a new token to replace it.</FieldDescription>
            </Field>
            <!-- pointer-coarse:min-h-11 keeps the controls at a phone-usable height on touch screens. -->
            <Button
              type="submit"
              class="min-h-9 shrink-0 pointer-coarse:min-h-11 sm:self-end"
              :disabled="busy"
            >
              {{ card.account ? 'Replace token' : 'Connect' }}
            </Button>
            <Button
              v-if="card.account"
              type="button"
              variant="ghost"
              data-cancel-credentials
              class="min-h-9 shrink-0 pointer-coarse:min-h-11 sm:self-end"
              :disabled="busy"
              @click="editingKinds[card.kind] = false"
            >
              Cancel
            </Button>
          </form>
        </template>
      </li>
    </ul>

    <ConfirmDialog
      :open="confirmingRemove !== null"
      :title="`Remove ${confirmingRemove?.displayName ?? 'Git connection'}?`"
      :description="removeDialogDescription"
      confirm-label="Remove connection"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-git-connection"
      :busy="remove.isPending.value"
      @update:open="(open) => { if (!open) confirmingRemove = null }"
      @confirm="confirmingRemove?.id && remove.mutate(confirmingRemove.id)"
    />
  </section>
</template>
