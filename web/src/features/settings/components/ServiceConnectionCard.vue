<script setup lang="ts">
import { computed } from 'vue'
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
const submitLabel = computed(() =>
  props.card.account ? (props.card.addressLabel ? 'Update' : 'Replace token') : 'Connect',
)
</script>

<template>
  <li
    :data-connection="card.kind"
    :data-service-connection="card.kind"
    class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:p-5"
  >
    <div class="flex flex-wrap items-baseline justify-between gap-2">
      <h3 class="font-serif text-lg font-semibold tracking-[-0.01em]">{{ card.displayName }}</h3>
      <div v-if="card.account" class="flex flex-col items-end gap-0.5 text-right text-sm text-muted-foreground">
        <p data-connected>Connected as {{ card.account }} since {{ connectedDate }}</p>
        <p v-if="card.address" data-address class="font-mono text-xs">{{ card.address }}</p>
      </div>
    </div>

    <p class="text-sm leading-relaxed text-muted-foreground">{{ card.secretHelp }}</p>
    <a v-if="card.helpUrl" data-help :href="card.helpUrl" target="_blank" rel="noopener noreferrer" class="w-fit text-sm text-primary underline-offset-4 hover:underline">
      How to make a token
    </a>

    <p data-scope-note class="rounded-xl border border-border bg-secondary/40 px-3.5 py-2.5 text-sm leading-relaxed text-muted-foreground">
      Agents can only use this connection in your private chat, and only at the address you connect. Sensitive actions still ask for your approval.
    </p>

    <p v-if="error" data-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-semibold text-destructive">{{ error }}</p>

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
          v-if="card.id"
          type="button"
          variant="outline"
          data-remove
          class="min-h-9 shrink-0 pointer-coarse:min-h-11 sm:self-end"
          :disabled="busy"
          @click="emit('remove')"
        >
          Remove
        </Button>
      </div>
    </form>
  </li>
</template>
