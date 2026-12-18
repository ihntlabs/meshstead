<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { useId } from 'vue'
import type { ModelRoutingPolicy } from '@/features/chat/types'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldError, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'

export interface FallbackDraft {
  id: string
  provider: string
  model: string
}

defineProps<{
  providers: string[]
  maxBackups: number
  routingInvalid: boolean
}>()

const emit = defineEmits<{
  addBackup: []
}>()

const fallbacks = defineModel<FallbackDraft[]>('fallbacks', { required: true })
const modelRouting = defineModel<ModelRoutingPolicy>('modelRouting', { required: true })

const routingEnabledId = useId()
const routingDescId = useId()
const highEffortId = useId()
const doomLoopId = useId()
const verificationId = useId()
const contextOverflowId = useId()
const complexTaskId = useId()

function removeBackup(index: number) {
  const next = fallbacks.value.filter((_, idx) => idx !== index)
  fallbacks.value = next
  if (next.length === 0 && modelRouting.value.enabled) {
    modelRouting.value = { ...modelRouting.value, enabled: false }
  }
}
</script>

<template>
  <FieldSet data-backups>
    <FieldLegend variant="label">Fallback models</FieldLegend>
    <FieldDescription>Tried in order if the primary model fails.</FieldDescription>
    <div v-for="(backup, i) in fallbacks" :key="backup.id" data-backup class="grid gap-2 sm:grid-cols-[1fr_1fr_auto] sm:items-center">
      <Select v-model="backup.provider">
        <SelectTrigger :id="`agent-backup-provider-${i}`" class="w-full" :aria-label="`Fallback ${i + 1} provider`">
          <SelectValue placeholder="Choose a provider" />
        </SelectTrigger>
        <SelectContent>
          <SelectGroup>
            <SelectItem v-for="p in providers" :key="p" :value="p">{{ p }}</SelectItem>
          </SelectGroup>
        </SelectContent>
      </Select>
      <Input
        :id="`agent-backup-model-${i}`"
        v-model="backup.model"
        autocorrect="off"
        autocapitalize="none"
        spellcheck="false"
        :aria-label="`Fallback ${i + 1} model`"
        placeholder="Model"
        required
      />
      <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" :aria-label="`Remove fallback ${i + 1}`" @click="removeBackup(i)">
        Remove fallback
      </Button>
    </div>
    <div v-if="fallbacks.length < maxBackups">
      <Button type="button" size="sm" variant="outline" data-add-backup class="pointer-coarse:min-h-11" @click="emit('addBackup')">
        <Plus data-icon="inline-start" />
        Add fallback
      </Button>
    </div>
    <FieldDescription v-if="fallbacks.length === 0" data-model-routing-hint>
      Add a fallback model to unlock verification-gated local-first routing.
    </FieldDescription>

    <div v-else data-model-routing class="mt-2 space-y-3 rounded-xl border border-border/70 bg-background/60 p-3.5">
      <Field>
        <label class="flex min-h-12 cursor-pointer items-start gap-3.5">
          <Checkbox
            :id="routingEnabledId"
            v-model="modelRouting.enabled"
            data-model-routing-enabled
            class="mt-0.5"
            :aria-describedby="routingDescId"
          />
          <span class="flex flex-col gap-0.5">
            <span class="font-semibold">Verification-gated escalation (local-first routing)</span>
            <span :id="routingDescId" class="text-xs text-muted-foreground">
              Starts each turn on the primary model and escalates to a fallback only for that turn when a selected check fails. Next turn returns to primary.
            </span>
          </span>
        </label>
      </Field>

      <div v-if="modelRouting.enabled" data-model-routing-triggers class="grid gap-2 pl-2 sm:grid-cols-2">
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
          <Checkbox :id="highEffortId" v-model="modelRouting.escalateOnHighEffort" data-routing-high-effort />
          <span>High reasoning effort</span>
        </label>
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
          <Checkbox :id="doomLoopId" v-model="modelRouting.escalateOnDoomLoop" data-routing-doom-loop />
          <span>Doom-loop circuit break</span>
        </label>
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
          <Checkbox :id="verificationId" v-model="modelRouting.escalateOnVerificationFailure" data-routing-verification />
          <span>Verification check failed</span>
        </label>
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
          <Checkbox :id="contextOverflowId" v-model="modelRouting.escalateOnContextOverflow" data-routing-context-overflow />
          <span>Context overflow after compaction</span>
        </label>
        <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm sm:col-span-2">
          <Checkbox :id="complexTaskId" v-model="modelRouting.escalateOnComplexTask" data-routing-complex-task />
          <span>Complex task (Decision classifier)</span>
        </label>
      </div>

      <FieldError v-if="routingInvalid" role="alert" data-model-routing-error>
        Select at least one escalation trigger when verification-gated routing is enabled.
      </FieldError>
    </div>
  </FieldSet>
</template>
