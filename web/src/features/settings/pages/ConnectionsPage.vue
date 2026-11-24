<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { connectGit, listGitConnections, removeGitConnection, type GitConnectionView } from '../connectionsApi'

const queryClient = useQueryClient()

// The server's answer: one card per registered Git provider, with the connected state where the caller has one. The card text is the
// server's own, so the page carries no provider-specific copy. When a refetch fails, the stale cards stay and the error line says why.
const connections = useQuery({ queryKey: keys.connections.mine(), queryFn: listGitConnections })
const cards = computed(() => connections.data.value)

// The typed token lives only in this page-local record, keyed by the card it belongs to: it is never a query key, never cached as
// query data, and cleared after a successful save. A blank refusal is page-local too, so no card asks the server for nothing.
const secrets = reactive<Record<string, string>>({})
const blank = reactive<Record<string, boolean>>({})

const loadError = computed(() => {
  const e = connections.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'The connections could not be loaded.'
})

// A save changes what the list says, and one the server refuses means nothing stored: either way the connections group is read again
// only on success, and a refusal's own sentence is shown as it is. The mutation's variables carry only the kind: the secret is read
// from the page-local record when the mutation runs, because TanStack keeps a mutation's variables in its cache after success and
// those variables must never hold the token.
const connect = useMutation({
  mutationFn: ({ kind }: { kind: string }) => connectGit(kind, (secrets[kind] ?? '').trim()),
  onSuccess: (_data, { kind }) => {
    secrets[kind] = ''
    return queryClient.invalidateQueries({ queryKey: keys.connections.root() })
  },
})
const remove = useMutation({
  mutationFn: (id: string) => removeGitConnection(id),
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.connections.root() }),
})

// A save and a removal never overlap: one that lands while the other is still going would undo it. Each stays pending until the list
// is read again (its onSuccess answers that read), so a removal names the connection the list shows now.
const busy = computed(() => connect.isPending.value || remove.isPending.value)

const day = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', year: 'numeric' })
const date = (iso: string) => day.format(new Date(iso))

function save(card: GitConnectionView) {
  // Enter submits the form whatever its button says.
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
    return connect.error.value instanceof ApiError ? connect.error.value.message : 'It could not be saved.'
  if (remove.error.value && remove.variables.value === card.id)
    return remove.error.value instanceof ApiError ? remove.error.value.message : 'It could not be removed.'
  return null
}
</script>

<template>
  <AdminPage
    title="Connections"
    description="Connect a Git provider so your agents can use its private repositories and, for GitHub, the gh command. The token is stored sealed on this server and never shown again."
  >
    <!-- Outside the chain below, so a message can never hide the cards or the empty state next to it, and a failed refetch never hides the stale cards. -->
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <div v-if="connections.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your connections">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <div v-else-if="cards && !cards.length" class="flex items-center gap-3.5 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
      <p data-empty class="min-w-0 flex-1 self-center text-[0.9375rem] leading-relaxed text-card-foreground">No Git providers are registered.</p>
    </div>

    <ul v-else-if="cards" class="flex flex-col gap-4">
      <li v-for="card in cards" :key="card.kind" :data-connection="card.kind" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
        <div class="flex flex-wrap items-baseline justify-between gap-2">
          <h2 class="font-serif text-lg font-semibold tracking-[-0.01em]">{{ card.displayName }}</h2>
          <p v-if="card.account" data-connected class="text-sm text-muted-foreground">Connected as {{ card.account }} since {{ card.connectedAt ? date(card.connectedAt) : '' }}</p>
        </div>

        <!-- The setup help and link are the provider's own sentences; the page composes nothing with them. -->
        <p class="text-sm leading-relaxed text-muted-foreground">{{ card.secretHelp }}</p>
        <a v-if="card.helpUrl" data-help :href="card.helpUrl" target="_blank" rel="noopener noreferrer" class="w-fit text-sm text-primary underline-offset-4 hover:underline">
          How to make a token
        </a>

        <p data-warning class="rounded-xl border border-border bg-secondary/40 px-3.5 py-2.5 text-sm leading-relaxed text-muted-foreground">
          While a command runs, any process or Git hook in the workspace can use this connection for anything the token allows,
          including another member's process in a shared room. Meshstead does not narrow what the token itself allows. A token that can
          push can also change or merge into main: only your provider's branch rules can stop that.
        </p>
        <p v-if="card.account" data-lfs class="rounded-xl border border-border bg-secondary/40 px-3.5 py-2.5 text-sm leading-relaxed text-muted-foreground">
          Git LFS is refused while this connection is active, rather than silently falling back to anonymous access.
        </p>

        <p v-if="cardError(card)" data-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-semibold text-destructive">{{ cardError(card) }}</p>

        <form class="flex flex-col gap-3 sm:flex-row" @submit.prevent="save(card)">
          <Field class="min-w-0 flex-1">
            <FieldLabel :for="`token-${card.kind}`">{{ card.secretLabel }}</FieldLabel>
            <Input
              :id="`token-${card.kind}`"
              v-model="secrets[card.kind]"
              type="password"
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
            v-if="card.id"
            type="button"
            variant="outline"
            data-remove
            class="min-h-9 shrink-0 pointer-coarse:min-h-11 sm:self-end"
            :disabled="busy"
            @click="remove.mutate(card.id!)"
          >
            Remove
          </Button>
        </form>
      </li>
    </ul>
  </AdminPage>
</template>
