<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { computed, useId } from 'vue'
import { RouterLink } from 'vue-router'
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
  escalationModelMissing: boolean
}>()

const emit = defineEmits<{
  addBackup: []
}>()

const fallbacks = defineModel<FallbackDraft[]>('fallbacks', { required: true })
const escalationProvider = defineModel<string>('escalationProvider', { required: true })
const escalationModel = defineModel<string>('escalationModel', { required: true })
const modelRouting = defineModel<ModelRoutingPolicy>('modelRouting', { required: true })

const escProviderId = useId()
const escModelId = useId()
const routingEnabledId = useId()
const routingDescId = useId()
const highEffortId = useId()
const doomLoopId = useId()
const verificationId = useId()
const contextOverflowId = useId()
const complexTaskId = useId()
const advisorBeforeEscalationId = useId()

const hasEscalation = computed(() => Boolean(escalationProvider.value && escalationModel.value.trim()))
const canClearEscalation = computed(() => Boolean(escalationProvider.value || escalationModel.value.trim()))

function clearEscalation() {
  escalationProvider.value = ''
  escalationModel.value = ''
  if (modelRouting.value.enabled) {
    modelRouting.value = { ...modelRouting.value, enabled: false }
  }
}

function removeBackup(index: number) {
  fallbacks.value = fallbacks.value.filter((_, idx) => idx !== index)
}
</script>

<template>
  <div class="space-y-5">
    <FieldSet data-escalation-section>
      <FieldLegend variant="label">Escalation model</FieldLegend>
      <FieldDescription>Optional stronger model used for in-chat retries and automatic per-turn escalation.</FieldDescription>
      <div class="grid gap-2 sm:grid-cols-[1fr_1fr_auto] sm:items-center">
        <Select v-model="escalationProvider">
          <SelectTrigger :id="escProviderId" data-escalation-provider class="w-full" aria-label="Escalation provider">
            <SelectValue placeholder="Choose a provider" />
          </SelectTrigger>
          <SelectContent>
            <SelectGroup>
              <SelectItem v-for="p in providers" :key="p" :value="p">{{ p }}</SelectItem>
            </SelectGroup>
          </SelectContent>
        </Select>
        <Input
          :id="escModelId"
          v-model="escalationModel"
          data-escalation-model
          autocorrect="off"
          autocapitalize="none"
          spellcheck="false"
          aria-label="Escalation model"
          placeholder="Stronger model ID"
        />
        <Button
          v-if="canClearEscalation"
          type="button"
          size="sm"
          variant="outline"
          data-escalation-clear
          class="pointer-coarse:min-h-11"
          @click="clearEscalation"
        >
          Clear
        </Button>
      </div>
      <FieldError v-if="escalationModelMissing" role="alert" data-escalation-error>
        Choose both a provider and a model ID, or clear the escalation model.
      </FieldError>

      <FieldDescription v-if="!hasEscalation" data-model-routing-hint>
        Set an escalation model above to configure automatic per-turn escalation.
      </FieldDescription>

      <div v-else data-model-routing class="mt-3 space-y-4 border-t border-border/60 pt-4">
        <Field>
          <label class="flex min-h-12 cursor-pointer items-start gap-3">
            <Checkbox
              :id="routingEnabledId"
              v-model="modelRouting.enabled"
              data-model-routing-enabled
              class="mt-0.5"
              :aria-describedby="routingDescId"
            />
            <span class="flex min-w-0 flex-col gap-0.5">
              <span class="text-sm font-medium text-foreground">Automatic escalation</span>
              <span :id="routingDescId" class="text-xs leading-normal text-muted-foreground">
                Starts each turn on the primary model, escalates to the stronger model for that turn when a selected condition hits, and returns to primary next turn.
              </span>
            </span>
          </label>
        </Field>

        <FieldSet v-if="modelRouting.enabled" data-model-routing-triggers class="gap-2">
          <FieldLegend variant="label">Escalate when</FieldLegend>
          <div class="divide-y divide-border/60 border-y border-border/60">
            <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
              <Checkbox :id="highEffortId" v-model="modelRouting.escalateOnHighEffort" data-routing-high-effort class="mt-0.5" />
              <span class="flex min-w-0 flex-col gap-0.5">
                <span class="text-sm font-medium text-foreground">High reasoning effort</span>
                <span class="text-xs leading-normal text-muted-foreground">The turn requests high reasoning depth.</span>
              </span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
              <Checkbox :id="doomLoopId" v-model="modelRouting.escalateOnDoomLoop" data-routing-doom-loop class="mt-0.5" />
              <span class="flex min-w-0 flex-col gap-0.5">
                <span class="text-sm font-medium text-foreground">Repeated tool loop</span>
                <span class="text-xs leading-normal text-muted-foreground">The agent hits the loop circuit breaker.</span>
              </span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
              <Checkbox :id="verificationId" v-model="modelRouting.escalateOnVerificationFailure" data-routing-verification class="mt-0.5" />
              <span class="flex min-w-0 flex-col gap-0.5">
                <span class="text-sm font-medium text-foreground">Verification check fails</span>
                <span class="text-xs leading-normal text-muted-foreground">A post-turn verification check does not pass.</span>
              </span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
              <Checkbox :id="contextOverflowId" v-model="modelRouting.escalateOnContextOverflow" data-routing-context-overflow class="mt-0.5" />
              <span class="flex min-w-0 flex-col gap-0.5">
                <span class="text-sm font-medium text-foreground">Context overflow after compaction</span>
                <span class="text-xs leading-normal text-muted-foreground">The prompt still exceeds the context window after compaction.</span>
              </span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
              <Checkbox :id="complexTaskId" v-model="modelRouting.escalateOnComplexTask" data-routing-complex-task class="mt-0.5" />
              <span class="flex min-w-0 flex-col gap-0.5">
                <span class="text-sm font-medium text-foreground">Complex task detected</span>
                <span class="text-xs leading-normal text-muted-foreground">
                  The org
                  <RouterLink
                    to="/admin/agents?tab=capabilities"
                    data-routing-classifier-link
                    class="font-medium text-foreground underline underline-offset-4 hover:text-primary"
                    @click.stop
                  >decision classifier</RouterLink>
                  flags the prompt as complex.
                </span>
              </span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
              <Checkbox :id="advisorBeforeEscalationId" v-model="modelRouting.useAdvisorBeforeEscalation" data-routing-advisor-before-escalation class="mt-0.5" />
              <span class="flex min-w-0 flex-col gap-0.5">
                <span class="text-sm font-medium text-foreground">Consult advisor before escalating</span>
                <span class="text-xs leading-normal text-muted-foreground">Asks the stronger model for read-only guidance on the first tool loop or verification failure while keeping the primary prompt cache warm.</span>
              </span>
            </label>
          </div>
        </FieldSet>

        <FieldError v-if="routingInvalid" role="alert" data-model-routing-error>
          Select at least one escalation trigger when automatic escalation is enabled.
        </FieldError>
      </div>
    </FieldSet>

    <div class="border-t border-border/60 pt-4">
      <FieldSet data-backups>
      <FieldLegend variant="label">Fallback models</FieldLegend>
      <FieldDescription>Tried in order if the primary provider is down, rate-limited, or refuses its key.</FieldDescription>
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
      </FieldSet>
    </div>
  </div>
</template>
