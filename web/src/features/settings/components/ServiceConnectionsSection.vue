<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { connectService, listServiceConnections, removeServiceConnection, type ServiceConnectionView } from '../connectionsApi'
import { startConnectionOAuth } from '../oauthApi'
import ServiceConnectionCard from './ServiceConnectionCard.vue'

const queryClient = useQueryClient()

const connections = useQuery({ queryKey: keys.connections.services(), queryFn: listServiceConnections })
const cards = computed(() => connections.data.value)

// Page-local form state: tokens never enter query keys, mutation variables, or query caches.
const secrets = reactive<Record<string, string>>({})
const addresses = reactive<Record<string, string>>({})
const validationErrors = reactive<Record<string, string | null>>({})

watch(
  cards,
  (list) => {
    if (!list) return
    for (const card of list) {
      if (addresses[card.kind] === undefined && card.address) {
        addresses[card.kind] = card.address
      }
    }
  },
  { immediate: true },
)

const loadError = computed(() => {
  const e = connections.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'The service connections could not be loaded.'
})

const connect = useMutation({
  mutationFn: ({ kind, expectsAddress }: { kind: string; expectsAddress: boolean }) =>
    connectService(kind, (secrets[kind] ?? '').trim(), expectsAddress ? (addresses[kind] ?? '').trim() : null),
  onSuccess: async (saved, { kind }) => {
    secrets[kind] = ''
    if (saved.address) addresses[kind] = saved.address
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.connections.root() }),
      queryClient.invalidateQueries({ queryKey: keys.network.root() }),
    ])
  },
})

const confirmingRemove = shallowRef<ServiceConnectionView | null>(null)

const remove = useMutation({
  mutationFn: (id: string) => removeServiceConnection(id),
  onSuccess: () => {
    confirmingRemove.value = null
    return queryClient.invalidateQueries({ queryKey: keys.connections.root() })
  },
  onError: () => {
    confirmingRemove.value = null
  },
})

const busy = computed(() => connect.isPending.value || remove.isPending.value || startingOAuthKind.value !== null)
const startingOAuthKind = shallowRef<string | null>(null)

const removeDialogDescription = computed(() => {
  const card = confirmingRemove.value
  const revokesUpstream = typeof card?.supportsUpstreamRevocation === 'boolean'
    ? card.supportsUpstreamRevocation
    : Boolean(card?.connectedViaOAuth && card?.oauth?.supportsUpstreamRevocation)
  if (revokesUpstream) {
    return 'Your saved token will be deleted, Meshstead will revoke this OAuth grant with the provider, and agents will lose access to this service in your private chats until you reconnect.'
  }
  return "Your saved credentials will be removed and agents will lose access to this service in your private chats until you connect it again. Revoke the token in your provider's settings if it is no longer needed."
})

async function handleOAuthConnect(card: ServiceConnectionView, scopePreset: string | null) {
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

function save(card: ServiceConnectionView) {
  if (busy.value) return
  const expectsAddress = card.addressLabel !== null
  if (expectsAddress && !(addresses[card.kind] ?? '').trim()) {
    validationErrors[card.kind] = 'Enter an address first.'
    return
  }
  if (!(secrets[card.kind] ?? '').trim()) {
    validationErrors[card.kind] = 'Enter a token first.'
    return
  }
  validationErrors[card.kind] = null
  connect.mutate({ kind: card.kind, expectsAddress })
}

function cardError(card: ServiceConnectionView): string | null {
  if (validationErrors[card.kind]) return validationErrors[card.kind]
  const tried = connect.variables.value
  if (connect.error.value && tried?.kind === card.kind)
    return connect.error.value instanceof ApiError ? connect.error.value.message : 'It could not be saved.'
  if (remove.error.value && remove.variables.value === card.id)
    return remove.error.value instanceof ApiError ? remove.error.value.message : 'It could not be removed.'
  return null
}
</script>

<template>
  <section v-if="connections.isPending.value || loadError || (cards && cards.length)" class="flex flex-col gap-3">
    <h2 class="font-serif text-base font-semibold tracking-[-0.01em] text-muted-foreground">Services</h2>

    <p v-if="loadError" data-service-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <div
      v-if="connections.isPending.value"
      data-service-loading
      class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft"
      aria-busy="true"
      aria-label="Loading service connections"
    >
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 15}%` }" />
    </div>

    <ul v-else-if="cards && cards.length" class="flex flex-col gap-4">
      <ServiceConnectionCard
        v-for="card in cards"
        :key="card.kind"
        :card="card"
        :busy="busy"
        :error="cardError(card)"
        :address="addresses[card.kind] ?? ''"
        :secret="secrets[card.kind] ?? ''"
        @update:address="addresses[card.kind] = $event"
        @update:secret="secrets[card.kind] = $event"
        @save="save(card)"
        @remove="confirmingRemove = card"
        @oauth-connect="handleOAuthConnect(card, $event)"
      />
    </ul>

    <ConfirmDialog
      :open="confirmingRemove !== null"
      :title="`Remove ${confirmingRemove?.displayName ?? 'service connection'}?`"
      :description="removeDialogDescription"
      confirm-label="Remove connection"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-service-connection"
      :busy="remove.isPending.value"
      @update:open="(open) => { if (!open) confirmingRemove = null }"
      @confirm="confirmingRemove?.id && remove.mutate(confirmingRemove.id)"
    />
  </section>
</template>
