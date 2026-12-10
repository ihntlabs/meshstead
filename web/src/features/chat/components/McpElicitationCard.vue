<script setup lang="ts">
import { Check, Info, MessageSquareMore, X } from '@lucide/vue'
import { computed, reactive, ref, useId, watch } from 'vue'
import { Alert } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/shared/ui/select'
import type { McpElicitation, McpElicitationField, McpElicitationRespondPayload } from '../types'

const props = defineProps<{
  elicitation: McpElicitation
  busy?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  respond: [payload: McpElicitationRespondPayload]
}>()

const baseId = useId()
const values = reactive<Record<string, string | boolean>>({})
const localError = ref<string | null>(null)

function initDefaults() {
  for (const field of props.elicitation.fields) {
    if (field.type === 'boolean') {
      values[field.name] = typeof field.defaultValue === 'boolean' ? field.defaultValue : false
    } else if (field.defaultValue !== null && field.defaultValue !== undefined) {
      values[field.name] = String(field.defaultValue)
    } else {
      values[field.name] = ''
    }
  }
}

initDefaults()

watch(
  () => props.elicitation.id,
  () => {
    localError.value = null
    initDefaults()
  },
)

watch(
  () => props.elicitation.status,
  (status) => {
    if (status !== 'pending') {
      for (const k of Object.keys(values)) {
        values[k] = typeof values[k] === 'boolean' ? false : ''
      }
      localError.value = null
    }
  },
)

const displayedError = computed(() => localError.value || props.error || null)

function inputTypeFor(field: McpElicitationField): string {
  if (field.type === 'number' || field.type === 'integer') return 'number'
  switch (field.format) {
    case 'email':
      return 'email'
    case 'uri':
      return 'url'
    case 'date':
      return 'date'
    case 'date-time':
      return 'datetime-local'
    default:
      return 'text'
  }
}

function fieldId(name: string) {
  return `${baseId}-${name}`
}

function onSubmit() {
  localError.value = null
  const content: Record<string, string | number | boolean> = {}

  for (const field of props.elicitation.fields) {
    const label = field.title || field.name
    if (field.type === 'boolean') {
      content[field.name] = Boolean(values[field.name])
      continue
    }

    const raw = String(values[field.name] ?? '')
    if (raw.trim() === '') {
      if (field.required) {
        localError.value = `${label} is required.`
        return
      }
      continue
    }

    if (field.type === 'number' || field.type === 'integer') {
      const parsed = Number(raw)
      if (!Number.isFinite(parsed)) {
        localError.value = `${label} must be a valid number.`
        return
      }
      if (field.type === 'integer' && !Number.isInteger(parsed)) {
        localError.value = `${label} must be a whole number.`
        return
      }
      content[field.name] = parsed
    } else {
      content[field.name] = raw
    }
  }

  emit('respond', { action: 'accept', content })
}
</script>

<template>
  <Alert
    data-mcp-elicitation-card
    :data-elicitation-status="elicitation.status"
    class="flex min-w-0 flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5"
  >
    <div class="flex items-start gap-3">
      <span
        class="grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong"
        aria-hidden="true"
      >
        <Check v-if="elicitation.status === 'accepted'" class="size-5" />
        <X v-else-if="elicitation.status === 'declined' || elicitation.status === 'cancelled' || elicitation.status === 'timedOut'" class="size-5" />
        <MessageSquareMore v-else class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-1 pt-0.5">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="inline-flex items-center gap-1.5 text-xs font-medium text-notice-foreground/75">
            <span data-elicitation-eyebrow>MCP · Input requested</span>
          </span>
          <Badge
            v-if="elicitation.status === 'accepted'"
            data-elicitation-badge="accepted"
            variant="outline"
            class="border-status-success/30 bg-status-success/15 text-status-success"
          >
            ✓ Submitted
          </Badge>
          <Badge
            v-else-if="elicitation.status === 'declined'"
            data-elicitation-badge="declined"
            variant="outline"
            class="border-muted-foreground/30 bg-muted/60 text-muted-foreground"
          >
            Declined
          </Badge>
          <Badge
            v-else-if="elicitation.status === 'cancelled'"
            data-elicitation-badge="cancelled"
            variant="outline"
            class="border-muted-foreground/30 bg-muted/60 text-muted-foreground"
          >
            Cancelled
          </Badge>
          <Badge
            v-else-if="elicitation.status === 'timedOut'"
            data-elicitation-badge="timedOut"
            variant="outline"
            class="border-muted-foreground/30 bg-muted/60 text-muted-foreground"
          >
            Timed out
          </Badge>
          <Badge
            v-else
            data-elicitation-badge="pending"
            variant="outline"
            class="border-notice-border bg-card/70 text-notice-foreground"
          >
            Pending
          </Badge>
        </div>

        <div class="flex flex-wrap items-center gap-2">
          <p data-elicitation-server class="text-[1.0625rem] leading-snug font-semibold break-words">
            {{ elicitation.serverName }}
          </p>
          <code
            data-elicitation-tool
            class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-xs text-notice-foreground/85"
          >{{ elicitation.toolName }}</code>
        </div>
        <p data-elicitation-message class="text-sm leading-relaxed break-words text-notice-foreground/90">
          {{ elicitation.message }}
        </p>
      </div>
    </div>

    <div
      data-elicitation-notice
      class="flex items-start gap-2 rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs text-card-foreground"
    >
      <Info class="mt-0.5 size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
      <span>
        Your response is sent directly to <strong>{{ elicitation.serverName }}</strong>, is not stored in Vault, and may be echoed back into the conversation.
      </span>
    </div>

    <form
      v-if="elicitation.status === 'pending' && elicitation.canAccept"
      data-elicitation-form
      class="flex flex-col gap-3"
      @submit.prevent="onSubmit"
    >
      <div
        v-for="field in elicitation.fields"
        :key="field.name"
        class="flex flex-col gap-1.5"
      >
        <template v-if="field.type === 'boolean'">
          <div class="flex items-center gap-2.5 pt-1">
            <Checkbox
              :id="fieldId(field.name)"
              :model-value="Boolean(values[field.name])"
              :data-elicitation-input="field.name"
              :disabled="busy"
              @update:model-value="(val) => { values[field.name] = Boolean(val) }"
            />
            <Label :for="fieldId(field.name)" class="cursor-pointer">
              {{ field.title || field.name }}
              <span v-if="field.required" class="text-destructive" aria-hidden="true">*</span>
            </Label>
          </div>
          <p v-if="field.description" class="text-xs text-muted-foreground">
            {{ field.description }}
          </p>
        </template>

        <template v-else-if="field.type === 'string' && field.enumValues">
          <Label :for="fieldId(field.name)">
            {{ field.title || field.name }}
            <span v-if="field.required" class="text-destructive" aria-hidden="true">*</span>
          </Label>
          <Select
            :model-value="String(values[field.name] ?? '')"
            :disabled="busy"
            @update:model-value="(val) => { values[field.name] = val == null ? '' : String(val) }"
          >
            <SelectTrigger :id="fieldId(field.name)" :data-elicitation-input="field.name">
              <SelectValue placeholder="Select an option" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem
                v-for="(option, idx) in field.enumValues"
                :key="option"
                :value="option"
              >
                {{ field.enumNames?.[idx] ?? option }}
              </SelectItem>
            </SelectContent>
          </Select>
          <p v-if="field.description" class="text-xs text-muted-foreground">
            {{ field.description }}
          </p>
        </template>

        <template v-else>
          <Label :for="fieldId(field.name)">
            {{ field.title || field.name }}
            <span v-if="field.required" class="text-destructive" aria-hidden="true">*</span>
          </Label>
          <Input
            :id="fieldId(field.name)"
            :model-value="String(values[field.name] ?? '')"
            :data-elicitation-input="field.name"
            :type="inputTypeFor(field)"
            :minlength="field.minLength ?? undefined"
            :maxlength="field.maxLength ?? undefined"
            :min="field.minimum ?? undefined"
            :max="field.maximum ?? undefined"
            :step="field.type === 'integer' ? '1' : field.type === 'number' ? 'any' : undefined"
            :required="field.required"
            :disabled="busy"
            @update:model-value="(val) => { values[field.name] = String(val ?? '') }"
          />
          <p v-if="field.description" class="text-xs text-muted-foreground">
            {{ field.description }}
          </p>
        </template>
      </div>

      <p
        v-if="displayedError"
        data-elicitation-error
        role="alert"
        class="text-sm font-medium text-destructive"
      >
        {{ displayedError }}
      </p>

      <div class="flex flex-wrap items-center gap-2 pt-0.5">
        <Button data-elicitation-submit type="submit" size="lg" :disabled="busy">
          {{ busy ? 'Sending…' : 'Submit' }}
        </Button>
        <Button
          v-if="elicitation.canDecline"
          data-elicitation-decline
          type="button"
          variant="outline"
          size="lg"
          :disabled="busy"
          @click="emit('respond', { action: 'decline' })"
        >
          Decline
        </Button>
        <Button
          v-if="elicitation.canDecline"
          data-elicitation-cancel
          type="button"
          variant="ghost"
          size="lg"
          :disabled="busy"
          @click="emit('respond', { action: 'cancel' })"
        >
          Cancel
        </Button>
      </div>
    </form>

    <div
      v-else-if="elicitation.status === 'pending'"
      class="flex flex-wrap items-center justify-between gap-2 text-sm text-notice-foreground/80"
    >
      <p data-elicitation-waiting>Waiting for {{ elicitation.targetPersonName }} to respond.</p>
      <Button
        v-if="elicitation.canDecline"
        data-elicitation-decline
        type="button"
        variant="outline"
        size="lg"
        :disabled="busy"
        @click="emit('respond', { action: 'decline' })"
      >
        Decline
      </Button>
    </div>

    <p v-else-if="elicitation.status === 'accepted'" data-elicitation-outcome class="text-sm font-medium text-status-success">
      ✓ Response sent to {{ elicitation.serverName }}.
    </p>
    <p v-else-if="elicitation.status === 'declined'" data-elicitation-outcome class="text-sm text-muted-foreground">
      Declined.
    </p>
    <p v-else-if="elicitation.status === 'timedOut'" data-elicitation-outcome class="text-sm text-muted-foreground">
      Timed out waiting for response.
    </p>
    <p v-else data-elicitation-outcome class="text-sm text-muted-foreground">
      Cancelled.
    </p>
  </Alert>
</template>
