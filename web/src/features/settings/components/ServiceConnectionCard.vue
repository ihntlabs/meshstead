<script setup lang="ts">
import { ExternalLink } from '@lucide/vue'
import { computed, shallowRef, watch } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import type { ServiceConnectionView } from '../connectionsApi'
import OAuthConnectBanner from './OAuthConnectBanner.vue'

const props = defineProps<{
  card: ServiceConnectionView
  busy: boolean
  error: string | null
  address: string
  secret: string
}>()

const emit = defineEmits<{
  'update:address': [value: string]
  'update:secret': [value: string]
  save: []
  remove: []
  oauthConnect: [scopePreset: string | null]
}>()

const editingCredentials = shallowRef(false)

watch(
  () => [props.card.id, props.card.connectedAt] as const,
  ([id, connectedAt], [prevId, prevConnectedAt]) => {
    if (id && (id !== prevId || connectedAt !== prevConnectedAt)) {
      editingCredentials.value = false
    }
  },
)

const isConnected = computed(() => Boolean(props.card.account))
const reconnectRequired = computed(() => props.card.reconnectRequired === true)
const showForm = computed(() => !isConnected.value || editingCredentials.value || Boolean(props.error))
const connectedAppsUrl = computed(() => props.card.connectedAppsUrl ?? props.card.oauth?.connectedAppsUrl ?? null)

const addressModel = computed({
  get: () => props.address,
  set: (value: string | number) => emit('update:address', String(value)),
})

const secretModel = computed({
  get: () => props.secret,
  set: (value: string | number) => emit('update:secret', String(value)),
})

const day = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', year: 'numeric' })
const connectedDate = computed(() => (props.card.connectedAt ? day.format(new Date(props.card.connectedAt)) : ''))
const expiresLabel = computed(() =>
  props.card.accessTokenExpiresAt ? new Date(props.card.accessTokenExpiresAt).toLocaleString() : '',
)
const submitLabel = computed(() =>
  props.card.account ? (props.card.addressLabel ? 'Update' : 'Replace token') : 'Connect',
)

function handleReconnect() {
  if (props.card.oauth?.available) {
    emit('oauthConnect', props.card.oauth.scopeOptions[0]?.id ?? null)
    return
  }
  editingCredentials.value = true
}
</script>

<template>
  <li
    :data-connection="card.kind"
    :data-service-connection="card.kind"
    class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:p-5"
  >
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div class="flex min-w-0 flex-1 flex-col gap-1">
        <div class="flex flex-wrap items-center gap-2">
          <h3 class="font-serif text-lg font-semibold tracking-[-0.01em]">{{ card.displayName }}</h3>
          <Badge
            v-if="reconnectRequired"
            variant="outline"
            data-reconnect-required
            class="border-status-warning/40 bg-status-warning/15 text-status-warning"
          >
            Reconnect required
          </Badge>
          <Badge v-else-if="isConnected" variant="outline" class="border-status-success/40 bg-status-success/10 text-status-success">
            Connected
          </Badge>
        </div>
        <div v-if="card.account" class="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-sm text-muted-foreground">
          <p data-connected>
            Connected as {{ card.account }} since {{ connectedDate }}
            <span v-if="expiresLabel"> · Token expires {{ expiresLabel }}</span>
          </p>
          <p v-if="card.address" data-address class="font-mono text-xs">{{ card.address }}</p>
        </div>
        <a
          v-if="isConnected && card.connectedViaOAuth === true && connectedAppsUrl"
          data-connected-apps-link
          :href="connectedAppsUrl"
          target="_blank"
          rel="noopener noreferrer"
          class="inline-flex w-fit items-center gap-1 text-xs text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
        >
          <span>Manage app access</span>
          <ExternalLink class="size-3" />
        </a>
      </div>

      <div v-if="isConnected" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button
          v-if="reconnectRequired"
          type="button"
          size="sm"
          data-reconnect-action
          class="min-h-9 pointer-coarse:min-h-11"
          :disabled="busy"
          @click="handleReconnect"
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
          @click="editingCredentials = !editingCredentials"
        >
          {{ showForm ? 'Hide form' : 'Update credentials' }}
        </Button>
        <Button
          v-if="card.id"
          type="button"
          variant="outline"
          size="sm"
          data-remove
          class="min-h-9 text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
          :disabled="busy"
          @click="emit('remove')"
        >
          Remove
        </Button>
      </div>
    </div>

    <p
      v-if="reconnectRequired && card.lastRefreshError"
      data-refresh-error
      role="status"
      class="rounded-xl border border-status-warning/40 bg-status-warning/10 px-3.5 py-2.5 text-sm text-status-warning"
    >
      {{ card.lastRefreshError }}
    </p>

    <p v-if="error" data-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-semibold text-destructive">{{ error }}</p>

    <template v-if="showForm">
      <p class="text-sm leading-relaxed text-muted-foreground">{{ card.secretHelp }}</p>
      <a v-if="card.helpUrl" data-help :href="card.helpUrl" target="_blank" rel="noopener noreferrer" class="w-fit text-sm text-primary underline-offset-4 hover:underline">
        How to make a token
      </a>

      <p data-scope-note class="rounded-xl border border-border bg-secondary/40 px-3.5 py-2.5 text-sm leading-relaxed text-muted-foreground">
        Agents can only use this connection in your private chat, and only at the address you connect. Sensitive actions still ask for your approval.
      </p>

      <OAuthConnectBanner
        v-if="card.oauth?.available"
        :kind="card.kind"
        :display-name="card.displayName"
        :connected="Boolean(card.account)"
        :scope-options="card.oauth.scopeOptions"
        :busy="busy"
        @connect="emit('oauthConnect', $event)"
      />

      <form class="flex flex-col gap-3" @submit.prevent="emit('save')">
        <Field v-if="card.addressLabel" class="min-w-0">
          <FieldLabel :for="`address-${card.kind}`">{{ card.addressLabel }}</FieldLabel>
          <Input
            :id="`address-${card.kind}`"
            v-model="addressModel"
            type="url"
            inputmode="url"
            autocomplete="off"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="http://192.168.1.20:8123"
            :disabled="busy"
          />
          <FieldDescription v-if="card.addressHelp">{{ card.addressHelp }}</FieldDescription>
        </Field>

        <div class="flex flex-col gap-3 sm:flex-row">
          <Field class="min-w-0 flex-1">
            <FieldLabel :for="`token-${card.kind}`">{{ card.secretLabel }}</FieldLabel>
            <SecretInput
              :id="`token-${card.kind}`"
              v-model="secretModel"
              autocomplete="off"
              :disabled="busy"
            />
            <FieldDescription v-if="card.account">Enter a new token to replace it.</FieldDescription>
          </Field>
          <Button
            type="submit"
            class="min-h-9 shrink-0 pointer-coarse:min-h-11 sm:self-end"
            :disabled="busy"
          >
            {{ submitLabel }}
          </Button>
          <Button
            v-if="isConnected"
            type="button"
            variant="ghost"
            data-cancel-credentials
            class="min-h-9 shrink-0 pointer-coarse:min-h-11 sm:self-end"
            :disabled="busy"
            @click="editingCredentials = false"
          >
            Cancel
          </Button>
        </div>
      </form>
    </template>
  </li>
</template>
